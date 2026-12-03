using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Testing;
using TUnit.Core.Enums;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Services;

/// <summary>
/// Windows services declared with <c>OnWindows(w =&gt; w.AddService(...))</c>, installed through the
/// harness on the fake service manager: first install, upgrade, repair, a dropped service, start
/// failures and their rollback, <c>StartFailureIsWarning</c>, a foreign service of the same name, a
/// missing executable and an install folder non-administrators can write.
/// </summary>
[RunOn(OS.Windows)]
[NotInParallel(new[] { "Environment", "Statics" })]
public partial class ServiceInstallTests
{
    private const string AppId = "com.example.app";
    private InMemoryFileSystem _fs = null!;
    private FakePlatformServices _platform = null!;
    private readonly List<InstellaTestHarness> _harnesses = [];
    private string _root = null!;
    private string _installPath = null!;

    [Before(Test)]
    public void SetUp()
    {
        _fs = new InMemoryFileSystem();
        _platform = new FakePlatformServices();
        _root = Path.Combine(Path.GetTempPath(), "instella-services", Guid.NewGuid().ToString("N"));
        _installPath = Path.Combine(_root, "App");
    }

    [After(Test)]
    public async Task TearDown()
    {
        foreach (var h in _harnesses) await h.DisposeAsync();
        _harnesses.Clear();
    }

    private FakeServiceManager Scm => _platform.ServiceManager;

    private static Dictionary<string, string> Files(string version) => new()
    {
        ["App.exe"] = $"app {version}",
        ["bin/App.Worker.exe"] = $"worker {version}",
    };

    private InstellaTestHarness Installer(
        string version,
        Action<WindowsBuilder> windows,
        Dictionary<string, string>? files = null,
        Action<InstallerBuilder>? more = null,
        string appId = AppId)
    {
        var builder = InstellaInstaller.Create()
            .WithApp("App", appId, Version.Parse(version))
            .WithExecutableName("App.exe")
            .WithElevation(ElevationMode.SystemWide)
            .OnWindows(windows);
        more?.Invoke(builder);
        var harness = InstellaTestHarness.Create()
            .WithInstaller(builder.Build())
            .WithFileSystem(_fs)
            .WithPlatformServices(_platform)
            .WithElevationService(new FakeElevationService(isElevated: true))
            .WithPayload(files ?? Files(version))
            .Build();
        _harnesses.Add(harness);
        return harness;
    }

    private Task<int> Install(InstellaTestHarness harness, string? path = null) =>
        harness.RunFullWithArgsAsync(["--install", "--silent", "--path", path ?? _installPath]);

    private string? Live(string rel, string? root = null)
    {
        var path = Path.GetFullPath(Path.Combine(root ?? _installPath, rel));
        return _fs.Snapshot().TryGetValue(path, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;
    }

    private Task<InstalledManifest?> Manifest() => new InstallManifestWriter(_fs).ReadAsync(_installPath, CancellationToken.None);

    private static string Log(InstellaTestHarness h) => string.Join("\n", h.LogSink.Entries.Select(e => e.Message));

    private string Binary(string rel, params string[] args) =>
        ServiceBinaryPath.Build(Path.Combine(_installPath, rel.Replace('/', Path.DirectorySeparatorChar)), args);

    private Task<ServiceConfigurationInfo> Query(string name) =>
        ((IServiceManager)Scm).QueryConfigurationAsync(name, CancellationToken.None).ContinueWith(t => t.Result.Value!);

    private static void SimpleService(WindowsBuilder w) => w.AddService("App.Svc", s => s.WithArguments("--service"));

    // ---- first install ----

    [Test]
    public async Task FirstInstall_RegistersTheService_StartsIt_AndRecordsItInTheManifest()
    {
        var exit = await Install(Installer("1.0", SimpleService));

        await Assert.That(exit).IsEqualTo(0);
        var svc = Scm.Find("App.Svc")!;
        await Assert.That(svc).IsNotNull();
        using (Assert.Multiple())
        {
            await Assert.That(svc.BinaryPath).IsEqualTo(Binary("App.exe", "--service")).Because("the default executable is the app's main executable");
            await Assert.That(svc.DisplayName).IsEqualTo("App.Svc").Because("the display name defaults to the service name");
            await Assert.That(svc.StartType).IsEqualTo(ManifestService.Automatic);
            await Assert.That(svc.AccountName).IsNull().Because("LocalSystem is the default account");
            await Assert.That(svc.State).IsEqualTo(FakeServiceState.Running);
            await Assert.That(Scm.Calls).IsEquivalentTo(new[] { "create:App.Svc", "start:App.Svc" }, CollectionOrdering.Matching);
        }

        var recorded = (await Manifest())!.Services!.Single();
        await Assert.That(recorded.Name).IsEqualTo("App.Svc");
        await Assert.That(recorded.ExecutablePath.Replace('\\', '/')).IsEqualTo("App.exe");
        await Assert.That(recorded.AccountName).IsNull();
        await Assert.That(recorded.StartType).IsEqualTo(ManifestService.Automatic);
        await Assert.That(recorded.CreatedByInstella).IsTrue();
    }

    [Test]
    public async Task FirstInstall_WritesEveryDeclaredSetting()
    {
        var exit = await Install(Installer("1.0", w => w.AddService("App.Worker", s => s
            .WithDisplayName("App worker")
            .WithDescription("Does the work")
            .WithExecutable("bin/App.Worker.exe")
            .WithArguments("--port", "8080")
            .WithStartType(ServiceStartMode.AutomaticDelayed)
            .DependsOn("Tcpip")
            .RestartOnFailure(TimeSpan.FromSeconds(30), TimeSpan.FromDays(1))
            .RunAs(ServiceAccount.VirtualAccount))));

        await Assert.That(exit).IsEqualTo(0);
        var info = await Query("App.Worker");
        using (Assert.Multiple())
        {
            await Assert.That(info.DisplayName).IsEqualTo("App worker");
            await Assert.That(info.Description).IsEqualTo("Does the work");
            await Assert.That(info.BinaryPath).IsEqualTo(Binary("bin/App.Worker.exe", "--port", "8080"));
            await Assert.That(info.StartType).IsEqualTo(ServiceStartType.AutomaticDelayed);
            await Assert.That(info.Dependencies).IsEquivalentTo(new[] { "Tcpip" }, CollectionOrdering.Matching);
            await Assert.That(info.AccountName).IsEqualTo(@"NT SERVICE\App.Worker");
            await Assert.That(info.SidType).IsEqualTo(ServiceSidType.Unrestricted).Because("a virtual account gets the unrestricted service SID");
            await Assert.That(info.FailureActions!.ResetPeriod).IsEqualTo(TimeSpan.FromDays(1));
            await Assert.That(info.FailureActions.Actions.Select(a => (a.Type, a.Delay))).All(x => Equals(x, (ServiceFailureActionType.Restart, TimeSpan.FromSeconds(30))));
        }
        await Assert.That((await Manifest())!.Services!.Single().AccountName).IsEqualTo(@"NT SERVICE\App.Worker");
    }

    [Test]
    [Arguments(nameof(ServiceAccount.LocalService), @"NT AUTHORITY\LocalService")]
    [Arguments(nameof(ServiceAccount.NetworkService), @"NT AUTHORITY\NetworkService")]
    public async Task TheBuiltInAccounts_AreWrittenByTheirWindowsNames(string account, string expected)
    {
        var chosen = account == nameof(ServiceAccount.LocalService) ? ServiceAccount.LocalService : ServiceAccount.NetworkService;
        await Assert.That(await Install(Installer("1.0", w => w.AddService("App.Svc", s => s.RunAs(chosen))))).IsEqualTo(0);
        await Assert.That(Scm.Find("App.Svc")!.AccountName).IsEqualTo(expected);
        await Assert.That((await Query("App.Svc")).SidType).IsEqualTo(ServiceSidType.None);
    }

    [Test]
    public async Task Services_StartInDependencyOrder_WhateverTheDeclarationOrder()
    {
        var exit = await Install(Installer("1.0", w => w
            .AddService("App.Worker", s => s.WithExecutable("bin/App.Worker.exe").DependsOn("App.Broker"))
            .AddService("App.Broker", _ => { })));

        await Assert.That(exit).IsEqualTo(0);
        var starts = Scm.Calls.Where(c => c.StartsWith("start:", StringComparison.Ordinal)).ToArray();
        await Assert.That(starts).IsEquivalentTo(new[] { "start:App.Broker", "start:App.Worker" }, CollectionOrdering.Matching);
        await Assert.That(Scm.Find("App.Worker")!.Dependencies).IsEquivalentTo(new[] { "App.Broker" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(ServiceStartMode.Manual, ManifestService.Manual)]
    [Arguments(ServiceStartMode.Disabled, ManifestService.Disabled)]
    public async Task AManualOrDisabledService_IsRegistered_ButNotStarted(ServiceStartMode mode, string recorded)
    {
        await Assert.That(await Install(Installer("1.0", w => w.AddService("App.Svc", s => s.WithStartType(mode))))).IsEqualTo(0);

        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Stopped);
        await Assert.That(Scm.Calls).DoesNotContain(x => x.StartsWith("start:", StringComparison.Ordinal));
        await Assert.That((await Manifest())!.Services!.Single().StartType).IsEqualTo(recorded);
    }

    [Test]
    public async Task StartAfterInstallFalse_RegistersAnAutomaticService_WithoutStartingIt()
    {
        await Assert.That(await Install(Installer("1.0", w => w.AddService("App.Svc", s => s.StartAfterInstall(false))))).IsEqualTo(0);
        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Stopped);
    }

    [Test]
    public async Task AnInstallWithoutServices_NeverTouchesTheServiceManager()
    {
        var builder = InstellaInstaller.Create().WithApp("App", AppId, new Version(1, 0))
            .WithExecutableName("App.exe").WithElevation(ElevationMode.SystemWide).Build();
        await using var harness = InstellaTestHarness.Create().WithInstaller(builder).WithFileSystem(_fs)
            .WithPlatformServices(_platform).WithElevationService(new FakeElevationService(isElevated: true))
            .WithPayload(Files("1.0")).Build();

        await Assert.That(await Install(harness)).IsEqualTo(0);
        await Assert.That(Scm.Calls).IsEmpty();
        await Assert.That((await Manifest())!.Services).IsNull().Or.IsEmpty();
    }

    // ---- upgrade and repair ----

    [Test]
    public async Task Upgrade_StopsTheServiceBeforeTheCommit_AppliesTheNewConfiguration_AndStartsItAfterTheUpgradeProgram()
    {
        await Assert.That(await Install(Installer("1.0", SimpleService))).IsEqualTo(0);
        var firstPid = Scm.Find("App.Svc")!.ProcessId;

        var seenBeforeStart = new List<(FakeServiceState State, string? Exe)>();
        var seenAfterStart = new List<FakeServiceState>();
        var v2 = Installer("2.0", w => w.AddService("App.Svc", s => s.WithArguments("--service", "--v2")), more: b => b
            .AddStep("observe-stopped", sb => sb
                .InStage(InstallStage.Finalize)
                .Before("start-services")
                .Execute((_, _, _) =>
                {
                    seenBeforeStart.Add((Scm.Find("App.Svc")!.State, Live("App.exe")));
                    return Task.FromResult(StepResult.Ok);
                })
                .NoRollbackNeeded("observes"))
            .AddStep("observe-running", sb => sb
                .InStage(InstallStage.Finalize)
                .Execute((_, _, _) =>
                {
                    seenAfterStart.Add(Scm.Find("App.Svc")!.State);
                    return Task.FromResult(StepResult.Ok);
                })
                .NoRollbackNeeded("observes")));

        await Assert.That(await Install(v2)).IsEqualTo(0);

        var calls = Scm.Calls.Skip(2).ToList();
        await Assert.That(calls).IsEquivalentTo(new[] { "config:App.Svc", "stop:App.Svc", "start:App.Svc" }, CollectionOrdering.Matching);
        await Assert.That(seenBeforeStart).IsEquivalentTo(new[] { (FakeServiceState.Stopped, (string?)"app 2.0") }, CollectionOrdering.Matching).Because("a step that says Before(\"start-services\") runs after the commit, while the service is stopped");
        await Assert.That(seenAfterStart).IsEquivalentTo(new[] { FakeServiceState.Running }, CollectionOrdering.Matching).Because("every other user Finalize step runs after start-services");
        var svc = Scm.Find("App.Svc")!;
        await Assert.That(svc.BinaryPath).IsEqualTo(Binary("App.exe", "--service", "--v2"));
        await Assert.That(svc.State).IsEqualTo(FakeServiceState.Running);
        await Assert.That(svc.ProcessId).IsNotEqualTo(firstPid).Because("the service was restarted");
    }

    [Test]
    public async Task Repair_StopsAndRestartsTheService()
    {
        await Assert.That(await Install(Installer("1.0", SimpleService))).IsEqualTo(0);
        await Assert.That(await Install(Installer("1.0", SimpleService))).IsEqualTo(0);

        await Assert.That(Scm.Calls.Skip(2)).IsEquivalentTo(new[] { "config:App.Svc", "stop:App.Svc", "start:App.Svc" }, CollectionOrdering.Matching);
        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Running);
        await Assert.That((await Manifest())!.Services!.Single().Name).IsEqualTo("App.Svc");
    }

    [Test]
    public async Task Upgrade_RestartsAManualServiceThatWasRunning()
    {
        await Assert.That(await Install(Installer("1.0", w => w.AddService("App.Svc", s => s.WithStartType(ServiceStartMode.Manual).StartAfterInstall(true))))).IsEqualTo(0);
        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Running);

        await Assert.That(await Install(Installer("2.0", w => w.AddService("App.Svc", s => s.WithStartType(ServiceStartMode.Manual))))).IsEqualTo(0);

        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Running).Because("it was running before the upgrade");
    }

    [Test]
    public async Task Upgrade_StopsServicesInDependencyOrder_AndStartsThemInReverse()
    {
        void Both(WindowsBuilder w) => w
            .AddService("App.Broker", _ => { })
            .AddService("App.Worker", s => s.WithExecutable("bin/App.Worker.exe").DependsOn("App.Broker"));
        await Assert.That(await Install(Installer("1.0", Both))).IsEqualTo(0);
        var before = Scm.Calls.Count;

        await Assert.That(await Install(Installer("2.0", Both))).IsEqualTo(0);

        var stopsAndStarts = Scm.Calls.Skip(before).Where(c => !c.StartsWith("config:", StringComparison.Ordinal)).ToArray();
        await Assert.That(stopsAndStarts).IsEquivalentTo(new[] { "stop:App.Worker", "stop:App.Broker", "start:App.Broker", "start:App.Worker" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Upgrade_DoesNotAskToCloseTheRunningService_ItStopsItThroughTheServiceManager()
    {
        await Assert.That(await Install(Installer("1.0", SimpleService))).IsEqualTo(0);
        var v2 = Installer("2.0", SimpleService);

        // The harness reports a running fake service as a program holding its executable, as
        // Restart Manager would; a silent upgrade without --force-close exits 24 for any other program.
        await Assert.That(await Install(v2)).IsEqualTo(0);
        await Assert.That(Scm.Calls).Contains("stop:App.Svc");
        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Running);
    }

    [Test]
    public async Task Upgrade_StillRefusesAnotherCopyOfTheServiceExecutable()
    {
        await Assert.That(await Install(Installer("1.0", SimpleService))).IsEqualTo(0);
        var v2 = Installer("2.0", SimpleService);
        v2.StartProcess(Path.Combine(_installPath, "App.exe"), closes: false);

        await Assert.That(await Install(v2)).IsEqualTo((int)InstellaExitCode.UpdateAppCouldNotClose).Because("only the service's own process is ignored");
        await Assert.That(Live("App.exe")).IsEqualTo("app 1.0");
        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Running);
    }

    [Test]
    public async Task Upgrade_ThatNoLongerDeclaresAService_StopsAndDeletesIt()
    {
        await Assert.That(await Install(Installer("1.0", w => w
            .AddService("App.Svc", _ => { })
            .AddService("App.Old", s => s.WithExecutable("bin/App.Worker.exe"))))).IsEqualTo(0);

        await Assert.That(await Install(Installer("2.0", w => w.AddService("App.Svc", _ => { })))).IsEqualTo(0);

        await Assert.That(Scm.Find("App.Old")).IsNull();
        await Assert.That(Scm.Calls).Contains("stop:App.Old").And.Contains("delete:App.Old");
        await Assert.That(Scm.Calls.ToList().IndexOf("stop:App.Old")).IsLessThan(Scm.Calls.ToList().IndexOf("delete:App.Old"));
        await Assert.That((await Manifest())!.Services!.Select(s => s.Name)).IsEquivalentTo(new[] { "App.Svc" }, CollectionOrdering.Matching);
    }

    // ---- start failures ----

    [Test]
    public async Task FirstInstall_WhenTheServiceFailsToStart_Exits16_AndRollsEverythingBack()
    {
        Scm.SetStartBehavior("App.Svc", FakeServiceBehavior.Fail);
        var harness = Installer("1.0", SimpleService);

        var exit = await Install(harness);

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.InstallServiceFailed);
        var code = (int)InstellaExitCode.InstallServiceFailed;
        await Assert.That(code).IsEqualTo(16);
        await Assert.That(Scm.Find("App.Svc")).IsNull().Because("the service the install created is deleted");
        await Assert.That(Live("App.exe")).IsNull().Because("the files are rolled back");
        await Assert.That(await Manifest()).IsNull();
        await Assert.That(Log(harness)).Contains("App.Svc").And.Contains("stopped while starting (exit code 1)").Because("the log says which service failed and why");
    }

    [Test]
    public async Task AStartThatTimesOut_FailsTheInstall_AfterTheDeclaredStartTimeout()
    {
        Scm.SetStartBehavior("App.Svc", FakeServiceBehavior.Hang);
        var harness = Installer("1.0", w => w.AddService("App.Svc", s => s.StartTimeout(TimeSpan.FromSeconds(5))));

        await Assert.That(await Install(harness)).IsEqualTo(16);
        await Assert.That(Log(harness)).Contains("within 5 s");
        await Assert.That(Live("App.exe")).IsNull();
    }

    [Test]
    public async Task TheDefaultStartTimeout_Is60Seconds()
    {
        Scm.SetStartBehavior("App.Svc", FakeServiceBehavior.Hang);
        var harness = Installer("1.0", SimpleService);

        await Assert.That(await Install(harness)).IsEqualTo(16);
        await Assert.That(Log(harness)).Contains("within 60 s");
    }

    [Test]
    public async Task Upgrade_WhenTheNewVersionFailsToStart_RestoresTheOldFilesAndConfiguration_AndRestartsTheOldVersion()
    {
        await Assert.That(await Install(Installer("1.0", SimpleService))).IsEqualTo(0);
        // Only the new version's start fails: the step arms the failure, and its rollback (which
        // runs before stop-services' and register-services' rollbacks) disarms it again.
        var v2 = Installer("2.0", w => w.AddService("App.Svc", s => s.WithArguments("--service", "--v2")),
            more: b => b.AddStep("fail-start", sb => sb
                .InStage(InstallStage.Finalize)
                .After("app-upgrade")
                .Before("start-services")
                .Execute((_, _, _) =>
                {
                    Scm.SetStartBehavior("App.Svc", FakeServiceBehavior.Fail);
                    return Task.FromResult(StepResult.Ok);
                })
                .Rollback((_, _) =>
                {
                    Scm.SetStartBehavior("App.Svc", FakeServiceBehavior.Succeed);
                    return Task.CompletedTask;
                })));

        await Assert.That(await Install(v2)).IsEqualTo((int)InstellaExitCode.InstallServiceFailed);

        await Assert.That(Live("App.exe")).IsEqualTo("app 1.0").Because("the files are rolled back");
        await Assert.That((await Manifest())!.Version).IsEqualTo(new Version(1, 0, 0)).Because("WithApp normalises 1.0 to 1.0.0");
        var svc = Scm.Find("App.Svc")!;
        await Assert.That(svc.State).IsEqualTo(FakeServiceState.Running).Because("the previous version runs again");
        await Assert.That(svc.BinaryPath).IsEqualTo(Binary("App.exe", "--service")).Because("the previous configuration is restored");
        var calls = Scm.Calls.ToList();
        await Assert.That(calls.LastIndexOf("config:App.Svc")).IsLessThan(calls.LastIndexOf("start:App.Svc")).Because("the previous version is restarted after its configuration is restored");
    }

    [Test]
    public async Task Upgrade_WhenEvenThePreviousVersionCannotRestart_StillExits16()
    {
        await Assert.That(await Install(Installer("1.0", SimpleService))).IsEqualTo(0);
        Scm.SetStartBehavior("App.Svc", FakeServiceBehavior.Fail);
        var harness = Installer("2.0", w => w.AddService("App.Svc", s => s.WithArguments("--service", "--v2")));

        await Assert.That(await Install(harness)).IsEqualTo((int)InstellaExitCode.InstallServiceFailed).Because("a failed start wins over rollback warnings, as a failed app-upgrade does");
        await Assert.That(Live("App.exe")).IsEqualTo("app 1.0");
        await Assert.That(Scm.Find("App.Svc")!.BinaryPath).IsEqualTo(Binary("App.exe", "--service"));
    }

    [Test]
    public async Task Upgrade_ThatFails_RecreatesTheServiceItDropped()
    {
        await Assert.That(await Install(Installer("1.0", w => w
            .AddService("App.Svc", _ => { })
            .AddService("App.Old", s => s.WithExecutable("bin/App.Worker.exe").WithArguments("--old"))))).IsEqualTo(0);
        var v2 = Installer("2.0", w => w.AddService("App.Svc", _ => { }), more: b => b.AddStep("boom", sb => sb
            .InStage(InstallStage.Finalize)
            .Execute((_, _, _) => Task.FromResult(StepResult.Fail("boom")))
            .NoRollbackNeeded("fails")));

        await Assert.That(await Install(v2)).IsNotEqualTo(0);

        var old = Scm.Find("App.Old")!;
        await Assert.That(old).IsNotNull().Because("rollback re-creates the dropped service");
        await Assert.That(old.BinaryPath).IsEqualTo(Binary("bin/App.Worker.exe", "--old"));
        await Assert.That(old.State).IsEqualTo(FakeServiceState.Running).Because("it was running before the upgrade");
        await Assert.That((await Manifest())!.Services!.Select(s => s.Name)).IsEquivalentTo(new[] { "App.Svc", "App.Old" });
    }

    [Test]
    public async Task StartFailureIsWarning_InstallsAnyway_AndWarns()
    {
        Scm.SetStartBehavior("App.Svc", FakeServiceBehavior.Fail);
        var harness = Installer("1.0", w => w.AddService("App.Svc", s => s.StartFailureIsWarning()));

        await Assert.That(await Install(harness)).IsEqualTo(0);

        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Stopped);
        await Assert.That(Live("App.exe")).IsEqualTo("app 1.0");
        await Assert.That(harness.LogSink.Entries.Where(e => e.Level == Instella.Core.Logging.InstellaLogLevel.Warn).Select(e => e.Message)).Contains(x => x.Contains("App.Svc", StringComparison.Ordinal));
        await Assert.That((await Manifest())!.Services!.Single().Name).IsEqualTo("App.Svc");
    }

    // ---- refusals before anything changes ----

    [Test]
    public async Task FirstInstall_RefusesAForeignServiceOfTheSameName_AndChangesNothing()
    {
        var otherPath = Path.Combine(_root, "Other");
        await Assert.That(await Install(Installer("1.0", SimpleService, appId: "com.example.other"), otherPath)).IsEqualTo(0);
        var foreign = Scm.Find("App.Svc")!;
        var callsBefore = Scm.Calls.Count;
        var harness = Installer("1.0", SimpleService);

        var exit = await Install(harness);

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
        var after = Scm.Find("App.Svc")!;
        await Assert.That((after.BinaryPath, after.State, after.ProcessId)).IsEqualTo((foreign.BinaryPath, foreign.State, foreign.ProcessId)).Because("the foreign service is untouched");
        await Assert.That(Scm.Calls.Skip(callsBefore)).IsEmpty().Because("queries only: nothing is created, changed, stopped or deleted");
        await Assert.That(Live("App.exe")).IsNull();
        await Assert.That(await Manifest()).IsNull();
        await Assert.That(Log(harness)).Contains("App.Svc");
    }

    [Test]
    public async Task APayloadWithoutTheServiceExecutable_IsRefused_WithExit10()
    {
        var harness = Installer("1.0", w => w.AddService("App.Svc", s => s.WithExecutable("bin/Missing.exe")));

        await Assert.That(await Install(harness)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
        await Assert.That(Scm.Find("App.Svc")).IsNull();
        await Assert.That(Scm.Calls).IsEmpty();
        await Assert.That(Live("App.exe")).IsNull();
        await Assert.That(Log(harness)).Contains("bin/Missing.exe").Or.Contains(@"bin\Missing.exe");
    }

    [Test]
    public async Task AnInstallFolderNonAdministratorsCanWrite_IsRefused_WithExit10()
    {
        _platform.MarkWritableByNonAdmins(_root);
        var harness = Installer("1.0", SimpleService);

        await Assert.That(await Install(harness)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
        await Assert.That(Scm.Calls).IsEmpty();
        await Assert.That(Live("App.exe")).IsNull();
        await Assert.That(Log(harness)).Contains(_installPath).Or.Contains(_root).Because("the message names the folder");
    }

    [Test]
    public async Task AWritableFolder_DoesNotMatter_WithoutServices()
    {
        _platform.MarkWritableByNonAdmins(_root);
        var builder = InstellaInstaller.Create().WithApp("App", AppId, new Version(1, 0))
            .WithExecutableName("App.exe").WithElevation(ElevationMode.SystemWide).Build();
        await using var harness = InstellaTestHarness.Create().WithInstaller(builder).WithFileSystem(_fs)
            .WithPlatformServices(_platform).WithElevationService(new FakeElevationService(isElevated: true))
            .WithPayload(Files("1.0")).Build();

        await Assert.That(await Install(harness)).IsEqualTo(0);
    }
}
