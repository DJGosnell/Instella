# Automatic Server Upgrades

A Docker host can install each new Instella server release by itself: a cron entry checks for a new
release every 15 minutes, backs up, upgrades, and puts the backup back if the new version does not
start. It needs nothing from this repository on the host but the release's deployment files, and no
git checkout.

This page assumes a deployment set up as in [Deploying Instella Server](server-deployment.md), with the
registry image (`INSTELLA_IMAGE=ghcr.io/djgosnell/instella-server`). Automatic upgrades are available
from the first server release after 0.1.0.

## How it works

Every server release carries an asset, `instella-deploy-<version>.tar.gz`: the repository's `deploy/`
directory at that version. Its entry point is `deploy.sh`; the other files (the compose file, the
override example, the cron entry, `config/`) can change from one release to the next.

Each run of `deploy.sh auto`:

1. Lists the releases (`api.github.com/repos/djgosnell/Instella/releases`, one unauthenticated request)
   and picks the newest `server-v<version>` above `VERSION` in `.env`, leaving out versions in
   `state/failed-versions` and, unless `INSTELLA_PRERELEASES=true`, versions with a suffix such as
   `0.2.0-rc.1`. With nothing new it ends without output. A release page is created after its image is
   pushed, so a release found here is ready to pull.
2. Downloads and unpacks that release's asset into `scripts/releases/<version>/`. A release whose
   `deploy.sh` does not support automatic upgrades is refused here.
3. Runs the **new** `deploy.sh pull`: the image is fetched while the server keeps running.
4. Runs the **installed** `deploy.sh backup`: the server stops and `.env`, the compose files, `config/`
   and `packages/` are copied to the backup directory.
5. Runs the **new** `deploy.sh upgrade`: `docker compose down`, the release's `docker-compose.yml` is put
   in place, `VERSION` is set, `docker compose up`, and it waits for the server to report healthy.
6. On success, `scripts/current` points at the new release's files, and older backups and staged
   releases are deleted. On failure, the **installed** `deploy.sh restore` puts the backup back and starts
   the old version.

The installed version's script backs up and restores the install it knows; the new release's script
handles the upgrade to its own version, so a release that needs extra steps carries them itself.

| Failure | What happens | Next run |
|---|---|---|
| Release list or asset cannot be downloaded | Nothing is touched | Tries again |
| Image cannot be pulled | Nothing is touched | Tries again |
| Backup fails | The server is started again unchanged | Tries again |
| New version does not become healthy | The backup is restored; the version is added to `state/failed-versions` | Skips that version; delete its line to try it again |
| Restore fails too | Exit code 2; the log names the backup | Tries a newer release only |

## The deployment directory

```
.env                            VERSION, INSTELLA_IMAGE, INSTELLA_PORT and the settings below
docker-compose.yml              the installed release's copy; replaced on each upgrade
docker-compose.override.yml     your settings; never replaced
config/  packages/              the server's data
backup/                         the backup made before the last upgrade
scripts/current -> releases/<version>/
scripts/releases/<version>/     the deployment files of the installed and the previous release
state/failed-versions           versions that did not start
state/deploy.lock               held while a run is in progress
```

The compose file must be named `docker-compose.yml`: `deploy.sh` refuses to run when a
`compose.yaml`, `compose.yml` or `docker-compose.yaml` would be read instead. Settings of your own go in
`docker-compose.override.yml` (`deploy/docker-compose.override.example.yml`). An override adds to lists
such as `ports` rather than replacing them, so set the listening address with `INSTELLA_PORT` in `.env`
(`INSTELLA_PORT=10.0.0.5:8580`).

### Backups

Each upgrade makes one backup, `backup/instella-<old version>-<timestamp>/`. Once the new version is
healthy the older `instella-*` backups are deleted, so the one made before the last upgrade is kept.
After a failed upgrade both are kept. Other folders in the backup directory are left alone. The package
files are hard links when the backup is on the same file system, so a backup takes little extra space.
These backups are for rolling back an upgrade, not a replacement for regular backups
([Backups](server-deployment.md#backups)).

## Settings

In `.env` in the deployment directory, next to the compose variables:

| Setting | Default | Meaning |
|---|---|---|
| `INSTELLA_PRERELEASES` | `false` | `true` also installs pre-releases (`0.2.0-rc.1`) |
| `INSTELLA_BACKUP_DIR` | `backup` | Backup directory, relative to the deployment directory or absolute |
| `INSTELLA_HEALTH_SECONDS` | `90` | How long to wait for the new version to report healthy |
| `INSTELLA_REPO` | `djgosnell/Instella` | Repository whose releases are installed, for a fork |

`deploy.sh auto` runs as root with the files of that repository's releases: point `INSTELLA_REPO` only at
a repository you control.

## Setting it up

The host needs Docker Compose v2, `curl`, `tar` and `flock`. In the deployment directory, as root:

1. Make sure the compose file is `docker-compose.yml` as shipped, with your changes moved to
   `docker-compose.override.yml`, and `.env` has `INSTELLA_IMAGE=ghcr.io/djgosnell/instella-server`.
2. Install the deployment files of the version you are running:

   ```sh
   v=0.2.0     # the installed version (VERSION in .env)
   curl -fsSL "https://github.com/djgosnell/Instella/releases/download/server-v$v/instella-deploy-$v.tar.gz" | tar -xz -C /tmp
   DEPLOY_DIR=$PWD bash /tmp/deploy.sh stage "$v" --activate
   ```

   On server 0.1.0, which has no such asset, put the repository's `deploy/` directory in
   `scripts/releases/0.1.0/` and run `ln -s releases/0.1.0 scripts/current` instead.
3. Install the cron entry and set `DEPLOY_DIR` in it:

   ```sh
   cp scripts/current/instella-deploy.cron /etc/cron.d/instella-deploy
   ```

   It runs `scripts/current/deploy.sh auto` every 15 minutes and appends to
   `/var/log/instella-deploy.log`.
4. Run it once by hand to check: `DEPLOY_DIR=$PWD scripts/current/deploy.sh auto` prints nothing when the
   installed version is the newest.

## Commands

`deploy.sh` (in a checkout: `deploy/deploy.sh`, or `scripts/deploy.sh`) works on the directory in
`DEPLOY_DIR` (default `/opt/instella`):

| Command | What it does |
|---|---|
| `deploy.sh <version> [--pull \| --load] [--no-backup] [--dry-run]` | Deploy a version by hand: image, backup, upgrade; keeps only the new backup once healthy |
| `deploy.sh backup` | Stop the server and back it up; prints the backup's path |
| `deploy.sh restore <backup>` | Put a backup back (a folder name in the backup directory, or a path) and start it |
| `deploy.sh pull <version>` | Pull the image |
| `deploy.sh upgrade <version>` | Replace the running version without a backup |
| `deploy.sh stage <version> [--activate]` | Download and unpack a release's deployment files |
| `deploy.sh auto` | Upgrade to the newest release, if there is one |

## For maintainers

- `deploy/deploy.sh` is the fixed entry point. `auto` calls an old release's `backup`, `restore` and
  `auto` and a new release's `pull` and `upgrade`, so these commands, their arguments and their output
  (the backup path on stdout) must keep working in every release. The line `# deploy-contract: 1` in
  `deploy.sh` marks a release that supports this.
- Steps an upgrade needs from older versions go in `cmd_upgrade`, keyed on `--from`.
- The release job packs `deploy/` into the asset (`.github/workflows/release.yml`, "Pack deployment
  files"); a change under `deploy/` is a server change and needs a server release note.
- `tests/deploy/test-deploy.sh` tests the script with stand-ins for `docker` and `curl`; the Server job
  runs it. Locally: `docker run --rm -v "$PWD:/src:ro" debian:12 bash /src/tests/deploy/test-deploy.sh`.
