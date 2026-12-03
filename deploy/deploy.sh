#!/bin/bash
# Instella server deployment (Linux): back up, upgrade and restore a Docker Compose install, by hand or
# unattended from cron. docs/server-deployment.md describes the deployment directory and the commands.
#
# deploy-contract: 1
# This file is the entry point of the deploy/ directory, which each server release also ships as the
# asset instella-deploy-<version>.tar.gz. The other files in it may change between releases; this
# file's name and the commands below may not.
# Automatic upgrades ("auto", run from cron) use two copies of the directory: the installed version's
# (scripts/current/deploy.sh) backs up and, if the upgrade fails, restores; the new release's, from its
# asset, pulls and upgrades. So old code handles the old install and new code
# the new one. Keep these commands, their arguments and their output working in every version:
#   backup                                   stop the server, back up, print the backup's path
#   restore <backup>                         put a backup back and start it
#   pull <version>                           fetch the image
#   upgrade <version> [--from <v>] [--backup <dir>]  replace the running version (no backup)
#   auto                                     the cron entry point

set -euo pipefail

DEPLOY_DIR="${DEPLOY_DIR:-/opt/instella}"
BACKUP_DIR="${BACKUP_DIR:-}"
SCRIPT_PATH="$(readlink -f "${BASH_SOURCE[0]}")"
SCRIPT_DIR="$(dirname "$SCRIPT_PATH")"
COMPOSE_BASE="docker-compose.yml"
COMPOSE_OVERRIDE="docker-compose.override.yml"
DEFAULT_REPO="djgosnell/Instella"

if [[ -t 2 ]]; then
    RED='\033[0;31m'; GREEN='\033[0;32m'; YELLOW='\033[1;33m'; CYAN='\033[0;36m'; NC='\033[0m'
else
    RED=''; GREEN=''; YELLOW=''; CYAN=''; NC=''
fi

# Messages go to stderr: stdout carries only results (the backup path, the staged directory).
# Without a terminal (cron) each line gets a timestamp.
stamp() {
    if [[ ! -t 2 ]]; then printf '%s ' "$(date '+%Y-%m-%d %H:%M:%S')"; fi
}
log_info()    { echo -e "$(stamp)${CYAN}[INFO]${NC} $1" >&2; }
log_success() { echo -e "$(stamp)${GREEN}[OK]${NC} $1" >&2; }
log_warn()    { echo -e "$(stamp)${YELLOW}[WARN]${NC} $1" >&2; }
log_error()   { echo -e "$(stamp)${RED}[ERROR]${NC} $1" >&2; }
die()         { log_error "$1"; exit "${2:-1}"; }

usage() {
    cat >&2 <<'EOF'
Usage: deploy.sh <command> ...     (DEPLOY_DIR, default /opt/instella, is the deployment directory)

  deploy.sh <version> [--pull | --load | --no-load] [--no-backup] [--dry-run]
        Deploy a version by hand: get the image, back up, upgrade. --pull fetches it from the registry
        (INSTELLA_IMAGE in .env), --load loads instella-server-<version>.tar. After a healthy start only
        the backup just made is kept.
  deploy.sh backup                  Stop the server and back it up; prints the backup's path
  deploy.sh restore <backup>        Restore a backup (a folder name in the backup directory, or a path)
  deploy.sh --restore <backup>      The same
  deploy.sh pull <version>          Pull the image
  deploy.sh upgrade <version> [--from <version>] [--backup <dir>]
        Replace the running version without backing up (the installed version's script did that)
  deploy.sh stage <version> [--activate]
        Download the deployment files of release server-v<version> (its instella-deploy-<version>.tar.gz)
        into scripts/releases/<version>; --activate makes them the installed scripts (scripts/current)
  deploy.sh auto                    Upgrade to the newest release, if there is one (run from cron)

.env settings: VERSION, INSTELLA_IMAGE, INSTELLA_PORT (compose); INSTELLA_BACKUP_DIR (default backup),
INSTELLA_REPO (default djgosnell/Instella), INSTELLA_PRERELEASES (true to include pre-releases),
INSTELLA_HEALTH_SECONDS (default 90).
EOF
    exit 1
}

# --- .env --------------------------------------------------------------------------------------

fix_env_line_endings() {
    if [[ -f .env ]] && grep -q $'\r' .env; then
        log_warn "Converting .env to Unix line endings..."
        sed -i 's/\r$//' .env
    fi
}

get_env_value() {
    if [[ -f .env ]]; then
        grep -E "^$1=" .env | tail -n1 | cut -d= -f2- | tr -d '\r' || true
    fi
}

set_env_value() {
    local key="$1" value="$2" tmp found=false line
    tmp=$(mktemp "$DEPLOY_DIR/.env.XXXXXX")
    if [[ -f .env ]]; then
        while IFS= read -r line || [[ -n "$line" ]]; do
            if [[ "$line" == "$key="* ]]; then
                echo "$key=$value"
                found=true
            else
                echo "$line"
            fi
        done < .env > "$tmp"
        chmod --reference=.env "$tmp"
    fi
    if [[ "$found" == false ]]; then
        echo "$key=$value" >> "$tmp"
    fi
    mv "$tmp" .env
}

# cd to the deployment directory and resolve the settings that depend on it.
enter_deploy_dir() {
    if [[ ! -d "$DEPLOY_DIR" ]]; then
        die "Deployment directory not found: $DEPLOY_DIR (set DEPLOY_DIR)"
    fi
    cd "$DEPLOY_DIR"
    DEPLOY_DIR="$(pwd -P)"
    fix_env_line_endings
    if [[ -z "$BACKUP_DIR" ]]; then
        BACKUP_DIR="$(get_env_value INSTELLA_BACKUP_DIR)"
        BACKUP_DIR="${BACKUP_DIR:-backup}"
    fi
    if [[ "$BACKUP_DIR" != /* ]]; then
        BACKUP_DIR="$DEPLOY_DIR/$BACKUP_DIR"
    fi
    export DEPLOY_DIR BACKUP_DIR
}

image_name() {
    local name
    name="$(get_env_value INSTELLA_IMAGE)"
    echo "${name:-instella-server}"
}

repo_name() {
    local name
    name="$(get_env_value INSTELLA_REPO)"
    echo "${name:-$DEFAULT_REPO}"
}

# --- compose ---------------------------------------------------------------------------------

# Compose reads docker-compose.yml and docker-compose.override.yml from the deployment directory.
compose() {
    docker compose "$@" 1>&2
}

# Another compose file name would be picked before docker-compose.yml and skip the override.
check_compose_files() {
    local f
    if [[ ! -f "$COMPOSE_BASE" ]]; then
        die "Compose file not found: $DEPLOY_DIR/$COMPOSE_BASE"
    fi
    for f in compose.yaml compose.yml docker-compose.yaml; do
        if [[ -e "$f" ]]; then
            die "$DEPLOY_DIR/$f would be used instead of $COMPOSE_BASE. Move your settings to $COMPOSE_OVERRIDE and remove it."
        fi
    done
}

# The container runs as uid/gid 1654 (the .NET image's "app" user). Creates config/ and
# packages/ and, as root, gives them to that user; otherwise prints the command to run.
prepare_volumes() {
    local dir
    for dir in config packages; do
        if [[ ! -d "$dir" ]]; then
            mkdir -p "$dir"
            log_info "Created $dir directory"
        fi
    done
    if [[ $EUID -eq 0 ]]; then
        chown -R 1654:1654 config packages
    elif [[ "$(stat -c '%u' config)" != "1654" || "$(stat -c '%u' packages)" != "1654" ]]; then
        log_warn "config/ and packages/ must belong to uid 1654 (the container's user). Run:"
        log_info "  sudo chown -R 1654:1654 config packages"
    fi
}

# Waits for the server container to report healthy (INSTELLA_HEALTH_SECONDS, default 90).
wait_for_healthy() {
    local id status="starting" seconds waited=0
    seconds="$(get_env_value INSTELLA_HEALTH_SECONDS)"
    seconds="${seconds:-90}"
    id=$(docker compose ps -q instella-server)
    if [[ -z "$id" ]]; then
        log_error "The instella-server container is not running"
        return 1
    fi
    while (( waited < seconds )); do
        status=$(docker inspect --format '{{.State.Health.Status}}' "$id" 2>/dev/null || echo "missing")
        if [[ "$status" == "healthy" ]]; then
            return 0
        fi
        if [[ "$status" == "unhealthy" ]]; then
            break
        fi
        sleep 2
        waited=$((waited + 2))
    done
    log_error "The server did not become healthy (status: $status). Last health check output:"
    docker inspect --format '{{range .State.Health.Log}}{{.Output}}{{end}}' "$id" 2>/dev/null | tail -n 5 >&2 || true
    return 1
}

# --- versions --------------------------------------------------------------------------------

is_release_version() {
    [[ "$1" =~ ^[0-9]+(\.[0-9]+)*(-[0-9A-Za-z.]+)?$ ]]
}

# True when $1 is a later version than $2. A release sorts above its own pre-releases (0.2.0 > 0.2.0-rc.1).
version_gt() {
    local a="$1" b="$2" a_base a_pre="" b_base b_pre="" top
    if [[ "$a" == "$b" ]]; then
        return 1
    fi
    a_base="${a%%-*}"
    b_base="${b%%-*}"
    if [[ "$a" == *-* ]]; then a_pre="${a#*-}"; fi
    if [[ "$b" == *-* ]]; then b_pre="${b#*-}"; fi
    if [[ "$a_base" != "$b_base" ]]; then
        top=$(printf '%s\n%s\n' "$a_base" "$b_base" | sort -V | tail -n1)
        [[ "$top" == "$a_base" ]]
        return
    fi
    if [[ -z "$a_pre" ]]; then
        return 0
    fi
    if [[ -z "$b_pre" ]]; then
        return 1
    fi
    top=$(printf '%s\n%s\n' "$a_pre" "$b_pre" | sort -V | tail -n1)
    [[ "$top" == "$a_pre" ]]
}

# --- backup and restore ----------------------------------------------------------------------

# Copy a directory preserving modes and ownership. Package blobs are content-addressed and
# never modified in place, so hard links (cp -al) snapshot them without doubling disk use;
# a plain copy is the fallback when the backup is on another file system.
copy_tree() {
    local src="$1" dest="$2" link="${3:-false}"
    if [[ "$link" == true ]] && cp -al "$src" "$dest" 2>/dev/null; then
        return 0
    fi
    rm -rf "$dest"
    cp -a "$src" "$dest"
}

# Each step returns on failure: this runs in an "if", where set -e does not apply.
backup_into() {
    local dest="$1" f
    mkdir -p "$dest" || return 1
    for f in .env "$COMPOSE_BASE" "$COMPOSE_OVERRIDE"; do
        if [[ -f "$f" ]]; then
            cp -p "$f" "$dest/$f" || return 1
        fi
    done
    if [[ -d config ]]; then
        copy_tree config "$dest/config" || return 1
    fi
    if [[ -d packages ]]; then
        copy_tree packages "$dest/packages" true || return 1
    fi
}

# Stops the server (a live SQLite database can be copied mid-write), backs up .env, the compose
# files, config/ and packages/, and prints the backup's path. The server stays stopped; on failure
# it is started again and nothing is left behind.
cmd_backup() {
    local version dest size base n
    enter_deploy_dir
    version="$(get_env_value VERSION)"
    version="${version:-unknown}"
    dest="$BACKUP_DIR/instella-${version}-$(date +%Y%m%d_%H%M%S)"
    n=2
    base="$dest"
    while [[ -e "$dest" ]]; do
        dest="${base}_$n"
        n=$((n + 1))
    done

    log_info "Stopping the server for a consistent copy..."
    if [[ -f "$COMPOSE_BASE" ]]; then
        compose stop || true
    fi
    log_info "Backing up to $dest"
    if ! backup_into "$dest"; then
        rm -rf "$dest"
        if [[ -f "$COMPOSE_BASE" ]]; then
            compose start || true
        fi
        die "Backup failed; the server was started again unchanged"
    fi
    size=$(du -sh "$dest" | cut -f1)
    log_success "Backup complete: $(basename "$dest") ($size)"
    echo "$dest"
}

cmd_restore() {
    local name="${1:-}" path restore_version f
    if [[ -z "$name" ]]; then
        die "restore needs a backup folder name or path"
    fi
    enter_deploy_dir
    if [[ "$name" == */* ]]; then path="$name"; else path="$BACKUP_DIR/$name"; fi
    if [[ ! -d "$path" ]]; then
        log_error "Backup folder not found: $path"
        log_info "Available backups:"
        ls -1 "$BACKUP_DIR" >&2 2>/dev/null || echo "  (none)" >&2
        exit 1
    fi
    if [[ ! -f "$path/$COMPOSE_BASE" || ! -d "$path/config" ]]; then
        die "Backup is incomplete: $path needs $COMPOSE_BASE and config/"
    fi
    restore_version=$(grep -E '^VERSION=' "$path/.env" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
    log_info "Restoring $(basename "$path")${restore_version:+ (version $restore_version)}"

    if [[ -f "$COMPOSE_BASE" ]]; then
        compose down || true
    fi
    for f in .env "$COMPOSE_BASE" "$COMPOSE_OVERRIDE"; do
        if [[ -f "$path/$f" ]]; then
            cp -p "$path/$f" "$f"
        fi
    done
    # Replace the directories rather than copying into them (cp into config/ would make config/config).
    rm -rf config
    cp -a "$path/config" config
    if [[ -d "$path/packages" ]]; then
        rm -rf packages
        copy_tree "$path/packages" packages true
    else
        log_warn "The backup has no packages/; package storage left as is"
    fi
    fix_env_line_endings

    check_compose_files
    compose up -d --remove-orphans
    if ! wait_for_healthy; then
        die "Restored, but the server did not become healthy. Check: docker compose logs instella-server"
    fi
    log_success "Restore complete"
}

# Keeps only the given backup of those this script made (instella-*); other folders are left alone.
prune_backups() {
    local keep d
    keep="$(basename "$1")"
    shopt -s nullglob
    for d in "$BACKUP_DIR"/instella-*/; do
        d="${d%/}"
        if [[ "$(basename "$d")" != "$keep" ]]; then
            log_info "Removing older backup $(basename "$d")"
            rm -rf "$d"
        fi
    done
    shopt -u nullglob
}

# --- pull and upgrade ------------------------------------------------------------------------

cmd_pull() {
    local version="${1:-}"
    if [[ -z "$version" ]]; then
        die "pull needs a version"
    fi
    enter_deploy_dir
    log_info "Pulling $(image_name):$version..."
    docker pull "$(image_name):$version" 1>&2
    log_success "Image pulled"
}

# Replaces the running version: compose down, the release's compose file (when this script was
# staged with one), VERSION in .env, compose up, health check. Makes no backup.
cmd_upgrade() {
    local version="" from="" backup=""
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --from)   from="${2:-}"; shift 2 ;;
            --backup) backup="${2:-}"; shift 2 ;;
            -*)       die "upgrade: unknown option $1" ;;
            *)        version="$1"; shift ;;
        esac
    done
    if [[ -z "$version" ]]; then
        die "upgrade needs a version"
    fi
    enter_deploy_dir
    from="${from:-$(get_env_value VERSION)}"
    if ! docker image inspect "$(image_name):$version" &>/dev/null; then
        die "Image not found: $(image_name):$version (pull or load it first)"
    fi
    log_info "Upgrading ${from:-unknown} -> $version"

    if [[ -f "$COMPOSE_BASE" ]]; then
        compose down || true
    fi
    # A staged release (scripts/releases/<version>, marked by stage) brings its own compose file.
    if [[ -f "$SCRIPT_DIR/.staged-release" && -f "$SCRIPT_DIR/$COMPOSE_BASE" ]]; then
        cp "$SCRIPT_DIR/$COMPOSE_BASE" "$COMPOSE_BASE"
        log_info "Installed the release's $COMPOSE_BASE"
    fi
    # Steps a release needs when coming from an older version go here, keyed on $from.
    check_compose_files
    set_env_value VERSION "$version"
    prepare_volumes
    compose up -d --remove-orphans

    log_info "Waiting for health check..."
    if ! wait_for_healthy; then
        log_error "Version $version did not start. Logs: docker compose logs instella-server"
        if [[ -n "$backup" ]]; then
            log_info "To go back: $SCRIPT_PATH restore $backup"
        fi
        exit 1
    fi
    log_success "Version $version is running"
}

# Deploy by hand: image, backup, upgrade with this script. Keeps only the new backup once healthy.
cmd_deploy() {
    local version="" mode="none" skip_backup=false dry_run=false backup="" tar
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --pull)      mode="pull"; shift ;;
            --load)      mode="load"; shift ;;
            --no-load)   mode="none"; shift ;;
            --no-backup) skip_backup=true; shift ;;
            --dry-run)   dry_run=true; shift ;;
            -h|--help)   usage ;;
            -*)          die "Unknown option: $1" ;;
            *)           version="$1"; shift ;;
        esac
    done
    if [[ -z "$version" ]]; then
        usage
    fi
    enter_deploy_dir
    tar="$(image_name)-$version.tar"

    if [[ "$dry_run" == true ]]; then
        log_warn "DRY RUN - no changes will be made"
        log_info "Image: $(image_name):$version ($mode)"
        log_info "Current version: $(get_env_value VERSION)"
        if [[ "$skip_backup" == false ]]; then
            log_info "Would back up to $BACKUP_DIR/instella-$(get_env_value VERSION)-<timestamp>/"
        fi
        log_info "Would run: docker compose down; set VERSION=$version; docker compose up -d"
        return 0
    fi

    case "$mode" in
        pull) cmd_pull "$version" ;;
        load)
            if [[ ! -f "$tar" ]]; then
                die "Image archive not found: $DEPLOY_DIR/$tar"
            fi
            log_info "Loading $tar..."
            docker load -i "$tar" 1>&2
            ;;
    esac
    if ! docker image inspect "$(image_name):$version" &>/dev/null; then
        die "Image not found: $(image_name):$version"
    fi

    if [[ "$skip_backup" == false && -n "$(get_env_value VERSION)" ]]; then
        backup="$(cmd_backup)"
    elif [[ "$skip_backup" == true ]]; then
        log_warn "Skipping backup (--no-backup)"
    fi
    cmd_upgrade "$version" --backup "$backup"
    if [[ -n "$backup" ]]; then
        prune_backups "$backup"
    fi
    log_success "Deployment complete"
}

# --- automatic upgrades ----------------------------------------------------------------------

# Downloads the deployment files of release server-v<version> (the release asset
# instella-deploy-<version>.tar.gz, the deploy/ directory of that version) into
# scripts/releases/<version>/ and prints that directory.
cmd_stage() {
    local version="" activate=false url dir tmp
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --activate) activate=true; shift ;;
            -*)         die "stage: unknown option $1" ;;
            *)          version="$1"; shift ;;
        esac
    done
    if ! is_release_version "$version"; then
        die "stage needs a release version, not '$version'"
    fi
    enter_deploy_dir
    url="https://github.com/$(repo_name)/releases/download/server-v$version/instella-deploy-$version.tar.gz"
    dir="$DEPLOY_DIR/scripts/releases/$version"
    tmp="$dir.download"
    rm -rf "$tmp"
    mkdir -p "$tmp"
    if ! curl -fsSL --max-time 120 "$url" -o "$tmp.tar.gz"; then
        rm -rf "$tmp" "$tmp.tar.gz"
        die "Could not download $url"
    fi
    if ! tar -xzf "$tmp.tar.gz" -C "$tmp"; then
        rm -rf "$tmp" "$tmp.tar.gz"
        die "Could not unpack the deployment files of server-v$version"
    fi
    rm -f "$tmp.tar.gz"
    if [[ ! -f "$tmp/deploy.sh" ]] || ! grep -q '^# deploy-contract: 1$' "$tmp/deploy.sh" || ! bash -n "$tmp/deploy.sh"; then
        rm -rf "$tmp"
        die "The deploy.sh of server-v$version does not support automatic upgrades"
    fi
    chmod 755 "$tmp/deploy.sh"
    echo "$version" > "$tmp/.staged-release"
    rm -rf "$dir"
    mv "$tmp" "$dir"
    if [[ "$activate" == true ]]; then
        ln -sfn "releases/$version" "$DEPLOY_DIR/scripts/current"
        log_info "scripts/current -> releases/$version"
    fi
    echo "$dir"
}

# Prints the newest server release above $1 that is not in state/failed-versions, or nothing.
# A version with a suffix (0.2.0-rc.1) is a pre-release, skipped unless INSTELLA_PRERELEASES=true.
find_upgrade() {
    local current="$1" json tag v best="" pre
    pre="$(get_env_value INSTELLA_PRERELEASES)"
    json=$(curl -fsSL --max-time 30 -H 'Accept: application/vnd.github+json' \
        "https://api.github.com/repos/$(repo_name)/releases?per_page=100") || return 1
    while read -r tag; do
        v="${tag#server-v}"
        if ! is_release_version "$v"; then continue; fi
        if [[ "$v" == *-* && "$pre" != true ]]; then continue; fi
        if [[ -f state/failed-versions ]] && grep -qxF "$v" state/failed-versions; then continue; fi
        if ! version_gt "$v" "$current"; then continue; fi
        if [[ -z "$best" ]] || version_gt "$v" "$best"; then best="$v"; fi
    done < <(grep -o '"tag_name": *"server-v[^"]*"' <<<"$json" | sed -E 's/.*"(server-v[^"]*)"$/\1/' || true)
    echo "$best"
}

# Upgrade to the newest release. This copy (the installed version's) backs up and restores; the
# release's own deploy.sh pulls and upgrades. A failed upgrade is restored and the version recorded
# in state/failed-versions, which "auto" skips; delete the line to try it again.
cmd_auto() {
    local current target staged new backup
    enter_deploy_dir
    mkdir -p state
    exec 9>"$DEPLOY_DIR/state/deploy.lock"
    if ! flock -n 9; then
        exit 0
    fi

    current="$(get_env_value VERSION)"
    if ! is_release_version "$current"; then
        log_warn "VERSION=$current in .env is not a release version: automatic upgrades skip this install"
        exit 0
    fi
    if ! target="$(find_upgrade "$current")"; then
        die "Could not list the releases of $(repo_name); trying again next run"
    fi
    if [[ -z "$target" ]]; then
        exit 0
    fi

    log_info "Release $target is available (running $current)"
    staged="$(cmd_stage "$target")"
    new="$staged/deploy.sh"
    if ! "$new" pull "$target"; then
        die "Could not pull $target; the server was not touched. Trying again next run"
    fi
    if ! backup="$("$SCRIPT_PATH" backup)"; then
        die "Backup failed; the server is still on $current. Trying again next run"
    fi

    if "$new" upgrade "$target" --from "$current" --backup "$backup"; then
        ln -sfn "releases/$target" "$DEPLOY_DIR/scripts/current"
        prune_backups "$backup"
        prune_releases "$target" "$current"
        log_success "Upgraded $current -> $target"
        return 0
    fi

    log_error "The upgrade to $target failed; restoring $current"
    echo "$target" >> state/failed-versions
    if "$SCRIPT_PATH" restore "$backup"; then
        die "Restored $current. $target is listed in state/failed-versions and will not be tried again until removed"
    fi
    die "The restore failed too: the server may be down. Backup: $backup" 2
}

# Removes staged scripts other than the two named versions.
prune_releases() {
    local d name
    shopt -s nullglob
    for d in "$DEPLOY_DIR"/scripts/releases/*/; do
        name="$(basename "$d")"
        if [[ "$name" != "$1" && "$name" != "$2" ]]; then
            rm -rf "$d"
        fi
    done
    shopt -u nullglob
}

# --- main ------------------------------------------------------------------------------------

case "${1:-}" in
    backup)        shift; cmd_backup "$@" ;;
    restore)       shift; cmd_restore "$@" ;;
    --restore)     shift; cmd_restore "$@" ;;
    pull)          shift; cmd_pull "$@" ;;
    upgrade)       shift; cmd_upgrade "$@" ;;
    stage)         shift; cmd_stage "$@" ;;
    auto)          shift; cmd_auto "$@" ;;
    ""|-h|--help)  usage ;;
    *)             cmd_deploy "$@" ;;
esac
