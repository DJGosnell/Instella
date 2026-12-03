# The Installer Builder

An Instella installer is a small console project, usually named `*.Installer`, whose `Program.cs`
describes the installer with a fluent builder and runs it. The same program is the installer, the
uninstaller, the updater and the maintenance window: the build compiles it to one executable and
appends your app to it.

This page covers the builder, custom pages and steps, how the installer is built, and what an
author needs to know about scope, uninstall, logging, preview mode and platforms. The installer's
own command line and exit codes are on [The Installer Command Line](command-line.md). Testing an
installer with in-memory fakes is on [Testing Installers](testing.md), and the app's side of updates
on [In-App Updates](sdk.md).

## A complete installer

Only `WithApp` is required. `WithServer` then requires `WithPublisherKey`, unless you call
`AllowUnsignedUpdates()`.

```csharp
using Instella.Core.Installation;            // InstallStage, StepResult
using Instella.Core.Manifest;                // ElevationMode
using Instella.Core.Platform;                // RegistryHive
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.UI.Widgets; // ImageSource

return await InstellaInstaller.Create()
    .WithApp("QuickNotes", "com.example.quicknotes", new Version(1, 2, 0))
    .WithServer("https://updates.example.com")
    .WithPublisherKey("MFkwEwYHKoZIzj0CAQYI...")           // from instella keys generate
    .WithPublisherKey("MFkwEwYHKoZIzj0CAQYI...")           // offline backup key
    .WithPublisher("Example Corp")
    .WithIcon(ImageSource.FromFile("../QuickNotes/Assets/icon.ico"))
    .WithShortcuts(s => s.Desktop().StartMenu())
    .WithFileAssociation(".qnote", "QuickNotes Document")
    .WithPrerequisite(p => p
        .WithName("VC++ 2022 Runtime")
        .WithDownloadUrl("https://aka.ms/vs/17/release/vc_redist.x64.exe")
        .WithSha256("<64 hex chars>")                       // required with WithDownloadUrl
        .WithDetectionRegistry(@"HKLM\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\X64"))
    .WithElevation(ElevationMode.UserChoice)
    .AddPage("license", p => p
        .Heading("Licence")
        .ScrollableText("...")
        .CheckBox("agree", "I accept the licence")
        .ContinueWhen(s => s.Bool("agree")))
    .AddCliFlag<bool>("accept-license")
    .MapCliFlag("accept-license", "license.agree")          // silent installs need --accept-license
    .AddStep("post-install", sb => sb
        .InStage(InstallStage.Finalize)
        .Execute((ctx, progress, ct) => { ctx.Log.Info("hi"); return Task.FromResult(StepResult.Ok); })
        .NoRollbackNeeded("log-only"))
    .OnWindows(w => w.AddRegistryKey(RegistryHive.CurrentUser, @"Software\QuickNotes",
        k => k.SetString("InstalledBy", "Instella")))       // removed again by uninstall
    .Build()                                                // throws on a bad configuration
    .RunAsync(args);
```

`Build()` returns an `IInstellaInstaller`; `RunAsync(args)` returns the process exit code. The
[sample installer](https://github.com/DJGosnell/Instella/blob/master/samples/SampleApp.Installer/Program.cs)
is a complete project, and [`instella init`](cli.md#init) writes one for your app.

The builder types (`InstallerBuilder`, `PageBuilder`, `StepBuilder`, `ShortcutBuilder`,
`PrerequisiteBuilder`, `PayloadFilterBuilder`, `WindowsBuilder`, `RegistryKeyBuilder` and the
others) are sealed classes with internal constructors, so later versions can add builder methods
without breaking your code.

## The root builder

Every method returns the builder, except `Build()`.

### Identity, server and trust

| Method | Purpose |
|---|---|
| `WithApp(name, appId, version)` | Required. The display name, a stable reverse-DNS id and the version this installer installs. |
| `WithServer(url)` | The update server. Requires a publisher key. |
| `WithChannel(channel)` | The release channel, default `stable`: 1-32 characters of `[a-z0-9-]`. The server creates a channel on its first upload. |
| `WithPublisherKey(base64Spki)` | Trust updates signed by this ECDSA P-256 public key. Repeat it for a backup key. See [Signing and Keys](../signing-and-keys.md). |
| `AllowUnsignedUpdates()` | Development only: no key needed and releases are not verified. Every run logs a warning. |
| `AllowInsecureServer()` | Permit plain `http` to a host other than loopback. Every run logs a warning. |
| `WithDownloadToken(token)` | A download token (`idt_` and 43 characters, created in the server's package panel) for a package that requires one. Requires `WithServer`. Anyone with the installer can read it: it limits access, it is not a secret. See [Security Model: Download tokens](../security-model.md#download-tokens). |

### Metadata and branding

| Method | Purpose |
|---|---|
| `WithPublisher`, `WithHomepage`, `WithLicense`, `WithDescription` | Shown in the wizard and in Installed Apps. The publisher also names the machine-wide install folder. |
| `WithIcon(ImageSource)` | The app icon. An installer exe with no icon at all (no `<ApplicationIcon>`, no `.ico` here) shows the Instella logo. See [The exe icon](../distribution-and-signing.md#the-exe-icon). |
| `WithExecutableName(name)` | The app's main executable, when the payload has more than one candidate. Resolved at build time; an ambiguous payload fails with `INSTELLA0102`. |
| `WithBrandImage(ImageSource?)` | The image at the top of the Welcome page, scaled to 64 px high at 100 %. Default: the Instella logo; `null` shows none. |

An `ImageSource` comes from `ImageSource.FromFile`, `FromResource` or `FromBytes`. Use forward
slashes in file paths: a backslash is a file-name character on Linux build hosts.

### Where and how it installs

| Method | Purpose |
|---|---|
| `WithElevation(ElevationMode)` | `PerUser`, `SystemWide` or `UserChoice` (default). See [Scope and elevation](#scope-and-elevation). |
| `WithInstallPath(Func<InstallContext, string>)` | Choose the install folder at run time. `ctx.Scope` is already resolved. A throw or an unusable folder exits 10. |
| `WithShortcuts(s => ...)` | `Desktop()` and `StartMenu()`. There are no custom shortcut locations. |
| `WithFileAssociation(ext, description, icon?)` | Register a file type. The icon must come from `ImageSource.FromFile`; anything else throws. |
| `WithAutoStart()` / `WithPathRegistration()` | Start the app at sign-in / add the install folder to PATH. |
| `WithAppManagedAutoStart(runValueName)` | The app writes its own Windows `Run` value. Uninstall deletes it only while it points into the installation. Not together with `WithAutoStart()` and the app id as the name. |
| `WithLaunchAfterInstall(checkedByDefault)` | The wizard's last page offers "Launch {app} when I click Finish". Interactive installs only; an elevated install starts the app as the signed-in user. |
| `WithPrerequisite(p => ...)` | A prerequisite installer. See [Prerequisites](#prerequisites). |
| `WithPayloadFilter(f => ...)` | `Include` and `Exclude` globs over the payload's entries, and `ExcludeDefaults(PayloadFilterPreset.DebugArtifacts)`. Applied at build time. |
| `OnWindows` / `OnLinux` / `OnMacOS(b => ...)` | Platform sub-builders. The delegate runs only on that OS. Windows has registry keys and services; the Linux and macOS builders are empty. |

### Versions offered to the user

| Method | Purpose |
|---|---|
| `WithNewerVersionPrompt()` | Before a first install or upgrade in the wizard, look for a newer published version on the channel and offer to download and run it instead. The download must match the signed release. A failure before the prompt (offline, timeout, untrusted release) is logged and the install carries on. Requires `WithServer` and a publisher key. |
| `WithVersionSelection()` | Accept `--list-versions`, `--app-version` and `--choose-version` (see [Choosing a version](command-line.md#choosing-a-version)). Requires `WithServer` and a publisher key. Without it those flags exit 40. |

### Pages, steps, migrations and flags

| Method | Purpose |
|---|---|
| `AddPage(id, p => ...)` | A wizard page with a unique id. See [Pages and widgets](#pages-and-widgets). |
| `AddStep(name, s => ...)` | An install step with a unique name. See [Custom steps](#custom-steps). |
| `AddMigration<T>()` / `AddMigration(migration)` | An install migration. See [Install Migrations](../migrations.md). |
| `AddCliFlag<T>(name, default, help)` | A typed flag of your own. `T` is `bool`, `int`, `long`, `string`, `string[]`, `FileInfo` or `DirectoryInfo`. A reserved flag name throws at `Build()`. |
| `MapCliFlag(flag, "pageId.widgetId")` | The flag's value pre-fills that widget in the wizard and answers it in a silent install. |
| `WithUninstallDataChoice(label)` | Offer "also remove the app's data" at uninstall. See [Uninstall and cleanup](#uninstall-and-cleanup). |
| `ConfigureLogging(l => ...)` / `WithLogLevel(level)` | See [Logging](#logging). |
| `EnablePreview()` | Accept `--preview`. See [Preview mode](#preview-mode). |

### What `Build()` refuses

`Build()` freezes the configuration and throws on a mistake, so a broken installer fails on the
developer's machine, not the user's. It refuses, among others: a missing `WithApp`, a bad server
URL, a server without a publisher key, duplicate page ids or step names, a reserved flag declared
with `AddCliFlag`, a `MapCliFlag` it cannot map, and an invalid migration.

For `MapCliFlag`, the flag must be declared with `AddCliFlag`, the key must name an existing page
and widget (a widget id without a page is accepted only when exactly one page has it), and the
types must fit: `bool` maps to a `CheckBox`; `string` maps to a `TextInput`, `Dropdown`,
`RadioGroup`, `FolderPicker` or `FilePicker`.

### Windows registry keys and services

`OnWindows(w => w.AddRegistryKey(hive, keyPath, k => ...))` writes registry values during the
install and removes them at uninstall. The key builder has `SetString`, `SetExpandString`,
`SetDWord`, `SetQWord`, `SetMultiString` and `SetBinary`, each with a fixed value or a
`Func<InstallContext, T>` evaluated at install time. `RegistryHive.AutoFromScope` is HKCU for a
per-user install and HKLM for a machine-wide one; `CurrentUser` and `LocalMachine` are fixed.

`OnWindows(w => w.AddService(name, s => ...))` declares a Windows service. Services have their own
page: [Windows Services](../windows-services.md).

### Prerequisites

`WithPrerequisite` takes `WithName` (required), then `WithBundlePath` or `WithDownloadUrl` with
`WithSha256`, and optionally `WithDetectionRegistry` (skip the prerequisite when that key exists),
`WithInstallArguments` (default `/quiet /norestart`) and `WithSuccessExitCodes` (default 0 and
3010).

A download runs only after its SHA-256 matches. Exit code 3010 marks the install as needing a
restart. On Windows without administrator rights, a prerequisite that needs them runs through a
UAC prompt in the wizard; a silent install refuses it and does not prompt. A declined prompt or a
silent refusal fails the install with exit 11. Off Windows a prerequisite runs with the
installer's own rights, and registry detection is skipped with a warning. See
[Security Model: Prerequisites](../security-model.md#prerequisites).

## Pages and widgets

`AddPage(id, p => ...)` adds a wizard page. Widgets are added with typed methods on the
`PageBuilder`, in the order they appear on the page:

| Method | Widget |
|---|---|
| `Heading(text)`, `Paragraph(text)` | Text |
| `ScrollableText(text)` | A read-only text box that takes the page's spare height (a licence, release notes) |
| `BrandImage(ImageSource, maxHeight = 96)` | An image |
| `TextInput(id, label, default = "")` | A text field |
| `PasswordInput(id, label)` | A masked text field (see [Page state](#page-state)) |
| `CheckBox(id, label, default = false)` | A check box |
| `RadioGroup(id, label, params RadioOption[])` | Radio buttons; `new RadioOption(value, label)` |
| `Dropdown(id, label, params string[])` | A drop-down list |
| `FolderPicker(id, label, defaultPath?)` | A path field with a Browse button |
| `FilePicker(id, label, params FileFilter[])` | A file field with a Browse button; `new FileFilter(description, extensions)` |
| `Progress()`, `StatusLine()` | A progress bar and a status line |
| `Widget(widget)` | Any `Widget` record, for example with `Visible` or `Enabled` set |

Widgets map to native controls: Win32 on Windows, GTK 3 on Linux and Cocoa on macOS. The layout is
a fixed vertical stack; there is no flexible layout.

`Pages.License(text)`, `Pages.Destination(defaultPath)` and `Pages.ReleaseNotes(text)` return
ready-made page definitions: `.AddPage("license", Pages.License(licenceText))`. `Pages.License`
stores its check box as `accepted`.

Page behaviour:

| Method | Purpose |
|---|---|
| `ContinueWhen(state => bool)` | Next is enabled only while this returns true. |
| `OnValidate(state => ValidationResult)` | Checked on Next; `ValidationResult.Fail(message)` keeps the page open and shows the message. |
| `OnEnter` / `OnLeave((ctx, ct) => Task)` | Run when the page opens / when the user leaves it with Next. |
| `When(ctx => bool)` | Show the page only when this returns true. |
| `InModes(params InstallerMode[])` | The modes the page appears in. Default: `FirstInstall` only, so a licence page is not shown again on an upgrade or repair. |

`InModes` applies to the wizard and to silent runs alike. The wizard predicts the mode
(`FirstInstall`, `Upgrade` or `Repair`) from its default folder before the first page, and the
Options page refuses a folder holding another copy of the app, so the mode does not change later.

A callback that throws does not end the installer: a throwing `When` shows the page, a throwing
`ContinueWhen` or `OnValidate` blocks it, a throwing widget `Visible` shows the widget and a
throwing `Enabled` disables it.

### Page state

Each page has a `PageState` holding its widgets' values by widget id: `Bool(id)`, `Text(id)`,
`Get<T>(id)`, `TryGet<T>(id, out value)` and `Set(id, value)`. A step reads them through the
install context: `ctx.Pages["license"].Bool("agree")`.

A `PasswordInput` value is kept apart from the page's other values: `Text`, `Get`, `TryGet` and
`Snapshot` do not see it. Read it with `state.UsePassword(id, span => ...)`; it is zeroed when the
installer is done with it. It has no default, and `MapCliFlag` onto it fails `Build()`. See
[Security Model: Service account credentials](../security-model.md#service-account-credentials).

### Silent installs

`--silent` answers your pages without a window. For each page that applies (`InModes` and `When`),
the installer seeds the widget defaults, applies mapped CLI flags, runs `OnEnter`, checks
`OnValidate` and `ContinueWhen`, and runs `OnLeave`. A page that would block exits **14**, with a
message naming the page and the `MapCliFlag` that would answer it. This happens before anything
is downloaded or written.

Every page that can block therefore needs a mapped flag. With the installer at the top of this
page, `--silent --accept-license` installs and `--silent` alone exits 14.

## Custom steps

An install runs a pipeline of built-in steps in four stages, `Prereqs`, `Extract`, `Register` and
`Finalize`, inside one transaction: files are staged and moved into place together, and a failure
rolls back what has been done. `AddStep` adds your own step to that pipeline.

```csharp
.AddStep("write-config", s => s
    .WithDisplayName("Writing the configuration")
    .InStage(InstallStage.Finalize)
    .Execute(async (ctx, progress, ct) =>
    {
        var path = Path.Combine(ctx.InstallPath, "config.json");
        await File.WriteAllTextAsync(path, "{}", ct);
        ctx.TrackFile(path);                                // rollback and uninstall delete it
        progress.Report(1.0);
        return StepResult.Ok;
    })
    .UseTrackedRollback())
```

`Execute` is required. Its delegate receives the `InstallContext`, an `IStepProgress`
(`Report(fraction, status)`) and a `CancellationToken`, and returns `StepResult.Ok`,
`StepResult.Fail(error)` or `StepResult.OkWithWarnings(warnings)`.

Exactly one rollback choice is required, or `Build()` throws:

| Method | Rollback |
|---|---|
| `Rollback((ctx, ct) => Task)` | Your own undo code. |
| `UseTrackedRollback()` | Undo what the step recorded with the `ctx.Track*` methods. |
| `NoRollbackNeeded(reason)` | The step changes nothing that needs undoing. |

On a failure or a cancellation, completed steps are rolled back in reverse order. Rollback gets
its own five-minute cancellation token.

Ordering and other options:

| Method | Purpose |
|---|---|
| `InStage(stage)` | The stage, default `Register`. |
| `Before(name or stage)` / `After(name or stage)` | Order relative to a built-in or custom step, or a stage. |
| `When(ctx => bool)` | Run only when this returns true. |
| `Weight(int)` | The step's share of the progress bar. |
| `WithDisplayName(text)` | Shown as "{text}…" while the step runs and in the error details if it fails. Default: the step name. |
| `PointOfNoReturn(reason)` | Once this step succeeds, a later failure no longer rolls it back. Allowed only in `Finalize`, which is the default stage for such a step. |
| `OnUninstall((ctx, ct) => Task)` | Run at uninstall, in reverse stage order, before the built-in removal. |

During `Extract` and `Register` the new files are staged and not yet in the install folder;
`ctx.ExtractedFiles` lists them. Every `Finalize` step and every point-of-no-return step runs after
the files are moved into place (`commit-transaction`), after the app's upgrade program
(`app-upgrade`, see [Upgrading the App's Data](../app-upgrade.md)) and after declared services
start (`start-services`). A step that is not a point of no return can run earlier by saying
`Before("commit-transaction")`, `Before("app-upgrade")` or `Before("start-services")`.

Step names starting with `migration:`, and `app-upgrade`, `register-services`,
`remove-dropped-services`, `stop-services` and `start-services`, are reserved. To change machine
state left by an earlier version, an [install migration](../migrations.md) is usually a better fit
than a step.

### The install context

Every step, page callback and `WithInstallPath` resolver gets the `InstallContext`:

| Member | Holds |
|---|---|
| `AppName`, `AppId`, `AppVersion` | The app's identity from `WithApp`. |
| `InstallPath`, `Mode`, `Scope` | The install folder, the `InstallerMode` and the `InstallationScope`. |
| `Manifest` | The installer's build manifest. |
| `ExistingInstallation` | The installed manifest of the version being upgraded or repaired, or `null`. |
| `Cli` | Parsed flags: `ctx.Cli.Get<T>("flag")`, `TryGet`, `WasProvided`, `IsSilent`. |
| `Pages` | Page state by page id. |
| `Platform`, `FileSystem`, `Log` | Platform services, the file system and the logger. |
| `ExtractedFiles`, `ExecutablePath` | The staged payload files and the main executable. |
| `RebootRequired` | Set it to ask for a restart at the end. |

The tracking methods record what a step creates, so that rollback and uninstall can remove it:
`TrackFile`, `TrackDirectory(path, recursive)`, `TrackRegistryValue`, `TrackRegistryValueRestore`
(puts back a previous value), `TrackRegistryKey` and `TrackPathEntry`. Tracked items are stored in
the installed manifest and reversed by uninstall.

`InstallContext` has an internal constructor. Tests get one from `InstellaTestHarness` in
Instella.Installer.Testing (see [Testing Installers](testing.md#running-steps)).

## Building the installer

Add the `Instella.Installer.Build` package to the installer project and reference the app project
as its payload:

```xml
<ItemGroup>
  <ProjectReference Include="..\QuickNotes\QuickNotes.csproj">
    <InstellaPayload>true</InstellaPayload>
    <ReferenceOutputAssembly>false</ReferenceOutputAssembly>
    <Private>false</Private>
  </ProjectReference>
</ItemGroup>
```

Alternatively `<InstellaPayload Include="..\dir" />` takes an already built folder as it is, with
optional `<Subdirectory>` metadata to place it under a folder in the payload.

`dotnet publish` of the installer project then runs in two stages:

1. **The payload.** Each payload project is published into its own folder under the installer's
   `obj/` folder, with the installer's `Configuration` and `RuntimeIdentifier`. Each payload
   project keeps its own AOT, trimming and self-contained settings.
2. **The manifest and the append.** The installer project is built again for the build machine
   and run with `--emit-manifest`, which writes `instella.json` from your builder code (a failure
   is `INSTELLA0203`). The payload and the manifest are then appended to the published installer
   exe, which is signed when `InstellaSignCommand` is set.

Because the builder code runs on the build machine to produce the manifest, `Program.cs` must have
no side effects before `RunAsync` and must not branch on the build machine's OS. In return, any
target RID (win-arm64 on x64, Linux on Windows) can be built on any build machine.

Republishing never stacks payloads, an unchanged republish changes nothing, and the output is
byte-identical between runs except for an Authenticode timestamp. `dotnet clean` removes
everything Instella wrote under `obj/`.

`InstellaEnabled` is true by default. `instella init` and the sample set it to false for **Debug**,
so `dotnet run` gives a quick installer without a payload for the development loop. The online
installer, which downloads the app from the server, is also published with
`-p:InstellaEnabled=false`; see [Publishing Releases](../publishing.md).

On a Windows build machine the package also supplies a default application manifest (common
controls v6, per-monitor DPI v2, `asInvoker`): the installer elevates itself when it needs to. A
Windows installer built on Linux or macOS gets no application manifest unless the project sets
`<ApplicationManifest>`.

Signing, the footer hash and the exe icon are covered in
[Distribution and Signing](../distribution-and-signing.md).

## Scope and elevation

`WithElevation` decides whether the app installs for one user or for the machine:

| `ElevationMode` | Interactive | Silent |
|---|---|---|
| `PerUser` | Per user | Per user |
| `SystemWide` | Machine; relaunches elevated if not elevated | Machine; exit 51 if not elevated |
| `UserChoice` (default) | A scope page comes first; "all users" relaunches elevated | `--scope user` or `--scope machine`, default `user`; machine without elevation exits 51 |

The relaunch runs the same exe through a UAC prompt with the original arguments plus
`--scope machine`; the first process waits and returns the elevated process's exit code. If the
user declines UAC, a `UserChoice` wizard returns to the scope page with a notice; otherwise the
installer exits 51. Page answers are not carried across: the elevated process shows your pages.

A machine-wide install goes to `%ProgramFiles%\{Publisher}\{App}` and uses the all-users shortcut
folders and HKLM. Uninstall, update and repair of a machine-wide install elevate again (a silent
uninstall exits 51 instead). The Manage window opens without elevation and elevates only for
Uninstall, Update or Repair.

Windows services require `SystemWide`. The elevation boundary is described in
[Security Model: Elevation boundary](../security-model.md#elevation-boundary).

## Uninstall and cleanup

Each installation has a copy of your installer, `instella.exe` in the install folder, which
Windows Settings runs to uninstall. Uninstall, in order:

1. Finishes or undoes any interrupted transaction, then reads the installed manifest (missing:
   exit 31).
2. Asks for confirmation in an interactive run. With `WithUninstallDataChoice(label)`, or when the
   app has [external files](../external-files.md), this is a page with a check box per choice.
3. Finds programs using the app's files. Interactive asks the user to close them; silent exits 32
   with nothing changed, unless `--force-close` is given.
4. Stops and deletes the app's [Windows services](../windows-services.md#uninstall). A failure
   exits 33 and removes nothing else.
5. Runs the app's own uninstall handler, if it declares one, and uninstall-time
   [migrations](../migrations.md). Failures are logged.
6. Runs the `OnUninstall` hooks of your custom steps.
7. Removes shortcuts, file associations, PATH entries, auto-start, the Installed Apps entry,
   registry values, tracked items and the installed files, then the chosen external files.

With `WithUninstallDataChoice` the check box starts unchecked (`--remove-app-data` in a silent
run). When it is chosen, the app's uninstall handler is told to remove the app's data; Instella
itself never deletes the app's data. See
[Removing the app's data at uninstall](../app-upgrade.md#removing-the-apps-data-at-uninstall).

What uninstall cannot delete (its own running exe, locked files) is handed to a cleanup copy that
runs from `%TEMP%` once the uninstaller has exited; the exit code is then 32. Cleanup deletes only
the files the uninstall listed, then empty folders; files the user added stay. It refuses to run
on a drive root or a system folder. See
[Security Model: Uninstall cleanup](../security-model.md#uninstall-cleanup).

## Logging

Logging uses Instella's own types in `Instella.Core.Logging`. Each run writes a log file to
`%TEMP%` by default, and the error messages shown to the user end with its path.

```csharp
.ConfigureLogging(l => l
    .WithLevel(InstellaLogLevel.Debug)
    .File("C:/Logs/quicknotes-setup.log")
    .Console())
```

`LoggingBuilder` methods: `WithLevel`, `LevelFromEnvironment(name)` (default
`INSTELLA_LOG_LEVEL`), `DisableEnvironmentLevel`, `File(path)`, `NoFile`, `Console`,
`AddSink(IInstellaLogSink)` and `OnInternalError(handler)`. Levels are `Trace`, `Debug`, `Info`,
`Warn`, `Error` and `Critical`. The level comes from `--log-level`, then the environment variable,
then `WithLogLevel` or `WithLevel`, then the default. A sink that fails is ignored: logging never
fails an install.

Steps log through `ctx.Log` (`Trace`, `Debug`, `Info`, `Warn`, `Error`).

## Preview mode

Preview mode walks through the wizard without changing the machine, for reviewing pages and text.
Call `EnablePreview()` and run the installer with `--preview`:

```
QuickNotes.Installer.exe --preview --preview-mode=upgrade --preview-speed=slow
QuickNotes.Installer.exe --preview --preview-fail=write-config
```

| Flag | Values |
|---|---|
| `--preview-mode` | `install`, `upgrade`, `repair`, `update` (wizard and simulated steps), `uninstall` (confirmation and simulated steps), `manage`, `cleanup` (a text report) |
| `--preview-speed` | `fast`, `normal`, `slow` |
| `--preview-fail` | A step name: that step fails, so you can see the error and rollback screens. An unknown name exits 40. |

The steps are simulated: nothing is written, registered or downloaded. The title bar and each page
are marked "PREVIEW". Without `EnablePreview()`, `--preview` exits 40.

## Platforms

Windows is the supported platform. Linux and macOS are experimental: there is no elevation, and
their wizard UI is used by preview only. A run off Windows that is not silent exits 40.

| Feature | Windows | Linux | macOS |
|---|---|---|---|
| Default install folder | Per user `%LOCALAPPDATA%\Programs\{App}`; machine `%ProgramFiles%\{Publisher}\{App}` | `~/.local/share/{app}` | `~/Applications/{App}` |
| Shortcuts | `.lnk` files; machine-wide in the all-users folders | `.desktop` files | Desktop symlink only |
| File associations | Registry (HKCU or HKLM classes) | MIME XML and `xdg-mime` | `duti` |
| PATH | User or machine `Environment` | `.profile`, `.bashrc`, `.zshrc` | `.zshrc` |
| Auto-start | `Run` key | `~/.config/autostart` | `~/Library/LaunchAgents` |
| Elevation | UAC relaunch | None | None |
| Wizard | Win32 | GTK 3 (preview only) | Cocoa (preview only) |

Registry keys from `OnWindows` are not written off Windows, and Windows services exist only on
Windows.
