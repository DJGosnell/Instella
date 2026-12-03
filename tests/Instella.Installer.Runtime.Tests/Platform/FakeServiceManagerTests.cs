using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Testing;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Platform;

/// <summary>
/// The harness's in-memory service manager (<see cref="FakePlatformServices.ServiceManager"/>):
/// the state machine, configurable failures and timeouts, deletion semantics, and the public view.
/// </summary>
public sealed class FakeServiceManagerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static ServiceConfiguration Config(string name = "Svc", params string[] dependencies) => new()
    {
        Name = name,
        DisplayName = name + " display",
        Description = "A test service",
        ExecutablePath = @"C:\Program Files\App\svc.exe",
        Arguments = ["--run"],
        StartType = ServiceStartType.AutomaticDelayed,
        AccountName = @"NT AUTHORITY\LocalService",
        Dependencies = dependencies,
    };

    [Test]
    public async Task Create_RegistersAStoppedService_WithAQuotedBinaryPath()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;

        var result = await services.CreateAsync(Config(), null, Ct);

        await Assert.That(result.Outcome.Success).IsTrue().Because(result.Outcome.Error ?? "");
        var svc = platform.ServiceManager.Services.Single();
        using (Assert.Multiple())
        {
            await Assert.That(svc.Name).IsEqualTo("Svc");
            await Assert.That(svc.DisplayName).IsEqualTo("Svc display");
            await Assert.That(svc.Description).IsEqualTo("A test service");
            await Assert.That(svc.BinaryPath).IsEqualTo("\"C:\\Program Files\\App\\svc.exe\" --run");
            await Assert.That(svc.StartType).IsEqualTo(ManifestService.AutomaticDelayed);
            await Assert.That(svc.AccountName).IsEqualTo(@"NT AUTHORITY\LocalService");
            await Assert.That(svc.State).IsEqualTo(FakeServiceState.Stopped);
            await Assert.That(svc.ProcessId).IsEqualTo(0);
            await Assert.That(svc.MarkedForDeletion).IsFalse();
        }
    }

    [Test]
    public async Task Create_OfAnExistingName_IsAlreadyExists()
    {
        IServiceManager services = new FakePlatformServices().ServiceManager;
        await services.CreateAsync(Config(), null, Ct);

        var again = await services.CreateAsync(Config(), null, Ct);

        await Assert.That(again.Outcome.Success).IsFalse();
        await Assert.That(again.Failure).IsEqualTo(ServiceFailure.AlreadyExists);
    }

    [Test]
    public async Task QueryAndConfigure_ReadBackWhatWasWritten()
    {
        IServiceManager services = new FakePlatformServices().ServiceManager;
        await services.CreateAsync(Config(), null, Ct);

        var changed = await services.ChangeConfigurationAsync(Config() with
        {
            DisplayName = "Changed",
            StartType = ServiceStartType.Manual,
            SidType = ServiceSidType.Restricted,
            Dependencies = ["RpcSs"],
            FailureActions = new ServiceFailureActions(TimeSpan.FromHours(1),
                [new ServiceFailureAction(ServiceFailureActionType.Restart, TimeSpan.FromSeconds(10))]),
        }, null, Ct);
        var read = await services.QueryConfigurationAsync("svc", Ct);   // names are case-insensitive

        await Assert.That(changed.Outcome.Success).IsTrue().Because(changed.Outcome.Error ?? "");
        await Assert.That(read.Outcome.Success).IsTrue().Because(read.Outcome.Error ?? "");
        var config = read.Value!;
        using (Assert.Multiple())
        {
            await Assert.That(config.DisplayName).IsEqualTo("Changed");
            await Assert.That(config.StartType).IsEqualTo(ServiceStartType.Manual);
            await Assert.That(config.SidType).IsEqualTo(ServiceSidType.Restricted);
            await Assert.That(config.Dependencies).IsEquivalentTo(new[] { "RpcSs" }, CollectionOrdering.Matching);
            await Assert.That(config.FailureActions!.Actions.Single().Delay).IsEqualTo(TimeSpan.FromSeconds(10));
            await Assert.That(config.BinaryPath).IsEqualTo("\"C:\\Program Files\\App\\svc.exe\" --run");
        }
    }

    [Test]
    public async Task AMissingService_IsNotFound_ForEveryOperation()
    {
        IServiceManager services = new FakePlatformServices().ServiceManager;

        using (Assert.Multiple())
        {
            await Assert.That((await services.QueryStatusAsync("nope", Ct)).Failure).IsEqualTo(ServiceFailure.NotFound);
            await Assert.That((await services.QueryConfigurationAsync("nope", Ct)).Failure).IsEqualTo(ServiceFailure.NotFound);
            await Assert.That((await services.ChangeConfigurationAsync(Config("nope"), null, Ct)).Failure).IsEqualTo(ServiceFailure.NotFound);
            await Assert.That((await services.StartAsync("nope", Timeout, Ct)).Failure).IsEqualTo(ServiceFailure.NotFound);
            await Assert.That((await services.StopAsync("nope", Timeout, Ct)).Failure).IsEqualTo(ServiceFailure.NotFound);
            await Assert.That((await services.DeleteAsync("nope", Ct)).Failure).IsEqualTo(ServiceFailure.NotFound);
        }
    }

    [Test]
    public async Task StartThenStop_WalksTheStateMachine()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config(), null, Ct);

        var started = await services.StartAsync("Svc", Timeout, Ct);
        var running = (await services.QueryStatusAsync("Svc", Ct)).Value!;
        var stopped = await services.StopAsync("Svc", Timeout, Ct);
        var after = (await services.QueryStatusAsync("Svc", Ct)).Value!;

        await Assert.That(started.Outcome.Success).IsTrue().Because(started.Outcome.Error ?? "");
        await Assert.That(running.State).IsEqualTo(ServiceState.Running);
        await Assert.That(running.ProcessId).IsGreaterThan(0);
        await Assert.That(stopped.Outcome.Success).IsTrue().Because(stopped.Outcome.Error ?? "");
        await Assert.That(after.State).IsEqualTo(ServiceState.Stopped);
        await Assert.That(after.ProcessId).IsEqualTo(0);
    }

    [Test]
    public async Task AFailingStart_LeavesTheServiceStopped()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config(), null, Ct);
        platform.ServiceManager.SetStartBehavior("Svc", FakeServiceBehavior.Fail);

        var started = await services.StartAsync("Svc", Timeout, Ct);

        await Assert.That(started.Outcome.Success).IsFalse();
        await Assert.That(started.Failure).IsEqualTo(ServiceFailure.Failed);
        await Assert.That(platform.ServiceManager.Services.Single().State).IsEqualTo(FakeServiceState.Stopped);
    }

    [Test]
    public async Task AHangingStart_TimesOut_StuckInStartPending()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config(), null, Ct);
        platform.ServiceManager.SetStartBehavior("Svc", FakeServiceBehavior.Hang);

        var started = await services.StartAsync("Svc", Timeout, Ct);

        await Assert.That(started.Failure).IsEqualTo(ServiceFailure.Timeout);
        await Assert.That(platform.ServiceManager.Services.Single().State).IsEqualTo(FakeServiceState.StartPending);
        await Assert.That((await services.QueryStatusAsync("Svc", Ct)).Value!.State).IsEqualTo(ServiceState.StartPending);
    }

    [Test]
    public async Task FailingAndHangingStops_KeepOrStickTheState()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config("A"), null, Ct);
        await services.CreateAsync(Config("B"), null, Ct);
        await services.StartAsync("A", Timeout, Ct);
        await services.StartAsync("B", Timeout, Ct);
        platform.ServiceManager.SetStopBehavior("A", FakeServiceBehavior.Fail);
        platform.ServiceManager.SetStopBehavior("B", FakeServiceBehavior.Hang);

        var a = await services.StopAsync("A", Timeout, Ct);
        var b = await services.StopAsync("B", Timeout, Ct);

        await Assert.That(a.Failure).IsEqualTo(ServiceFailure.Failed);
        await Assert.That(b.Failure).IsEqualTo(ServiceFailure.Timeout);
        await Assert.That(platform.ServiceManager.Find("A")!.State).IsEqualTo(FakeServiceState.Running);
        await Assert.That(platform.ServiceManager.Find("B")!.State).IsEqualTo(FakeServiceState.StopPending);
    }

    [Test]
    public async Task Stop_StopsRunningDependentsFirst()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config("Core"), null, Ct);
        await services.CreateAsync(Config("Worker", "Core"), null, Ct);
        await services.StartAsync("Core", Timeout, Ct);
        await services.StartAsync("Worker", Timeout, Ct);

        var stopped = await services.StopAsync("Core", Timeout, Ct);

        await Assert.That(stopped.Outcome.Success).IsTrue().Because(stopped.Outcome.Error ?? "");
        await Assert.That(platform.ServiceManager.Find("Worker")!.State).IsEqualTo(FakeServiceState.Stopped);
        var stops = platform.ServiceManager.Calls.Where(c => c.StartsWith("stop:", StringComparison.Ordinal)).ToArray();
        await Assert.That(stops).IsEquivalentTo(new[] { "stop:Worker", "stop:Core" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task DeletingARunningService_MarksItForDeletion_UntilItStops()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config(), null, Ct);
        await services.StartAsync("Svc", Timeout, Ct);

        var deleted = await services.DeleteAsync("Svc", Ct);
        await Assert.That(deleted.Outcome.Success).IsTrue().Because(deleted.Outcome.Error ?? "");
        await Assert.That(platform.ServiceManager.Find("Svc")!.MarkedForDeletion).IsTrue();

        var recreate = await services.CreateAsync(Config(), null, Ct);
        await Assert.That(recreate.Failure).IsEqualTo(ServiceFailure.MarkedForDeletion);

        await services.StopAsync("Svc", Timeout, Ct);
        await Assert.That(platform.ServiceManager.Find("Svc")).IsNull();
        await Assert.That((await services.QueryStatusAsync("Svc", Ct)).Failure).IsEqualTo(ServiceFailure.NotFound);
    }

    [Test]
    public async Task DeletingAStoppedService_RemovesIt()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config(), null, Ct);

        var deleted = await services.DeleteAsync("Svc", Ct);

        await Assert.That(deleted.Outcome.Success).IsTrue().Because(deleted.Outcome.Error ?? "");
        await Assert.That(platform.ServiceManager.Services).IsEmpty();
    }

    [Test]
    public async Task DenyAccess_FailsChangesWithAccessDenied()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config("Existing"), null, Ct);
        platform.ServiceManager.DenyAccess = true;

        using (Assert.Multiple())
        {
            await Assert.That((await services.CreateAsync(Config("New"), null, Ct)).Failure).IsEqualTo(ServiceFailure.AccessDenied);
            await Assert.That((await services.ChangeConfigurationAsync(Config("Existing"), null, Ct)).Failure).IsEqualTo(ServiceFailure.AccessDenied);
            await Assert.That((await services.StartAsync("Existing", Timeout, Ct)).Failure).IsEqualTo(ServiceFailure.AccessDenied);
            await Assert.That((await services.StopAsync("Existing", Timeout, Ct)).Failure).IsEqualTo(ServiceFailure.AccessDenied);
            await Assert.That((await services.DeleteAsync("Existing", Ct)).Failure).IsEqualTo(ServiceFailure.AccessDenied);
        }
        await Assert.That(platform.ServiceManager.Services.Select(s => s.Name)).IsEquivalentTo(new[] { "Existing" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task APassword_IsZeroedAndNeverExposed()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        var password = "s3cret!".ToCharArray();

        await services.CreateAsync(Config() with { AccountName = @".\svcuser" }, password, Ct);

        await Assert.That(password).All(c => c == '\0');
        var svc = platform.ServiceManager.Services.Single();
        await Assert.That(svc.PasswordSupplied).IsTrue();
        await Assert.That(svc.ToString()).DoesNotContain("s3cret!");
        await Assert.That(string.Join("|", platform.ServiceManager.Calls)).DoesNotContain("s3cret!");
    }

    [Test]
    public async Task InstallerServices_CarryTheSeam_DefaultingToTheRealImplementation()
    {
        var platform = new FakePlatformServices();
        var injected = new InstallerServices(platform, new InMemoryFileSystem(), ServiceManager: platform.ServiceManager);
        var defaulted = new InstallerServices(platform, new InMemoryFileSystem());

        await Assert.That(injected.ServiceManagerOrDefault).IsSameReferenceAs(platform.ServiceManager);
        await Assert.That(defaulted.ServiceManagerOrDefault).IsNotNull();
        await Assert.That(defaulted.ServiceManagerOrDefault).IsNotAssignableTo<FakeServiceManager>();
    }

    [Test]
    public async Task Create_WithASelfDependency_IsRefusedAsOnWindows()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        var config = new ServiceConfiguration
        {
            Name = "Loop",
            DisplayName = "Loop",
            ExecutablePath = @"C:\App\svc.exe",
            Dependencies = new[] { "Loop" },
        };

        var result = await services.CreateAsync(config, null, CancellationToken.None);

        // Windows: ERROR_CIRCULAR_DEPENDENCY (1059). Accepting it lets StopAsync recurse without end.
        await Assert.That(result.Outcome.Success).IsFalse().Because("a service that depends on itself must be refused; stopping it would overflow the stack");
    }

    [Test]
    public async Task ASelfDependency_IsRefused_LikeTheScm()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        var created = await services.CreateAsync(new ServiceConfiguration
        {
            Name = "Loop",
            DisplayName = "Loop",
            ExecutablePath = @"C:\a\svc.exe",
            Dependencies = new[] { "Loop" },
        }, null, CancellationToken.None);
        await Assert.That(created.Outcome.Success).IsFalse().Because("the SCM refuses a circular dependency (1059); accepting it lets the fake's recursive stop overflow the stack");
    }

    [Test]
    public async Task AChangeThatClosesADependencyCycle_IsRefused_AndStopStillReturns()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config("A"), null, Ct);
        await services.CreateAsync(Config("B", "a"), null, Ct);

        var changed = await services.ChangeConfigurationAsync(Config("A", "B"), null, Ct);

        await Assert.That(changed.Outcome.Success).IsFalse();
        await Assert.That(changed.NativeError).IsEqualTo(1059);
        await Assert.That(platform.ServiceManager.Find("A")!.Dependencies).IsEmpty();
        await services.StartAsync("A", Timeout, Ct);
        await services.StartAsync("B", Timeout, Ct);
        var stopped = await services.StopAsync("A", Timeout, Ct);
        await Assert.That(stopped.Outcome.Success).IsTrue().Because(stopped.Outcome.Error ?? "");
        await Assert.That(platform.ServiceManager.Services.Select(s => s.State)).All(s => s == FakeServiceState.Stopped);
    }

    [Test]
    public async Task EndStopPendingProcess_StopsAHungService_AndLogsKill()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config(), null, Ct);
        await services.StartAsync("Svc", Timeout, Ct);
        platform.ServiceManager.SetStopBehavior("Svc", FakeServiceBehavior.Hang);
        await services.StopAsync("Svc", Timeout, Ct);
        await Assert.That(platform.ServiceManager.Find("Svc")!.State).IsEqualTo(FakeServiceState.StopPending);

        var ended = await services.EndStopPendingProcessAsync("Svc", Timeout, Ct);

        await Assert.That(ended.Outcome.Success).IsTrue().Because(ended.Outcome.Error ?? "");
        await Assert.That(platform.ServiceManager.Find("Svc")!.State).IsEqualTo(FakeServiceState.Stopped);
        await Assert.That(platform.ServiceManager.Find("Svc")!.ProcessId).IsEqualTo(0);
        await Assert.That(platform.ServiceManager.Calls.Last()).IsEqualTo("kill:Svc");
    }

    [Test]
    public async Task EndStopPendingProcess_OfARunningService_FailsAndLeavesItRunning()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config(), null, Ct);
        await services.StartAsync("Svc", Timeout, Ct);

        var ended = await services.EndStopPendingProcessAsync("Svc", Timeout, Ct);

        await Assert.That(ended.Outcome.Success).IsFalse();
        await Assert.That(platform.ServiceManager.Find("Svc")!.State).IsEqualTo(FakeServiceState.Running);
    }

    [Test]
    public async Task EndStopPendingProcess_OfAMarkedService_RemovesIt()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config(), null, Ct);
        await services.StartAsync("Svc", Timeout, Ct);
        platform.ServiceManager.SetStopBehavior("Svc", FakeServiceBehavior.Hang);
        await services.DeleteAsync("Svc", Ct);
        await services.StopAsync("Svc", Timeout, Ct);

        var ended = await services.EndStopPendingProcessAsync("Svc", Timeout, Ct);

        await Assert.That(ended.Outcome.Success).IsTrue().Because(ended.Outcome.Error ?? "");
        await Assert.That(platform.ServiceManager.Find("Svc")).IsNull();
    }

    [Test]
    public async Task IsMarkedForDeletion_TellsADeletedRunningServiceFromALiveOne()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config("A"), null, Ct);
        await services.CreateAsync(Config("B"), null, Ct);
        await services.StartAsync("B", Timeout, Ct);
        await services.DeleteAsync("B", Ct);

        var a = await services.IsMarkedForDeletionAsync("A", Ct);
        var b = await services.IsMarkedForDeletionAsync("B", Ct);
        var missing = await services.IsMarkedForDeletionAsync("Nope", Ct);

        await Assert.That(a.Value).IsFalse();
        await Assert.That(b.Value).IsTrue();
        await Assert.That(missing.Failure).IsEqualTo(ServiceFailure.NotFound);
    }

    [Test]
    public async Task HeldOpen_KeepsADeletedStoppedService_UntilReleased()
    {
        var platform = new FakePlatformServices();
        IServiceManager services = platform.ServiceManager;
        await services.CreateAsync(Config(), null, Ct);
        platform.ServiceManager.SetHeldOpen("Svc", held: true);

        await services.DeleteAsync("Svc", Ct);

        await Assert.That(platform.ServiceManager.Find("Svc")!.MarkedForDeletion).IsTrue();
        await Assert.That((await services.CreateAsync(Config(), null, Ct)).Failure).IsEqualTo(ServiceFailure.MarkedForDeletion);
        platform.ServiceManager.SetHeldOpen("Svc", held: false);
        await Assert.That(platform.ServiceManager.Find("Svc")).IsNull();
    }
}
