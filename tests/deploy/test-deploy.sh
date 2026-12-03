#!/bin/bash
# Tests for deploy/deploy.sh with stand-ins for docker and curl: automatic upgrade, failed upgrade
# with restore, backup retention, release selection and a deploy by hand. Needs bash, flock and
# GNU coreutils; run it in a Linux container from the repository root:
#   docker run --rm -v "$PWD:/src:ro" debian:12 bash /src/tests/deploy/test-deploy.sh
set -euo pipefail

SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
STUB="$WORK/stub"
BIN="$WORK/bin"
export DEPLOY_DIR="$WORK/instella"
export STUB
mkdir -p "$STUB/assets" "$BIN" "$DEPLOY_DIR"
failures=0

pass() { echo "  ok   $1"; }
fail() { echo "  FAIL $1"; failures=$((failures + 1)); }
check() { if eval "$2"; then pass "$1"; else fail "$1"; fi; }

# docker: keeps the container's state in $STUB. The container is healthy unless its version (VERSION in
# the deployment's .env when it started) is listed in $STUB/bad-versions; such a version also changes
# the database as it starts.
cat > "$BIN/docker" <<'EOF'
#!/bin/bash
set -e
echo "docker $*" >> "$STUB/docker.log"
case "$1 $2" in
    "compose up")    grep -E '^VERSION=' "$DEPLOY_DIR/.env" | cut -d= -f2 > "$STUB/running"
                     # a version that fails has already changed the database (a migration)
                     if grep -qxF "$(cat "$STUB/running")" "$STUB/bad-versions" 2>/dev/null; then echo migrated > "$DEPLOY_DIR/config/instella.db"; fi
                     exit 0 ;;
    "compose down")  rm -f "$STUB/running"; exit 0 ;;
    "compose stop")  rm -f "$STUB/running"; exit 0 ;;
    "compose start") exit 0 ;;
    "compose ps")    if [[ -f "$STUB/running" ]]; then echo cid; fi; exit 0 ;;
    "image inspect") grep -qxF "$3" "$STUB/images" 2>/dev/null; exit ;;
    "pull "*)        echo "$2" >> "$STUB/images"; exit 0 ;;
esac
if [[ "$1" == inspect ]]; then
    if [[ "$*" == *Health.Log* ]]; then echo "health check output"; exit 0; fi
    if grep -qxF "$(cat "$STUB/running")" "$STUB/bad-versions" 2>/dev/null; then echo unhealthy; else echo healthy; fi
    exit 0
fi
echo "docker stub: unexpected: $*" >&2
exit 1
EOF

# curl: the GitHub releases list from $STUB/releases.json, release assets from $STUB/assets/<tag>/<file>.
cat > "$BIN/curl" <<'EOF'
#!/bin/bash
out="" url=""
while [[ $# -gt 0 ]]; do
    case "$1" in
        -o) out="$2"; shift 2 ;;
        -H|--max-time) shift 2 ;;
        -*) shift ;;
        *) url="$1"; shift ;;
    esac
done
case "$url" in
    https://api.github.com/repos/*/releases*) file="$STUB/releases.json" ;;
    https://github.com/*/releases/download/*) file="$STUB/assets/$(echo "$url" | cut -d/ -f8-)" ;;
    *) exit 22 ;;
esac
[[ -f "$file" ]] || exit 22
if [[ -n "$out" ]]; then cp "$file" "$out"; else cat "$file"; fi
EOF
chmod +x "$BIN/docker" "$BIN/curl"
export PATH="$BIN:$PATH"

releases() {
    local first=true t
    printf '[' > "$STUB/releases.json"
    for t in "$@"; do
        if [[ "$first" == false ]]; then printf ',' >> "$STUB/releases.json"; fi
        printf '{"tag_name": "%s", "prerelease": false}' "$t" >> "$STUB/releases.json"
        first=false
    done
    printf ']' >> "$STUB/releases.json"
}

# A release's asset instella-deploy-<version>.tar.gz: this repository's deploy/ directory, its compose
# file marked with the version, packed as the release job packs it.
publish() {
    local pack="$WORK/pack-$1"
    rm -rf "$pack"
    cp -a "$SRC/deploy" "$pack"
    echo "# release $1" >> "$pack/docker-compose.yml"
    mkdir -p "$STUB/assets/server-v$1"
    tar -czf "$STUB/assets/server-v$1/instella-deploy-$1.tar.gz" -C "$pack" .
}

backups() { ls -1 "$DEPLOY_DIR/backup" 2>/dev/null | tr '\n' ' '; }
env_version() { grep -E '^VERSION=' "$DEPLOY_DIR/.env" | cut -d= -f2; }

# An install on 0.1.0 whose scripts were set up by hand (deploy.sh stage 0.1.0 --activate).
cd "$DEPLOY_DIR"
printf 'VERSION=0.1.0\nINSTELLA_IMAGE=ghcr.io/djgosnell/instella-server\nINSTELLA_PORT=10.0.0.5:8580\n' > .env
cp "$SRC/deploy/docker-compose.yml" docker-compose.yml
echo "# local settings" > docker-compose.override.yml
mkdir -p config packages backup/instella-0.0.9-20260101_000000 backup/manual-copy
echo db > config/instella.db
echo blob > packages/aa
echo ghcr.io/djgosnell/instella-server:0.1.0 > "$STUB/images"
echo 0.1.0 > "$STUB/running"
publish 0.1.0
releases server-v0.1.0 packages-v0.1.0 cli-v0.1.0
"$SRC/deploy/deploy.sh" stage 0.1.0 --activate > /dev/null 2>&1
CUR="$DEPLOY_DIR/scripts/current/deploy.sh"

echo "stage"
check "scripts/current points at releases/0.1.0" '[[ "$(readlink scripts/current)" == releases/0.1.0 ]]'
check "staged deploy.sh is executable" '[[ -x scripts/releases/0.1.0/deploy.sh ]]'
check "whole deploy/ directory staged" '[[ -f scripts/releases/0.1.0/config/appsettings.json && -f scripts/releases/0.1.0/instella-deploy.cron ]]'

echo "auto, nothing new"
out=$("$CUR" auto 2>&1)
check "prints nothing" '[[ -z "$out" ]]'
check "still on 0.1.0" '[[ "$(env_version)" == 0.1.0 && "$(cat "$STUB/running")" == 0.1.0 ]]'

echo "auto, 0.2.0 released"
publish 0.2.0
releases server-v0.2.0 packages-v0.2.0 server-v0.1.0
"$CUR" auto > "$WORK/out" 2>&1 || { cat "$WORK/out"; fail "auto exit code"; }
check "VERSION is 0.2.0" '[[ "$(env_version)" == 0.2.0 ]]'
check "0.2.0 is running" '[[ "$(cat "$STUB/running")" == 0.2.0 ]]'
check "scripts/current points at releases/0.2.0" '[[ "$(readlink scripts/current)" == releases/0.2.0 ]]'
check "release compose file installed" 'grep -q "# release 0.2.0" docker-compose.yml'
check "override untouched" '[[ "$(cat docker-compose.override.yml)" == "# local settings" ]]'
check "only the new backup is kept, other folders stay" '[[ "$(backups)" =~ ^instella-0\.1\.0-[0-9_]+\ manual-copy\ $ ]]'
check "backup holds the database and packages" 'compgen -G "backup/instella-0.1.0-*/config/instella.db" >/dev/null && compgen -G "backup/instella-0.1.0-*/packages/aa" >/dev/null'
check "backup holds the old .env" 'grep -qx VERSION=0.1.0 backup/instella-0.1.0-*/.env'
check "other .env settings kept" 'grep -qx INSTELLA_PORT=10.0.0.5:8580 .env'
check "log says upgraded" 'grep -q "Upgraded 0.1.0 -> 0.2.0" "$WORK/out"'

echo "auto, 0.3.0 does not start"
CUR="$DEPLOY_DIR/scripts/current/deploy.sh"
publish 0.3.0
releases server-v0.3.0 server-v0.2.0 server-v0.1.0
echo 0.3.0 > "$STUB/bad-versions"
set +e; "$CUR" auto > "$WORK/out" 2>&1; code=$?; set -e
check "exit code 1" '[[ $code -eq 1 ]]'
check "back on 0.2.0" '[[ "$(env_version)" == 0.2.0 && "$(cat "$STUB/running")" == 0.2.0 ]]'
check "database restored" '[[ "$(cat config/instella.db)" == db ]]'
check "0.2.0 compose file restored" 'grep -q "# release 0.2.0" docker-compose.yml'
check "scripts/current still releases/0.2.0" '[[ "$(readlink scripts/current)" == releases/0.2.0 ]]'
check "0.3.0 recorded as failed" 'grep -qx 0.3.0 state/failed-versions'
check "both backups kept after a failure" '[[ "$(ls -d backup/instella-* | wc -l)" -eq 2 ]]'

echo "auto, failed version skipped"
out=$("$CUR" auto 2>&1)
check "prints nothing" '[[ -z "$out" ]]'

echo "auto, release selection"
publish 0.10.0
publish 0.9.0
releases server-v0.9.0 server-v0.10.0 server-v0.11.0-rc.1 server-v0.3.0
rm -f "$STUB/bad-versions"
"$CUR" auto > "$WORK/out" 2>&1 || { cat "$WORK/out"; fail "auto exit code"; }
check "0.10.0 chosen over 0.9.0, pre-release skipped" '[[ "$(env_version)" == 0.10.0 ]]'
check "one backup left" '[[ "$(ls -d backup/instella-* | wc -l)" -eq 1 ]]'
check "staged scripts pruned to two versions" '[[ "$(ls scripts/releases | tr "\n" " ")" == "0.10.0 0.2.0 " ]]'

echo "auto, pre-releases enabled"
CUR="$DEPLOY_DIR/scripts/current/deploy.sh"
publish 0.11.0-rc.1
echo INSTELLA_PRERELEASES=true >> .env
"$CUR" auto > "$WORK/out" 2>&1 || { cat "$WORK/out"; fail "auto exit code"; }
check "0.11.0-rc.1 deployed" '[[ "$(env_version)" == 0.11.0-rc.1 ]]'

echo "auto, a release without automatic upgrades"
CUR="$DEPLOY_DIR/scripts/current/deploy.sh"
mkdir -p "$WORK/old-pack" "$STUB/assets/server-v0.11.0"
echo '#!/bin/bash' > "$WORK/old-pack/deploy.sh"
cp "$SRC/deploy/docker-compose.yml" "$WORK/old-pack/"
tar -czf "$STUB/assets/server-v0.11.0/instella-deploy-0.11.0.tar.gz" -C "$WORK/old-pack" .
releases server-v0.11.0 server-v0.11.0-rc.1
set +e; "$CUR" auto > "$WORK/out" 2>&1; code=$?; set -e
check "refused before touching the server" '[[ $code -ne 0 && "$(env_version)" == 0.11.0-rc.1 && "$(cat "$STUB/running")" == 0.11.0-rc.1 ]]'
check "says why" 'grep -q "does not support automatic upgrades" "$WORK/out"'

echo "auto, a release without the asset"
releases server-v0.11.1 server-v0.11.0-rc.1
set +e; "$CUR" auto > "$WORK/out" 2>&1; code=$?; set -e
check "refused before touching the server" '[[ $code -ne 0 && "$(env_version)" == 0.11.0-rc.1 && "$(cat "$STUB/running")" == 0.11.0-rc.1 ]]'
check "not recorded as failed, so the next run tries again" '! grep -qx 0.11.1 state/failed-versions'
check "no partial download left" '[[ ! -e scripts/releases/0.11.1 && ! -e scripts/releases/0.11.1.download ]]'

echo "deploy by hand"
echo ghcr.io/djgosnell/instella-server:0.12.0 >> "$STUB/images"
"$SRC/scripts/deploy.sh" 0.12.0 > "$WORK/out" 2>&1 || { cat "$WORK/out"; fail "deploy exit code"; }
check "0.12.0 running" '[[ "$(env_version)" == 0.12.0 && "$(cat "$STUB/running")" == 0.12.0 ]]'
check "compose file not replaced from a checkout" 'grep -q "# release 0.11.0-rc.1" docker-compose.yml'
check "one backup, of 0.11.0-rc.1" '[[ "$(ls -d backup/instella-*)" == backup/instella-0.11.0-rc.1-* ]]'

echo "restore by name"
name=$(basename backup/instella-0.11.0-rc.1-*)
"$SRC/scripts/deploy.sh" --restore "$name" > "$WORK/out" 2>&1 || { cat "$WORK/out"; fail "restore exit code"; }
check "0.11.0-rc.1 running" '[[ "$(env_version)" == 0.11.0-rc.1 && "$(cat "$STUB/running")" == 0.11.0-rc.1 ]]'

echo "compose file name check"
touch docker-compose.yaml
echo ghcr.io/djgosnell/instella-server:0.12.0 >> "$STUB/images"
set +e; "$SRC/deploy/deploy.sh" upgrade 0.12.0 > "$WORK/out" 2>&1; code=$?; set -e
check "refuses with docker-compose.yaml present" '[[ $code -ne 0 ]] && grep -q "would be used instead" "$WORK/out"'
rm docker-compose.yaml

echo
if [[ $failures -gt 0 ]]; then
    echo "$failures check(s) failed"
    exit 1
fi
echo "all checks passed"
