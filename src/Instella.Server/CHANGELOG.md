# Changelog: the Instella server (`ghcr.io/djgosnell/instella-server`)

All notable changes to the Instella server (`ghcr.io/djgosnell/instella-server`) are documented in this file. The packages (Instella.Core, Sdk,
Installer.Runtime, Installer.Build, Installer.Testing), the CLI and the server are released with
their own versions; see [docs/releasing.md](../../docs/releasing.md). Before 0.1.0 all three shared
one changelog, [CHANGELOG.md](../../CHANGELOG.md).

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.0] - 2026-09-27

### Added since 0.1.0-rc.3

- Server download links ([docs/security-model.md](../../docs/security-model.md)): a link is a secret URL,
  `/get/{key}`, that offers the installers of every package carrying one of its tags, whatever the
  package's access mode. An admin creates and edits links on the new **Links** page (name, tags,
  channel, latest-only or full version history) and can set an alias (`/get/{alias}`), a password,
  an expiry date, revoke a link, or regenerate its key, which stops the old URL and installer URLs
  copied from it at once. The link pane shows each matched package and whether installs from it can
  update (a `PackageKeyRequired` package needs a download token; `MasterKeyRequired` cannot
  update). A wrong password is rate-limited per link and address, and changing or removing the
  password ends issued unlocks. Unknown, revoked, expired and retired keys all get the same 404.
  Link pages and installer downloads are rate-limited (`Links:PermitsPerMinute`, default 60).
- Package tags: the package pane has a Tags editor; download links match packages by tag.
- New security log entries for download links: created, revoked, key regenerated, alias changed and
  retired key used.
- `/download` lists the server's `Open` packages when **Public download index** is turned on in
  Settings (off by default; 404 while off).

### Changed since 0.1.0-rc.3

- The public download pages (`/download`, `/download/{packageId}`) and the new `/get` pages are
  plain HTML with no scripts. Their 404 and error pages are script-free too, including unhandled
  errors outside Development. The URLs are unchanged.
- The server database gains the `PublicDownloadIndex` and `DownloadLinks` migrations, applied at
  startup. Existing data is kept; no empty database is needed.

### Fixed since 0.1.0-rc.3

- The installer, build ZIP and patch links in the admin build pane now download for private packages
  (`PackageKeyRequired`, `MasterKeyRequired`) and for draft and pending builds. They go through the
  new admin-only `/admin/files/...` routes, which do not change download counts.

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
