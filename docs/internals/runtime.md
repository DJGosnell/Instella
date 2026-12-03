# Runtime Internals

This page describes how the installer runtime (`Instella.Installer.Runtime`) works inside: the order
in which a run starts, the mode runners, the step pipeline, the install transaction, the update
engine, the three manifests and the shared diff and path helpers. It is for contributors and for
anyone who needs to know why the installer behaves as it does. Most type names here are internal
and are not in the API reference; source paths are relative to the repository root.

For the flags, modes and exit codes as a user of the installer sees them, see
[The Installer Command Line](../guides/command-line.md). For what each check protects against, see
the [Security Model](../security-model.md).

## Entry sequence

`InstellaInstallerImpl.RunAsync` runs these steps in order:

1. `DllSearchHardening.Apply()` calls `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)` on
   Windows, before any UI or COM work. The assembly also carries
   `[DefaultDllImportSearchPaths(System32)]`.
2. `--emit-manifest` writes the build manifest and exits 0. `--preview` starts the preview runner
   (exit 40 when the installer was built without `EnablePreview()`).
3. `ModeDispatcher.Resolve(args)` picks the mode; `--help`, `-h` and `-?` print help.
   `CliArgParser.Parse` runs once. It is strict (an unknown flag exits 40) except in Update and
   Recover, which log and ignore unknown options, because the updater command line is a
   cross-version contract (see [Updater command line](../compatibility.md#updater-command-line)).
   Everything after `--extra-args` belongs to the app. `--path` is normalised here
   (`InstallPaths.TryNormalize`: rooted against the current directory, trailing separators
   dropped; an unusable path exits 40).
4. Logging starts. Off Windows an experimental-platform banner is written. `AllowInsecureServer`
   and `AllowUnsignedUpdates` each log a warning.
5. In the install modes, `EmbeddedResources.EnsurePayloadIntact()` checks the payload footer. A
   footer that exists but fails verification exits 12 before any UI or network access ("the
   installer file is damaged"). Only a file with no footer at all (a lite installer) downloads its
   payload.
6. The elevation gate (`ElevationGate`) runs, then the run is handed to the mode runner.

## Modes and runners

`InstallerMode` (`Instella.Core.Installation`) has the values `FirstInstall`, `Upgrade`,
`Repair`, `Update`, `Uninstall`, `Manage`, `Cleanup` and `Recover`. Each mode has a runner:

| Mode | Runner | What it does |
|---|---|---|
| FirstInstall, Upgrade, Repair | `InstallModeRunner` (with `InteractiveInstallRunner` for the wizard) | `InstallModeResolver` picks the mode once the path is known. Files come from the embedded payload or a verified server download. The built-in and user steps run in one `InstallTransaction`. |
| Update | `UpdateModeRunner` | `UpdaterEngine` with `HttpUpdateDownloader` and `BsDiffEngine`. Shows `UpdateWindow` (Win32) unless `--silent`. |
| Uninstall | `UninstallModeRunner` | Recovers, confirms, stops and deletes services, runs `OnUninstall` hooks, removes integrations, tracked items and files, then writes the tombstone and starts the cleanup copy. |
| Manage | `ManageModeRunner` | The default when a sibling `.instella-manifest.json` exists: Uninstall, Check for updates, Repair, Close. Silent or off Windows it prints a report. |
| Cleanup | `CleanupModeRunner` | Deletes, guarded by the tombstone, what the uninstaller could not delete. Started by uninstall only. |
| Recover | `RecoverModeRunner` | Finishes or undoes an interrupted transaction in `--path` (or the stub's folder), then exits. |
| (preview) | `PreviewModeRunner` | Runs `--preview` against the simulated executor. |

`ModeDispatcher.Resolve(args, siblingManifestProbe?)` returns a `DispatchResult`: kind, mode,
install path, silent, scope argument, `AllowDowngrade`, `Force`, `ForceClose`, `ElevatedChild`
and the parsed command line. An explicit flag picks the mode. Without one, the mode is `Manage`
when a sibling manifest is present and `FirstInstall` otherwise.

### Target binding

`--update` only targets the stub's own folder (`InstallPaths.StubDirectory`); any other path
exits 40 before a manifest is read. Uninstall, recover and manage accept another folder with
`--path` but never elevate for it (exit 51), and an `--elevated-child` with a foreign target is
refused. The updater refuses a manifest of another app id (exit 20). Uninstall deletes manifest
entries through `SafePath` and skips entries that escape the install folder.

Install paths are normalised everywhere: `--path`, the result of `WithInstallPath` (a throw or an
unusable folder exits 10) and the Options page (which blocks a folder that is not a full path). The
elevated child receives the normalised `--path`. The uninstall command written to Installed Apps is
quoted by `WindowsCommandLine.Join`, so a trailing backslash cannot swallow the closing quote.

### Existing installations

Before the scope is resolved, `ExistingInstallTargeting` (in `InstalledVersionProbe.cs`) calls
`InstalledVersionProbe.FindInstallationsAsync`. It reads `InstallLocation` under HKCU and HKLM,
then the two default folders, and keeps only folders whose manifest names this app. The rules that
follow (one installation becomes the target, two need `--scope`) are described in
[Installing over an existing folder](../guides/command-line.md#installing-over-an-existing-folder).

`InstallModeResolver` decides the mode for the chosen folder. It recovers any transaction first,
then compares the installed manifest with the installer, as the table on the command-line page
shows. A folder holding only `.instella/` leftovers of an uninstall, with no manifest, counts as
empty, and the leftovers are deleted. For Upgrade and Repair, `InstallModeResolver.FollowExisting`
sets the Options (shortcuts, PATH, auto-start, associations) to the existing installation's choices,
in the wizard and in silent runs.

The wizard checks early with the read-only `PrecheckAsync` (another app id, or an older installer
without `--allow-downgrade`; skipped while a `.instella/txn/` folder exists). It runs at the
default path before the wizard opens, where a refusal shows a one-page `instella-refused` window and
exits with the same code, and again on leaving the Options page for the chosen folder, where a
refusal blocks the page with a message box. `ResolveAsync` still makes the final decision.

### Programs using the app's files

`RunningAppGate` runs before uninstall, upgrade, repair and updates. It finds every process that
has a file under the install folder open or loaded: on Windows through Restart Manager
(`RmGetList` over all files), plus processes named like the main executable under the folder,
which is the only check on Linux and macOS. It ignores this process, other processes of the same
program (the parent of an elevated child), and Explorer, services and critical processes, which are
never closed and are reported in the log. Closing a process means `CloseMainWindow`, a 10-second
wait (in the updater, 2 seconds after its own `GracefulTimeout`), then a kill. `RmShutdown` is not
used, because it has its own timeouts and sends `WM_QUERYENDSESSION`.

`RunningAppGate.IgnoredProcessIds` (empty by default) is skipped in both lookups. Every gate over an
installation whose manifest records services passes the running PIDs of those services
(`ServicePids.ForAsync`, `QueryStatusAsync`), so a service is stopped through the service manager
rather than closed or killed: by `stop-services` in an install, by the updater before its gate, and
by uninstall right after its gate. Other copies of the service's executable still count.

## Step pipeline

`StepExecutor` runs an ordered `IReadOnlyList<IInstallStepExecution>`. Built-in steps have kebab-case
names, which `--preview-fail`, `Before` and `After` refer to. They are grouped by `InstallStage`:

| Stage | Step | What it does |
|---|---|---|
| Prereqs | `prerequisites` | Installs missing prerequisites. |
| Extract | `extract-payload` | Begins the `InstallTransaction` and stages every payload entry; nothing is live yet. Adds a delete for every file the previous version had and this payload lacks. |
| Register | `create-shortcuts`, `register-file-associations`, `add-to-path`, `configure-auto-start` | Creates the requested integrations. |
| Register | `remove-dropped-integrations` | On an upgrade, removes a shortcut, association, PATH entry or auto-start the new version no longer requests. Rollback re-creates exactly what it removed, pointing at the previous executable, so the manifest's "created" flags always equal "present" and uninstall reverses exactly what exists. |
| Register | `stage-uninstaller-stub`, `register-uninstall-entry` | Stages `instella.exe` and writes the Installed Apps entry. |
| Register | `write-registry-specs` | Only when the installer calls `OnWindows().AddRegistryKey(...)`. |
| Register | `register-services` | When services are declared or the existing manifest records some. Creates missing services and reconfigures recorded ones after snapshotting them, in dependency order. Rollback deletes what it created and restores the snapshots. |
| Register | `remove-dropped-services` | With services. Stops and deletes recorded services the new version no longer declares. Rollback re-creates and restarts them. |
| Finalize | `write-manifest` | Stages the installed manifest as the transaction's last operation. |
| Finalize | `stop-services` | With services. Stops the recorded services, dependents first, each with its `StopTimeout`. Rollback restores the previous configuration, then restarts them. |
| Finalize | `commit-transaction` | Swaps everything live. Held when the payload contains `instella-upgrade.json`. |
| Finalize | `app-upgrade` | Runs the app's upgrade program, then confirms the held commit. Skipped without a declaration; see [Upgrading the App's Data](../app-upgrade.md). |
| Finalize | `start-services` | With services. Starts the services that start after install, plus every one `stop-services` stopped (unless Disabled), in dependency order, and waits up to `StartTimeout` for Running. A failure fails the install with exit 16 unless `StartFailureIsWarning()`. |

`OfflineInstallRunner.BuildDefaultSteps()` is the shared source of the 12 unconditional steps.
`Installation/BuiltInSteps.For(config, existing)` places the conditional ones for both runners:
the Register ones at the end of Register, `stop-services` right before `commit-transaction`, and
`start-services` right after `app-upgrade`. Before any step runs, `Runners/ServicePreflight`
exits 10 for a service executable missing from the payload, an install folder that non-admins can
write (`IInstallFolderAcl`; the real one is `Core/Security/InstallFolderAcl`), or a service of the
same name that this installation's manifest does not record. Recorded services go into
`InstalledManifest.Services`. Service steps are described for installer authors in
[Windows Services](../windows-services.md#steps-and-ordering).

### Ordering user steps

`StepOrdering` merges the conditional steps and the user steps into the built-in list with a
topological sort (Kahn's algorithm), bucketed by stage. The rules:

- Every user Finalize step and every `PointOfNoReturn` step is ordered after `commit-transaction`.
  A user step may opt to run earlier with an explicit `Before("write-manifest")` or
  `Before("commit-transaction")`; a point-of-no-return step never can.
- Every user Finalize step also follows `app-upgrade`, unless it says `Before("app-upgrade")` and
  is not a point of no return. `Build()` refuses a point-of-no-return step with
  `Before("app-upgrade")`, and a user step named `app-upgrade`.
- `start-services` is an anchor of the same kind: user Finalize and point-of-no-return steps follow
  it unless a step that is not a point of no return says `Before("start-services")` (or names an
  earlier anchor). Without service steps the anchor is ignored.

During Extract and Register the new files are staged, not live, so `ExecutableResolver` resolves
executables from `ExtractedFiles`. How to write a step is described in
[Custom steps](../guides/builder.md#custom-steps).

### Rollback

On any failure, including cancellation, the executor reverses the completed steps in reverse order:
each step's `RollbackAsync`, then the generic unwind of the tracking ledger. Cancellation gets a
fresh 5-minute token for the rollback. A failure while rolling back is collected as a warning.

The ledger (`ctx.TrackFile`, `TrackDirectory`, `TrackRegistryValue`, `TrackRegistryValueRestore`,
`TrackRegistryKey`, `TrackPathEntry`) is persisted into the installed manifest as `trackedItems`,
and uninstall reverses it. A `PointOfNoReturn` step that succeeds snapshots the completed-step and
ledger indices, so only work after it is unwound. A failed upgrade re-registers integrations from
the previous `InstalledManifest`.

## Transactions

`InstallTransaction` (`src/Instella.Installer.Runtime/Core/Transactions/InstallTransaction.cs`) is
the one component that replaces files, for first install, upgrade, repair and update. Its layout
under the install root:

```
.instella/txn/{txnId}/journal.json
.instella/txn/{txnId}/stage/...
.instella/txn/{txnId}/backup/...
```

Everything is on the same volume as the installation, so every commit step is a rename, and Windows
allows renaming a running `.exe`.

- **Stage.** `StageFileAsync` hashes each file while writing it into `stage/`. A mismatch with the
  expected hash or size deletes the staged file and throws `UpdateTrustException`. Paths go through
  `SafePath`; Instella-owned paths can be staged only through `StageOwnedFileAsync`.
- **Verify.** Every staged file is re-hashed, and the state becomes `Staged`.
- **Commit.** Commit ignores cancellation. Operations run in this order: payload replacements,
  deletes, owned files, and the installed manifest last. Each live file is renamed into `backup/`
  and the staged file into its place. A rename retries a transient lock 5 times (100 to 1600 ms).
- **Rollback and recovery** decide what to do by inspecting which of the live, stage and backup
  copies exist, so both can be interrupted and run again.
- **Journal.** `TransactionJournal` (Core, `journalVersion` 1) is written only at state transitions
  (`Staging`, `Staged`, `Committing`, `Committed`, or `RolledBack`), through `journal.tmp`,
  `Flush(flushToDisk: true)` and a rename.
- **Durability.** Each staged file is flushed (`FlushFileBuffers`) while its write handle is open,
  before `Committing` is journalled.
- **Bounded downloads.** Staged files, BSPatch output, the patch archive and its entries, the
  full-build spool and the lite payload are capped at their signed sizes; JSON responses at 4 MiB.

### Recovery

`InstallTransaction.RecoverAsync` runs first in Update, Uninstall, Manage, install over an existing
installation (`InstallModeResolver`) and `--recover`. A journal in `Committing` is rolled back;
any other leftover transaction folder is deleted. A journal with an unknown version is not touched,
and the run exits 23.

Each recovery runs through `ServiceRecovery.RecoverAsync`. It first reads every
`.instella/txn/{id}/services-running.json` (the services the updater or `stop-services` stopped;
an unreadable file is logged and ignored), recovers, then starts the listed services that the
manifest records, that exist and that are not running. A start failure there is a warning; the exit
code stays 0.

The SDK's `InstellaClient.GetInstallationHealth()` reads only the journal, to report an interrupted
commit.

### The install-root lock

`InstallRootLock` is a named mutex, `Global\Instella-{sha256(lower(root))[..32]}`, held on a
dedicated thread and re-entrant within a process. Update, uninstall, recover, manage, and silent and
interactive installs take it. When it is busy the run exits 52 (`InstallationBusy`) after 60
seconds (silent) or 10 seconds (interactive). A mutex created by an elevated process counts as busy;
an abandoned one counts as acquired.

### Instella-owned paths

`InstellaOwnedPaths` (Core, internal) lists the paths Instella owns in an installation:

- `instella.exe` (`instella` off Windows), the stub;
- `.instella-manifest.json`;
- `.instella/`: transaction folders and journals, the uninstall tombstone and `app.ico`. In the
  payload it also carries the signed stub, which is staged at the install root rather than
  extracted under `.instella/`.

Updates never delete or replace these paths, and a release may not list them. The stub is replaced
only by running a newer installer (upgrade or repair), never by an auto-update.

## Update engine

`UpdaterEngine` is a linear pipeline:

1. **Recover** any interrupted transaction.
2. **Read the installed manifest.** A `--from-version` that differs from the installed version is
   a stale launch and exits 20.
3. **Fetch and verify the release.** It fetches `release/{appId}/{to}/{os}/{arch}` and verifies it
   with `ReleaseVerifier.Verify` against the installed manifest's `trustedKeys` (`MustBeNewerThan`
   the installed version, `MustEqual` the target).
4. **Plan each file.** A file whose on-disk hash equals the release's is unchanged. A patch is used
   only if the live file still has its recorded hash; otherwise the whole file is downloaded from
   `download/.../file/{path}`. Deletions (installed files the release lacks) are computed locally,
   and owned paths are skipped.
5. **Close the app.** Wait for `--parent-pid` to exit, then call `CloseMainWindow` on every program
   using the app's files (`RunningAppGate`), wait `GracefulTimeout`, and kill only with
   `--allow-force-close`. Otherwise an interactive update asks Continue, Try Again or Cancel, and a
   silent one exits 24.
6. **Stage.** Patched outputs and downloads are hashed against the signed release. Any patch
   failure falls back to a full download.
7. **Commit.** The new installed manifest gets the version and file list, and `trustedKeys` is
   rotated when the release carries keys. The manifest refresh also records the release's channel
   (not on repair).
8. **Upgrade program.** When the release lists `instella-upgrade.json`, the commit is held, the
   state is `UpgradingData`, and the app's upgrade program runs in mode `update` or `repair`. A
   failure rolls back and exits 25.
9. **Complete.** On Windows, when the install registered an Installed Apps entry, its
   `DisplayVersion` and `EstimatedSize` are updated (HKCU or HKLM per `installedPerUser`; a
   failure is only logged).
10. **Post-update marker.** For a real update (not a repair) the engine writes
    `{root}/.instella/post-update/{appId}.{updateId}.json` (`.tmp`, flush, rename) and deletes the
    app's older markers. A failure is a warning.
11. **Restart** when `--restart` is given. A silent update restarts at once. The window shows
    "{App} was updated to {v}" and counts down `--restart-countdown` seconds (default 5; 0 closes
    at once) with a "Restart now" button, and closing it in any way also restarts. With
    `--no-restart` the button is "Close" and nothing restarts. `AppLauncher` starts the app through
    `%WINDIR%\explorer.exe` when the updater is elevated, so the app never runs as admin, and
    directly otherwise. It never passes arguments; `--extra-args` travel in the marker.

The SDK side of this pipeline (checking, starting the updater, reading the marker) is described in
[In-App Updates](../guides/sdk.md).

### Exit codes

| Code | Meaning |
|---|---|
| 0 | Success. |
| 1 | Cancelled (only possible before commit). |
| 20 | Failure before commit, including any trust failure. |
| 21 | Server unreachable. |
| 22 | Commit failed and was rolled back. |
| 23 | Rollback failed, or the journal has an unknown version. Run `--recover`. |
| 24 | The app would not close. |
| 25 | The app's upgrade program failed; rolled back. |
| 26 | `UpdateServiceFailed`: a recorded service would not stop, or the new version's would not start. |

The full list for every mode is in [Exit codes](../guides/command-line.md#exit-codes).

### External files

`Core/Update/UpdaterExternalFiles.cs` handles the files described in
[External files](../external-files.md#in-an-in-app-update). After the plan,
`ReadExternalDeclarationAsync` takes `instella-external.json` from the target release: downloaded
through `IUpdateDownloader.DownloadFileAsync` and read up to its size plus one byte, or the
installed copy when its bytes equal the signed entry (the full build ZIP with
`AllowUnsignedUpdates`). It checks the size and SHA-256 against the release entry (otherwise
`UpdateTrustException`, exit 20) and parses it (a refused declaration exits 20 with the reader's
message). The bytes are staged from memory, not fetched twice.

`UpdaterExternalFiles.PlanAsync` resolves every target (`ExternalFileTargets`, with the scope from
`installedPerUser`), tidies unjournaled leftovers, skips files whose record and size match (a repair
re-hashes them), and lists the files to drop (shared or refused ones are kept). Then, before the app
is closed, it writes its journal (target = the release version) and downloads each file to
`.instella-partial` (state `Downloading`, status "Downloading {name}… (x of y)", one progress
report per MiB). A transport failure (open, read, stall, server status) is an
`ExternalFileUpdateException` of kind Unreachable and exits 21; a size or hash mismatch exits 20.

The swap (`SwapAsync`) runs after `StageAsync` and before the commit. `RevertAsync` runs on a
commit rollback (22), `RollBackHeldCommitAsync` on 25, 26 or an unconfirmed commit, and
`AbandonAsync` on cancellation or any failure before commit. None of them runs when the transaction
rollback itself failed (23); recovery decides then. After `CompleteAsync`, `FinishAsync` removes
the old copies and dropped files; its failures are warnings and its journal is kept. The staged
manifest sets `externalFiles` to the target declaration (null when there is none) and `installedAt`
to now, which recovery uses as its committed test. The log has one line per file: "skipped",
"downloaded (N bytes)" or "failed: reason".

### Services

`InstallationServices` (`Core/Services`) stops and starts the app's Windows services around an
update (see [Updates and repair](../windows-services.md#updates-and-repair)). After `--parent-pid`
exits and before the gate, the engine stops every running service the manifest records, dependents
first, with the `StopTimeout` of the stub's `ServiceSpec` of that name (30 s when there is none).
A stop stuck in `StopPending` ends the service's process through
`IServiceManager.EndStopPendingProcessAsync`. A stop failure exits 26 before staging.

After `UpgradeAppDataAsync` and before `CompleteAsync`, the engine starts what was running. A
start failure (without `StartFailureIsWarning()`) stops them, rolls back, starts the previous
version's services and exits 26. Every other failure restarts the stopped services once the files
are back, except 23, which is left for `--recover`. With `--restart`, the services whose
executable is the main executable are started instead of `IAppLauncher.Launch`. The Manage
window's Update and Repair pass the service manager and the declared services too.

`--service-update` (`UpdaterArgs.ServiceUpdate`, written by the SDK's
`InstellaClient.StartServiceUpdateAsync`; additive, so older stubs ignore it) makes
`ModeDispatcher` treat the run as silent even without `--silent`. `InstellaInstallerImpl` returns
51 at once when the process is not elevated (after the `--app-path` binding check and before
`EnsureElevatedForInstallationAsync`; it never relaunches). `UpdateModeRunner` then opens no window,
shows no running-app prompt and never launches the app; the engine restarts the services it stopped.
The updater does not re-check the manifest's `services` field, because the SDK refuses first. See
[Updating a service](../windows-services.md#updating-a-service).

### Repair and check for updates

Repair (`--repair`, or Repair in the Manage window) runs the same engine with the installed version
as the target and `MustEqual` only: every file whose on-disk hash differs from the signed release
is replaced. Check for updates in the Manage window calls `check-update` and runs the engine in
the same process. Both are hidden when the installation has no server URL. With
`AllowUnsignedUpdates` and no keys, the engine uses the full build ZIP as the file list; files are
hashed while staging but not verified.

## Manifests

Instella has three manifests. Their version fields and reader rules are in
[Formats and reader rules](../compatibility.md#formats-and-reader-rules); what each one is trusted
for is in [The three manifests](../security-model.md#the-three-manifests).

### Build manifest (`instella.json`)

<xref:Instella.Core.Manifest.InstellaManifest>, `SchemaVersion` 1. Fields: `AppName`, `AppId`,
`Version`, `ServerUrl`, `ExecutableName`, `Shortcuts`, `PathRegistration`, `AutoStart`,
`FileAssociations`, `Prerequisites`, `Elevation`, `IconPath`, `Channel`, `Description`,
`Publisher`, `HomepageUrl`, `LicenseUrl`, `PayloadFilter`, `PublisherKeys`,
`AllowUnsignedUpdates`, `AllowInsecureServer`, `DownloadToken`. `--emit-manifest` produces it
and the build embeds it in the installer. `Validate()` throws
<xref:Instella.Core.Manifest.InvalidManifestException>, including for the server URL rule. It is
serialized as camelCase JSON through `ManifestJsonContext`.

### Installed manifest (`.instella-manifest.json`)

<xref:Instella.Core.Installation.InstalledManifest>, `ManifestVersion` 4. `WriteManifestStep`
stages it and the transaction commits it last; uninstall, the updater, Manage and the SDK read it.
It is the single source of truth about an installation. Its flat camelCase fields:

- Identity and layout: `appName`, `appId`, `version`, `installDirectory`, `executableName`,
  `installedAt`, `platform`, `architecture`, `installedPerUser`.
- Integrations: `hasDesktopShortcut`, `hasStartMenuShortcut`, `addedToPath`, `hasAutoStart`,
  `hasUninstallEntry`, `fileAssociations`.
- Updates and trust: `serverUrl`, `channel`, `trustedKeys` (`{keyId, publicKey}`),
  `allowUnsignedUpdates`, `allowInsecureServer`, `downloadToken` (optional).
- Contents: `files` (`{relativePath, sha256, size}`), `registry`
  (`{hive, keyPath, valueName, kind, perUser, isKey}`), `trackedItems`
  (`{kind, path, recursive, hive, valueName}`).
- Optional records: `completedMigrations` (sorted ids of run-once migrations that succeeded),
  `adoptedItems` (`{kind: "run-value", name, perUser, source}`, where `source` is a migration id or
  `"app-managed"`), `services` (`{name, executablePath, accountName, startType, createdByInstella}`;
  `executablePath` is relative to the install folder; `startType` is `automatic`,
  `automatic-delayed`, `manual` or `disabled`), `externalFiles`
  (`{name, folder, path, sha256, size, shared}`; `folder` is `LocalAppData`, `RoamingAppData` or
  `ProgramData`).
- Runtime settings: `declaredCliFlags` (`{name, typeName, mapsTo}`), `logging`
  (`{defaultLevel, fileSinkPath, retainCount}`).

`trustedKeys` is copied from the build manifest's `PublisherKeys` on a first install or by an
installer for a newer version; a repair or downgrade keeps the recorded list
(`WriteManifestStep.TrustedKeysAfterInstall`). `InstallManifestWriter.ReadAsync` returns null when
the file is missing, unreadable or has a `ManifestVersion` other than 4; uninstall then exits 31.
Writers keep unknown JSON properties through read-modify-write, so a field added by a newer
installer survives a rewrite by an older updater.

### Release manifest

<xref:Instella.Core.Trust.ReleaseManifest>, `formatVersion` 1: `appId`, `version`, `os`, `arch`,
`channel`, `createdAt`, `files` (`{path, size, sha256, executable}`), `trustedKeys` (optional) and
`installers` (optional, `{kind, fileName, size, sha256}` with kind `online` or `offline`).
`installers` was added without changing `formatVersion`; readers that predate it ignore it.
`instella upload` builds and signs the release manifest. The server stores the exact bytes and
serves them as <xref:Instella.Core.Trust.SignedRelease> (manifest and signature in base64, plus the
key id). Signing and verification are described in the [Security Model](../security-model.md#trust-chain).

## Payload format

The installer carries its payload after the native binary, described by an 80-byte v3 footer at the
logical end of the file. The layout and integrity check are in
[Payload Footer Format](../footer-format.md); the reader is
`src/Instella.Core/Internal/PayloadFooterReader.cs`. In outline:

- The order is manifest, config, archive, footer.
- `VerifyIntegrity()` hashes `[0, footerStart)` with the PE `CheckSum` and security directory
  entry read as zeros, so Authenticode signing keeps the hash valid, and throws
  `FooterIntegrityException` on a mismatch.
- A newer `formatVersion` or an unknown flag is refused as "built by a newer Instella" (exit 12).
- `GetPayloadEndOffset` parses the `IMAGE_DIRECTORY_ENTRY_SECURITY` table, so the Authenticode blob
  of a signed Windows executable is skipped.
- On macOS the payload can be `Contents/Resources/payload.instella` in a `.app` bundle, resolved by
  the runtime's `EmbeddedResources`.

## Diff, checksums and paths

These helpers live in `Instella.Core` and are internal, visible to the runtime, the server and the
CLI.

- **Binary diff.** `Instella.Core.BSDiff.BSDiffEncoder.Create(ReadOnlySpan<byte> old,
  ReadOnlySpan<byte> new, Stream out)` writes a patch; `Instella.Core.BSDiff.BSPatch.Apply(...)`
  applies one (in-memory and streamed overloads). The format has the `BSDIFF40` signature and
  Brotli-compressed blocks. The encoder is named `BSDiffEncoder` rather than `BSDiff`, because a type
  named `BSDiff` inside the `Instella.Core.BSDiff` namespace is shadowed by the namespace anywhere in
  the `Instella.Core` tree.
- **Checksums.** `Instella.Core.Utilities.Checksum` computes SHA-256: `ComputeSHA256Async(Stream, ct)`,
  `ComputeSHA256(byte[])` and a span overload, and `VerifySHA256Async`. Hashes are lowercase hex.
- **Paths.** `Instella.Core.FileSystem.SafePath` is the one place where untrusted relative paths
  (archive entries, patch and release paths, uploads, tombstone entries) become file-system paths.
  Its rules are in [Path containment](../security-model.md#path-containment).
- **Platform names.** The server persists its own `TargetOS` and `Architecture` enums
  (`Instella.Server.Models`, 0-based), while Core's `TargetPlatform` and `Architecture` are
  1-based. Only canonical names cross the wire (`PlatformStrings`: `windows`, `linux`, `macos`;
  `x64`, `x86`, `arm64`, `arm32`), and every server-side parse goes through
  `Instella.Server.Models.PlatformMapping`, so the numeric difference has no effect.
- **Channel names.** Channels are free names, checked everywhere by `ChannelNames`: 1 to 32
  characters of `[a-z0-9-]`, not starting or ending with `-`, normalised to lower case.
  `upload/start`, `check-update` and `installer/...` answer 400 with `ChannelNames.Rule` for an
  invalid name. A valid name the package has no release on is empty (`check-update` reports no
  update).
