# The Installer Command Line

The installer exe built from your installer project accepts a fixed set of flags, plus any flags
you declare with `AddCliFlag`. The same exe is installed with the app as `instella.exe` in the
install folder, where it serves as the uninstaller, the updater and the maintenance window. This page is for
anyone who runs an installer from a script, a deployment tool or a terminal. For the builder
itself, see [The Installer Builder](builder.md).

```
QuickNotes.Installer.exe --silent --scope machine --accept-license
QuickNotes.Installer.exe --silent --path "D:/Apps/QuickNotes" --accept-license
"%LOCALAPPDATA%\Programs\QuickNotes\instella.exe" --uninstall --silent
```

## Flags

| Flag | Meaning |
|---|---|
| `--silent` | No window. Pages are answered from mapped flags; a page that would block exits 14. |
| `--path <dir>` | The install folder (install), or the installation to uninstall, recover or manage. Relative paths are taken from the current directory. |
| `--install`, `--uninstall`, `--manage`, `--recover` | Choose the mode explicitly (see [Modes](#modes)). `--update` and `--cleanup` are also modes, started by the app and by uninstall. |
| `--scope user` / `--scope machine` | The install scope when the installer lets the user choose. Silent default: `user`. |
| `--allow-downgrade` | Let an older installer replace a newer installed version. |
| `--force` | Install into a folder that is not empty and holds no installation. |
| `--force-close` | Close programs using the app's files without asking. Without it a silent upgrade or repair exits 24 and a silent uninstall exits 32 when such programs run. |
| `--remove-app-data` | Uninstall only: tell the app's uninstall handler to remove its data (installers built with `WithUninstallDataChoice`; otherwise logged and ignored). In an interactive uninstall the box starts checked. |
| `--keep-external-files` / `--remove-external-files` | Uninstall only: keep or remove every [external file](../external-files.md). Default: remove the ones not shared, keep the shared ones. Not both. |
| `--no-newer-check` | Do not offer a newer version (installers built with `WithNewerVersionPrompt`). |
| `--list-versions`, `--app-version`, `--choose-version` | Choose the version to install; see [Choosing a version](#choosing-a-version). |
| `--service-account <user>` | The account for services declared with `ServiceAccount.FromInstaller`, in a silent install. |
| `--service-password-file <path>` | A file holding that account's password (one trailing newline is trimmed). See [Windows Services](../windows-services.md#frominstaller-an-account-the-person-installing-supplies). |
| `--log-level <level>` | `Trace`, `Debug`, `Info`, `Warn`, `Error` or `Critical`. Overrides the level the installer was built with. |
| `--preview` | [Preview mode](builder.md#preview-mode), when the installer was built with `EnablePreview()`; otherwise exit 40. |
| `--help`, `-h`, `-?` | Print the flags, including the installer's own. |

There is no `--service-password` flag, so a password never appears in a process list: use
`--service-password-file` or the environment variable `INSTELLA_SERVICE_PASSWORD` (or the name set
with `WindowsBuilder.WithServicePasswordVariable`).

Flags the installer reserves for its own use, and that an installer project cannot declare:
`--emit-manifest` (used by the build), `--elevated-child` (the UAC relaunch), `--token` and
`--parent-pid` (cleanup and the updater), the updater's flags (`--app-path`, `--app-exe`,
`--from-version`, `--to-version`, `--channel`, `--use-patch`, `--patch-sha256`,
`--allow-force-close`, `--restart`, `--no-restart`, `--graceful-timeout`, `--extra-args`,
`--repair`, `--service-update`) and the preview flags (`--preview-mode`, `--preview-speed`,
`--preview-fail`). There is no `--server-url` or `--package-id`: the updater reads both from the
installation.

An unknown flag, or a value of the wrong type, prints the error and the `--help` text and exits
40. The updater and recovery modes are the exception: they log and ignore unknown flags, because
an app built with a newer SDK may pass flags an older installed copy does not know. See
[Compatibility Policy: Updater command line](../compatibility.md#updater-command-line).

### Choosing a version

An installer built with `WithVersionSelection()` accepts:

| Flag | Meaning |
|---|---|
| `--list-versions` | Print the versions on the channel (`--channel`, default the installer's own) that have an installer for this OS and architecture, newest first, with their changelogs, then exit. |
| `--app-version <version>` | Install that version, or `latest`. This installer's own version installs here; another listed version is downloaded, verified against the publisher key and run with the same arguments. Works with `--silent`. A version not listed exits 40. |
| `--choose-version` | Show a page with a drop-down of versions. Interactive only: with `--silent` it exits 40. |

Without `WithVersionSelection()` these flags exit 40. A server error exits 21; a downloaded
installer that does not verify exits 12.

## Modes

Without a mode flag, the installer chooses the mode from where it is run: next to an installed
manifest (`.instella-manifest.json`) it opens **Manage**; anywhere else it **installs**.

| Mode | Started by | What it does |
|---|---|---|
| Install (first install, upgrade, repair) | Running the installer, or `--install` | Installs into the default or given folder. The installer decides between first install, upgrade and repair once the folder is known. |
| Manage | Running the installed `instella.exe`, or `--manage` | A window with Uninstall, Check for updates, Repair and Close. Silent, or off Windows, it prints a report instead. |
| Uninstall | Installed Apps, the Manage window, or `--uninstall` | Removes the installation (see [Uninstall and cleanup](builder.md#uninstall-and-cleanup)). |
| Update | The app, through Instella.Sdk (`--update`) | Downloads, verifies and applies an update. Shows a progress window unless `--silent`. |
| Cleanup | Uninstall only (`--cleanup`) | Deletes what the uninstaller could not delete while it ran. |
| Recover | `--recover` | Finishes or undoes an interrupted install or update in `--path` (default: the folder of the exe), then exits. |

Install, uninstall and update recover an interrupted transaction first, so `--recover` is rarely
needed by hand.

`--update` only targets the folder the exe is in; any other `--path` exits 40. Uninstall, recover
and manage accept another folder with `--path` but do not elevate for one (exit 51).

### Installing over an existing folder

When the install folder already exists:

| The folder holds | Result |
|---|---|
| Nothing, or does not exist | First install |
| This app, an older version | Upgrade |
| This app, the same version | Repair |
| This app, a newer version | Exit 40, unless `--allow-downgrade` |
| Another app's installation | Exit 10 |
| Files but no installation | Exit 10, unless `--force` |

Upgrade and repair keep the existing installation's choices (shortcuts, PATH, auto-start, file
associations) as their defaults, in the wizard and in silent runs.

Before choosing the folder, the installer looks for this app's existing installations: per user
and machine-wide. With one, it targets that installation's folder and scope, and the wizard's first
page says what will be upgraded or repaired. With two, `--scope` chooses (silent without it: exit
40). `--path` takes its scope from the installation there; a contradicting `--scope` exits 40.

### Programs using the app's files

Uninstall, upgrade, repair and updates first look for programs that have a file in the install
folder open. Interactive runs ask to close them (Continue, Try Again, Cancel). Silent runs need
`--force-close`, or exit 24 (install) or 32 (uninstall) with nothing changed. Closing asks each
program's main window to close, waits 10 seconds, then ends the process. The app's own Windows
services are stopped through the service manager instead.

Only one Instella process works on an install folder at a time. Another one waits (60 seconds
silent, 10 seconds interactive), then exits 52.

## Exit codes

The values of `InstellaExitCode` in `Instella.Core.Installation` do not change between versions,
so scripts can depend on them.

| Code | Name | Meaning |
|---|---|---|
| 0 | `Success` | |
| 1 | `UserCancelled` | The user cancelled. Nothing changed. |
| 10 | `InstallGeneralFailure` | The install failed and was rolled back; or the folder holds another app, or files but no installation (without `--force`). |
| 11 | `InstallPrereqFailed` | A prerequisite failed: hash mismatch, an exit code not listed as success, failed detection, or elevation declined or refused. |
| 12 | `InstallIntegrityFailed` | The installer file is damaged (footer hash mismatch), was built by a newer Instella, or a download (online installer payload, or another version's installer) did not verify. |
| 13 | `InstallRollbackCompletedWithWarnings` | The install failed and the rollback left something behind. |
| 14 | `InstallSilentMissingState` | A silent run met a page no mapped flag answered. |
| 15 | `InstallAppUpgradeFailed` | The app's upgrade program failed, timed out or could not start; the install was rolled back. See [Upgrading the App's Data](../app-upgrade.md). |
| 16 | `InstallServiceFailed` | A declared Windows service did not start; the install was rolled back and the previous version's services restarted. |
| 20 | `UpdateGeneralFailure` | The update failed before it changed anything (for example a release that failed verification). |
| 21 | `UpdateServerUnreachable` | The server could not be reached; also an online installer that cannot reach its server. |
| 22 | `UpdateRolledBack` | The update failed while applying and was rolled back; the previous version is intact. |
| 23 | `UpdateRollbackFailed` | The rollback failed, or an interrupted update could not be recovered; nothing was touched. |
| 24 | `UpdateAppCouldNotClose` | The app could not be closed; also a silent upgrade or repair with the app running and no `--force-close`. |
| 25 | `UpdateAppUpgradeFailed` | The app's upgrade program failed during an update; the update was rolled back. |
| 26 | `UpdateServiceFailed` | A service would not stop before an update or repair, or the new version's service would not start (rolled back). |
| 30 | `UninstallGeneralFailure` | The uninstall failed. |
| 31 | `UninstallManifestMissing` | No readable installation in the folder. |
| 32 | `UninstallFilesLocked` | Files still in use were handed to cleanup; or a silent uninstall found programs using the app's files and had no `--force-close` (nothing changed). |
| 33 | `UninstallServiceFailed` | A service could not be stopped or deleted; nothing else was removed. |
| 40 | `UsageInvalidArgs` | Bad flags, `--preview` without `EnablePreview()`, a downgrade without `--allow-downgrade`, a non-silent run off Windows, or a refused cleanup. |
| 41 | `UsageUnknownMode` | The mode could not be determined. |
| 50 | `UnsupportedPlatform` | The OS or process architecture is not supported. |
| 51 | `InsufficientPrivileges` | A machine-wide operation without elevation in a silent run, or UAC declined; or a machine-wide installation in another folder given with `--path`. |
| 52 | `InstallationBusy` | Another Instella process is working on the install folder. |

A run that is not silent also shows why it stopped in a message box, which ends with the log
file's path; the same text goes to stderr. An unexpected error exits 10 (install), 20 (update) or
30 (uninstall).

Windows services add detail to 16, 26 and 33: see
[Windows Services: Exit codes](../windows-services.md#exit-codes).
