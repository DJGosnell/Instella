using System.Text.Json;
using Instella.Core.Installation;
using Instella.Core.Platform;
using Instella.Core.Update;
using Instella.Sdk;
using Instella.Sdk.Internal;
using TUnit.Assertions.Enums;

namespace Instella.Sdk.Tests;

/// <summary>
/// Self-update started from inside a Windows service (<see cref="InstellaClient.StartServiceUpdateAsync"/>):
/// the checks before anything starts, the updater arguments, and the refusal of the desktop calls
/// inside a service. Everything the OS answers goes through <see cref="IServiceUpdateSystem"/>.
/// </summary>
public class ServiceUpdateTests
{
    private const int UpdaterPid = 9876;
    private string _root = null!;

    [Before(Test)]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("instella-sdk-svc-").FullName;
        File.WriteAllBytes(Path.Combine(_root, InstellaOwnedPaths.StubFileName), []);
    }

    [After(Test)]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public async Task Refuses_WhenTheManifestHasNoServicesField()
    {
        // An installer older than service support wrote no `services`: its stub ignores
        // --service-update and would not stop the service.
        var system = new FakeSystem();

        var result = await ServiceUpdateLauncher.StartAsync(Update(), Info(services: null), system, CancellationToken.None);

        await AssertRefused(result, system, "services");
    }

    [Test]
    public async Task Refuses_WhenNoServiceIsRecorded()
    {
        var system = new FakeSystem();

        var result = await ServiceUpdateLauncher.StartAsync(Update(), Info(services: []), system, CancellationToken.None);

        await AssertRefused(result, system, "service");
    }

    [Test]
    public async Task Refuses_WhenNotElevated()
    {
        var system = new FakeSystem { IsElevated = false };

        var result = await ServiceUpdateLauncher.StartAsync(Update(), Info(), system, CancellationToken.None);

        await AssertRefused(result, system, "elevated");
    }

    [Test]
    public async Task Refuses_WhenTheInstallRootCannotBeWritten_NamingIt()
    {
        var system = new FakeSystem { WriteError = "Access to the path is denied." };

        var result = await ServiceUpdateLauncher.StartAsync(Update(), Info(), system, CancellationToken.None);

        await AssertRefused(result, system, "cannot write");
        await Assert.That(result.RefusalReason).Contains(_root);
        await Assert.That(system.WriteChecks).Contains(_root);
    }

    [Test]
    public async Task Refuses_WhenARecordedServiceCannotBeStoppedAndStarted_NamingIt()
    {
        var system = new FakeSystem();
        system.ServiceErrors["App.Worker"] = "access denied";

        var result = await ServiceUpdateLauncher.StartAsync(Update(), Info(services: ["App.Svc", "App.Worker"]), system, CancellationToken.None);

        await AssertRefused(result, system, "App.Worker");
        await Assert.That(system.ServiceChecks).IsEquivalentTo(new[] { "App.Svc", "App.Worker" }).Because("every recorded service is checked");
    }

    [Test]
    public async Task Refuses_InAJobThatForbidsBreakaway()
    {
        // The updater would be killed with the service's job when the service stops.
        var system = new FakeSystem { Job = JobBreakaway.Forbidden };

        var result = await ServiceUpdateLauncher.StartAsync(Update(), Info(), system, CancellationToken.None);

        await AssertRefused(result, system, "job");
    }

    [Test]
    public async Task Refuses_WhenTheStubIsMissing()
    {
        File.Delete(Path.Combine(_root, InstellaOwnedPaths.StubFileName));
        var system = new FakeSystem();

        var result = await ServiceUpdateLauncher.StartAsync(Update(), Info(), system, CancellationToken.None);

        await AssertRefused(result, system, InstellaOwnedPaths.StubFileName);
    }

    [Test]
    public async Task Starts_TheStubSilently_WithServiceUpdate_WithoutParentPid_OrRestart()
    {
        var system = new FakeSystem();
        var update = Update();

        var result = await ServiceUpdateLauncher.StartAsync(update, Info(), system, CancellationToken.None);

        await Assert.That(result.IsStarted).IsTrue().Because(result.RefusalReason ?? string.Empty);
        await Assert.That(result.ProcessId).IsEqualTo(UpdaterPid);
        await Assert.That(result.RefusalReason).IsNull();
        var started = system.Started.Single();
        await Assert.That(started.Executable).IsEqualTo(Path.Combine(_root, InstellaOwnedPaths.StubFileName));
        await Assert.That(started.WorkingDirectory).IsEqualTo(_root);
        await Assert.That(started.Breakaway).IsFalse().Because("not in a job: nothing to break away from");
        await Assert.That(started.Arguments).Contains("--service-update").And.Contains("--silent").And.DoesNotContain("--parent-pid");

        var args = UpdaterArgs.Parse(started.Arguments);
        await Assert.That(args).IsNotNull();
        await Assert.That(args!.ServiceUpdate).IsTrue();
        await Assert.That(args.Silent).IsTrue().Because("session 0 has no desktop");
        await Assert.That(args.ParentPid).IsNull().Because("the updater stops the service through the SCM, it does not wait for this process");
        await Assert.That(args.Restart).IsFalse().Because("the updater starts the stopped services again; it never launches the app in session 0");
        await Assert.That(args.AppPath).IsEqualTo(_root);
        await Assert.That(args.AppExecutable).IsEqualTo("Svc.exe");
        await Assert.That(args.FromVersion).IsEqualTo(new Version(1, 0, 0));
        await Assert.That(args.ToVersion).IsEqualTo(new Version(1, 1, 0));
        await Assert.That(args.Channel).IsEqualTo("beta");
        await Assert.That(args.UsePatch).IsTrue();
        await Assert.That(args.PatchSha256).IsEqualTo(update.PatchSha256);
        await Assert.That(ServiceUpdateLauncher.BuildArgs(update, Info())).IsEqualTo(args).Because("BuildArgs is what gets started");
    }

    [Test]
    public async Task Starts_WithBreakaway_InAJobThatAllowsIt()
    {
        var system = new FakeSystem { Job = JobBreakaway.Allowed };

        var result = await ServiceUpdateLauncher.StartAsync(Update(), Info(), system, CancellationToken.None);

        await Assert.That(result.IsStarted).IsTrue().Because(result.RefusalReason ?? string.Empty);
        await Assert.That(system.Started.Single().Breakaway).IsTrue();
    }

    [Test]
    public async Task IsRunningAsService_ComparesTheServicesProcessIds()
    {
        var system = new FakeSystem { CurrentProcessId = 100 };
        system.ServicePids["App.Worker"] = 100;

        await Assert.That(await ServiceUpdateLauncher.IsRunningAsServiceAsync(Info(services: ["App.Svc", "App.Worker"]), system, CancellationToken.None)).IsTrue();
        await Assert.That(await ServiceUpdateLauncher.IsRunningAsServiceAsync(Info(services: ["App.Svc"]), system, CancellationToken.None)).IsFalse();
        await Assert.That(await ServiceUpdateLauncher.IsRunningAsServiceAsync(Info(services: null), system, CancellationToken.None)).IsFalse();
    }

    [Test]
    public async Task DesktopUpdater_InsideAService_ThrowsPointingToStartServiceUpdateAsync()
    {
        var system = new FakeSystem { CurrentProcessId = 100 };
        system.ServicePids["App.Svc"] = 100;

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            UpdaterLauncher.StartAsync(Update(), new UpdateOptions(), Info(), system, CancellationToken.None));

        await Assert.That(ex!.Message).Contains(nameof(InstellaClient.StartServiceUpdateAsync));
        await Assert.That(system.Started).IsEmpty();
    }

    [Test]
    public async Task ManifestLoader_ReadsTheRecordedServiceNames_AndNullWithoutTheField()
    {
        WriteManifest([new ManifestService("App.Svc", "Svc.exe", null, ManifestService.Automatic, true)]);
        await Assert.That(ManifestLoader.TryLoad(_root, out var reason)!.ServiceNames).IsEquivalentTo(new[] { "App.Svc" }, CollectionOrdering.Matching).Because(reason ?? string.Empty);

        WriteManifest(null);
        await Assert.That(ManifestLoader.TryLoad(_root, out reason)!.ServiceNames).IsNull().Because(reason ?? string.Empty);
    }

    [Test]
    public async Task StartServiceUpdateAsync_IsPublic_AndRefusesWhenNotInstalled()
    {
        // The test host has no installed manifest: a refusal with the reason, not an exception.
        Func<UpdateInfo, CancellationToken, Task<ServiceUpdateStartResult>> call = InstellaClient.StartServiceUpdateAsync;

        var result = await call(Update(), CancellationToken.None);

        await Assert.That(result.IsStarted).IsFalse();
        await Assert.That(result.ProcessId).IsNull();
        await Assert.That(result.RefusalReason).Contains("not installed by Instella");
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() => InstellaClient.StartServiceUpdateAsync(null!));
    }

    [Test]
    public void StartUpdaterAsync_NullUpdate_ThrowsSynchronously_AsOnTheBase()
    {
        Assert.ThrowsExactly<System.ArgumentNullException>(() => { _ = Instella.Sdk.InstellaClient.StartUpdaterAsync(null!); });
    }

    // ---- helpers ----

    private static async Task AssertRefused(ServiceUpdateStartResult result, FakeSystem system, string reasonContains)
    {
        await Assert.That(result.IsStarted).IsFalse();
        await Assert.That(result.ProcessId).IsNull();
        await Assert.That(result.RefusalReason).Contains(reasonContains).IgnoringCase();
        await Assert.That(system.Started).IsEmpty().Because("nothing is started after a refusal");
    }

    private static UpdateInfo Update() => new()
    {
        Version = new Version(1, 1), Changelog = "", FullSize = 1, PatchAvailable = true,
        PatchSha256 = new string('c', 64), Channel = "beta",
    };

    /// <summary>A machine installation recording one service, App.Svc.</summary>
    private InstellaInfo Info() => Info(services: ["App.Svc"]);

    /// <summary>Null <paramref name="services"/>: the manifest has no <c>services</c> field.</summary>
    private InstellaInfo Info(IReadOnlyList<string>? services) => new()
    {
        AppName = "Svc", AppId = "com.svc", Version = new Version(1, 0), InstallRoot = _root, Channel = "beta",
        ExecutableName = "Svc.exe", ServiceNames = services,
    };

    private void WriteManifest(IReadOnlyList<ManifestService>? services)
    {
        var manifest = new InstalledManifest
        {
            AppName = "Svc", AppId = "com.svc", Version = new Version(1, 0), InstallDirectory = _root,
            ExecutableName = "Svc.exe", InstalledAt = DateTime.UtcNow, InstalledPerUser = false,
            Platform = TargetPlatform.Windows, ServerUrl = "https://updates.example.com", Files = [], Services = services,
        };
        File.WriteAllBytes(Path.Combine(_root, InstellaOwnedPaths.InstalledManifest),
            JsonSerializer.SerializeToUtf8Bytes(manifest, InstalledManifestJsonContext.Default.InstalledManifest));
    }

    private sealed class FakeSystem : IServiceUpdateSystem
    {
        public int CurrentProcessId { get; init; } = 4242;
        public bool IsElevated { get; init; } = true;
        public string? WriteError { get; init; }
        public JobBreakaway Job { get; init; } = JobBreakaway.NotInJob;
        public Dictionary<string, string> ServiceErrors { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> ServicePids { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> WriteChecks { get; } = [];
        public List<string> ServiceChecks { get; } = [];
        public List<(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory, bool Breakaway)> Started { get; } = [];

        public string? CheckCanWrite(string directory)
        {
            WriteChecks.Add(directory);
            return WriteError;
        }

        public Task<string?> CheckCanStopAndStartAsync(string serviceName, CancellationToken ct)
        {
            ServiceChecks.Add(serviceName);
            return Task.FromResult(ServiceErrors.GetValueOrDefault(serviceName));
        }

        public Task<int?> GetServiceProcessIdAsync(string serviceName, CancellationToken ct) =>
            Task.FromResult(ServicePids.TryGetValue(serviceName, out var pid) ? pid : (int?)null);

        public JobBreakaway GetJobBreakaway() => Job;

        public int StartDetached(string executable, IReadOnlyList<string> arguments, string workingDirectory, bool breakawayFromJob)
        {
            Started.Add((executable, arguments, workingDirectory, breakawayFromJob));
            return UpdaterPid;
        }
    }
}
