using System.Text;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Testing.Tests;

/// <summary>
/// <see cref="InstellaTestHarness.WhenProgramRuns"/> and <see cref="InstellaTestHarness.ProgramRuns"/>,
/// used the way an app's tests would: check the app's <c>instella-upgrade.json</c> is honoured, and
/// what the installer does with each way the program can end. Nothing is ever really started.
/// </summary>
[NotInParallel("Statics")]
public class UpgradeProgramHarnessTests
{
    private static readonly string Upgrade = OperatingSystem.IsWindows() ? "App.Upgrade.exe" : "App.Upgrade";
    private readonly string _installPath = Path.Combine(Path.GetTempPath(), "instella-harness-upgrade", Guid.NewGuid().ToString("N"));
    private readonly InstellaTestHarness _harness = NewHarness();

    private static InstellaTestHarness NewHarness()
    {
        var installer = InstellaInstaller.Create()
            .WithApp("App", "com.example.app", new Version(1, 4))
            .WithExecutableName("App.exe")
            .WithElevation(ElevationMode.PerUser)
            .Build();
        return InstellaTestHarness.Create()
            .WithInstaller(installer)
            .WithPayload(new Dictionary<string, string>
            {
                ["App.exe"] = "app",
                [Upgrade] = "upgrade program",
                ["instella-upgrade.json"] = """{"contractVersion":1,"program":"App.Upgrade","arguments":["--verbose"]}""",
            })
            .Build();
    }

    [After(Test)]
    public async Task TearDown() => await _harness.DisposeAsync();

    private Task<int> Install() => _harness.RunFullWithArgsAsync(["--install", "--silent", "--path", _installPath]);

    private bool Installed => _harness.FileSystem.Exists(Path.Combine(_installPath, "App.exe"));

    private string Log => string.Join("\n", _harness.LogSink.Entries.Select(e => e.Message));

    [Test]
    public async Task ByDefault_TheProgramSucceeds_AndItsRunIsRecorded()
    {
        await Assert.That(await Install()).IsEqualTo(0);

        var run = _harness.ProgramRuns.Single();
        await Assert.That(run.Path).IsEqualTo(Path.Combine(_installPath, Upgrade));
        await Assert.That(run.WorkingDirectory).IsEqualTo(_installPath);
        await Assert.That(run.Arguments).IsEquivalentTo(new[]
        {
            "--instella-upgrade", "--contract", "1", "--mode", "first-install", "--from", "none", "--to", "1.4.0",
            "--scope", "user", "--install-path", _installPath, "--app-id", "com.example.app", "--verbose",
        }, CollectionOrdering.Matching);
        await Assert.That(Installed).IsTrue();
    }

    [Test]
    public async Task AFailingProgram_RollsTheInstallBack_WithExit15_AndItsOutputIsLogged()
    {
        _harness.WhenProgramRuns(_ => ProgramOutcome.Exit(1, "opening the database").WithErrorOutput("the database is locked"));

        await Assert.That(await Install()).IsEqualTo((int)InstellaExitCode.InstallAppUpgradeFailed);
        await Assert.That(Installed).IsFalse();
        await Assert.That(Log).Contains("app-upgrade: opening the database");
        await Assert.That(Log).Contains("app-upgrade (stderr): the database is locked");
    }

    [Test]
    public async Task AProgramThatTimesOut_RollsTheInstallBack()
    {
        _harness.WhenProgramRuns(_ => ProgramOutcome.TimeOut());
        await Assert.That(await Install()).IsEqualTo(15);
        await Assert.That(Installed).IsFalse();
    }

    [Test]
    public async Task AProgramThatCannotStart_RollsTheInstallBack()
    {
        _harness.WhenProgramRuns(_ => ProgramOutcome.CannotStart("access is denied"));
        await Assert.That(await Install()).IsEqualTo(15);
        await Assert.That(Log).Contains("access is denied");
    }

    [Test]
    public async Task TheBehaviour_CanSimulateTheProgramsData()
    {
        var data = Path.Combine(Path.GetTempPath(), "instella-harness-data", Guid.NewGuid().ToString("N"), "app.db");
        _harness.WhenProgramRuns(run =>
        {
            ((IFakeFileSystem)_harness.FileSystem).AddFile(data, Encoding.UTF8.GetBytes("schema " + run.Arguments[8]));
            return ProgramOutcome.Exit(0, "##instella progress 100 Database ready");
        });

        await Assert.That(await Install()).IsEqualTo(0);
        await Assert.That(Encoding.UTF8.GetString(_harness.FileSystem.Snapshot()[Path.GetFullPath(data)])).IsEqualTo("schema 1.4.0");
    }

    [Test]
    public async Task Outcomes_CarryWhatTheyWereGiven()
    {
        var exit = ProgramOutcome.Exit(2, "a", "b").WithErrorOutput("c");
        using (Assert.Multiple())
        {
            await Assert.That(exit.ExitCode).IsEqualTo(2);
            await Assert.That(exit.Output).IsEquivalentTo(new[] { "a", "b" }, CollectionOrdering.Matching);
            await Assert.That(exit.ErrorOutput).IsEquivalentTo(new[] { "c" }, CollectionOrdering.Matching);
            await Assert.That(exit.TimesOut).IsFalse();
            await Assert.That(exit.StartError).IsNull();
            await Assert.That(ProgramOutcome.TimeOut().TimesOut).IsTrue();
            await Assert.That(ProgramOutcome.CannotStart("gone").StartError).IsEqualTo("gone");
        }
        Assert.ThrowsExactly<ArgumentException>(() => ProgramOutcome.CannotStart(""));
        Assert.ThrowsExactly<ArgumentNullException>(() => _harness.WhenProgramRuns(null!));
    }
}
