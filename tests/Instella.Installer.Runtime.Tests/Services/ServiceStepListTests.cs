using System;
using System.Linq;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Runners;
using TUnit.Core.Enums;

namespace Instella.Installer.Runtime.Tests.Services;

/// <summary>
/// Where the built-in service steps sit in the install pipeline, as preview mode lists it:
/// <c>register-services</c> with the Register steps, <c>stop-services</c> between
/// <c>write-manifest</c> and <c>commit-transaction</c>, <c>start-services</c> right after
/// <c>app-upgrade</c>. Without a declared service the list is what it was.
/// </summary>
[RunOn(OS.Windows)]
public class ServiceStepListTests
{
    private static FrozenConfig Config(Action<InstallerBuilder>? configure = null)
    {
        var b = InstellaInstaller.Create()
            .WithApp("App", "com.example.app", new Version(1, 0))
            .WithExecutableName("App.exe")
            .WithElevation(ElevationMode.SystemWide);
        configure?.Invoke(b);
        return ((InstellaInstallerImpl)b.Build()).ConfigForTests;
    }

    private static FrozenConfig WithService() => Config(b => b.OnWindows(w => w.AddService("App.Svc", _ => { })));

    [Test]
    [Arguments(InstallerMode.FirstInstall)]
    [Arguments(InstallerMode.Upgrade)]
    [Arguments(InstallerMode.Repair)]
    public async Task ThePreviewList_PlacesTheServiceSteps(InstallerMode mode)
    {
        var names = PreviewStepLists.Build(WithService(), mode).Select(s => s.Name).ToList();
        int At(string name) => names.IndexOf(name);

        await Assert.That(names).Contains("register-services").And.Contains("stop-services").And.Contains("start-services");
        await Assert.That(At("register-services")).IsGreaterThan(At("extract-payload"));
        await Assert.That(At("register-services")).IsLessThan(At("write-manifest"));
        await Assert.That(At("stop-services")).IsGreaterThan(At("write-manifest"));
        await Assert.That(At("stop-services")).IsLessThan(At("commit-transaction"));
        await Assert.That(At("start-services")).IsEqualTo(At("app-upgrade") + 1).Because("start-services follows app-upgrade at once");
    }

    [Test]
    public async Task ThePreviewList_PutsUserFinalizeStepsAfterStartServices()
    {
        var config = Config(b => b
            .OnWindows(w => w.AddService("App.Svc", _ => { }))
            .AddStep("user-finalize", sb => sb
                .InStage(InstallStage.Finalize)
                .Execute((_, _, _) => System.Threading.Tasks.Task.FromResult(StepResult.Ok))
                .NoRollbackNeeded("test")));
        var names = PreviewStepLists.Build(config, InstallerMode.FirstInstall).Select(s => s.Name).ToList();

        await Assert.That(names.IndexOf("user-finalize")).IsGreaterThan(names.IndexOf("start-services"));
    }

    [Test]
    [Arguments("register-services")]
    [Arguments("stop-services")]
    [Arguments("start-services")]
    public async Task PreviewFail_AcceptsTheServiceSteps(string step)
    {
        await Assert.That(() => new SimulatedStepExecutor(PreviewStepLists.Build(WithService(), InstallerMode.Upgrade), PreviewSpeed.Fast, step)).ThrowsNothing().Because("--preview-fail can name a service step");
    }

    [Test]
    public async Task TheServiceSteps_HaveDisplayNames()
    {
        var map = StepDisplayNames.Map(PreviewStepLists.Build(WithService(), InstallerMode.Upgrade));
        foreach (var step in new[] { "register-services", "stop-services", "start-services" })
            await Assert.That(map[step]).IsNotEqualTo(step).Because($"{step} has a display name of its own");
    }

    [Test]
    public async Task WithoutServices_NoServiceStepIsListed()
    {
        var names = PreviewStepLists.Build(Config(), InstallerMode.FirstInstall).Select(s => s.Name).ToList();
        await Assert.That(names).DoesNotContain(x => x.EndsWith("-services", StringComparison.Ordinal));
    }
}
