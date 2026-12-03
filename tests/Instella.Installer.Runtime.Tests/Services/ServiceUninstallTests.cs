using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Platform;
using Instella.Installer.Testing;
using TUnit.Core.Enums;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Services;

/// <summary>
/// Uninstalling an installation with Windows services: they are stopped (dependents first) before
/// the app's uninstall hooks and deleted before any file goes; a service that cannot be stopped
/// stops the uninstall with exit 33 before anything is removed. And a later install that meets a
/// service still marked for deletion.
/// </summary>
public partial class ServiceInstallTests
{
    private Task<int> Uninstall(InstellaTestHarness harness) =>
        harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--path", _installPath]);

    [Test]
    public async Task Uninstall_StopsTheServiceBeforeTheUninstallHooks_AndDeletesIt()
    {
        var seenByHook = new List<FakeServiceState?>();
        var h = Installer("1.0", SimpleService, more: b => b.AddStep("observe-uninstall", sb => sb
            .Execute((_, _, _) => Task.FromResult(StepResult.Ok))
            .NoRollbackNeeded("observes")
            .OnUninstall((_, _) =>
            {
                seenByHook.Add(Scm.Find("App.Svc")?.State);
                return Task.CompletedTask;
            })));
        await Assert.That(await Install(h)).IsEqualTo(0);
        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Running);

        var exit = await Uninstall(h);

        await Assert.That(exit).IsEqualTo(0).Because(Log(h));
        await Assert.That(seenByHook).Count().IsEqualTo(1);
        await Assert.That(seenByHook[0]).IsNull().Or.IsEqualTo(FakeServiceState.Stopped).Because("the hook runs with the service stopped");
        await Assert.That(Scm.Find("App.Svc")).IsNull().Because("no service entry is left pointing at deleted files");
        await Assert.That(Scm.Calls.Skip(2)).IsEquivalentTo(new[] { "stop:App.Svc", "delete:App.Svc" }, CollectionOrdering.Matching);
        await Assert.That(Live("App.exe")).IsNull();
    }

    [Test]
    public async Task Uninstall_StopsDependentsFirst_AndDeletesEveryService()
    {
        var h = Installer("1.0", w => w
            .AddService("App.Core", _ => { })
            .AddService("App.Web", s => s.WithExecutable("bin/App.Worker.exe").DependsOn("App.Core")));
        await Assert.That(await Install(h)).IsEqualTo(0);

        var exit = await Uninstall(h);

        await Assert.That(exit).IsEqualTo(0).Because(Log(h));
        var calls = Scm.Calls.ToList();
        await Assert.That(calls.IndexOf("stop:App.Web")).IsGreaterThanOrEqualTo(0).And.IsLessThan(calls.IndexOf("stop:App.Core")).Because("the dependent stops first");
        await Assert.That(calls).Contains("delete:App.Web").And.Contains("delete:App.Core");
        await Assert.That(Scm.Services).IsEmpty();
    }

    [Test]
    public Task Uninstall_ServiceThatWillNotStop_Exits33_AndRemovesNothing() => UninstallRefused(denyAccess: false);

    [Test]
    public Task Uninstall_ServiceAccessDenied_Exits33_AndRemovesNothing() => UninstallRefused(denyAccess: true);

    private async Task UninstallRefused(bool denyAccess)
    {
        var h = Installer("1.0", SimpleService);
        await Assert.That(await Install(h)).IsEqualTo(0);
        if (denyAccess) Scm.DenyAccess = true;
        else Scm.SetStopBehavior("App.Svc", FakeServiceBehavior.Fail);

        var exit = await Uninstall(h);

        await Assert.That(exit).IsEqualTo(33).Because("UninstallServiceFailed: " + Log(h));
        await Assert.That(Log(h)).Contains("App.Svc").Because("the message names the service");
        await Assert.That(Scm.Find("App.Svc")).IsNotNull().Because("the service is not deleted");
        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Running);
        await Assert.That(Live("App.exe")).IsEqualTo("app 1.0").Because("no file is removed");
        await Assert.That(Live("bin/App.Worker.exe")).IsEqualTo("worker 1.0");
        await Assert.That(await Manifest()).IsNotNull().Because("the installation is still there to uninstall later");
    }

    [Test]
    public async Task Uninstall_ServiceStuckStopping_IsEnded_ThenDeleted()
    {
        var h = Installer("1.0", SimpleService);
        await Assert.That(await Install(h)).IsEqualTo(0);
        Scm.SetStopBehavior("App.Svc", FakeServiceBehavior.Hang);

        var exit = await Uninstall(h);

        await Assert.That(exit).IsEqualTo(0).Because(Log(h));
        await Assert.That(Scm.Find("App.Svc")).IsNull().Because("the stuck service's process was ended, so the delete completed");
        await Assert.That(Live("App.exe")).IsNull();
    }

    [Test]
    public async Task Uninstall_ServiceHeldOpen_FinishesWithAWarning_ThatARestartMayBeNeeded()
    {
        var h = Installer("1.0", SimpleService);
        await Assert.That(await Install(h)).IsEqualTo(0);
        Scm.SetHeldOpen("App.Svc", held: true);

        var exit = await Uninstall(h);

        await Assert.That(exit).IsEqualTo(0).Because(Log(h));
        await Assert.That(Scm.Find("App.Svc")!.MarkedForDeletion).IsTrue();
        await Assert.That(Log(h)).Contains("marked for deletion").And.Contains("restart");
        await Assert.That(Live("App.exe")).IsNull().Because("the uninstall finished");
    }

    [Test]
    public async Task FirstInstall_OverAServiceMarkedForDeletion_Exits16_AndSaysToRestart()
    {
        // What an uninstall can leave behind while Services or Event Viewer holds the service open.
        IServiceManager scm = Scm;
        await Assert.That((await scm.CreateAsync(new ServiceConfiguration
        {
            Name = "App.Svc", DisplayName = "App.Svc", ExecutablePath = System.IO.Path.Combine(_installPath, "App.exe"),
        }, null, CancellationToken.None)).Outcome.Success).IsTrue();
        await Assert.That((await scm.StartAsync("App.Svc", TimeSpan.FromSeconds(1), CancellationToken.None)).Outcome.Success).IsTrue();
        await Assert.That((await scm.DeleteAsync("App.Svc", CancellationToken.None)).Outcome.Success).IsTrue();
        await Assert.That(Scm.Find("App.Svc")!.MarkedForDeletion).IsTrue();
        var h = Installer("1.0", SimpleService);

        var exit = await Install(h);

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.InstallServiceFailed).Because(Log(h));
        await Assert.That(Log(h)).Contains("marked for deletion").IgnoringCase().And.Contains("restart").IgnoringCase();
        await Assert.That(Live("App.exe")).IsNull().Because("nothing was installed");
    }

    [Test, RunOn(OS.Windows)]
    public async Task Uninstall_DoesNotDelete_AServiceTheInstallationDidNotCreate()
    {
        var fs = new Instella.Installer.Testing.InMemoryFileSystem();
        var platform = new Instella.Installer.Testing.FakePlatformServices();
        var installPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "instella-probe", Guid.NewGuid().ToString("N"), "App");
        var builder = Instella.Installer.Runtime.Builders.InstellaInstaller.Create()
            .WithApp("App", "com.example.app", Version.Parse("1.0"))
            .WithExecutableName("App.exe")
            .WithElevation(Instella.Core.Manifest.ElevationMode.SystemWide)
            .OnWindows(w => w.AddService("App.Svc", s => s.WithArguments("--service")));
        await using var harness = Instella.Installer.Testing.InstellaTestHarness.Create()
            .WithInstaller(builder.Build())
            .WithFileSystem(fs)
            .WithPlatformServices(platform)
            .WithElevationService(new Instella.Installer.Testing.FakeElevationService(isElevated: true))
            .WithPayload(new System.Collections.Generic.Dictionary<string, string> { ["App.exe"] = "app 1.0" })
            .Build();
        await Assert.That(await harness.RunFullWithArgsAsync(["--install", "--silent", "--path", installPath])).IsEqualTo(0);

        var writer = new Instella.Core.Installation.InstallManifestWriter(fs);
        var manifest = (await writer.ReadAsync(installPath, System.Threading.CancellationToken.None))!;
        manifest = manifest with { Services = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select(manifest.Services!, s => s with { CreatedByInstella = false })) };
        await writer.WriteAsync(installPath, manifest, System.Threading.CancellationToken.None);

        var exit = await harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--path", installPath]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(platform.ServiceManager.Find("App.Svc")).IsNotNull().Because("a service the installation found already registered (CreatedByInstella false) is not deleted by uninstall");
    }
}
