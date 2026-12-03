# Instella server (unreleased)

<!--
Release notes for the next server release. Add one short, plain-language bullet per user-visible
change under the section that fits: docs/releases/README.md has the rules and an example.
When the version is bumped: git mv this file to <version>.md, change the heading to
"# Instella server <version>", write a one to three sentence summary, delete this comment and the empty
sections, and add a new unreleased.md (the template is in docs/releases/README.md).
-->

## Added

- **Automatic upgrades.** A cron entry on the Docker host installs each new server release: it backs up,
  upgrades, and puts the backup back if the new version does not start. Each release now carries its
  deployment files as `instella-deploy-<version>.tar.gz`. Setup:
  https://github.com/DJGosnell/Instella/blob/master/docs/server-upgrades.md
- `docker-compose.override.yml` holds settings of your own; upgrades replace only `docker-compose.yml`.

## Changed

- `scripts/deploy.sh` keeps only the backup made before the last deployment, also backs up
  `docker-compose.override.yml`, and has `backup` and `restore` commands of its own.

## Fixed

## Breaking
