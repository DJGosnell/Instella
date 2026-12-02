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
using NUnit.Framework;

namespace Instella.Installer.Runtime.Tests.Runners;

/// <summary>
/// WithUninstallDataChoice (issue #9): the uninstall page's check box and --remove-app-data reach the
/// app's uninstall handler as INSTELLA_UNINSTALL_REMOVE_DATA=1, only on uninstall, asked once.
/// </summary>
[TestFixture]
[NonParallelizable]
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

    [SetUp]
    public void SetUp()
    {
        _fs = new InMemoryFileSystem();
        _platform = new FakePlatformServices();
        _installPath = Path.Combine(Path.GetTempPath(), "instella-data-choice", Guid.NewGuid().ToString("N"), "ExampleApp");
    }

    [TearDown]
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
        Assert.That(await harness.RunFullWithArgsAsync(["--install", "--silent", "--path", _installPath]), Is.EqualTo(0));
        return harness;
    }

    private static ProgramRun UninstallRun(InstellaTestHarness harness) =>
        harness.ProgramRuns.Single(r => r.Arguments[0] == "--instella-uninstall");

    // ---- silent ----

    [Test]
    public async Task Silent_WithTheFlag_TheHandlerGetsTheVariable()
    {
        var harness = await InstalledAsync(optIn: true);

        Assert.That(await harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--remove-app-data", "--path", _installPath]), Is.EqualTo(0));

        var run = UninstallRun(harness);
        Assert.That(run.Environment[Variable], Is.EqualTo("1"));
        Assert.That(run.Arguments, Does.Not.Contain("--remove-app-data"), "contract 1 arguments are unchanged");
    }

    [Test]
    public async Task Silent_WithoutTheFlag_TheVariableIsAbsent()
    {
        var harness = await InstalledAsync(optIn: true);

        Assert.That(await harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--path", _installPath]), Is.EqualTo(0));

        Assert.That(UninstallRun(harness).Environment.ContainsKey(Variable), Is.False);
    }

    [Test]
    public async Task WithoutTheOptIn_TheFlagIsIgnored_AndTheEnvironmentIsAsBefore()
    {
        var harness = await InstalledAsync(optIn: false);

        Assert.That(await harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--remove-app-data", "--path", _installPath]), Is.EqualTo(0));

        Assert.That(UninstallRun(harness).Environment.Keys, Is.EqualTo(new[] { "INSTELLA_UPGRADE_CONTRACT" }));
    }

    [TestCase("--install", "--silent")]
    [TestCase("--update")]
    [TestCase("--manage")]
    [TestCase("--recover")]
    [TestCase("--cleanup")]
    [TestCase("--silent")]
    public async Task TheFlag_WithAnyOtherMode_Exits40(params string[] mode)
    {
        var harness = Harness(Installer(optIn: true));

        var exit = await harness.RunFullWithArgsAsync([.. mode, "--remove-app-data", "--path", _installPath]);

        Assert.That(exit, Is.EqualTo((int)InstellaExitCode.UsageInvalidArgs));
        Assert.That(harness.ProgramRuns, Is.Empty);
    }

    [Test]
    public async Task InstallAndRepair_NeverGetTheVariable()
    {
        var harness = await InstalledAsync(optIn: true);
        Assert.That(await harness.RunFullWithArgsAsync(["--install", "--silent", "--path", _installPath]), Is.EqualTo(0));

        Assert.That(harness.ProgramRuns.Select(r => r.Arguments[4]), Is.EqualTo(new[] { "first-install", "repair" }));
        Assert.That(harness.ProgramRuns.Select(r => r.Environment.ContainsKey(Variable)), Is.All.False);
    }

    [TestCase(AppUpgradeLaunchMode.FirstInstall)]
    [TestCase(AppUpgradeLaunchMode.Upgrade)]
    [TestCase(AppUpgradeLaunchMode.Repair)]
    [TestCase(AppUpgradeLaunchMode.Downgrade)]
    [TestCase(AppUpgradeLaunchMode.Update)]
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
        Assert.That(start.Environment.ContainsKey(Variable), Is.False);
        Assert.That(start.Unset, Does.Contain(Variable), "an inherited value is removed");
    }

    [TestCase(true)]
    [TestCase(false)]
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
            Assert.That(start.Environment[Variable], Is.EqualTo("1"));
            Assert.That(start.Unset ?? [], Does.Not.Contain(Variable));
        }
        else
        {
            Assert.That(start.Environment.ContainsKey(Variable), Is.False);
            Assert.That(start.Unset, Does.Contain(Variable));
        }
    }

    // ---- interactive: the uninstall page ----

    [TestCase(true)]
    [TestCase(false)]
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

        Assert.That(exit, Is.EqualTo(0));
        Assert.That(host.Shown, Has.Count.EqualTo(1), "one page, shown once");
        var box = host.Shown[0].Widgets.OfType<CheckBox>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(box.Label, Is.EqualTo(Label));
            Assert.That(box.Default, Is.False, "unchecked by default");
            Assert.That(host.Defaults[UninstallPage.RemoveAppDataId], Is.EqualTo(false));
        });
        var env = programs.CapturedRuns.Single().Environment;
        if (check) Assert.That(env[Variable], Is.EqualTo("1"));
        else Assert.That(env.ContainsKey(Variable), Is.False);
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

        Assert.That(exit, Is.EqualTo((int)InstellaExitCode.UserCancelled));
        Assert.That(programs.Runs, Is.Empty);
        Assert.That(_fs.Snapshot().Keys, Is.EquivalentTo(before));
    }

    [Test]
    public async Task Interactive_WithoutTheOptIn_KeepsTheYesNoBox()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("the Yes/No box is Windows-only");
        await InstalledAsync(optIn: false);
        var host = new PageHost(_ => throw new AssertionException("no page without WithUninstallDataChoice"));
        var messages = new Messages(confirm: true);
        var programs = new FakePrograms();

        var exit = await RunWithHostAsync(Installer(optIn: false), ["--uninstall", "--path", _installPath], host, programs, messages);

        Assert.That(exit, Is.EqualTo(0));
        Assert.That(host.Shown, Is.Empty);
        Assert.That(messages.Confirmed, Is.EqualTo(new[] { "Are you sure you want to uninstall ExampleApp?" }));
        Assert.That(programs.CapturedRuns.Single().Environment.ContainsKey(Variable), Is.False);
    }

    [Test]
    public async Task Interactive_No_AtTheYesNoBox_Exits1()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("the Yes/No box is Windows-only");
        await InstalledAsync(optIn: false);
        var programs = new FakePrograms();

        var exit = await RunWithHostAsync(Installer(optIn: false), ["--uninstall", "--path", _installPath],
            new PageHost(_ => InteractiveHostOutcome.Completed), programs, new Messages(confirm: false));

        Assert.That(exit, Is.EqualTo((int)InstellaExitCode.UserCancelled));
        Assert.That(programs.Runs, Is.Empty);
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

        Assert.That(exit, Is.EqualTo(0), "the fake elevated copy exited 0");
        Assert.That(harness.ShownMessages, Is.Empty, "the parent showed nothing");
        Assert.That(harness.ProgramRuns.Where(r => r.Arguments[0] == "--instella-uninstall"), Is.Empty, "the parent ran no handler");
        var relaunch = harness.Elevation.RelaunchRequests.Single();
        Assert.That(relaunch.Count(a => a == "--remove-app-data"), Is.EqualTo(1));
        Assert.That(relaunch, Does.Contain("--elevated-child"));

        // The elevated child: the box starts checked from the flag, the user keeps it, and the handler is told.
        Assert.That(ModeDispatcher.Resolve([.. relaunch], siblingManifestProbe: false).RemoveAppData, Is.True);
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);
        var programs = new FakePrograms();
        var childExit = await RunWithHostAsync(Installer(optIn: true), [.. relaunch], host, programs,
            elevation: new FakeElevationService(isElevated: true));

        Assert.That(childExit, Is.EqualTo(0));
        Assert.That(host.Shown, Has.Count.EqualTo(1));
        Assert.That(host.Defaults[UninstallPage.RemoveAppDataId], Is.EqualTo(true));
        Assert.That(programs.CapturedRuns.Single().Environment[Variable], Is.EqualTo("1"));
    }

    [Test]
    public async Task MachineWide_WithoutTheFlag_TheRelaunchCarriesNoChoice()
    {
        var harness = await InstalledAsync(optIn: true);
        await MakeMachineWideAsync();

        Assert.That(await harness.RunFullWithArgsAsync(["--uninstall", "--path", _installPath]), Is.EqualTo(0));

        Assert.That(harness.Elevation.RelaunchRequests.Single(), Does.Not.Contain("--remove-app-data"));
        Assert.That(harness.ShownMessages, Is.Empty);
    }

    // ---- builder, reserved flag, help ----

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public void Build_RejectsABlankLabel(string? label)
    {
        var builder = InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).WithUninstallDataChoice(label!);

        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.That(ex!.Message, Does.Contain("WithUninstallDataChoice"));
    }

    [Test]
    public void TheFlag_IsReserved()
    {
        Assert.That(ReservedCliFlags.All, Does.Contain("--remove-app-data"));
        var builder = InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).AddCliFlag("--remove-app-data", false);

        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.That(ex!.Message, Does.Contain("reserved"));
    }

    [Test]
    public void ConfigCarriesTheLabel_OnlyWhenOptedIn()
    {
        Assert.That(Installer(optIn: true).ConfigForTests.UninstallDataChoiceLabel, Is.EqualTo(Label));
        Assert.That(Installer(optIn: false).ConfigForTests.OffersUninstallDataChoice, Is.False);
    }

    [Test]
    public async Task Help_ListsTheFlag()
    {
        var original = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            Assert.That(await Installer(optIn: false).RunAsync(["--help"]), Is.EqualTo(0));
        }
        finally
        {
            Console.SetOut(original);
        }
        Assert.That(writer.ToString(), Does.Contain("--remove-app-data"));
    }

    [Test]
    public void Choices_HaveOneRowForTheDataChoice_CheckedByTheFlag()
    {
        var config = Installer(optIn: true).ConfigForTests;
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.Uninstall, _installPath);

        Assert.That(UninstallPage.Choices(config, dispatch), Is.EqualTo(new[] { new UninstallChoice(UninstallPage.RemoveAppDataId, Label, false) }));
        Assert.That(UninstallPage.Choices(config, dispatch with { RemoveAppData = true }).Single().Checked, Is.True);
        Assert.That(UninstallPage.Choices(Installer(optIn: false).ConfigForTests, dispatch), Is.Empty);
    }

    // ---- helpers ----

    private Task<int> RunWithHostAsync(InstellaInstallerImpl installer, string[] args, PageHost host, FakePrograms programs,
        Messages? messages = null, FakeElevationService? elevation = null) =>
        installer.RunAsync(args, new InstallerServices(_platform, _fs,
            Elevation: elevation ?? new FakeElevationService(),
            Messages: messages ?? new Messages(confirm: false),
            HostFactory: host.Create,
            ProcessFinder: new FakeProcesses(),
            ScopePrompt: (_, _) => throw new AssertionException("no scope page on uninstall"),
            StubDirectory: () => _installPath,
            ManagerUi: (_, _, _, _, _, _) => throw new AssertionException("no manager window"),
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
