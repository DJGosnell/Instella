using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Installation.BuiltIn;
using Instella.Installer.Runtime.Installation.Builders;
using Instella.Installer.Testing;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.AppUpgrade;

/// <summary>
/// The app's upgrade program in the install pipeline, through the real installer on the harness
/// fakes: the arguments for each mode, and a failure (exit code, timeout, bad declaration) rolling
/// the install back with exit 15.
/// </summary>
[NotInParallel("Statics")]
public class AppUpgradeInstallTests
{
    private static readonly string Upgrade = OperatingSystem.IsWindows() ? "ExampleApp.Upgrade.exe" : "ExampleApp.Upgrade";
    private const string Declaration = """{"contractVersion":1,"program":"ExampleApp.Upgrade"}""";

    private readonly string _installPath = Path.Combine(Path.GetTempPath(), "instella-app-upgrade", Guid.NewGuid().ToString("N"), "ExampleApp");
    private InMemoryFileSystem _fs = null!;
    private FakePlatformServices _platform = null!;
    private readonly List<InstellaTestHarness> _harnesses = [];

    [Before(Test)]
    public void SetUp()
    {
        _fs = new InMemoryFileSystem();
        _platform = new FakePlatformServices(OperatingSystem.IsWindows() ? Instella.Core.Platform.TargetPlatform.Windows
            : OperatingSystem.IsMacOS() ? Instella.Core.Platform.TargetPlatform.MacOS : Instella.Core.Platform.TargetPlatform.Linux);
    }

    [After(Test)]
    public async Task TearDown()
    {
        foreach (var h in _harnesses) await h.DisposeAsync();
    }

    /// <summary>A harness on the shared file system and platform, installing <paramref name="version"/>.</summary>
    private InstellaTestHarness Harness(string version, string? declaration = Declaration,
        Func<InstallerBuilder, InstallerBuilder>? configure = null)
    {
        var builder = InstellaInstaller.Create()
            .WithApp("ExampleApp", "com.example.app", Version.Parse(version))
            .WithExecutableName("ExampleApp.exe")
            .WithElevation(ElevationMode.PerUser);
        var payload = new Dictionary<string, string>
        {
            ["ExampleApp.exe"] = $"app {version}",
            [Upgrade] = $"upgrade program {version}",
        };
        if (declaration is not null) payload["instella-upgrade.json"] = declaration;
        var harness = InstellaTestHarness.Create()
            .WithInstaller((configure?.Invoke(builder) ?? builder).Build())
            .WithFileSystem(_fs)
            .WithPlatformServices(_platform)
            .WithPayload(payload)
            .Build();
        _harnesses.Add(harness);
        return harness;
    }

    private Task<int> Install(InstellaTestHarness harness, params string[] extra) =>
        harness.RunFullWithArgsAsync(["--install", "--silent", "--path", _installPath, .. extra]);

    private string? Live(string rel)
    {
        var path = Path.Combine(_installPath, rel);
        return _fs.Exists(path) ? Encoding.UTF8.GetString(_fs.Snapshot()[Path.GetFullPath(path)]) : null;
    }

    private Task<InstalledManifest?> Manifest() => new InstallManifestWriter(_fs).ReadAsync(_installPath, CancellationToken.None);

    private static string[] ContractArgs(ProgramRun run) => run.Arguments.Take(15).ToArray();

    private string[] Expected(string mode, string from, string to) =>
    [
        "--instella-upgrade", "--contract", "1", "--mode", mode, "--from", from, "--to", to,
        "--scope", "user", "--install-path", _installPath, "--app-id", "com.example.app",
    ];

    private static string Log(InstellaTestHarness h) => string.Join("\n", h.LogSink.Entries.Select(e => $"{e.Level} {e.Message}"));

    [Test]
    public async Task AFirstInstall_RunsTheProgram_FromTheNewFiles_WithNoFromVersion()
    {
        var h = Harness("1.0");
        string? journalDuringRun = null;
        bool? newFilesInPlace = null;
        h.WhenProgramRuns(run =>
        {
            journalDuringRun = JournalState();
            newFilesInPlace = _fs.Exists(run.Path);
            return ProgramOutcome.Exit(0, "##instella progress 50 Creating the database");
        });

        await Assert.That(await Install(h)).IsEqualTo(0).Because(Log(h));
        await Assert.That(newFilesInPlace).IsTrue().Because("the new files are in place when the program runs");

        var run = h.ProgramRuns.Single();
        await Assert.That(run.Path).IsEqualTo(Path.Combine(_installPath, Upgrade));
        await Assert.That(run.WorkingDirectory).IsEqualTo(_installPath);
        await Assert.That(ContractArgs(run)).IsEquivalentTo(Expected("first-install", "none", "1.0.0"), CollectionOrdering.Matching);
        await Assert.That(journalDuringRun).IsEqualTo("Committing").Because("the commit is held while the program runs");
        await Assert.That(JournalState()).IsNull().Because("the transaction folder is gone after the install");
        await Assert.That(Live("ExampleApp.exe")).IsEqualTo("app 1.0");
    }

    [Test]
    public async Task AFailingProgram_OnAFirstInstall_RemovesEverything_Exit15()
    {
        var h = Harness("1.0");
        h.WhenProgramRuns(_ => ProgramOutcome.Exit(1, "creating tables").WithErrorOutput("disk full"));

        await Assert.That(await Install(h)).IsEqualTo((int)InstellaExitCode.InstallAppUpgradeFailed);

        await Assert.That(Live("ExampleApp.exe")).IsNull();
        await Assert.That(await Manifest()).IsNull();
        await Assert.That(Log(h)).Contains("failed with exit code 1: disk full");
        await Assert.That(Log(h)).Contains("app-upgrade (stderr): disk full");
    }

    [Test]
    public async Task AnUpgrade_PassesBothVersions_AndAFailure_RestoresThePreviousVersion()
    {
        await Assert.That(await Install(Harness("1.0"))).IsEqualTo(0);

        var v2 = Harness("2.0");
        v2.WhenProgramRuns(_ => ProgramOutcome.Exit(1));
        await Assert.That(await Install(v2)).IsEqualTo(15);

        await Assert.That(ContractArgs(v2.ProgramRuns.Single())).IsEquivalentTo(Expected("upgrade", "1.0.0", "2.0.0"), CollectionOrdering.Matching);
        await Assert.That(Live("ExampleApp.exe")).IsEqualTo("app 1.0").Because("the previous files are back");
        await Assert.That(Live(Upgrade)).IsEqualTo("upgrade program 1.0");
        await Assert.That((await Manifest())!.Version).IsEqualTo(new Version(1, 0, 0));
        await Assert.That(JournalState()).IsNull();

        var retry = Harness("2.0");
        await Assert.That(await Install(retry)).IsEqualTo(0).Because("a retry is a new operation");
        await Assert.That(ContractArgs(retry.ProgramRuns.Single())).IsEquivalentTo(Expected("upgrade", "1.0.0", "2.0.0"), CollectionOrdering.Matching);
        await Assert.That(Live("ExampleApp.exe")).IsEqualTo("app 2.0");
    }

    [Test]
    public async Task ARepair_PassesTheSameVersionTwice()
    {
        await Assert.That(await Install(Harness("1.5"))).IsEqualTo(0);
        var repair = Harness("1.5");
        await Assert.That(await Install(repair)).IsEqualTo(0);
        await Assert.That(ContractArgs(repair.ProgramRuns.Single())).IsEquivalentTo(Expected("repair", "1.5.0", "1.5.0"), CollectionOrdering.Matching);
    }

    [Test]
    public async Task ADowngrade_PassesTheNewerVersionAsFrom_AndTheAppMayRefuseIt()
    {
        await Assert.That(await Install(Harness("2.0"))).IsEqualTo(0);

        var older = Harness("1.0");
        older.WhenProgramRuns(_ => ProgramOutcome.Exit(2).WithErrorOutput("the database is from a newer version"));
        await Assert.That(await Install(older, "--allow-downgrade")).IsEqualTo(15);

        await Assert.That(ContractArgs(older.ProgramRuns.Single())).IsEquivalentTo(Expected("downgrade", "2.0.0", "1.0.0"), CollectionOrdering.Matching);
        await Assert.That(Log(older)).Contains("refused this change: the database is from a newer version");
        await Assert.That(Live("ExampleApp.exe")).IsEqualTo("app 2.0");
    }

    [Test]
    public async Task ATimeout_RollsBack_Exit15()
    {
        await Assert.That(await Install(Harness("1.0"))).IsEqualTo(0);
        var v2 = Harness("2.0");
        v2.WhenProgramRuns(_ => ProgramOutcome.TimeOut());

        await Assert.That(await Install(v2)).IsEqualTo(15);
        await Assert.That(Live("ExampleApp.exe")).IsEqualTo("app 1.0");
        await Assert.That(Log(v2)).Contains("did not finish within 30 minute(s)");
    }

    [Test]
    public async Task AProgramThatCannotStart_RollsBack_Exit15()
    {
        var h = Harness("1.0");
        h.WhenProgramRuns(_ => ProgramOutcome.CannotStart("access is denied"));
        await Assert.That(await Install(h)).IsEqualTo(15);
        await Assert.That(Live("ExampleApp.exe")).IsNull();
    }

    [Test]
    [Arguments("""{"contractVersion":2,"program":"ExampleApp.Upgrade"}""", "contract version 2")]
    [Arguments("""{"contractVersion":1,"program":"Missing.Upgrade"}""", "not one of the app's files")]
    [Arguments("""{"contractVersion":1,"program":"../ExampleApp.Upgrade"}""", "illegal segment")]
    [Arguments("not json", "is not valid")]
    public async Task ADeclarationThatCannotBeHonoured_FailsTheInstall_WithoutRunningAnything(string declaration, string reason)
    {
        await Assert.That(await Install(Harness("1.0"))).IsEqualTo(0);
        var v2 = Harness("2.0", declaration);

        await Assert.That(await Install(v2)).IsEqualTo(15);
        await Assert.That(v2.ProgramRuns).IsEmpty();
        await Assert.That(Log(v2)).Contains(reason);
        await Assert.That(Live("ExampleApp.exe")).IsEqualTo("app 1.0");
    }

    [Test]
    public async Task WithoutADeclaration_NothingRuns_AndTheCommitIsNotHeld()
    {
        var h = Harness("1.0", declaration: null);
        await Assert.That(await Install(h)).IsEqualTo(0);
        await Assert.That(h.ProgramRuns).IsEmpty();
        await Assert.That(Log(h)).Contains("app-upgrade: skipped");
    }

    [Test]
    public async Task ALaterFinalizeStepFailing_RollsTheFilesBack_AndWarnsThatTheDataWasUpgraded()
    {
        await Assert.That(await Install(Harness("1.0"))).IsEqualTo(0);
        var ranBefore = false;
        var v2 = Harness("2.0", configure: b => b
            .AddStep("start-service", s => s.InStage(InstallStage.Finalize)
                .Execute((_, _, _) => Task.FromResult(StepResult.Fail("the service would not start")))
                .NoRollbackNeeded("test")));
        v2.WhenProgramRuns(_ => { ranBefore = true; return ProgramOutcome.Exit(0); });

        var exit = await Install(v2);

        await Assert.That(ranBefore).IsTrue();
        await Assert.That(exit).IsIn((int)InstellaExitCode.InstallGeneralFailure, (int)InstellaExitCode.InstallRollbackCompletedWithWarnings);
        await Assert.That(Live("ExampleApp.exe")).IsEqualTo("app 1.0");
        await Assert.That(Log(v2)).Contains("the app's upgrade program already ran");
    }

    [Test]
    public async Task ACancelWhileTheProgramRuns_DoesNotRollTheFilesBackOverUpgradedData()
    {
        await Assert.That(await Install(Harness("1.0"))).IsEqualTo(0);
        using var cts = new CancellationTokenSource();
        var laterStepRan = false;
        var v2 = Harness("2.0", configure: b => b
            .AddStep("start-service", s => s.InStage(InstallStage.Finalize)
                .Execute((_, _, _) => { laterStepRan = true; return Task.FromResult(StepResult.Ok); })
                .NoRollbackNeeded("test")));
        v2.WhenProgramRuns(_ => { cts.Cancel(); return ProgramOutcome.Exit(0); });

        var exit = await v2.RunFullWithArgsAsync(["--install", "--silent", "--path", _installPath], cts.Token);

        await Assert.That(exit).IsEqualTo(0).Because(Log(v2));
        await Assert.That(laterStepRan).IsTrue().Because("the install runs to its end");
        await Assert.That(Live("ExampleApp.exe")).IsEqualTo("app 2.0");
        await Assert.That((await Manifest())!.Version).IsEqualTo(new Version(2, 0, 0));
        await Assert.That(Log(v2)).Contains("can no longer be cancelled");
    }

    // ---- Ordering and configuration ---------------------------------------------------------

    private static FrozenConfig Config(InstallerBuilder builder) => ((InstellaInstallerImpl)builder.Build()).ConfigForTests;

    private static InstallerBuilder App() =>
        InstellaInstaller.Create().WithApp("ExampleApp", "com.example.app", new Version(2, 0)).WithExecutableName("ExampleApp.exe");

    private static StepExecuteAsync Ok => (_, _, _) => Task.FromResult(StepResult.Ok);

    [Test]
    public async Task AppUpgrade_RunsRightAfterTheCommit_BeforeCustomFinalizeSteps_AndPointsOfNoReturn()
    {
        var config = Config(App()
            .AddStep("user-finalize", s => s.InStage(InstallStage.Finalize).Execute(Ok).NoRollbackNeeded("t"))
            .AddStep("ponr", s => s.InStage(InstallStage.Finalize).Execute(Ok).NoRollbackNeeded("t").PointOfNoReturn("t"))
            .AddStep("early", s => s.InStage(InstallStage.Finalize).Before(AppUpgradeStep.StepName).After(CommitTransactionStep.StepName)
                .Execute(Ok).NoRollbackNeeded("t"))
            .AddMigration(new Migrations.TestMigration("after")));
        var names = StepOrdering.BuildOrderedSteps(OfflineInstallRunner.BuildDefaultSteps(), config.UserSteps, config.MigrationsOrEmpty)
            .Select(s => s.Name).ToList();
        int At(string name) => names.IndexOf(name);

        await Assert.That(At("early")).IsEqualTo(At(CommitTransactionStep.StepName) + 1).Because("Before(\"app-upgrade\") opts in to running earlier");
        await Assert.That(At(AppUpgradeStep.StepName)).IsEqualTo(At("early") + 1);
        await Assert.That(At("user-finalize")).IsGreaterThan(At(AppUpgradeStep.StepName));
        await Assert.That(At("ponr")).IsGreaterThan(At(AppUpgradeStep.StepName));
        await Assert.That(names.Last()).IsEqualTo("migration:after");
    }

    [Test]
    public async Task WithoutCustomSteps_AppUpgrade_FollowsTheCommit()
    {
        var names = OfflineInstallRunner.BuildDefaultSteps().Select(s => s.Name).ToList();
        await Assert.That(names.TakeLast(2)).IsEquivalentTo(new[] { CommitTransactionStep.StepName, AppUpgradeStep.StepName }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task APointOfNoReturn_BeforeAppUpgrade_IsRefusedAtBuild()
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => App()
            .AddStep("ponr", s => s.InStage(InstallStage.Finalize).Before(AppUpgradeStep.StepName)
                .Execute(Ok).NoRollbackNeeded("t").PointOfNoReturn("t"))
            .Build());
        await Assert.That(ex!.Message).Contains("must run after 'app-upgrade'");
    }

    [Test]
    public async Task TheStepName_IsReserved()
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => App()
            .AddStep(AppUpgradeStep.StepName, s => s.Execute(Ok).NoRollbackNeeded("t")).Build());
        await Assert.That(ex!.Message).Contains("reserved for the app's upgrade program");
    }

    [Test]
    public async Task TheProgressPage_ShowsUpgradingYourData() =>
        await Assert.That(StepDisplayNames.For(new AppUpgradeStep())).IsEqualTo("Upgrading your data");

    // ---- Uninstall ---------------------------------------------------------------------------

    private const string HandlesUninstall = """{"contractVersion":1,"program":"ExampleApp.Upgrade","handlesUninstall":true}""";

    private Task<int> Uninstall(InstellaTestHarness harness) =>
        harness.RunFullWithArgsAsync(["--uninstall", "--silent", "--path", _installPath]);

    [Test]
    public async Task Uninstall_RunsTheHandlerFirst_BeforeMigrationsAndHooks()
    {
        var order = new List<string>();
        var migration = new Migrations.TestMigration("goodbye", Instella.Installer.Runtime.Migrations.MigrationTiming.Uninstall)
        {
            RunOnceValue = false,
            WhenFactory = t => t.IsUninstall(),
            Body = (_, _) => { order.Add("migration"); return Task.CompletedTask; },
        };
        var h = Harness("1.0", HandlesUninstall, b => b
            .AddMigration(migration)
            .AddStep("hooked", s => s.Execute(Ok).NoRollbackNeeded("t")
                .OnUninstall((_, _) => { order.Add("hook"); return Task.CompletedTask; })));
        bool? appPresentAtUninstall = null;
        h.WhenProgramRuns(run =>
        {
            if (run.Arguments[0] == "--instella-uninstall")
            {
                order.Add("program");
                appPresentAtUninstall = _fs.Exists(Path.Combine(_installPath, "ExampleApp.exe"));
            }
            return ProgramOutcome.Exit(0);
        });
        await Assert.That(await Install(h)).IsEqualTo(0);

        await Assert.That(await Uninstall(h)).IsEqualTo(0).Because(Log(h));
        await Assert.That(appPresentAtUninstall).IsTrue().Because("nothing is removed yet");

        await Assert.That(order).IsEquivalentTo(new[] { "program", "migration", "hook" }, CollectionOrdering.Matching);
        var run = h.ProgramRuns.Last();
        await Assert.That(ContractArgs(run)).IsEquivalentTo(new[]
        {
            "--instella-uninstall", "--contract", "1", "--mode", "uninstall", "--from", "1.0.0", "--to", "none",
            "--scope", "user", "--install-path", _installPath, "--app-id", "com.example.app",
        }, CollectionOrdering.Matching);
        await Assert.That(Live("ExampleApp.exe")).IsNull().Because("the uninstall went ahead");
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Uninstall_ContinuesWhenTheHandlerFails(int exitCode)
    {
        var h = Harness("1.0", HandlesUninstall);
        await Assert.That(await Install(h)).IsEqualTo(0);
        h.WhenProgramRuns(_ => ProgramOutcome.Exit(exitCode));

        await Assert.That(await Uninstall(h)).IsEqualTo(0);
        await Assert.That(Live("ExampleApp.exe")).IsNull();
        await Assert.That(Log(h)).Contains("uninstall handler did not succeed");
    }

    [Test]
    public async Task Uninstall_ContinuesWhenTheHandlerTimesOut()
    {
        var h = Harness("1.0", HandlesUninstall);
        await Assert.That(await Install(h)).IsEqualTo(0);
        h.WhenProgramRuns(_ => ProgramOutcome.TimeOut());

        await Assert.That(await Uninstall(h)).IsEqualTo(0);
        await Assert.That(Live("ExampleApp.exe")).IsNull();
    }

    [Test]
    public async Task Uninstall_ContinuesWhenTheProgramIsMissing()
    {
        var h = Harness("1.0", HandlesUninstall);
        await Assert.That(await Install(h)).IsEqualTo(0);
        await _fs.DeleteFileAsync(Path.Combine(_installPath, Upgrade), CancellationToken.None);

        await Assert.That(await Uninstall(h)).IsEqualTo(0);
        await Assert.That(h.ProgramRuns).Count().IsEqualTo(1).Because("only the install ran it");
        await Assert.That(Log(h)).Contains("is missing");
    }

    [Test]
    public async Task Uninstall_WithoutHandlesUninstall_DoesNotRunTheProgram()
    {
        var h = Harness("1.0");
        await Assert.That(await Install(h)).IsEqualTo(0);

        await Assert.That(await Uninstall(h)).IsEqualTo(0);
        await Assert.That(h.ProgramRuns).Count().IsEqualTo(1).Because("only the install ran it");
    }

    [Test]
    public async Task Uninstall_NeverRunsAProgramThatWasChangedAfterInstall()
    {
        var h = Harness("1.0", HandlesUninstall);
        await Assert.That(await Install(h)).IsEqualTo(0);
        _fs.AddFile(Path.Combine(_installPath, Upgrade), Encoding.UTF8.GetBytes("replaced by someone else"));

        await Assert.That(await Uninstall(h)).IsEqualTo(0);
        await Assert.That(h.ProgramRuns).Count().IsEqualTo(1).Because("only the install ran it");
        await Assert.That(Log(h)).Contains("changed since it was installed");
    }

    [Test]
    public async Task Uninstall_NeverTrustsADeclarationThatWasChangedAfterInstall()
    {
        var h = Harness("1.0", HandlesUninstall);
        await Assert.That(await Install(h)).IsEqualTo(0);
        // Another genuine app file (its hash still matches), with arguments of someone else's choosing.
        _fs.AddFile(Path.Combine(_installPath, "instella-upgrade.json"), Encoding.UTF8.GetBytes(
            """{"contractVersion":1,"program":"ExampleApp","arguments":["--chosen"],"handlesUninstall":true}"""));

        await Assert.That(await Uninstall(h)).IsEqualTo(0);
        await Assert.That(h.ProgramRuns).Count().IsEqualTo(1).Because("only the install ran a program");
        await Assert.That(Log(h)).Contains("'instella-upgrade.json' changed since it was installed");
    }

    private string? JournalState()
    {
        var txnRoot = Path.GetFullPath(Path.Combine(_installPath, ".instella", "txn"));
        var journal = _fs.Snapshot().Where(kv => kv.Key.StartsWith(txnRoot, StringComparison.OrdinalIgnoreCase)
                                                && kv.Key.EndsWith("journal.json", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value).SingleOrDefault();
        return journal is null ? null
            : System.Text.Json.JsonSerializer.Deserialize(journal, TransactionJournalJsonContext.Default.TransactionJournal)!.State.ToString();
    }
}
