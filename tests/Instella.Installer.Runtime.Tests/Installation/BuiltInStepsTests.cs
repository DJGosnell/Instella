using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Installation;
using TUnit.Core.Enums;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// <see cref="BuiltInSteps.For"/>: the built-ins a configuration adds (registry writes, Windows
/// services) run in their stage, before <c>write-manifest</c> and the commit, whether or not the
/// installer has custom steps. Without custom steps <see cref="StepOrdering"/> keeps the list as it
/// is, so the position in it is the position the step runs at.
/// </summary>
[RunOn(OS.Windows)]
public sealed class BuiltInStepsTests
{
    private static FrozenConfig Config(bool userStep)
    {
        var builder = InstellaInstaller.Create()
            .WithApp("App", "com.example.app", new Version(1, 0))
            .WithExecutableName("App.exe")
            .WithElevation(ElevationMode.SystemWide)
            .OnWindows(w => w
                .AddRegistryKey(RegistryHive.LocalMachine, @"Software\App", k => k.SetString("Dir", "x"))
                .AddService("App.Svc", _ => { }));
        if (userStep)
            builder.AddStep("user-register", sb => sb
                .InStage(InstallStage.Register)
                .Execute((_, _, _) => Task.FromResult(StepResult.Ok))
                .NoRollbackNeeded("test"));
        return ((InstellaInstallerImpl)builder.Build()).ConfigForTests;
    }

    private static List<string> Ordered(FrozenConfig config) =>
        StepOrdering.BuildOrderedSteps(BuiltInSteps.For(config, existing: null), config.UserSteps, config.MigrationsOrEmpty)
            .Select(s => s.Name).ToList();

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryWritesAndServiceRegistration_RunBeforeTheManifestAndTheCommit(bool userStep)
    {
        var names = Ordered(Config(userStep));
        int At(string name) => names.IndexOf(name);

        await Assert.That(At("write-registry-specs")).IsGreaterThan(At("register-uninstall-entry"));
        await Assert.That(At("write-registry-specs")).IsLessThan(At("write-manifest"));
        await Assert.That(At("register-services")).IsGreaterThan(At("write-registry-specs"));
        await Assert.That(At("register-services")).IsLessThan(At("write-manifest"));
        await Assert.That(At("remove-dropped-services")).IsEqualTo(At("register-services") + 1);
        await Assert.That(At("stop-services")).IsEqualTo(At("commit-transaction") - 1);
        await Assert.That(At("start-services")).IsEqualTo(At("app-upgrade") + 1);
    }

    [Test]
    public async Task TheUnconditionalBuiltIns_KeepTheirOrder()
    {
        var plain = ((InstellaInstallerImpl)InstellaInstaller.Create()
            .WithApp("App", "com.example.app", new Version(1, 0)).Build()).ConfigForTests;

        await Assert.That(BuiltInSteps.For(plain, existing: null).Select(s => s.Name)).IsEquivalentTo(OfflineInstallRunner.BuildDefaultSteps().Select(s => s.Name), CollectionOrdering.Matching);
    }

    [Test]
    public async Task AnInstallationThatRecordsServices_GetsTheServiceSteps_EvenWhenNoneAreDeclared()
    {
        var plain = ((InstellaInstallerImpl)InstellaInstaller.Create()
            .WithApp("App", "com.example.app", new Version(2, 0)).Build()).ConfigForTests;
        var existing = new InstalledManifest
        {
            AppName = "App",
            AppId = "com.example.app",
            Version = new Version(1, 0, 0),
            InstallDirectory = @"C:\App",
            ExecutableName = "App.exe",
            InstalledAt = DateTime.UtcNow,
            Files = [],
            Services = [new ManifestService("App.Old", "App.exe", null, ManifestService.Automatic, true)],
        };

        await Assert.That(BuiltInSteps.For(plain, existing).Select(s => s.Name)).Contains("remove-dropped-services").And.Contains("stop-services");
    }
}
