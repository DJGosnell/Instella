using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.AppUpgrade;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Runtime.Tests.Migrations;
using Instella.Installer.Runtime.UI.Widgets;
using Instella.Installer.Testing;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Runners;

/// <summary>
/// WithUninstallDataChoice (issue #9): the uninstall page's check box and --remove-app-data reach the
/// app's uninstall handler as INSTELLA_UNINSTALL_REMOVE_DATA=1, only on uninstall, asked once.
/// </summary>
[NotInParallel("Statics")]
internal class UninstallDataChoiceTests
{
    private const string Variable = "INSTELLA_UNINSTALL_REMOVE_DATA";
    private const string Label = "Also remove the downloaded models (5 GB)";
    private static readonly string Upgrade = OperatingSystem.IsWindows() ? "ExampleApp.Upgrade.exe" : "ExampleApp.Upgrade";
    private const string Declaration = """{"contractVersion":1,"program":"ExampleApp.Upgrade","handlesUninstall":true}""";

    private InMemoryFileSystem _fs = null!;
    private FakePlatformServices _platform = null!;
    private string _installPath = null!;
    private readonly List<InstellaTestHarness> _harnesses = [];

    [Before(Test)]
    public void SetUp()
    {
        _fs = new InMemoryFileSystem();
        _platform = new FakePlatformServices();
        _installPath = Path.Combine(Path.GetTempPath(), "instella-data-choice", Guid.NewGuid().ToString("N"), "ExampleApp");
    }

    [After(Test)]
    public async Task TearDown()
    {
        foreach (var h in _harnesses) await h.DisposeAsync();
        _harnesses.Clear();
    }

    private static InstellaInstallerImpl Installer(bool optIn) =>
        (InstellaInstallerImpl)Configure(optIn).Build();

    private static InstallerBuilder Configure(bool optIn)
    {
        var b = InstellaInstaller.Create()
            .WithApp("ExampleApp", "com.example.app", new Version(1, 0))
            .WithExecutableName("ExampleApp.exe")
            .WithElevation(ElevationMode.PerUser);
        return optIn ? b.WithUninstallDataChoice(Label) : b;
    }

    private InstellaTestHarness Harness(InstellaInstallerImpl installer)
    {
        var harness = InstellaTestHarness.Create()
            .WithInstaller(installer).WithFileSystem(_fs).WithPlatformServices(_platform).WithInstallPath(_installPath)
            .WithPayload(new Dictionary<string, string>
            {
                ["ExampleApp.exe"] = "app",
                [Upgrade] = "upgrade program",
                ["instella-upgrade.json"] = Declaration,
            })
            .Build();
        _harnesses.Add(harness);
        return harness;
    }

    /// <summary>Installs silently; returns the harness, with the install's program run recorded.</summary>
    private async Task<InstellaTestHarness> InstalledAsync(bool optIn)
    {
        var harness = Harness(Installer(optIn));
        await Assert.That(await harness.RunFullWithArgsAsync(["--install", "--silent", "--path", _installPath])).IsEqualTo(0);
        return harness;
    }

    private static ProgramRun UninstallRun(InstellaTestHarness harness) =>
        harness.ProgramRuns.Single(r => r.Arguments[0] == "--instella-uninstall");

    // ---- silent ----

    [Test]
    public async Task Silent_WithTheFlag_TheHandlerGetsTheVariable()
    {
        var harness = await InstalledAsync(optIn: true);

        await Assert.That(await harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--remove-app-data", "--path", _installPath])).IsEqualTo(0);

        var run = UninstallRun(harness);
        await Assert.That(run.Environment[Variable]).IsEqualTo("1");
        await Assert.That(run.Arguments).DoesNotContain("--remove-app-data").Because("contract 1 arguments are unchanged");
    }

    [Test]
    public async Task Silent_WithoutTheFlag_TheVariableIsAbsent()
    {
        var harness = await InstalledAsync(optIn: true);

        await Assert.That(await harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--path", _installPath])).IsEqualTo(0);

        await Assert.That(UninstallRun(harness).Environment.ContainsKey(Variable)).IsFalse();
    }

    [Test]
    public async Task WithoutTheOptIn_TheFlagIsIgnored_AndTheEnvironmentIsAsBefore()
    {
        var harness = await InstalledAsync(optIn: false);

        await Assert.That(await harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--remove-app-data", "--path", _installPath])).IsEqualTo(0);

        await Assert.That(UninstallRun(harness).Environment.Keys).IsEquivalentTo(new[] { "INSTELLA_UPGRADE_CONTRACT" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("--install", "--silent")]
    [Arguments("--update")]
    [Arguments("--manage")]
    [Arguments("--recover")]
    [Arguments("--cleanup")]
    [Arguments("--silent")]
    public async Task TheFlag_WithAnyOtherMode_Exits40(params string[] mode)
    {
        var harness = Harness(Installer(optIn: true));

        var exit = await harness.RunFullWithArgsAsync([.. mode, "--remove-app-data", "--path", _installPath]);

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.UsageInvalidArgs);
        await Assert.That(harness.ProgramRuns).IsEmpty();
    }

    [Test]
    public async Task InstallAndRepair_NeverGetTheVariable()
    {
        var harness = await InstalledAsync(optIn: true);
        await Assert.That(await harness.RunFullWithArgsAsync(["--install", "--silent", "--path", _installPath])).IsEqualTo(0);

        await Assert.That(harness.ProgramRuns.Select(r => r.Arguments[4])).IsEquivalentTo(new[] { "first-install", "repair" }, CollectionOrdering.Matching);
        await Assert.That(harness.ProgramRuns.Select(r => r.Environment.ContainsKey(Variable))).All(x => !x);
    }

    [Test]
    [Arguments(AppUpgradeLaunchMode.FirstInstall)]
    [Arguments(AppUpgradeLaunchMode.Upgrade)]
    [Arguments(AppUpgradeLaunchMode.Repair)]
    [Arguments(AppUpgradeLaunchMode.Downgrade)]
    [Arguments(AppUpgradeLaunchMode.Update)]
    public async Task TheRunner_SetsTheVariableOnlyForUninstall(AppUpgradeLaunchMode mode)
    {
        var root = Path.Combine(Path.GetTempPath(), "instella-data-choice", Guid.NewGuid().ToString("N"));
        _fs.AddFile(Path.Combine(root, "instella-upgrade.json"), Encoding.UTF8.GetBytes(Declaration));
        _fs.AddFile(Path.Combine(root, Upgrade), Encoding.UTF8.GetBytes("program"));
        var programs = new FakePrograms();

        await new AppUpgradeRunner(_fs, programs, new NullLog()).RunAsync(new AppUpgradeRequest
        {
            Mode = mode,
            From = mode == AppUpgradeLaunchMode.FirstInstall ? null : new Version(1, 0),
            To = new Version(2, 0),
            Scope = InstallationScope.PerUser,
            InstallPath = root,
            AppId = "com.example.app",
            Platform = OperatingSystem.IsWindows() ? Instella.Core.Platform.TargetPlatform.Windows : Instella.Core.Platform.TargetPlatform.Linux,
            InstalledFiles = ["instella-upgrade.json", Upgrade],
            RemoveAppData = true,
        }, progress: null, CancellationToken.None);

        var start = programs.CapturedRuns.Single();
        await Assert.That(start.Environment.ContainsKey(Variable)).IsFalse();
        await Assert.That(start.Unset).Contains(Variable).Because("an inherited value is removed");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TheRunner_OnUninstall_SetsOrUnsetsTheVariable(bool remove)
    {
        var root = Path.Combine(Path.GetTempPath(), "instella-data-choice", Guid.NewGuid().ToString("N"));
        _fs.AddFile(Path.Combine(root, "instella-upgrade.json"), Encoding.UTF8.GetBytes(Declaration));
        _fs.AddFile(Path.Combine(root, Upgrade), Encoding.UTF8.GetBytes("program"));
        var programs = new FakePrograms();

        await new AppUpgradeRunner(_fs, programs, new NullLog()).RunAsync(new AppUpgradeRequest
        {
            Mode = AppUpgradeLaunchMode.Uninstall,
            From = new Version(1, 0),
            Scope = InstallationScope.PerUser,
            InstallPath = root,
            AppId = "com.example.app",
            Platform = OperatingSystem.IsWindows() ? Instella.Core.Platform.TargetPlatform.Windows : Instella.Core.Platform.TargetPlatform.Linux,
            InstalledFiles = ["instella-upgrade.json", Upgrade],
            RemoveAppData = remove,
        }, progress: null, CancellationToken.None);

        var start = programs.CapturedRuns.Single();
        if (remove)
        {
            await Assert.That(start.Environment[Variable]).IsEqualTo("1");
            await Assert.That(start.Unset ?? []).DoesNotContain(Variable);
        }
        else
        {
            await Assert.That(start.Environment.ContainsKey(Variable)).IsFalse();
            await Assert.That(start.Unset).Contains(Variable);
        }
    }

    // ---- interactive: the uninstall page ----

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Interactive_ThePageCarriesTheChoice(bool check)
    {
        await InstalledAsync(optIn: true);
        var host = new PageHost(state =>
        {
            state.Set(UninstallPage.RemoveAppDataId, check);
            return InteractiveHostOutcome.Completed;
        });
        var programs = new FakePrograms();

        var exit = await RunWithHostAsync(Installer(optIn: true), ["--uninstall", "--path", _installPath], host, programs);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(host.Shown).Count().IsEqualTo(1).Because("one page, shown once");
        var box = host.Shown[0].Widgets.OfType<CheckBox>().Single();
        using (Assert.Multiple())
        {
            await Assert.That(box.Label).IsEqualTo(Label);
            await Assert.That(box.Default).IsFalse().Because("unchecked by default");
            await Assert.That((bool)host.Defaults[UninstallPage.RemoveAppDataId]!).IsFalse();
        }
        var env = programs.CapturedRuns.Single().Environment;
        if (check) await Assert.That(env[Variable]).IsEqualTo("1");
        else await Assert.That(env.ContainsKey(Variable)).IsFalse();
    }

    [Test]
    public async Task Interactive_Cancel_Exits1_WithNothingChanged()
    {
        await InstalledAsync(optIn: true);
        var before = _fs.Snapshot().Keys.ToList();
        var host = new PageHost(state =>
        {
            state.Set(UninstallPage.RemoveAppDataId, true);
            return InteractiveHostOutcome.Cancelled;
        });
        var programs = new FakePrograms();

        var exit = await RunWithHostAsync(Installer(optIn: true), ["--uninstall", "--path", _installPath], host, programs);

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.UserCancelled);
        await Assert.That(programs.Runs).IsEmpty();
        await Assert.That(_fs.Snapshot().Keys).IsEquivalentTo(before);
    }

    [Test]
    public async Task Interactive_WithoutTheOptIn_KeepsTheYesNoBox()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("the Yes/No box is Windows-only");
        await InstalledAsync(optIn: false);
        var host = new PageHost(_ => throw new TUnit.Assertions.Exceptions.AssertionException("no page without WithUninstallDataChoice"));
        var messages = new Messages(confirm: true);
        var programs = new FakePrograms();

        var exit = await RunWithHostAsync(Installer(optIn: false), ["--uninstall", "--path", _installPath], host, programs, messages);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(host.Shown).IsEmpty();
        await Assert.That(messages.Confirmed).IsEquivalentTo(new[] { "Are you sure you want to uninstall ExampleApp?" }, CollectionOrdering.Matching);
        await Assert.That(programs.CapturedRuns.Single().Environment.ContainsKey(Variable)).IsFalse();
    }

    [Test]
    public async Task Interactive_No_AtTheYesNoBox_Exits1()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("the Yes/No box is Windows-only");
        await InstalledAsync(optIn: false);
        var programs = new FakePrograms();

        var exit = await RunWithHostAsync(Installer(optIn: false), ["--uninstall", "--path", _installPath],
            new PageHost(_ => InteractiveHostOutcome.Completed), programs, new Messages(confirm: false));

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.UserCancelled);
        await Assert.That(programs.Runs).IsEmpty();
    }

    // ---- machine-wide: the elevated relaunch carries the choice ----

    private async Task MakeMachineWideAsync()
    {
        var writer = new InstallManifestWriter(_fs);
        var manifest = (await writer.ReadAsync(_installPath, CancellationToken.None))!;
        await writer.WriteAsync(_installPath, manifest with { InstalledPerUser = false }, CancellationToken.None);
    }

    [Test]
    public async Task MachineWide_ThePageIsShownOnlyInTheElevatedChild_AndTheChoiceIsKept()
    {
        var harness = await InstalledAsync(optIn: true);
        await MakeMachineWideAsync();

        // The parent (not elevated) asks nothing and relaunches; the harness opens no window.
        var exit = await harness.RunFullWithArgsAsync(["--uninstall", "--remove-app-data", "--path", _installPath]);

        await Assert.That(exit).IsEqualTo(0).Because("the fake elevated copy exited 0");
        await Assert.That(harness.ShownMessages).IsEmpty().Because("the parent showed nothing");
        await Assert.That(harness.ProgramRuns.Where(r => r.Arguments[0] == "--instella-uninstall")).IsEmpty().Because("the parent ran no handler");
        var relaunch = harness.Elevation.RelaunchRequests.Single();
        await Assert.That(relaunch.Count(a => a == "--remove-app-data")).IsEqualTo(1);
        await Assert.That(relaunch).Contains("--elevated-child");

        // The elevated child: the box starts checked from the flag, the user keeps it, and the handler is told.
        await Assert.That(ModeDispatcher.Resolve([.. relaunch], siblingManifestProbe: false).RemoveAppData).IsTrue();
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);
        var programs = new FakePrograms();
        var childExit = await RunWithHostAsync(Installer(optIn: true), [.. relaunch], host, programs,
            elevation: new FakeElevationService(isElevated: true));

        await Assert.That(childExit).IsEqualTo(0);
        await Assert.That(host.Shown).Count().IsEqualTo(1);
        await Assert.That((bool)host.Defaults[UninstallPage.RemoveAppDataId]!).IsTrue();
        await Assert.That(programs.CapturedRuns.Single().Environment[Variable]).IsEqualTo("1");
    }

    [Test]
    public async Task MachineWide_WithoutTheFlag_TheRelaunchCarriesNoChoice()
    {
        var harness = await InstalledAsync(optIn: true);
        await MakeMachineWideAsync();

        await Assert.That(await harness.RunFullWithArgsAsync(["--uninstall", "--path", _installPath])).IsEqualTo(0);

        await Assert.That(harness.Elevation.RelaunchRequests.Single()).DoesNotContain("--remove-app-data");
        await Assert.That(harness.ShownMessages).IsEmpty();
    }

    // ---- builder, reserved flag, help ----

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments(null)]
    public async Task Build_RejectsABlankLabel(string? label)
    {
        var builder = InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).WithUninstallDataChoice(label!);

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("WithUninstallDataChoice");
    }

    [Test]
    public async Task TheFlag_IsReserved()
    {
        await Assert.That(ReservedCliFlags.All).Contains("--remove-app-data");
        var builder = InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).AddCliFlag("--remove-app-data", false);

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("reserved");
    }

    [Test]
    public async Task ConfigCarriesTheLabel_OnlyWhenOptedIn()
    {
        await Assert.That(Installer(optIn: true).ConfigForTests.UninstallDataChoiceLabel).IsEqualTo(Label);
        await Assert.That(Installer(optIn: false).ConfigForTests.OffersUninstallDataChoice).IsFalse();
    }

    [Test]
    public async Task Help_ListsTheFlag()
    {
        await Assert.That(await Installer(optIn: false).RunAsync(["--help"])).IsEqualTo(0);
        await Assert.That(TestContext.Current!.GetStandardOutput()).Contains("--remove-app-data");
    }

    [Test]
    public async Task Choices_HaveOneRowForTheDataChoice_CheckedByTheFlag()
    {
        var config = Installer(optIn: true).ConfigForTests;
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.Uninstall, _installPath);

        await Assert.That(UninstallPage.Choices(config, dispatch)).IsEquivalentTo(new[] { new UninstallChoice(UninstallPage.RemoveAppDataId, Label, false) }, CollectionOrdering.Matching);
        await Assert.That(UninstallPage.Choices(config, dispatch with { RemoveAppData = true }).Single().Checked).IsTrue();
        await Assert.That(UninstallPage.Choices(Installer(optIn: false).ConfigForTests, dispatch)).IsEmpty();
    }

    // ---- helpers ----

    private Task<int> RunWithHostAsync(InstellaInstallerImpl installer, string[] args, PageHost host, FakePrograms programs,
        Messages? messages = null, FakeElevationService? elevation = null) =>
        installer.RunAsync(args, new InstallerServices(_platform, _fs,
            Elevation: elevation ?? new FakeElevationService(),
            Messages: messages ?? new Messages(confirm: false),
            HostFactory: host.Create,
            ProcessFinder: new FakeProcesses(),
            ScopePrompt: (_, _) => throw new TUnit.Assertions.Exceptions.AssertionException("no scope page on uninstall"),
            StubDirectory: () => _installPath,
            ManagerUi: (_, _, _, _, _, _) => throw new TUnit.Assertions.Exceptions.AssertionException("no manager window"),
            KnownFolders: new KnownFolderResolver((_, _) => null),
            Programs: programs,
            Log: new NullLog(),
            ServiceManager: _platform.ServiceManager,
            LogonRights: _platform.LogonRights)
        {
            ServiceDeletionWait = TimeSpan.Zero,
        }, CancellationToken.None);

    /// <summary>A window that answers with <c>answer</c>; records the pages and their seeded defaults.</summary>
    private sealed class PageHost(Func<PageState, InteractiveHostOutcome> answer) : IInteractiveHost
    {
        private PageState? _state;
        public List<PageSpec> Shown { get; } = [];
        public Dictionary<string, object?> Defaults { get; } = [];

        public IInteractiveHost Create(string title, IReadOnlyList<PageSpec> pages, IReadOnlyList<PageState> states)
        {
            Shown.AddRange(pages);
            _state = states[0];
            foreach (var (k, v) in _state.Snapshot()) Defaults[k] = v;
            return this;
        }

        public event Action<int>? PageChanged { add { } remove { } }
        public void PostToUiThread(Action action) => action();
        public void LockNavigation() { }
        public void LockBackNavigation() { }
        public InteractiveHostOutcome Run() => answer(_state!);
        public Func<bool>? CancelInterceptor { set { } }
        public Func<int, string?>? BeforeLeave { set { } }
        public void Close() { }
        public void Dispose() { }
    }

    private sealed class Messages(bool confirm) : IUserMessages
    {
        public List<string> Confirmed { get; } = [];
        public void Error(string title, string text) { }
        public void Info(string title, string text) { }
        public bool Confirm(string title, string text) { Confirmed.Add(text); return confirm; }
    }

    private sealed class NullLog : IInstellaLogger
    {
        public void Trace(string message) { }
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? exception = null) { }
        public IDisposable Scope(string segment) => new MemoryStream();
        public bool IsEnabled(InstellaLogLevel level) => true;
    }
}
