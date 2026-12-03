using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Manifest;
using Instella.Core.Platform;
using Instella.Core.Platform.Windows;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Core;
using Instella.Installer.Runtime.Core.Elevation;
using Instella.Installer.Runtime.Core.Update;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Testing;
using Instella.Core.Update;
using TUnit.Core.Enums;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>Scope resolution, the UAC relaunch, and machine-scope targets.</summary>
[NotInParallel("Statics")]
public partial class ElevationTests
{
    // ---- 7.1 scope-resolution table ----

    [Test]
    [Arguments(ElevationMode.PerUser, false, null, false, "Proceed", InstallationScope.PerUser)]
    [Arguments(ElevationMode.PerUser, true, null, false, "Proceed", InstallationScope.PerUser)]
    [Arguments(ElevationMode.PerUser, false, "machine", false, "Proceed", InstallationScope.PerUser)]
    [Arguments(ElevationMode.SystemWide, false, null, true, "Proceed", InstallationScope.SystemWide)]
    [Arguments(ElevationMode.SystemWide, false, null, false, "RelaunchElevated", null)]
    [Arguments(ElevationMode.SystemWide, true, null, false, "RefuseNotElevated", null)]
    [Arguments(ElevationMode.SystemWide, true, null, true, "Proceed", InstallationScope.SystemWide)]
    [Arguments(ElevationMode.UserChoice, false, null, false, "AskUser", null)]
    [Arguments(ElevationMode.UserChoice, false, null, true, "AskUser", null)]
    [Arguments(ElevationMode.UserChoice, true, null, false, "Proceed", InstallationScope.PerUser)]
    [Arguments(ElevationMode.UserChoice, true, "user", false, "Proceed", InstallationScope.PerUser)]
    [Arguments(ElevationMode.UserChoice, true, "machine", false, "RefuseNotElevated", null)]
    [Arguments(ElevationMode.UserChoice, true, "machine", true, "Proceed", InstallationScope.SystemWide)]
    [Arguments(ElevationMode.UserChoice, false, "machine", false, "RelaunchElevated", null)]
    [Arguments(ElevationMode.UserChoice, false, "Machine", true, "Proceed", InstallationScope.SystemWide)]
    [Arguments(ElevationMode.UserChoice, false, "everyone", false, "InvalidScopeArgument", null)]
    public async Task ScopeResolution_Table(
        ElevationMode mode, bool silent, string? scopeArg, bool elevated, string action, InstallationScope? scope)
    {
        var decision = ScopeResolver.Resolve(mode, silent, scopeArg, elevated);
        await Assert.That(decision.Action.ToString()).IsEqualTo(action);
        await Assert.That(decision.Scope).IsEqualTo(scope);
    }

    // ---- 7.2 WindowsCommandLine round trip ----

    private static readonly string[][] QuotingTable =
    [
        ["plain"],
        [""],
        ["with space"],
        [@"C:\Program Files\App\"],
        [@"C:\path\"],
        ["quote\"inside"],
        [@"back\slash"],
        [@"trailing\\"],
        [@"a\\""b"],
        ["tab\there"],
        [@"\\server\share\dir with space\"],
        ["--path", @"C:\Users\x y\AppData\Local\Programs\Q N\", "--scope", "machine"],
        ["\"", @"\", @"\\", "\\\""],
    ];

    public static IEnumerable<Func<string[]>> QuotingCases() => QuotingTable.Select(row => (Func<string[]>)(() => row));

    [Test]
    [MethodDataSource(nameof(QuotingCases))]
    public async Task WindowsCommandLine_RoundTripsThroughCommandLineToArgvW(string[] args)
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("CommandLineToArgvW is Windows-only");

        // CommandLineToArgvW parses argv[0] by different rules; put a plain program name first.
        var parsed = SplitWithShell32("prog.exe " + WindowsCommandLine.Join(args));
        await Assert.That(parsed.Skip(1)).IsEquivalentTo(args, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ForwardArgs_ReplacesScopeAndMarksTheChild()
    {
        var forwarded = ElevationGate.ForwardArgs(["--install", "--scope", "user", "--path", @"C:\x", "--elevated-child", "--scope=user"], "machine");
        await Assert.That(forwarded).IsEquivalentTo(new[] { "--install", "--path", @"C:\x", "--scope", "machine", "--elevated-child" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(@"C:\")]
    [Arguments(@"D:\Apps\QN")]
    [Arguments(@"C:\Program Files\Acme Inc\Quick Notes")]
    [RunOn(OS.Windows)]
    public async Task UninstallCommand_ParsesBackToExactlyThePath(string installPath)
    {
        var stub = System.IO.Path.Combine(installPath, "instella.exe");
        var command = Instella.Installer.Runtime.Installation.BuiltIn.RegisterUninstallEntryStep.UninstallCommandFor(stub, installPath);

        await Assert.That(SplitWithShell32(command)).IsEquivalentTo(new[] { stub, "--uninstall", "--path", installPath }, CollectionOrdering.Matching).Because(command);
    }

    [Test]
    public async Task ForwardArgs_ReplacesThePathWithTheNormalisedOne()
    {
        var forwarded = ElevationGate.ForwardArgs(["--uninstall", "--path", "rel", "--silent"], scope: null, installPath: @"C:\work\rel");
        await Assert.That(forwarded).IsEquivalentTo(new[] { "--uninstall", "--path", @"C:\work\rel", "--silent", "--elevated-child" }, CollectionOrdering.Matching);
        var equalsForm = ElevationGate.ForwardArgs(["--install", "--path=rel"], "machine", installPath: @"C:\work\rel");
        await Assert.That(equalsForm).IsEquivalentTo(new[] { "--install", "--path", @"C:\work\rel", "--scope", "machine", "--elevated-child" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ForwardArgs_CopiesTheAppsArgumentsVerbatim()
    {
        var forwarded = ElevationGate.ForwardArgs(["--update", "--app-path", @"C:\x", "--extra-args", "--scope", "user", "--elevated-child"], scope: null);
        await Assert.That(forwarded).IsEquivalentTo(new[] { "--update", "--app-path", @"C:\x", "--elevated-child", "--extra-args", "--scope", "user", "--elevated-child" }, CollectionOrdering.Matching);
    }

    // ---- relaunch behaviour ----

    [Test]
    public async Task SilentSystemWide_NotElevated_Exits51_WithoutPrompting()
    {
        var elevation = new FakeElevation(elevated: false);
        var installer = (InstellaInstallerImpl)InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0))
            .WithElevation(ElevationMode.SystemWide).Build();

        var exit = await installer.RunAsync(["--install", "--silent", "--path", TempPath()],
            new InstallerServices(new FakePlatformServices(), new InMemoryFileSystem(), Elevation: elevation), CancellationToken.None);

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.InsufficientPrivileges);
        await Assert.That(elevation.Relaunches).IsEmpty().Because("silent installs never show a UAC prompt");
    }

    [Test]
    public async Task InteractiveSystemWide_NotElevated_RelaunchesWithScopeMachine_AndReturnsChildExit()
    {
        var elevation = new FakeElevation(elevated: false) { ChildExit = 0 };
        var (dispatch, exit) = await ElevationGate.ResolveInstallScopeAsync(
            Config(ElevationMode.SystemWide), ["--install"], Dispatch(silent: false), elevation, (_, _) => "user", new NullLog(), CancellationToken.None);

        await Assert.That(dispatch).IsNull();
        await Assert.That(exit).IsEqualTo(InstellaExitCode.Success);
        await Assert.That(elevation.Relaunches.Single()).IsEquivalentTo(new[] { "--install", "--scope", "machine", "--elevated-child" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ScopePage_ShowsTheVersionUnderTheHeading()
    {
        // Hand test: the first window said "Install QuickNotes" with no version anywhere.
        IReadOnlyList<PageSpec>? shown = null;
        var prompt = ElevationGate.DefaultScopePrompt((title, pages, states) =>
        {
            shown = pages;
            return new ClosedHost();
        }, new Version(1, 2, 0));

        await Assert.That(prompt("QuickNotes", null)).IsNull().Because("closed without choosing");

        var widgets = shown!.Single().Widgets;
        await Assert.That(widgets[0]).IsEqualTo(new Instella.Installer.Runtime.UI.Widgets.Heading("Install QuickNotes"));
        await Assert.That(widgets[1]).IsEqualTo(new Instella.Installer.Runtime.UI.Widgets.Paragraph("Version 1.2.0"));
    }

    /// <summary>A window the user closes straight away.</summary>
    private sealed class ClosedHost : IInteractiveHost
    {
        public event Action<int>? PageChanged { add { } remove { } }
        public void PostToUiThread(Action action) => action();
        public void LockNavigation() { }
        public void LockBackNavigation() { }
        public InteractiveHostOutcome Run() => InteractiveHostOutcome.Cancelled;
        public Func<bool>? CancelInterceptor { set { } }
        public Func<int, string?>? BeforeLeave { set { } }
        public void Close() { }
        public void Dispose() { }
    }

    [Test]
    public async Task UserChoice_DeclinedUac_ReturnsToTheScopePageWithANotice()
    {
        var elevation = new FakeElevation(elevated: false) { ChildExit = null };
        var answers = new Queue<string?>(["machine", "user"]);
        var notices = new List<string?>();

        var (dispatch, exit) = await ElevationGate.ResolveInstallScopeAsync(
            Config(ElevationMode.UserChoice), ["--install"], Dispatch(silent: false), elevation,
            (_, notice) => { notices.Add(notice); return answers.Dequeue(); }, new NullLog(), CancellationToken.None);

        await Assert.That(exit).IsNull();
        await Assert.That(dispatch!.Value.Scope).IsEqualTo(InstallationScope.PerUser);
        await Assert.That(notices).Count().IsEqualTo(2);
        await Assert.That(notices[0]).IsNull();
        await Assert.That(notices[1]).Contains("not granted");
    }

    [Test]
    public async Task ElevatedChildStillNotElevated_Exits51_InsteadOfLooping()
    {
        var elevation = new FakeElevation(elevated: false);
        var (_, exit) = await ElevationGate.ResolveInstallScopeAsync(
            Config(ElevationMode.SystemWide), ["--install"], Dispatch(silent: false) with { ElevatedChild = true },
            elevation, (_, _) => "user", new NullLog(), CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.InsufficientPrivileges);
        await Assert.That(elevation.Relaunches).IsEmpty();
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task OperationsOnAMachineInstall_RelaunchElevated(bool perUserInstall, bool expectRelaunch)
    {
        var fs = new InMemoryFileSystem();
        var root = TempPath();
        await new InstallManifestWriter(fs).WriteAsync(root, new InstalledManifest
        {
            AppName = "App", AppId = "com.app", Version = new Version(1, 0), InstallDirectory = root,
            ExecutableName = "App.exe", InstalledAt = DateTime.UtcNow, InstalledPerUser = perUserInstall, Files = [],
        }, CancellationToken.None);
        var elevation = new FakeElevation(elevated: false) { ChildExit = 0 };

        var result = await ElevationGate.EnsureElevatedForInstallationAsync(
            root, ["--uninstall", "--path", root], Dispatch(silent: false), fs, elevation, false, new NullLog(), CancellationToken.None);

        if (expectRelaunch)
            await Assert.That(result).IsEqualTo(InstellaExitCode.Success);
        else
            await Assert.That(result).IsNull();
        await Assert.That(elevation.Relaunches.Count).IsEqualTo(expectRelaunch ? 1 : 0);
        if (expectRelaunch)
            await Assert.That(elevation.Relaunches[0][^1]).IsEqualTo("--elevated-child");
    }

    [Test]
    public async Task SilentRecoverOfAMachineInstall_PromptsForElevation()
    {
        // The SDK starts recovery with --silent, but a user is there, so UAC may be shown:
        // refusing to elevate would leave a machine-wide install unrecoverable from the app.
        var fs = new InMemoryFileSystem();
        var root = await WriteManifest(fs, perUser: false);
        var elevation = new FakeElevation(elevated: false) { ChildExit = 0 };

        var exit = await WithStubIn(root, () => Installer().RunAsync(["--recover", "--path", root, "--silent"],
            new InstallerServices(new FakePlatformServices(), fs, Elevation: elevation), CancellationToken.None));

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.Success);
        await Assert.That(elevation.Relaunches).Count().IsEqualTo(1);
    }

    // ---- target binding: an elevated maintenance mode acts only on the stub's own folder ----

    [Test]
    public async Task ForeignMachineInstall_NotElevated_Exits51_WithoutAPrompt()
    {
        var fs = new InMemoryFileSystem();
        var root = await WriteManifest(fs, perUser: false);
        var elevation = new FakeElevation(elevated: false) { ChildExit = 0 };

        var result = await ElevationGate.EnsureElevatedForInstallationAsync(
            root, ["--uninstall", "--path", root], Dispatch(silent: false), fs, elevation, false, new NullLog(), CancellationToken.None,
            foreign: true);

        await Assert.That(result).IsEqualTo(InstellaExitCode.InsufficientPrivileges);
        await Assert.That(elevation.Relaunches).IsEmpty().Because("the stub never elevates for a folder that is not its own");
    }

    [Test]
    public async Task ForeignMachineUninstall_ThroughRunAsync_Exits51_AndNeverRelaunches()
    {
        var fs = new InMemoryFileSystem();
        var root = await WriteManifest(fs, perUser: false);
        var elevation = new FakeElevation(elevated: false) { ChildExit = 0 };

        var exit = await WithStubIn(TempPath(), () => Installer().RunAsync(["--uninstall", "--silent", "--path", root],
            new InstallerServices(new FakePlatformServices(), fs, Elevation: elevation), CancellationToken.None));

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.InsufficientPrivileges);
        await Assert.That(elevation.Relaunches).IsEmpty();
    }

    [Test]
    public async Task OwnMachineUninstall_ThroughRunAsync_StillRelaunchesElevated()
    {
        var fs = new InMemoryFileSystem();
        var root = await WriteManifest(fs, perUser: false);
        var elevation = new FakeElevation(elevated: false) { ChildExit = 0 };

        var exit = await WithStubIn(root + Path.DirectorySeparatorChar, () => Installer().RunAsync(["--uninstall", "--path", root],
            new InstallerServices(new FakePlatformServices(), fs, Elevation: elevation), CancellationToken.None));

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.Success);
        await Assert.That(elevation.Relaunches).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ForeignPerUserUninstall_Works()
    {
        var fs = new InMemoryFileSystem();
        var root = await WriteManifest(fs, perUser: true);
        var elevation = new FakeElevation(elevated: false);

        var exit = await WithStubIn(TempPath(), () => Installer().RunAsync(["--uninstall", "--silent", "--path", root],
            new InstallerServices(new FakePlatformServices(), fs, Elevation: elevation), CancellationToken.None));

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.Success);
        await Assert.That(elevation.Relaunches).IsEmpty();
        await Assert.That(fs.Exists(Path.Combine(root, InstellaOwnedPaths.InstalledManifest))).IsFalse();
    }

    [Test]
    [Arguments("--uninstall")]
    [Arguments("--recover")]
    [Arguments("--manage")]
    public async Task ForeignTarget_InAnElevatedChild_Exits51(string mode)
    {
        var fs = new InMemoryFileSystem();
        var root = await WriteManifest(fs, perUser: true);
        var elevation = new FakeElevation(elevated: true);

        var exit = await WithStubIn(TempPath(), () => Installer().RunAsync([mode, "--silent", "--path", root, "--elevated-child"],
            new InstallerServices(new FakePlatformServices(), fs, Elevation: elevation), CancellationToken.None));

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.InsufficientPrivileges);
        await Assert.That(fs.Exists(Path.Combine(root, InstellaOwnedPaths.InstalledManifest))).IsTrue().Because("nothing was touched");
    }

    [Test]
    public async Task ForeignUpdateAppPath_Exits40_BeforeReadingTheManifestOrElevating()
    {
        var fs = new InMemoryFileSystem();
        var root = await WriteManifest(fs, perUser: false);
        var elevation = new FakeElevation(elevated: false) { ChildExit = 0 };
        var args = new UpdaterArgs
        {
            AppPath = root, AppExecutable = "App.exe", FromVersion = new Version(1, 0), ToVersion = new Version(1, 1),
        }.ToArgumentList().ToArray();

        var exit = await WithStubIn(TempPath(), () => Installer().RunAsync(args,
            new InstallerServices(new FakePlatformServices(), fs, Elevation: elevation), CancellationToken.None));

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.UsageInvalidArgs);
        await Assert.That(elevation.Relaunches).IsEmpty();
    }

    [Test]
    public async Task ServiceUpdate_NotElevated_Exits51_AtOnce_WithoutRelaunching()
    {
        // A service runs in session 0: no UAC prompt can be answered, so the updater started by
        // StartServiceUpdateAsync never relaunches elevated, even for a machine install.
        var fs = new InMemoryFileSystem();
        var root = await WriteManifest(fs, perUser: false);
        var elevation = new FakeElevation(elevated: false) { ChildExit = 0 };
        var args = new UpdaterArgs
        {
            AppPath = root, AppExecutable = "App.exe", FromVersion = new Version(1, 0), ToVersion = new Version(1, 1), Silent = true,
        }.ToArgumentList().Append("--service-update").ToArray();

        var exit = await WithStubIn(root, () => Installer().RunAsync(args,
            new InstallerServices(new FakePlatformServices(), fs, Elevation: elevation), CancellationToken.None));

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.InsufficientPrivileges);
        await Assert.That(elevation.Relaunches).IsEmpty().Because("never asks for elevation");
    }

    private static async Task<int> WithStubIn(string folder, Func<Task<int>> run)
    {
        var saved = InstallPaths.StubDirectory;
        InstallPaths.StubDirectory = () => folder;
        try
        {
            return await run();
        }
        finally
        {
            InstallPaths.StubDirectory = saved;
        }
    }

    private static InstellaInstallerImpl Installer() =>
        (InstellaInstallerImpl)InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).Build();

    private static async Task<string> WriteManifest(InMemoryFileSystem fs, bool perUser)
    {
        var root = TempPath();
        await new InstallManifestWriter(fs).WriteAsync(root, new InstalledManifest
        {
            AppName = "App", AppId = "com.app", Version = new Version(1, 0), InstallDirectory = root,
            ExecutableName = "App.exe", InstalledAt = DateTime.UtcNow, InstalledPerUser = perUser, Files = [],
        }, CancellationToken.None);
        return root;
    }

    // ---- 7.3 machine-scope targets ----

    [Test]
    public async Task MachineDefaultPath_IncludesPublisher()
    {
        var config = ((InstellaInstallerImpl)InstellaInstaller.Create().WithApp("QuickNotes", "com.q", new Version(1, 0))
            .WithPublisher("Acme: Inc.").Build()).ConfigForTests;
        var platform = new FakePlatformServices();

        await Assert.That(InstallPaths.Default(config, platform, InstallationScope.SystemWide)).IsEqualTo(platform.GetDefaultInstallPath(Path.Combine("Acme Inc", "QuickNotes"), perUser: false));
        await Assert.That(InstallPaths.Default(config, platform, InstallationScope.PerUser)).IsEqualTo(platform.GetDefaultInstallPath("QuickNotes", perUser: true));
    }

    // ---- helpers ----

    private static FrozenConfig Config(ElevationMode mode) =>
        ((InstellaInstallerImpl)InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).WithElevation(mode).Build()).ConfigForTests;

    private static DispatchResult Dispatch(bool silent) =>
        new(DispatchKind.Mode, InstallerMode.FirstInstall, null, IsSilent: silent);

    private static string TempPath() => Path.Combine(Path.GetTempPath(), "instella-elev-tests", Guid.NewGuid().ToString("N"));

    private static string[] SplitWithShell32(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var argc);
        try
        {
            var result = new string[argc];
            for (var i = 0; i < argc; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
            return result;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr hMem);

    private sealed class FakeElevation(bool elevated) : IElevationService
    {
        public bool IsElevated => elevated;
        public int? ChildExit { get; init; }
        public List<IReadOnlyList<string>> Relaunches { get; } = [];

        public Task<int?> RelaunchElevatedAsync(IReadOnlyList<string> args, CancellationToken ct)
        {
            Relaunches.Add(args);
            return Task.FromResult(ChildExit);
        }
    }

    private sealed class NullLog : IInstellaLogger
    {
        public void Trace(string message) { }
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? exception = null) { }
        public IDisposable Scope(string segment) => new MemoryStream();
        public bool IsEnabled(InstellaLogLevel level) => false;
    }
}
