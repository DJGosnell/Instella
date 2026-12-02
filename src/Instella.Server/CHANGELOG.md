# Changelog: the Instella server (`ghcr.io/djgosnell/instella-server`)

All notable changes to the Instella server (`ghcr.io/djgosnell/instella-server`) are documented in this file. The packages (Instella.Core, Sdk,
Installer.Runtime, Installer.Build, Installer.Testing), the CLI and the server are released with
their own versions; see [docs/releasing.md](../../docs/releasing.md). Before 0.1.0 all three shared
one changelog, [CHANGELOG.md](../../CHANGELOG.md).

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.0] - 2026-09-27

### Added since 0.1.0-rc.2

- **Release approval**, a package setting in the admin UI: `Automatic` (the default, unchanged
  behaviour), `Delayed` (a signed upload goes live after a hold of 1 hour to 7 days unless someone
  rejects it) or `Required` (it waits until someone approves it). A held release is invisible to
  installers, apps, the download page and "latest". Release approval only holds releases back; it
  never changes what installations verify. `Delayed` and `Required` need a registered publisher key.
- Approve and Reject in the admin UI: the package pane lists what awaits a decision, the build pane
  has Approve and Reject behind a confirmation, the tree marks pending and draft builds, and the
  dashboard counts pending releases. Reject deletes the build; the version number can be uploaded
  again.
- Security log entries for pending, approved, rejected and automatically published releases, a
  blocked automatic publish, release approval changes, publisher key changes and signed drafts. These
  are never collapsed into "(+N similar)".
- New API routes `api/v1/approvals/{packageId}[/{version}/{os}/{arch}[/approve|/reject]]`.

### Changed since 0.1.0-rc.2

- A signed draft (`instella publish`) follows the package's release approval, so with `Required` it
  still waits for approval.
- Approving a release, and publishing it at the end of a delay, check its signature again against the
  publisher keys registered at that moment: removing a leaked key stops its pending releases. A
  package's last publisher key cannot be removed while release approval is `Delayed` or `Required`,
  or while a release is pending.
- The server database gains the `ReleaseApproval` migration, applied at startup. Existing data is kept
  (drafts stay drafts, existing packages stay `Automatic`); no empty database is needed.

### Breaking changes (wire protocol) since 0.1.0-rc.2

- `POST api/v1/drafts/.../publish` answers with `PublishDraftResponse` (`message`, `state`,
  `publishAfter`) instead of `MessageResponse`. `message` is kept, so older CLIs still print it.
- `CompleteUploadResponse` gains `state` and `publishAfter`; older clients ignore them.

### Changed since 0.1.0-rc.1

- Server images are published only by release tags: every release publishes `:<version>` (and a
  release without a suffix `:latest`) together with the NuGet packages. The automatic `:edge` and
  `:sha-<commit>` images from pushes to `master` are gone; `:edge` is now a one-off build started by
  hand (`server-image.yml`).

### Features

**Server** (`Instella.Server`, Docker)
- Packages, versions, channels and builds with deduplicated content, patch generation in the
  background, drafts, installers (`upload --installer/--offline-installer`) and a public download
  page per package.
- "Latest" is the highest published version on a channel, and an admin can cap it to hold a rollout.
- Access per package: open, API key, or download tokens (`idt_...`) compiled into installers with
  `WithDownloadToken`. A private package answers requests without valid credentials like an unknown
  one (404).
- API keys with separate permissions (upload, manage versions, ...), TOTP two-factor sign-in, a
  first-run setup token, IP bans, rate limits, security event logging with retention, and
  protected secrets at rest.
- Local or S3-compatible storage with an orphan sweeper that only deletes Instella's own objects.
- `/healthz`, EF Core migrations applied at startup, and an image that runs as uid 1654.

[0.1.0]: https://github.com/DJGosnell/Instella/releases/tag/server-v0.1.0
