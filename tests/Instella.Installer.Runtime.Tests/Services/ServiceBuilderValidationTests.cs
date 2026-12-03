using System;
using System.Linq;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using TUnit.Core.Enums;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Services;

/// <summary>
/// <c>OnWindows(w =&gt; w.AddService(...))</c>: what <see cref="InstallerBuilder.Build"/> accepts and
/// refuses. <c>OnWindows</c> only runs its delegate on Windows, so these run there only.
/// </summary>
[RunOn(OS.Windows)]
public class ServiceBuilderValidationTests
{
    private static InstallerBuilder App(ElevationMode elevation = ElevationMode.SystemWide) =>
        InstellaInstaller.Create()
            .WithApp("App", "com.example.app", new Version(1, 0))
            .WithExecutableName("App.exe")
            .WithElevation(elevation);

    private static string Refusal(InstallerBuilder builder) =>
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build())!.Message;

    [Test]
    public async Task SeveralServices_AreAccepted_AndFrozenInDeclarationOrder()
    {
        var installer = (InstellaInstallerImpl)App()
            .OnWindows(w => w
                .AddService("App.Worker", s => s
                    .WithDisplayName("App worker")
                    .WithDescription("Does the work")
                    .WithExecutable("bin/App.Worker.exe")
                    .WithArguments("--service", "--port", "8080")
                    .WithStartType(ServiceStartMode.AutomaticDelayed)
                    .DependsOn("App.Broker")
                    .RestartOnFailure(TimeSpan.FromSeconds(30), TimeSpan.FromDays(1))
                    .RunAs(ServiceAccount.VirtualAccount)
                    .StartTimeout(TimeSpan.FromSeconds(90))
                    .StopTimeout(TimeSpan.FromSeconds(10)))
                .AddService("App.Broker", s => s.RunAs(ServiceAccount.LocalService)))
            .Build();

        await Assert.That(installer.ConfigForTests.Services.Select(s => s.Name)).IsEquivalentTo(new[] { "App.Worker", "App.Broker" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task TheEmittedBuildManifest_NamesEachServiceAndItsExecutable()
    {
        var installer = (InstellaInstallerImpl)App()
            .OnWindows(w => w
                .AddService("App.Worker", s => s.WithExecutable("bin/App.Worker.exe"))
                .AddService("App.Main", _ => { }))
            .Build();

        var services = installer.ConfigForTests.ToManifest().Services!;
        await Assert.That(services.Select(s => (s.Name, s.Executable))).IsEquivalentTo(new (string, string?)[]
        {
            ("App.Worker", "bin/App.Worker.exe"),
            ("App.Main", null),
        }, CollectionOrdering.Matching).Because("a null executable is the app's main executable");
    }

    [Test]
    [Arguments(ElevationMode.PerUser)]
    [Arguments(ElevationMode.UserChoice)]
    public async Task AServiceWithoutSystemWideElevation_IsRefused(ElevationMode elevation)
    {
        var message = Refusal(App(elevation).OnWindows(w => w.AddService("App.Svc", _ => { })));
        await Assert.That(message).Contains("App.Svc").And.Contains("SystemWide");
    }

    [Test]
    public async Task TheDefaultElevation_IsRefusedForAService()
    {
        var builder = InstellaInstaller.Create()
            .WithApp("App", "com.example.app", new Version(1, 0))
            .OnWindows(w => w.AddService("App.Svc", _ => { }));
        await Assert.That(Refusal(builder)).Contains("SystemWide");
    }

    [Test]
    [Arguments("")]
    [Arguments("has space")]
    [Arguments("slash/name")]
    [Arguments("back\\slash")]
    [Arguments("ünicode")]
    public async Task AnInvalidServiceName_IsRefused(string name)
    {
        var ex = Assert.Throws<Exception>(() => App().OnWindows(w => w.AddService(name, _ => { })).Build());
        await Assert.That(ex is InvalidOperationException or ArgumentException).IsTrue();
    }

    [Test]
    public async Task AServiceNameOf81Characters_IsRefused_And80IsAccepted()
    {
        await Assert.That(Refusal(App().OnWindows(w => w.AddService(new string('a', 81), _ => { })))).Contains("80");
        await Assert.That(() => App().OnWindows(w => w.AddService(new string('a', 80), _ => { })).Build()).ThrowsNothing();
    }

    [Test]
    public async Task ADuplicateServiceName_IsRefused_WhateverItsCase()
    {
        var message = Refusal(App().OnWindows(w => w
            .AddService("App.Svc", _ => { })
            .AddService("app.svc", _ => { })));
        await Assert.That(message).Contains("duplicate").IgnoringCase().And.Contains("app.svc").IgnoringCase();
    }

    [Test]
    public async Task ADependencyCycleAmongDeclaredServices_IsRefused()
    {
        var message = Refusal(App().OnWindows(w => w
            .AddService("A", s => s.DependsOn("B"))
            .AddService("B", s => s.DependsOn("C"))
            .AddService("C", s => s.DependsOn("A"))));
        await Assert.That(message).Contains("cycle").IgnoringCase();
    }

    [Test]
    public async Task AServiceThatDependsOnItself_IsRefused()
    {
        await Assert.That(Refusal(App().OnWindows(w => w.AddService("A", s => s.DependsOn("A"))))).Contains("cycle").IgnoringCase();
    }

    [Test]
    public async Task ADependencyOnAServiceTheInstallerDoesNotDeclare_IsAccepted()
    {
        await Assert.That(() => App().OnWindows(w => w.AddService("A", s => s.DependsOn("Tcpip", "EventLog"))).Build()).ThrowsNothing();
    }

    [Test]
    [Arguments("../outside.exe")]
    [Arguments("C:\\Windows\\System32\\cmd.exe")]
    [Arguments("/abs/svc.exe")]
    [Arguments("bin/../../svc.exe")]
    public async Task AnExecutableOutsideThePayload_IsRefused(string executable)
    {
        var message = Refusal(App().OnWindows(w => w.AddService("App.Svc", s => s.WithExecutable(executable))));
        await Assert.That(message).Contains("App.Svc");
    }

    [Test]
    [Arguments("instella.exe")]
    [Arguments(".instella/instella.exe")]
    [Arguments(".instella-manifest.json")]
    public async Task AnInstellaOwnedExecutable_IsRefused(string executable)
    {
        var message = Refusal(App().OnWindows(w => w.AddService("App.Svc", s => s.WithExecutable(executable))));
        await Assert.That(message).Contains("App.Svc");
    }

    [Test]
    public async Task StartFailureIsWarning_WithNothingToStart_IsRefused()
    {
        await Assert.That(Refusal(App().OnWindows(w => w.AddService("App.Svc", s => s.StartAfterInstall(false).StartFailureIsWarning())))).Contains("StartFailureIsWarning");
        await Assert.That(Refusal(App().OnWindows(w => w.AddService("App.Svc", s => s.WithStartType(ServiceStartMode.Manual).StartFailureIsWarning())))).Contains("StartFailureIsWarning").Because("a manual service is not started after install unless it says so");
        await Assert.That(Refusal(App().OnWindows(w => w.AddService("App.Svc", s => s.WithStartType(ServiceStartMode.Disabled).StartFailureIsWarning())))).Contains("StartFailureIsWarning");
    }

    [Test]
    public async Task StartFailureIsWarning_OnAManualServiceThatIsStartedAfterInstall_IsAccepted()
    {
        await Assert.That(() => App().OnWindows(w => w.AddService("App.Svc", s => s
            .WithStartType(ServiceStartMode.Manual).StartAfterInstall(true).StartFailureIsWarning())).Build()).ThrowsNothing();
    }

    [Test]
    [Arguments("register-services")]
    [Arguments("stop-services")]
    [Arguments("start-services")]
    public async Task AUserStepNamedLikeABuiltInServiceStep_IsRefused(string name)
    {
        var builder = App().AddStep(name, sb => sb
            .InStage(Instella.Core.Installation.InstallStage.Finalize)
            .Execute((_, _, _) => System.Threading.Tasks.Task.FromResult(Instella.Core.Installation.StepResult.Ok))
            .NoRollbackNeeded("test"));
        await Assert.That(Refusal(builder)).Contains(name);
    }

    [Test]
    public async Task APointOfNoReturnBeforeStartServices_IsRefused()
    {
        var builder = App()
            .OnWindows(w => w.AddService("App.Svc", _ => { }))
            .AddStep("ponr", sb => sb
                .Execute((_, _, _) => System.Threading.Tasks.Task.FromResult(Instella.Core.Installation.StepResult.Ok))
                .NoRollbackNeeded("test")
                .PointOfNoReturn("test")
                .Before("start-services"));
        await Assert.That(Refusal(builder)).Contains("start-services");
    }

    [Test]
    public void ServiceBuilderArguments_AreCheckedWhenGiven()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => App().OnWindows(w => w.AddService("App.Svc", null!)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => App().OnWindows(w => w.AddService("App.Svc", s => s.StartTimeout(TimeSpan.Zero))));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => App().OnWindows(w => w.AddService("App.Svc", s => s.StopTimeout(TimeSpan.FromSeconds(-1)))));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => App().OnWindows(w => w.AddService("App.Svc", s => s.RestartOnFailure(TimeSpan.FromSeconds(-1), TimeSpan.FromDays(1)))));
        Assert.ThrowsExactly<ArgumentNullException>(() => App().OnWindows(w => w.AddService("App.Svc", s => s.RunAs(null!))));
    }
}
