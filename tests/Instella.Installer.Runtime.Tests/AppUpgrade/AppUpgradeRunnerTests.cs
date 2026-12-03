using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Platform;
using Instella.Installer.Runtime.AppUpgrade;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Runtime.Tests.Migrations;
using Instella.Installer.Testing;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.AppUpgrade;

/// <summary>
/// <see cref="AppUpgradeRunner"/> on a fake program runner: one test per outcome, the progress
/// protocol, the output caps, and exactly what the program is started with.
/// </summary>
internal class AppUpgradeRunnerTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Apps\Example" : "/opt/example";
    private const string Declaration = """{"contractVersion":1,"program":"App.Upgrade","arguments":["--db","data.db"]}""";

    private InMemoryFileSystem _fs = null!;
    private FakePrograms _programs = null!;
    private RecordingLog _log = null!;
    private List<AppUpgradeProgress> _progress = null!;

    [Before(Test)]
    public void SetUp()
    {
        _fs = new InMemoryFileSystem();
        _programs = new FakePrograms();
        _log = new RecordingLog();
        _progress = [];
    }

    private static string Exe => OperatingSystem.IsWindows() ? "App.Upgrade.exe" : "App.Upgrade";

    private void Seed(string? declaration = Declaration, bool program = true)
    {
        if (declaration is not null) _fs.AddFile(Path.Combine(Root, "instella-upgrade.json"), Encoding.UTF8.GetBytes(declaration));
        if (program) _fs.AddFile(Path.Combine(Root, Exe), Encoding.UTF8.GetBytes("program"));
    }

    private AppUpgradeRequest Request(AppUpgradeLaunchMode mode = AppUpgradeLaunchMode.Update, IReadOnlyCollection<string>? files = null) => new()
    {
        Mode = mode,
        From = new Version(1, 0),
        To = mode == AppUpgradeLaunchMode.Uninstall ? null : new Version(2, 0),
        Scope = InstallationScope.PerUser,
        InstallPath = Root,
        AppId = "com.example.app",
        Platform = OperatingSystem.IsWindows() ? TargetPlatform.Windows : TargetPlatform.Linux,
        InstalledFiles = files ?? ["App.exe", Exe, "instella-upgrade.json"],
    };

    private Task<AppUpgradeResult> RunAsync(AppUpgradeRequest? request = null, AppUpgradeRunner? runner = null) =>
        (runner ?? new AppUpgradeRunner(_fs, _programs, _log))
            .RunAsync(request ?? Request(), new SyncProgress(_progress), CancellationToken.None);

    [Test]
    public async Task WithoutADeclaration_NothingRuns()
    {
        var result = await RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.NotDeclared);
        await Assert.That(result.Success).IsTrue();
        await Assert.That(_programs.CapturedRuns).IsEmpty();
    }

    [Test]
    public async Task AnInvalidDeclaration_FailsWithoutRunningAnything()
    {
        Seed("""{"contractVersion":2,"program":"App.Upgrade"}""");
        var result = await RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.InvalidDeclaration);
        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Message).Contains("contract version 2");
        await Assert.That(_programs.CapturedRuns).IsEmpty();
    }

    [Test]
    public async Task AProgramThatIsNotOneOfTheAppsFiles_IsNeverRun()
    {
        Seed();
        var result = await RunAsync(Request(files: ["App.exe", "instella-upgrade.json"]));
        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.InvalidDeclaration);
        await Assert.That(result.Message).Contains("not one of the app's files");
        await Assert.That(_programs.CapturedRuns).IsEmpty();
    }

    [Test]
    public async Task AProgramMissingFromTheFolder_FailsAsNotStarted()
    {
        Seed(program: false);
        var result = await RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.NotStarted);
        await Assert.That(result.Message).Contains("missing");
    }

    [Test]
    public async Task TheProgram_IsStartedWithTheContract_InTheInstallFolder()
    {
        Seed();
        var result = await RunAsync();

        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.Succeeded);
        var start = _programs.CapturedRuns.Single();
        using (Assert.Multiple())
        {
            await Assert.That(start.ExePath).IsEqualTo(Path.Combine(Root, Exe));
            await Assert.That(start.WorkingDirectory).IsEqualTo(Root);
            await Assert.That(start.Environment["INSTELLA_UPGRADE_CONTRACT"]).IsEqualTo("1");
            await Assert.That(start.Arguments).IsEquivalentTo(new[]
            {
                "--instella-upgrade", "--contract", "1", "--mode", "update", "--from", "1.0.0", "--to", "2.0.0",
                "--scope", "user", "--install-path", Root, "--app-id", "com.example.app", "--db", "data.db",
            }, CollectionOrdering.Matching);
        }
    }

    [Test]
    [Arguments(1, AppUpgradeOutcome.Failed)]
    [Arguments(7, AppUpgradeOutcome.Failed)]
    [Arguments(-1, AppUpgradeOutcome.Failed)]
    [Arguments(2, AppUpgradeOutcome.Refused)]
    [Arguments(3, AppUpgradeOutcome.NotUnderstood)]
    public async Task ANonZeroExit_IsAFailure(int code, AppUpgradeOutcome outcome)
    {
        Seed();
        _programs.Behaviour = (_, line) =>
        {
            line(ProgramStream.Error, "the schema is locked");
            return code;
        };
        var result = await RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(outcome);
        await Assert.That(result.ExitCode).IsEqualTo(code);
        await Assert.That(result.Success).IsFalse();
        if (outcome is AppUpgradeOutcome.Failed or AppUpgradeOutcome.Refused)
            await Assert.That(result.Message).Contains("the schema is locked").Because("the last stderr line explains it");
    }

    [Test]
    public async Task ATimeout_IsAFailure()
    {
        Seed();
        _programs.Behaviour = (_, _) => throw new TimeoutException("ended");
        var result = await RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.TimedOut);
        await Assert.That(result.Message).Contains("30 minute(s)");
    }

    [Test]
    public async Task AProgramThatCannotStart_IsAFailure()
    {
        Seed();
        _programs.Behaviour = (start, _) => throw new ProgramStartException(start.ExePath, "access is denied");
        var result = await RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.NotStarted);
        await Assert.That(result.Message).Contains("access is denied");
    }

    [Test]
    public async Task ProgressLines_DriveProgress_AndEverythingIsLogged()
    {
        Seed();
        _programs.Behaviour = (_, line) =>
        {
            line(ProgramStream.Output, "starting");
            line(ProgramStream.Output, "##instella progress 25 Migrating orders");
            line(ProgramStream.Output, "##instella progress 80");
            line(ProgramStream.Output, "##instella dance 3");
            line(ProgramStream.Error, "a warning");
            return 0;
        };
        await RunAsync();

        await Assert.That(_progress).IsEquivalentTo(new[]
        {
            new AppUpgradeProgress(0, "Upgrading your data"),
            new AppUpgradeProgress(0.25, "Migrating orders"),
            new AppUpgradeProgress(0.8, null),
        }, CollectionOrdering.Matching);
        await Assert.That(_log.Lines).Contains("INFO app-upgrade: starting");
        await Assert.That(_log.Lines).Contains("INFO app-upgrade: ##instella progress 25 Migrating orders");
        await Assert.That(_log.Lines).Contains("WARN app-upgrade (stderr): a warning");
        await Assert.That(_log.Warnings.Any(l => l.Contains("unknown instruction 'dance'"))).IsTrue();
    }

    [Test]
    public async Task LongLines_AreCut_AndOutputPastTheCap_IsCountedNotLogged()
    {
        Seed();
        var line = new string('x', 10_000);
        _programs.Behaviour = (_, write) =>
        {
            write(ProgramStream.Output, line);
            for (var i = 0; i < 300; i++) write(ProgramStream.Output, new string('y', 4000));   // about 1.2 MB
            write(ProgramStream.Output, "##instella progress 90 still read after the cap");
            return 0;
        };
        await RunAsync();

        var logged = _log.Lines.Where(l => l.StartsWith("INFO app-upgrade: x", StringComparison.Ordinal)).Single();
        await Assert.That(logged).EndsWith("(5904 more characters)");
        var yLines = _log.Lines.Count(l => l.StartsWith("INFO app-upgrade: yyyy", StringComparison.Ordinal));
        await Assert.That(yLines).IsLessThan(300);
        await Assert.That(_log.Warnings.Any(l => l.Contains("more output line(s) were not logged"))).IsTrue();
        await Assert.That(_progress.Last()).IsEqualTo(new AppUpgradeProgress(0.9, "still read after the cap"));
    }

    [Test]
    public async Task Uninstall_WithoutHandlesUninstall_IsSkipped()
    {
        Seed();
        var result = await RunAsync(Request(AppUpgradeLaunchMode.Uninstall));
        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.Skipped);
        await Assert.That(_programs.CapturedRuns).IsEmpty();
    }

    private const string UninstallDeclaration = """{"contractVersion":1,"program":"App.Upgrade","handlesUninstall":true}""";

    [Test]
    public async Task Uninstall_RunsTheProgram_WhenItsBytesMatchTheRecord()
    {
        Seed(UninstallDeclaration);
        var request = Request(AppUpgradeLaunchMode.Uninstall) with
        {
            ExpectedHashes = new Dictionary<string, string> { [Exe] = Sha("program"), ["instella-upgrade.json"] = Sha(UninstallDeclaration) },
        };
        var result = await RunAsync(request);
        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.Succeeded);
        await Assert.That(_programs.CapturedRuns.Single().Arguments.Take(9)).IsEquivalentTo(new[]
        {
            "--instella-uninstall", "--contract", "1", "--mode", "uninstall", "--from", "1.0.0", "--to", "none",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Uninstall_NeverRunsAProgramThatChangedSinceItWasInstalled()
    {
        Seed(UninstallDeclaration);
        var request = Request(AppUpgradeLaunchMode.Uninstall) with
        {
            ExpectedHashes = new Dictionary<string, string> { [Exe] = Sha("the installed bytes"), ["instella-upgrade.json"] = Sha(UninstallDeclaration) },
        };
        var result = await RunAsync(request);
        await Assert.That(result.Outcome).IsEqualTo(AppUpgradeOutcome.Skipped);
        await Assert.That(result.Message).Contains("changed since it was installed");
        await Assert.That(_programs.CapturedRuns).IsEmpty();
    }

    [Test]
    public async Task TheDeclaredTimeout_IsPassedToTheRunner()
    {
        Seed("""{"contractVersion":1,"program":"App.Upgrade","timeoutMinutes":45}""");
        var timeouts = new List<TimeSpan>();
        var runner = new AppUpgradeRunner(_fs, new TimeoutRecorder(timeouts), _log);
        await RunAsync(runner: runner);
        await Assert.That(timeouts).IsEquivalentTo(new[] { TimeSpan.FromMinutes(45) }, CollectionOrdering.Matching);
    }

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class SyncProgress(List<AppUpgradeProgress> sink) : IProgress<AppUpgradeProgress>
    {
        public void Report(AppUpgradeProgress value) => sink.Add(value);
    }

    private sealed class TimeoutRecorder(List<TimeSpan> timeouts) : IProgramRunner
    {
        public Task<int> RunAsync(string exePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ProgramExit> RunCapturedAsync(ProgramStart start, Action<ProgramStream, string> onLine, TimeSpan timeout, CancellationToken ct)
        {
            timeouts.Add(timeout);
            return Task.FromResult(new ProgramExit(0, []));
        }
    }
}
