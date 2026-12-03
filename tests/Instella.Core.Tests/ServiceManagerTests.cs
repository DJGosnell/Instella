using Instella.Core.Platform;

using TUnit.Core.Enums;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests;

/// <summary>
/// The service-manager seam's platform-neutral parts: the quoted binary path, the Win32 error
/// classification, and the off-Windows implementation that fails every call without throwing.
/// </summary>
internal class ServiceManagerTests
{
    [Test]
    public async Task BinaryPath_QuotesAnExecutableWithSpaces()
    {
        await Assert.That(ServiceBinaryPath.Build(@"C:\Program Files\My App\svc.exe", [])).IsEqualTo("\"C:\\Program Files\\My App\\svc.exe\"");
    }

    [Test]
    public async Task BinaryPath_QuotesTheExecutableEvenWithoutSpaces()
    {
        await Assert.That(ServiceBinaryPath.Build(@"C:\Apps\svc.exe", [])).IsEqualTo("\"C:\\Apps\\svc.exe\"");
    }

    [Test]
    public async Task BinaryPath_ArgumentsFollowTheQuotedExecutable_QuotedLikeACommandLine()
    {
        await Assert.That(ServiceBinaryPath.Build(@"C:\Program Files\App\svc.exe", ["--port", "80", "a b"])).IsEqualTo("\"C:\\Program Files\\App\\svc.exe\" --port 80 \"a b\"");
    }

    [Test]
    public void BinaryPath_RefusesAnExecutableContainingAQuote()
    {
        Assert.ThrowsExactly<ArgumentException>(() => ServiceBinaryPath.Build("C:\\a\" b\\svc.exe", []));
    }

    [Test]
    [Arguments(1060, ServiceFailure.NotFound)]          // ERROR_SERVICE_DOES_NOT_EXIST
    [Arguments(5, ServiceFailure.AccessDenied)]         // ERROR_ACCESS_DENIED
    [Arguments(1072, ServiceFailure.MarkedForDeletion)] // ERROR_SERVICE_MARKED_FOR_DELETE
    [Arguments(1073, ServiceFailure.AlreadyExists)]     // ERROR_SERVICE_EXISTS
    [Arguments(1053, ServiceFailure.Timeout)]           // ERROR_SERVICE_REQUEST_TIMEOUT
    [Arguments(1058, ServiceFailure.Failed)]            // ERROR_SERVICE_DISABLED
    public async Task Win32Errors_AreToldApart(int win32Error, ServiceFailure expected)
    {
        await Assert.That(ServiceErrors.Classify(win32Error)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(TargetPlatform.Linux)]
    [Arguments(TargetPlatform.MacOS)]
    public async Task OffWindows_EveryOperationFails_NamingThePlatform(TargetPlatform platform)
    {
        var services = ServiceManagerFactory.Create(platform);
        var config = new ServiceConfiguration
        {
            Name = "svc",
            DisplayName = "Service",
            ExecutablePath = "/opt/app/svc",
        };
        var ct = CancellationToken.None;
        var name = platform.ToString();

        var results = new List<(string Op, PlatformResult Outcome, ServiceFailure Failure)>();
        var r1 = await services.CreateAsync(config, null, ct);
        results.Add(("create", r1.Outcome, r1.Failure));
        var r2 = await services.ChangeConfigurationAsync(config, null, ct);
        results.Add(("config", r2.Outcome, r2.Failure));
        var r3 = await services.QueryConfigurationAsync("svc", ct);
        results.Add(("query-config", r3.Outcome, r3.Failure));
        var r4 = await services.QueryStatusAsync("svc", ct);
        results.Add(("query-status", r4.Outcome, r4.Failure));
        var r5 = await services.StartAsync("svc", TimeSpan.FromSeconds(1), ct);
        results.Add(("start", r5.Outcome, r5.Failure));
        var r6 = await services.StopAsync("svc", TimeSpan.FromSeconds(1), ct);
        results.Add(("stop", r6.Outcome, r6.Failure));
        var r7 = await services.DeleteAsync("svc", ct);
        results.Add(("delete", r7.Outcome, r7.Failure));

        using (Assert.Multiple())
        {
            foreach (var (op, outcome, failure) in results)
            {
                await Assert.That(outcome.Success).IsFalse().Because(op);
                await Assert.That(outcome.Error).Contains(name).Because(op);
                await Assert.That(failure).IsEqualTo(ServiceFailure.NotSupported).Because(op);
            }
            await Assert.That(r3.Value).IsNull();
            await Assert.That(r4.Value).IsNull();
        }
    }

    [Test]
    public async Task OffWindows_ThePasswordBufferIsZeroedAnyway()
    {
        var services = ServiceManagerFactory.Create(TargetPlatform.Linux);
        var password = "s3cret!".ToCharArray();
        await services.CreateAsync(new ServiceConfiguration
        {
            Name = "svc",
            DisplayName = "Service",
            ExecutablePath = "/opt/app/svc",
            AccountName = @".\svcuser",
        }, password, CancellationToken.None);

        await Assert.That(password).All(c => c == '\0');
    }
}

/// <summary>
/// The real SCM, read-only and without elevation: built-in services are queried, never changed.
/// Exercises the native QUERY_SERVICE_CONFIG / SERVICE_STATUS_PROCESS layouts on the host.
/// </summary>
[RunOn(OS.Windows)]
[NotInParallel("Services")]
public class WindowsServiceManagerTests
{
    private static IServiceManager Services => ServiceManagerFactory.Create(TargetPlatform.Windows);

    [Test]
    public async Task AMissingService_IsNotFound_NotAccessDenied()
    {
        var result = await Services.QueryStatusAsync("Instella-NoSuchService-" + Guid.NewGuid().ToString("N"), CancellationToken.None);

        await Assert.That(result.Outcome.Success).IsFalse();
        await Assert.That(result.Failure).IsEqualTo(ServiceFailure.NotFound);
        await Assert.That(result.NativeError).IsEqualTo(1060);
    }

    [Test]
    public async Task ABuiltInService_ReadsBackItsConfiguration()
    {
        var result = await Services.QueryConfigurationAsync("RpcSs", CancellationToken.None);

        await Assert.That(result.Outcome.Success).IsTrue().Because(result.Outcome.Error ?? "");
        var config = result.Value!;
        using (Assert.Multiple())
        {
            await Assert.That(config.Name).IsEqualTo("RpcSs").IgnoringCase();
            await Assert.That(config.DisplayName).IsNotEmpty();
            await Assert.That(config.Description).IsNotNull().And.IsNotEmpty();
            await Assert.That(config.BinaryPath).Contains("svchost.exe").IgnoringCase();
            await Assert.That(config.StartType).IsEqualTo(ServiceStartType.Automatic);
            await Assert.That(config.AccountName).IsEqualTo(@"NT AUTHORITY\NetworkService").IgnoringCase();
            await Assert.That(new[] { "RpcEptMapper", "DcomLaunch" }.Except(config.Dependencies, StringComparer.OrdinalIgnoreCase)).IsEmpty();
        }
    }

    [Test]
    public async Task ARunningBuiltInService_ReportsRunningAndItsProcessId()
    {
        var result = await Services.QueryStatusAsync("RpcSs", CancellationToken.None);

        await Assert.That(result.Outcome.Success).IsTrue().Because(result.Outcome.Error ?? "");
        await Assert.That(result.Value!.State).IsEqualTo(ServiceState.Running);
        await Assert.That(result.Value.ProcessId).IsGreaterThan(0);
    }
}

/// <summary>
/// Creates, configures, starts, stops and deletes a throwaway service built from
/// <c>Instella.TestServiceHost</c>, copied into a folder whose path has spaces. Needs an elevated
/// Windows session; run it by name.
/// </summary>
[Explicit("creates a real Windows service; needs an elevated session")]
[RunOn(OS.Windows)]
[NotInParallel("Services")]
public class WindowsServiceManagerElevatedTests
{
    [Test]
    public async Task AThrowawayService_GoesThroughItsWholeLife()
    {
        if (!IsElevated()) Skip.Test("needs an elevated session");

        var source = AppContext.BaseDirectory;
        var folder = Path.Combine(Path.GetTempPath(), "Instella Service Test " + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.GetFiles(source, "Instella.TestServiceHost.*"))
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        var exe = Path.Combine(folder, "Instella.TestServiceHost.exe");

        var name = "InstellaTest" + Guid.NewGuid().ToString("N")[..8];
        var services = ServiceManagerFactory.Create(TargetPlatform.Windows);
        var ct = CancellationToken.None;
        var timeout = TimeSpan.FromSeconds(30);

        var config = new ServiceConfiguration
        {
            Name = name,
            DisplayName = "Instella test service",
            Description = "Throwaway service created by Instella's tests.",
            ExecutablePath = exe,
            Arguments = ["--mode", "a b"],
            StartType = ServiceStartType.Manual,
        };

        try
        {
            var created = await services.CreateAsync(config, null, ct);
            await Assert.That(created.Outcome.Success).IsTrue().Because(created.Outcome.Error ?? "");

            var again = await services.CreateAsync(config, null, ct);
            await Assert.That(again.Failure).IsEqualTo(ServiceFailure.AlreadyExists);

            var read = (await services.QueryConfigurationAsync(name, ct)).Value!;
            await Assert.That(read.BinaryPath).IsEqualTo($"\"{exe}\" --mode \"a b\"");
            await Assert.That(read.BinaryPath).StartsWith("\"");
            await Assert.That(read.StartType).IsEqualTo(ServiceStartType.Manual);
            await Assert.That(read.AccountName).IsEqualTo("LocalSystem").IgnoringCase();

            var changed = await services.ChangeConfigurationAsync(config with
            {
                DisplayName = "Instella test service (changed)",
                Description = "Changed.",
                StartType = ServiceStartType.AutomaticDelayed,
                AccountName = @"NT AUTHORITY\LocalService",
                Dependencies = ["RpcSs"],
                SidType = ServiceSidType.Unrestricted,
                FailureActions = new ServiceFailureActions(TimeSpan.FromDays(1),
                [
                    new ServiceFailureAction(ServiceFailureActionType.Restart, TimeSpan.FromSeconds(5)),
                    new ServiceFailureAction(ServiceFailureActionType.Restart, TimeSpan.FromSeconds(30)),
                    new ServiceFailureAction(ServiceFailureActionType.None, TimeSpan.Zero),
                ]),
            }, null, ct);
            await Assert.That(changed.Outcome.Success).IsTrue().Because(changed.Outcome.Error ?? "");

            read = (await services.QueryConfigurationAsync(name, ct)).Value!;
            using (Assert.Multiple())
            {
                await Assert.That(read.DisplayName).IsEqualTo("Instella test service (changed)");
                await Assert.That(read.Description).IsEqualTo("Changed.");
                await Assert.That(read.StartType).IsEqualTo(ServiceStartType.AutomaticDelayed);
                await Assert.That(read.AccountName).IsEqualTo(@"NT AUTHORITY\LocalService").IgnoringCase();
                await Assert.That(read.Dependencies).IsEquivalentTo(new[] { "RpcSs" }, CollectionOrdering.Matching);
                await Assert.That(read.SidType).IsEqualTo(ServiceSidType.Unrestricted);
                await Assert.That(read.FailureActions!.ResetPeriod).IsEqualTo(TimeSpan.FromDays(1));
                await Assert.That(read.FailureActions.Actions.Select(a => a.Type)).IsEquivalentTo(new[] { ServiceFailureActionType.Restart, ServiceFailureActionType.Restart, ServiceFailureActionType.None }, CollectionOrdering.Matching);
                await Assert.That(read.FailureActions.Actions[1].Delay).IsEqualTo(TimeSpan.FromSeconds(30));
                await Assert.That(read.BinaryPath).IsEqualTo($"\"{exe}\" --mode \"a b\"");
            }

            var started = await services.StartAsync(name, timeout, ct);
            await Assert.That(started.Outcome.Success).IsTrue().Because(started.Outcome.Error ?? "");
            var status = (await services.QueryStatusAsync(name, ct)).Value!;
            await Assert.That(status.State).IsEqualTo(ServiceState.Running);
            await Assert.That(status.ProcessId).IsGreaterThan(0);

            var stopped = await services.StopAsync(name, timeout, ct);
            await Assert.That(stopped.Outcome.Success).IsTrue().Because(stopped.Outcome.Error ?? "");
            await Assert.That((await services.QueryStatusAsync(name, ct)).Value!.State).IsEqualTo(ServiceState.Stopped);

            var deleted = await services.DeleteAsync(name, ct);
            await Assert.That(deleted.Outcome.Success).IsTrue().Because(deleted.Outcome.Error ?? "");
            await Assert.That((await services.QueryStatusAsync(name, ct)).Failure).IsEqualTo(ServiceFailure.NotFound);
        }
        finally
        {
            await services.StopAsync(name, timeout, ct);
            await services.DeleteAsync(name, ct);
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsElevated()
    {
#pragma warning disable CA1416 // [RunOn(OS.Windows)]
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
#pragma warning restore CA1416
    }
}
