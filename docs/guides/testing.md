# Testing Installers (Instella.Installer.Testing)

`Instella.Installer.Testing` runs installer code in a unit test against in-memory fakes: a file system,
a registry, platform services (shortcuts, PATH, auto-start, uninstall entries, Windows services), an
elevation service and a log sink. Nothing on the machine changes, and no program, window, UAC prompt or
network request is real. It works with any test framework; the examples use TUnit.

```xml
<PackageReference Include="Instella.Installer.Testing" Version="..." />
```

The package has two entry points:

- `InstellaTestHarness` runs one step, a list of steps, or the whole installer (install, repair,
  uninstall) with the fakes.
- `MigrationHarness` runs one install migration alone. It is described in
  [Install Migrations](../migrations.md#testing).

## Worked example

An installer with one custom step that records the install folder in the registry. The step is a class
implementing `IInstallStepExecution`, so a test can run it alone, and the installer adds the same code with
`AddStep` (see [Custom steps](builder.md#custom-steps)):

```csharp
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Manifest;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Installation;

namespace QuickNotes.Installer;

public sealed class WriteSettingsStep : IInstallStepExecution
{
    public const string Key = @"Software\QuickNotes";

    public string Name => "write-settings";
    public InstallStage Stage => InstallStage.Register;

    public async Task<StepResult> ExecuteAsync(InstallContext context, IStepProgress progress, CancellationToken cancellationToken)
    {
        var perUser = context.Scope == InstallationScope.PerUser;
        var hive = perUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
        var written = await context.Platform.WriteRegistryValueAsync(
            hive, Key, "InstallPath", InstellaRegistryValueKind.String, context.InstallPath,
            perUser, cancellationToken);
        if (!written.Success)
            return StepResult.Fail($"Could not save the settings: {written.Error}");

        context.TrackRegistryValue(hive, Key, "InstallPath");
        context.Log.Info($"Settings saved for {context.InstallPath}");
        return StepResult.Ok;
    }
}

public static class QuickNotesInstaller
{
    public static InstallerBuilder Create() => InstellaInstaller.Create()
        .WithApp("Quick Notes", "com.example.quicknotes", new Version(1, 2, 0))
        .WithExecutableName("QuickNotes.exe")
        .WithElevation(ElevationMode.PerUser)
        .AddStep("write-settings", step => step
            .Execute(new WriteSettingsStep().ExecuteAsync)
            .UseTrackedRollback());
}
```

The tests run the step alone (with a seeded and a failing registry), then the whole installer: a silent
install from a fake payload, and a silent uninstall that removes the tracked registry value again.

```csharp
using Instella.Core.Platform;
using Instella.Installer.Testing;
using QuickNotes.Installer;

namespace QuickNotes.Installer.Tests;

public class QuickNotesInstallerTests
{
    [Test]
    public async Task Step_records_the_install_path()
    {
        await using var harness = InstellaTestHarness.Create()
            .WithInstallPath(@"C:\FakeInstall\QuickNotes")
            .Build();

        var result = await harness.RunStepAsync(new WriteSettingsStep());

        await Assert.That(result.Success).IsTrue();
        await Assert.That(harness.Registry.Get(RegistryHive.CurrentUser, WriteSettingsStep.Key, "InstallPath"))
            .IsEqualTo(@"C:\FakeInstall\QuickNotes");
        await Assert.That(harness.LogSink.Entries.Any(e => e.Message.Contains("Settings saved"))).IsTrue();
    }

    [Test]
    public async Task Step_fails_when_the_key_cannot_be_written()
    {
        await using var harness = InstellaTestHarness.Create().Build();
        harness.PlatformServices.DenyRegistryWrites(RegistryHive.CurrentUser, WriteSettingsStep.Key);

        var result = await harness.RunStepAsync(new WriteSettingsStep());

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Error).Contains("Could not save the settings");
    }

    [Test]
    public async Task Silent_install_then_uninstall()
    {
        var installPath = Path.Combine(Path.GetTempPath(), "quicknotes-tests", Guid.NewGuid().ToString("N"), "QuickNotes");
        var exe = Path.Combine(installPath, "QuickNotes.exe");
        await using var harness = InstellaTestHarness.Create()
            .WithInstaller(QuickNotesInstaller.Create().Build())
            .WithPayload(new Dictionary<string, string> { ["QuickNotes.exe"] = "app 1.2.0" })
            .Build();

        var installed = await harness.RunFullWithArgsAsync(["--install", "--silent", "--path", installPath]);

        await Assert.That(installed).IsEqualTo(0);
        await Assert.That(harness.FileSystem.Snapshot().ContainsKey(exe)).IsTrue();
        await Assert.That(harness.Registry.Get(RegistryHive.CurrentUser, WriteSettingsStep.Key, "InstallPath")).IsEqualTo(installPath);

        var removed = await harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--path", installPath]);

        await Assert.That(removed).IsEqualTo(0);
        await Assert.That(harness.FileSystem.Snapshot().ContainsKey(exe)).IsFalse();
        await Assert.That(harness.Registry.Get(RegistryHive.CurrentUser, WriteSettingsStep.Key, "InstallPath")).IsNull();
    }
}
```

`WithPayload` takes the app's files as relative path and text content; a full install installs them as it
would the real payload. The install path is only a name in the fake file system: nothing is created on
disk.

## Running steps

```csharp
await using var harness = InstellaTestHarness.Create()
    .WithAppId("com.example.test")
    .WithInstallPath(@"C:\FakeInstall\Example")
    .WithScope(InstallationScope.SystemWide)
    .Build();

var one = await harness.RunStepAsync(new WriteSettingsStep());
var all = await harness.RunInstallAsync([new WriteSettingsStep(), new OtherStep()]);
```

Both return an `ExecutionResult`: `Success`, `Error`, `Warnings`, and `Steps` with each step's `Name` and
`Outcome`. A failing step rolls back the steps before it, as in a real install. The step receives
`harness.Context`, an `InstallContext` built from the builder settings, with `FileSystem`, `Platform` and
`Log` pointing at the harness's fakes.

`WithPageState(pageId, state => state.Set(...))` seeds a page's state as if the user had filled the page
in. The harness puts it in `Context.Pages`, so a step run with `RunStepAsync` or `RunInstallAsync` reads it
as it would in a real install: `ctx.Pages["license"].Bool("agree")`. `harness.PageStates` is the same
dictionary. A full run (`RunFullAsync`, `RunFullWithArgsAsync`) does not use it: the installer answers its
pages itself, as a silent install does, from widget defaults and mapped CLI flags.

## Running the whole installer

Attach the built installer with `WithInstaller(builder.Build())`, then:

- `RunFullAsync()` runs it with the arguments given to `WithCliArgs(...)`;
- `RunFullWithArgsAsync(args)` runs it with `args`, and can be called several times on one harness
  (install, then repair, then uninstall) with the same fake file system and registry.

Both return the installer's exit code. A full run never touches the host:

- UAC goes to `FakeElevationService` (not elevated by default): each relaunch request is recorded in
  `Elevation.RelaunchRequests` and answered with `RelaunchExitCode` (default 0).
- Message boxes are recorded in `ShownMessages`; programs the installer would launch (the app after
  install) in `LaunchedPrograms`.
- Restart Manager sees only the harness's fake running programs (`StartProcess(exe, closes)`,
  `IsProcessRunning(exe)`) and running fake services.
- Any window (wizard, scope page, update window, Manage window) throws "interactive UI requested in a
  harness run; use --silent or provide a host"; the installer reports it and exits 10. Pass `--silent`.
- Downloads of external files are never fetched: answer each URL with `AnswerDownload(url,
  DownloadAnswer.Bytes(...))`, `DownloadAnswer.Fail("...")` or `DownloadAnswer.Stall()` (fails after
  `DownloadStallTimeout`, 200 ms by default). A URL without an answer fails the install; `Downloads` lists
  the URLs requested. See [External files](../external-files.md).
- Programs such as the app's upgrade program and migration programs are never started.
  `WhenProgramRuns(run => ...)` decides each run's outcome: `ProgramOutcome.Exit(code, outputLines...)`,
  `ProgramOutcome.TimeOut()` or `ProgramOutcome.CannotStart(message)`, optionally
  `.WithErrorOutput(...)`. The default is exit 0. The delegate may change `FileSystem` to simulate the
  program's work. `ProgramRuns` records each `ProgramRun` (`Path`, `Arguments`, `WorkingDirectory`,
  `Environment` with the variables Instella added). See [Upgrading the App's Data](../app-upgrade.md#testing).

`LogSink` holds the full run's log, including program output. `KnownFolderPath(folder, scope)` returns
the path of a known folder in the fake profile that migrations see. Two harnesses that share a file system
(an install with version 1, then an upgrade with version 2) share known folders with
`WithKnownFoldersAt(root)`, and share the file system and platform with `WithFileSystem` and
`WithPlatformServices`.

## Builder settings

| Method | Default / meaning |
|---|---|
| `WithAppId`, `WithAppName`, `WithVersion` | `com.instella.tests.fake`, `FakeApp`, 1.0.0 |
| `WithInstallPath` | The context's install path |
| `WithMode(InstallerMode)` | `FirstInstall` |
| `WithScope(InstallationScope)` | `PerUser` |
| `WithElevation(ElevationMode)` | The manifest's elevation mode |
| `WithServerUrl` | The manifest's server URL |
| `WithCliArgs(...)` | Arguments for `RunFullAsync` |
| `WithPlatform(TargetPlatform)` | The platform the fakes behave as; default the host's |
| `WithFileSystem(IFakeFileSystem)`, `WithPlatformServices(FakePlatformServices)` | Share fakes between harnesses or seed them first |
| `WithLogSink(RecordingSink)` | Collect the log in a sink you hold |
| `WithElevationService(FakeElevationService)` | For example `new FakeElevationService(isElevated: true)` |
| `WithInstaller(IInstellaInstaller)` | The installer for full runs |
| `WithPayload(files)` | The app files a full install installs |
| `WithKnownFoldersAt(root)` | Known folders under a fixed root |
| `WithPageState(pageId, configure)` | Seeds a page's state in `Context.Pages` and `PageStates` (see above) |

Harness properties: `Context`, `FileSystem`, `Registry`, `PlatformServices`, `LogSink`, `Logger`,
`PageStates`, `Elevation`, `ShownMessages`, `LaunchedPrograms`, `ProgramRuns`, `Downloads`. The harness
is `IAsyncDisposable`; dispose it with `await using`.

## The fakes

They can also be used on their own.

- **`InMemoryFileSystem`** (`IFakeFileSystem`): an `IFileSystem` in a dictionary, with the host's path
  comparison and implicit parent folders. Seed and inspect with `AddFile`, `AddDirectory` and
  `Snapshot()` (full path to contents). `DenyWrites(path)` makes changes fail with access denied;
  `DenyReads(path)` makes `Exists` false, reads fail and enumeration throw
  `UnauthorizedAccessException`, as the real APIs do. `AllowAll()` clears both.
- **`InMemoryRegistry`** (`IFakeRegistry`): values keyed by hive, key path and name, case-insensitive, on
  every platform. `Set`, `Get`, `Contains`, `Delete`, `DeleteKey`, `Snapshot`.
- **`FakePlatformServices`**: the platform services over the fake registry, on every platform.
  `DenyRegistryWrites` / `DenyRegistryReads(hive, key)` simulate access denied (writes fail, reads return
  null). Calls are recorded in public lists: `Shortcuts`, `FileAssociations`, `PathEntries`,
  `AutoStarts`, `UninstallEntries`, each with a `...Removed` counterpart. `ServiceManager`
  (`FakeServiceManager`: `Services`, `Find`, `Calls`, `SetStartBehavior` / `SetStopBehavior` with
  `FakeServiceBehavior.Succeed`, `Fail` or `Hang`, `DenyAccess`), `Credentials` and `LogonRights` cover
  [Windows services](../windows-services.md). `MarkWritableByNonAdmins(folder)` marks a folder that
  non-administrators can write to.
- **`RecordingSink`**: a thread-safe log sink; `Entries`, `AtOrAbove(level)`, `Clear()`.
- **`RecordingLogger`**: a logger that writes straight to a `RecordingSink`, with no static state, so
  tests can run in parallel.

## Reference

- <xref:Instella.Installer.Testing.InstellaTestHarness>
- <xref:Instella.Installer.Testing.MigrationHarness>
- <xref:Instella.Installer.Testing.FakePlatformServices>
