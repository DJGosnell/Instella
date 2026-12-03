using System;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Platform;
using Instella.Installer.Testing;

namespace Instella.Installer.Runtime.Tests.Services;

/// <summary>Another product's service that depends on ours is stopped with it for an upgrade and started again afterwards.</summary>
public partial class ServiceInstallTests
{
    [Test]
    public async Task Upgrade_RestartsAnotherAppsServiceThatDependsOnOurs_WhichStopServicesStoppedWithIt()
    {
        await Assert.That(await Install(Installer("1.0", w => w.AddService("App.Svc", _ => { })))).IsEqualTo(0);

        IServiceManager scm = Scm;
        var created = await scm.CreateAsync(new ServiceConfiguration
        {
            Name = "Other.Svc",
            DisplayName = "Other",
            ExecutablePath = @"C:\Other\Other.exe",
            StartType = ServiceStartType.Automatic,
            Dependencies = ["App.Svc"],
        }, null, CancellationToken.None);
        await Assert.That(created.Outcome.Success).IsTrue();
        await Assert.That((await scm.StartAsync("Other.Svc", TimeSpan.FromSeconds(5), CancellationToken.None)).Outcome.Success).IsTrue();

        await Assert.That(await Install(Installer("2.0", w => w.AddService("App.Svc", _ => { })))).IsEqualTo(0);

        await Assert.That(Scm.Find("App.Svc")!.State).IsEqualTo(FakeServiceState.Running);
        await Assert.That(Scm.Find("Other.Svc")!.State).IsEqualTo(FakeServiceState.Running).Because("stopping App.Svc for the upgrade stopped its running dependent; the upgrade must start it again");
    }
}
