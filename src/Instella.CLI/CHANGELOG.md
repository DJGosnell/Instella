# Changelog: the Instella CLI (`instella-cli`)

All notable changes to the Instella CLI (`instella-cli`) are documented in this file. The packages (Instella.Core, Sdk,
Installer.Runtime, Installer.Build, Installer.Testing), the CLI and the server are released with
their own versions; see [docs/releasing.md](../../docs/releasing.md). Before 0.1.0 all three shared
one changelog, [CHANGELOG.md](../../CHANGELOG.md).

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.0] - 2026-09-27

### Added since 0.1.0-rc.2

- `instella pending`, `instella approve` and `instella reject`, with an API key that has the new
  **Approve releases** permission. A key cannot have both Upload and Approve releases, and a key never
  approves its own upload. `approve` shows the release, compares it with `--path`, `--installer` and
  `--offline-installer`, and approves exactly the manifest it showed.
- `instella ci init --no-environment` for GitHub repositories without deployment environments (such as
  private repositories on the free plan): no `environment: release` line, and OIDC subjects on the `v*`
  tag ref.

### Changed since 0.1.0-rc.2

- `instella upload` and `instella publish` report the state the server gives the release: published,
  pending approval (with the automatic publish time under `Delayed`) or draft. A pending release is a
  successful upload (exit 0).
- `ci init --signing secret` notes, and the docs, present a CI secret plus an offline backup key
  compiled into the installer as the default for a solo maintainer.

### Deprecated since 0.1.0-rc.2

- `instella ci init --signing draft` is now `--signing manual`. `draft` still works in this release,
  with a warning, and will be removed in the next one. "Draft" remains the name of an unsigned upload
  (`upload --draft`).

### Features

**CLI** (`instella-cli`)
- `init` scaffolds an installer project; `keys generate|show` creates publisher keys (owner-only
  files); `upload` signs and uploads a release (with `--sign-command` for a key service and
  `--draft`); `publish`, `list`, `delete`; `ci init` writes a GitHub or Gitea Actions release
  workflow that takes the version and channel from the tag.

[0.1.0]: https://github.com/DJGosnell/Instella/releases/tag/cli-v0.1.0
