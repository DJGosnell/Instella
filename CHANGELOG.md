# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Windows services: `OnWindows(w => w.AddService("name", s => ...))` declares a service that
  installs, upgrades and repairs register, reconfigure, stop and start through the new
  `register-services`, `remove-dropped-services`, `stop-services` and `start-services` steps, with
  rollback. A service needs `WithElevation(ElevationMode.SystemWide)`, runs as LocalSystem unless
  `RunAs(...)` says otherwise, and is refused (exit 10) when the install folder can be written by
  non-administrators or a same-named service belongs to something else. A service that fails to start
  rolls the install back with the new exit code 16 (`InstallServiceFailed`) unless
  `StartFailureIsWarning()` is set. The running-app gate no longer offers to close the installation's
  own services, and publishing fails with INSTELLA0105 when a service's executable is not in the
  payload. Guide: [docs/windows-services.md](docs/windows-services.md).
- Windows service accounts: `ServiceAccount.ManagedServiceAccount(@"DOMAIN\name$")` runs a service
  as a group-managed service account, and `ServiceAccount.FromInstaller(defaultUser)` as a user
  account the person installing supplies, shared by every such service. The wizard asks for it on a
  new built-in `service-account` page with masked fields; a silent install takes the new reserved
  flags `--service-account <user>` and `--service-password-file <path>`, or the
  `INSTELLA_SERVICE_PASSWORD` environment variable (renamed with
  `WindowsBuilder.WithServicePasswordVariable`), and exits 14 without them. There is no
  `--service-password` flag. Accounts get "Log on as a service" when they lack it, recorded in the
  installed manifest (`grantedLogonRights`) and revoked on rollback and uninstall. A wrong password
  fails `start-services` with error 1069 explained (exit 16). An author flag named `service-account`
  or `service-password-file` now fails `Build()` as a reserved flag.
- `PasswordInput` widget (`PageBuilder.PasswordInput(id, label)`): a masked field whose value stays
  out of `PageState`'s values; read it with `PageState.UsePassword`. `MapCliFlag` onto one fails
  `Build()`.
- Windows services in updates, repair, uninstall and recovery: the updater and Manage → Repair stop
  the installation's running services before the files change and start them again afterwards; a
  service that will not stop, or a new version that will not start (rolled back, previous version
  started again), exits with the new code 26 (`UpdateServiceFailed`). Uninstall stops and deletes
  every service before anything else is removed, or exits with the new code 33
  (`UninstallServiceFailed`) and removes nothing. `--recover` starts again the services an interrupted
  update stopped, `--restart` starts the app's service instead of launching its executable, and an
  install over a service still marked for deletion exits 16 and says to restart Windows.
- Self-update from inside a Windows service (opt-in): `InstellaClient.StartServiceUpdateAsync(update)`
  starts the updater detached with the new `--service-update` flag and returns a
  `ServiceUpdateStartResult` (started with its process id, or refused with the reason) without
  exiting the process. It refuses unless the service runs elevated (LocalSystem or an administrator
  account), can write the install folder, can stop and start every recorded service, does not run in a
  job that forbids breakaway, and the installation was made by an installer with service support. The
  updater then stays headless, exits 51 instead of asking for elevation, never launches the app, and
  starts the stopped services again. `InstellaClient.IsRunningAsServiceAsync()` says whether the
  process is one of the installation's services; inside one, `StartUpdaterAsync` and
  `LaunchUpdaterAndExitAsync` now throw `InvalidOperationException`. Guide:
  [docs/windows-services.md](docs/windows-services.md#updating-a-service).
- Uninstall data choice (opt-in): `WithUninstallDataChoice("label")` adds an unchecked "also remove
  the app's data" box to the interactive uninstall, now a one-page uninstall window shared with the
  external-file rows below (it replaces the planned task dialog; the manage window's Uninstall shows the
  same page). A silent uninstall chooses it with the new reserved flag `--remove-app-data`; given to an
  interactive uninstall the flag starts the box checked, with any other mode it exits 40, and without
  `WithUninstallDataChoice` it is ignored (logged). When chosen, the uninstall handler gets
  `INSTELLA_UNINSTALL_REMOVE_DATA=1`, read in the SDK as `AppUpgradeContext.RemoveAppData`; the
  variable is never inherited by other modes. Instella never deletes the data itself. A blank label fails
  `Build()`. Guide: [docs/app-upgrade.md](docs/app-upgrade.md).
- External files ([docs/external-files.md](docs/external-files.md)): large files kept out of the payload
  and downloaded at install time into LocalAppData, RoamingAppData or ProgramData. Declare them with
  `InstellaExternalFile` MSBuild items (URL, SHA-256, size, folder, path, shared) or a hand-written
  `instella-external.json`; the SDK writes and publishes the file, and bad metadata fails the build with
  INSTELLA0305–INSTELLA0313. The new `external-files` install step (after `extract-payload`)
  downloads to a partial file, checks size and hash, skips files already in place, and swaps them in
  through a journal that recovery finishes or reverts after an interruption; a failure exits 10. The
  installed manifest records them in the new `externalFiles` field (`ManifestExternalFile`;
  `manifestVersion` stays 4). The test harness gains `AnswerDownload(url, DownloadAnswer.Bytes/Fail/Stall)`,
  `Downloads`, `DownloadStallTimeout`, `Builder.WithKnownFoldersAt(root)` and
  `ProgramRun.Environment`.
- External files in updates: the updater reads the release's `instella-external.json`, downloads new
  and changed files before services stop or the app closes, swaps them in with the update, drops entries
  that are no longer declared (shared ones are kept), and reverts the swap when the update rolls back.
  Repair re-checks the files' hashes. A failed download exits 20, or 21 when the server cannot be
  reached.
- External files at uninstall: the uninstall page lists each external file (name, size, path) as a row,
  checked when it will be removed; by default unshared files are removed and shared files kept. A
  silent uninstall takes the new reserved flags `--keep-external-files` or `--remove-external-files`
  (both, or either with a mode other than uninstall, exits 40; without external files they are ignored).
  A file that cannot be removed is a warning, not a failure.
- Server download links ([docs/security-model.md](docs/security-model.md)): a link is a secret URL,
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

### Changed

- Three new reserved flags: `--remove-app-data`, `--keep-external-files` and
  `--remove-external-files`. An author flag added with `AddCliFlag` under one of these names now fails
  `Build()` (breaking for an installer that already defines one).
- `installedAt` in the installed manifest now changes on an in-app update and on Manage → Repair, as
  it already did on an installer upgrade (breaking for code that read it as the first install time).
- The public download pages (`/download`, `/download/{packageId}`) and the new `/get` pages are
  plain HTML with no scripts. Their 404 and error pages are script-free too, including unhandled
  errors outside Development. The URLs are unchanged.
- The server database gains the `PublicDownloadIndex` and `DownloadLinks` migrations, applied at
  startup. Existing data is kept; no empty database is needed.

### Fixed

- The installer, build ZIP and patch links in the admin build pane now download for private packages
  (`PackageKeyRequired`, `MasterKeyRequired`) and for draft and pending builds. They go through the
  new admin-only `/admin/files/...` routes, which do not change download counts.
- Registry writes declared with `OnWindows(w => w.AddRegistryKey(...))` now run before the
  installed manifest is written and the files are committed when an installer has no custom
  steps. They used to run after the commit and after the app's upgrade program.

## [0.1.0] - 2026-09-27

The first public release. Windows (x64, arm64, x86) is supported; Linux and macOS are
experimental (silent installs only). Instella is tested but not yet field-tested: until 1.0 there
is no compatibility promise. Formats, the updater command line, the wire protocol and the public API
may change between 0.x releases, and this changelog says when a change needs installations to be
reinstalled ([docs/compatibility.md](docs/compatibility.md)).

Since 0.1.0-rc.2, a `v*` tag can become a release with no manual signing step, and projects that want
oversight get an approval step on the server instead ([docs/publishing.md](docs/publishing.md#publishing-tiers-and-release-approval)).

### Fixed since 0.1.0-rc.3

- `InstellaSignCommand` now signs the online installer. It is published with
  `-p:InstellaEnabled=false`, which skipped the only target that signed, so the online installer
  (and the `instella.exe` an online install stages) shipped unsigned even with the command passed
  to both builds, as `ci init` workflows do. A new target signs the published exe. Any publish with
  `InstellaEnabled=false` and `InstellaSignCommand` set now signs its exe.

### Added since 0.1.0-rc.2

- **Release approval**, a package setting in the admin UI: `Automatic` (the default, unchanged
  behaviour), `Delayed` (a signed upload goes live after a hold of 1 hour to 7 days unless someone
  rejects it) or `Required` (it waits until someone approves it). A held release is invisible to
  installers, apps, the download page and "latest". Release approval only holds releases back; it
  never changes what installations verify. `Delayed` and `Required` need a registered publisher key.
- **Publishing tiers** in the docs, the admin UI and `ci init`: Automatic (a CI signer with
  `Automatic` or `Delayed`), Approved (a CI signer with `Required`), Hand-signed (`--signing manual`).
- Approve and Reject in the admin UI: the package pane lists what awaits a decision, the build pane
  has Approve and Reject behind a confirmation, the tree marks pending and draft builds, and the
  dashboard counts pending releases. Reject deletes the build; the version number can be uploaded
  again.
- `instella pending`, `instella approve` and `instella reject`, with an API key that has the new
  **Approve releases** permission. A key cannot have both Upload and Approve releases, and a key never
  approves its own upload. `approve` shows the release, compares it with `--path`, `--installer` and
  `--offline-installer`, and approves exactly the manifest it showed.
- `instella ci init --no-environment` for GitHub repositories without deployment environments (such as
  private repositories on the free plan): no `environment: release` line, and OIDC subjects on the `v*`
  tag ref.
- Security log entries for pending, approved, rejected and automatically published releases, a
  blocked automatic publish, release approval changes, publisher key changes and signed drafts. These
  are never collapsed into "(+N similar)".
- New API routes `api/v1/approvals/{packageId}[/{version}/{os}/{arch}[/approve|/reject]]`.
- **App upgrade programs** ([docs/app-upgrade.md](docs/app-upgrade.md)): the app's own upgrade code
  (a database schema migration, a settings conversion) as a separate exe in the app's publish output.
  The installer (first install, upgrade, repair, downgrade) and the in-app updater run it headless on
  the new files, before the operation completes; a non-zero exit, a crash or the time limit (default
  30 minutes) rolls the operation back. With `handlesUninstall` it also runs before an uninstall. A
  crash while it runs is rolled back by the next run's recovery.
- `InstellaUpgrade.RunAsync` in Instella.Sdk: parses the launch contract, reports progress
  (`##instella progress` lines) and maps exceptions to exit codes (`AppUpgradeRefusedException` → 2).
  `AppUpgradeContext.ToArguments()` builds the exact arguments for tests.
- Instella.Sdk MSBuild properties `InstellaUpgradeProgram`, `InstellaUpgradeArguments`,
  `InstellaUpgradeTimeoutMinutes` and `InstellaUpgradeHandlesUninstall`, which generate
  `instella-upgrade.json` into the output and publish folders (errors INSTELLA0301–0303, warning
  INSTELLA0304).
- Exit codes **15** (`InstallAppUpgradeFailed`) and **25** (`UpdateAppUpgradeFailed`).
- `InstellaTestHarness.WhenProgramRuns` and `ProgramRuns`, with `ProgramRun` and `ProgramOutcome`: full
  harness runs never start real programs (the app's upgrade program or programs install migrations run).

### Changed since 0.1.0-rc.2

- `instella upload` and `instella publish` report the state the server gives the release: published,
  pending approval (with the automatic publish time under `Delayed`) or draft. A pending release is a
  successful upload (exit 0).
- A signed draft (`instella publish`) follows the package's release approval, so with `Required` it
  still waits for approval.
- Approving a release, and publishing it at the end of a delay, check its signature again against the
  publisher keys registered at that moment: removing a leaked key stops its pending releases. A
  package's last publisher key cannot be removed while release approval is `Delayed` or `Required`,
  or while a release is pending.
- `ci init --signing secret` notes, and the docs, present a CI secret plus an offline backup key
  compiled into the installer as the default for a solo maintainer.
- The install pipeline has a new built-in step, `app-upgrade`, right after `commit-transaction` and
  before custom Finalize steps. `app-upgrade` is a reserved step name, and a point-of-no-return step cannot
  be ordered before it.
- `InstellaTestHarness.LogSink` now also captures the log of a `RunFullAsync` run.
- Installations updated in-app by a 0.1.0-rc.1 or rc.2 stub do not run app upgrade programs until an
  installer runs on them (the stub is never replaced by an update).
- The server database gains the `ReleaseApproval` migration, applied at startup. Existing data is kept
  (drafts stay drafts, existing packages stay `Automatic`); no empty database is needed.

### Deprecated since 0.1.0-rc.2

- `instella ci init --signing draft` is now `--signing manual`. `draft` still works in this release,
  with a warning, and will be removed in the next one. "Draft" remains the name of an unsigned upload
  (`upload --draft`).

### Breaking changes (wire protocol) since 0.1.0-rc.2

- `POST api/v1/drafts/.../publish` answers with `PublishDraftResponse` (`message`, `state`,
  `publishAfter`) instead of `MessageResponse`. `message` is kept, so older CLIs still print it.
- `CompleteUploadResponse` gains `state` and `publishAfter`; older clients ignore them.

### Added since 0.1.0-rc.1

- **Install migrations** ([docs/migrations.md](docs/migrations.md)): classes derived from
  `InstallMigration`, registered with `InstallerBuilder.AddMigration<T>()` or `AddMigration(instance)`,
  that run under a condition during an install, upgrade, repair or uninstall. Conditions (mode,
  previous version range, files and folders, Run values, registry values, running programs, scope,
  custom) combine with `&`, `|` and `!`. Safe actions stop programs in a folder, repoint, delete or
  adopt Run values, delete named files and empty folders, and run programs; they refuse the install
  folder, protected folders and other Instella installations. `AfterCommit` migrations (the default)
  are best effort; `BeforeCommit` ones fail and roll back the install. A run-once migration is
  recorded and never runs again for the installation; one an in-app update skipped runs on the next
  installer run.
- `InstallerBuilder.WithAppManagedAutoStart(name)`: uninstall removes the app's own Run value while
  it points into the installation.
- `MigrationHarness` in `Instella.Installer.Testing` runs one migration on in-memory fakes, and
  `InstellaTestHarness` gains `WithPayload`, `KnownFolderPath`, `StartProcess`, `IsProcessRunning` and
  `RunFullWithArgsAsync` for full install/uninstall runs.
- Access-denied simulation in the test fakes: `InMemoryFileSystem.DenyWrites/DenyReads/AllowAll` and
  `FakePlatformServices.DenyRegistryWrites/DenyRegistryReads` report denials as the real file system
  and registry do; `MigrationHarness` exposes them as `DenyWrites`, `DenyReads`, `DenyRunKeyWrites`
  and `DenyRunKeyReads`; `InMemoryFileSystem.AddLink` simulates a symbolic link or junction.
- `IFileSystem.GetEntryState` (tells "absent" from "access denied"), `IsLink` and
  `EnumerateFilesWithoutLinks`, and `IPlatformServices.TryReadRegistryValueAsync` with
  `RegistryReadResult`, all with default implementations, so existing implementations keep compiling.
- Crash-safe migration undo: `BeforeCommit` changes are journaled (`undo.json`) before they are made,
  and the next installer run on the folder finishes an interrupted install's undo, or deletes the
  copies if the install was committed.

### Changed since 0.1.0-rc.1

- The installed manifest (`.instella-manifest.json`) gains two optional fields, `completedMigrations`
  and `adoptedItems`. `manifestVersion` stays 4; no reinstall is needed.
- Server images are published only by release tags: every release publishes `:<version>` (and a
  release without a suffix `:latest`) together with the NuGet packages. The automatic `:edge` and
  `:sha-<commit>` images from pushes to `master` are gone; `:edge` is now a one-off build started by
  hand (`server-image.yml`).

### Features

**Installer**
- A fluent builder (`InstellaInstaller.Create()`) describes the app, pages, steps, shortcuts, file
  associations, PATH entry, auto-start, registry values and prerequisites. `dotnet publish` produces
  one self-contained installer exe that carries the app, or an online (lite) installer that
  downloads it.
- A Win32 wizard with a licence page, options, progress with readable step names and selectable
  error details, `WithLaunchAfterInstall`, `WithBrandImage` and custom pages. Pages can be limited to
  install modes (`InModes`), and the wizard shows the pages for the mode it will run.
- Silent installs (`--silent`), with `AddCliFlag` / `MapCliFlag` to answer pages from the command
  line; a page a silent run cannot answer exits 14 naming the page and the flag.
- Per-user and machine-wide installs (UAC relaunch, Program Files, HKLM registration, all-users
  shortcuts), `--scope user|machine`, and a scope page for `ElevationMode.UserChoice`.
- Install over an existing installation: upgrade, repair, refused downgrade (`--allow-downgrade`),
  foreign-app detection. A re-install targets the existing installation's folder and scope, and an
  upgrade keeps the previous version's shortcuts, PATH entry, auto-start and file associations and
  removes the ones the new version dropped.
- Transactional installs and updates: files are staged, verified and flushed, then committed by
  same-volume renames under a journal; an interrupted commit is finished or rolled back by the next
  Instella process (`instella.exe --recover`, `InstellaClient.StartRecoveryAsync`). One Instella
  process at a time works on an installation (exit 52 when it is busy).
- Uninstall through the stub (`instella.exe --uninstall`), guarded by a tombstone: it refuses volume
  roots, protected folders and folders it did not install.
- `WithNewerVersionPrompt()` offers a newer published release before installing, and
  `WithVersionSelection()` adds `--list-versions`, `--app-version` and `--choose-version`. A signed
  installer hands over only to an installer with the same Authenticode signer.
- The Restart Manager finds processes that hold files and offers to close them.
- Authenticode signing in the build (`InstellaSignCommand`) signs the stub and the installer.
- `Instella.Installer.Testing`: a harness that runs installers against an in-memory file system,
  registry and fake platform services, never the host.

**Updates**
- Releases are signed with ECDSA P-256 by the publisher. Clients accept an update only if its
  signature verifies against a trusted key, it names the installed app, OS, architecture and
  channel, it is newer than the installed version, and every file matches its signed hash. Key
  rotation through a signed `trustedKeys` list.
- Binary patches (BSDiff) between consecutive versions, with a fall-back to full files; every
  download is capped at its signed size.
- Channels are free names (`stable`, `beta`, ...); versions are canonical (`1.3` is `1.3.0`).
- An update window with a restart countdown (`UpdateOptions.RestartCountdown`); the app is
  relaunched without admin rights, also after a machine-wide update.

**App SDK** (`Instella.Sdk`)
- `InstellaClient`: check for updates, download and apply them, `PostUpdate` / `PostUpdateArguments`
  after an update, installation health and recovery, and `DownloadTokenOverride`.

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

**CLI** (`instella-cli`)
- `init` scaffolds an installer project; `keys generate|show` creates publisher keys (owner-only
  files); `upload` signs and uploads a release (with `--sign-command` for a key service and
  `--draft`); `publish`, `list`, `delete`; `ci init` writes a GitHub or Gitea Actions release
  workflow that takes the version and channel from the tag.

**Tooling**
- `scripts/verify.ps1` runs nine stages (Build, Test, Migrations, Audit, Pack, Signing, Aot, E2E,
  Docker); `scripts/release.ps1` checks, gates and packs a release.
- Public API tracking (`PublicAPI.Shipped.txt`), XML documentation for every public member, symbol
  packages and deterministic builds.

[0.1.0]: https://github.com/DJGosnell/Instella/releases/tag/v0.1.0
