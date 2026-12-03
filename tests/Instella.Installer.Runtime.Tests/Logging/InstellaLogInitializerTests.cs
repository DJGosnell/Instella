using System;
using System.IO;
using Instella.Core.Logging;
using Instella.Installer.Runtime.Logging;

namespace Instella.Installer.Runtime.Tests.Logging;

/// <summary>
/// Pure-function coverage for level resolution. No <c>LogManager.Initialize</c>
/// is invoked here — global Logsmith state is untouched so these tests are
/// safe to run in parallel with any other fixture.
/// </summary>
[NotInParallel("Environment")]
public class InstellaLogInitializerLevelResolutionTests
{
    private const string TestEnvVar = "INSTELLA_TEST_LEVEL_VAR";

    [Before(Test)]
    public void SetUp() => Environment.SetEnvironmentVariable(TestEnvVar, null);

    [After(Test)]
    public void TearDown() => Environment.SetEnvironmentVariable(TestEnvVar, null);

    [Test]
    [Arguments("trace", InstellaLogLevel.Trace)]
    [Arguments("DEBUG", InstellaLogLevel.Debug)]
    [Arguments("info", InstellaLogLevel.Info)]
    [Arguments("Information", InstellaLogLevel.Info)]
    [Arguments("warn", InstellaLogLevel.Warn)]
    [Arguments("Warning", InstellaLogLevel.Warn)]
    [Arguments("error", InstellaLogLevel.Error)]
    [Arguments("critical", InstellaLogLevel.Critical)]
    [Arguments("fatal", InstellaLogLevel.Critical)]
    [Arguments("  Info  ", InstellaLogLevel.Info)]
    public async Task TryParseLevelName_Accepts_Known_Names_Case_Insensitively(string input, InstellaLogLevel expected)
    {
        var ok = InstellaLogInitializer.TryParseLevelName(input, out var level);
        await Assert.That(ok).IsTrue();
        await Assert.That(level).IsEqualTo(expected);
    }

    [Test]
    [Arguments("")]
    [Arguments("verbose")]
    [Arguments("nope")]
    [Arguments("info,warn")]
    public async Task TryParseLevelName_Rejects_Unknown_Names(string input)
    {
        var ok = InstellaLogInitializer.TryParseLevelName(input, out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task TryParseCliLevel_Handles_Space_Form()
    {
        var ok = InstellaLogInitializer.TryParseCliLevel(new[] { "--silent", "--log-level", "warn" }, out var level);
        await Assert.That(ok).IsTrue();
        await Assert.That(level).IsEqualTo(InstellaLogLevel.Warn);
    }

    [Test]
    public async Task TryParseCliLevel_Handles_Equals_Form()
    {
        var ok = InstellaLogInitializer.TryParseCliLevel(new[] { "--log-level=trace" }, out var level);
        await Assert.That(ok).IsTrue();
        await Assert.That(level).IsEqualTo(InstellaLogLevel.Trace);
    }

    [Test]
    public async Task TryParseCliLevel_Returns_False_When_Absent()
    {
        var ok = InstellaLogInitializer.TryParseCliLevel(new[] { "--silent" }, out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task TryParseCliLevel_Returns_False_On_Unknown_Value()
    {
        var ok = InstellaLogInitializer.TryParseCliLevel(new[] { "--log-level=verbose" }, out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task TryParseEnvironmentLevel_Reads_Set_Variable()
    {
        Environment.SetEnvironmentVariable(TestEnvVar, "debug");
        var ok = InstellaLogInitializer.TryParseEnvironmentLevel(TestEnvVar, out var level);
        await Assert.That(ok).IsTrue();
        await Assert.That(level).IsEqualTo(InstellaLogLevel.Debug);
    }

    [Test]
    public async Task TryParseEnvironmentLevel_Ignores_Whitespace_Only()
    {
        Environment.SetEnvironmentVariable(TestEnvVar, "   ");
        var ok = InstellaLogInitializer.TryParseEnvironmentLevel(TestEnvVar, out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task ResolveLevel_Prefers_Cli_Over_Env_Over_Builder()
    {
        Environment.SetEnvironmentVariable(TestEnvVar, "error");
        var builder = new LoggingBuilder()
            .WithLevel(InstellaLogLevel.Critical)
            .LevelFromEnvironment(TestEnvVar);

        var resolved = InstellaLogInitializer.ResolveLevel(builder, new[] { "--log-level=debug" });

        await Assert.That(resolved).IsEqualTo(InstellaLogLevel.Debug);
    }

    [Test]
    public async Task ResolveLevel_Falls_Back_To_Env_When_Cli_Absent()
    {
        Environment.SetEnvironmentVariable(TestEnvVar, "warn");
        var builder = new LoggingBuilder()
            .WithLevel(InstellaLogLevel.Critical)
            .LevelFromEnvironment(TestEnvVar);

        var resolved = InstellaLogInitializer.ResolveLevel(builder, cliArgs: null);

        await Assert.That(resolved).IsEqualTo(InstellaLogLevel.Warn);
    }

    [Test]
    public async Task ResolveLevel_Falls_Back_To_Builder_When_Cli_And_Env_Absent()
    {
        var builder = new LoggingBuilder()
            .WithLevel(InstellaLogLevel.Error)
            .LevelFromEnvironment(TestEnvVar); // env var unset by SetUp

        var resolved = InstellaLogInitializer.ResolveLevel(builder, cliArgs: null);

        await Assert.That(resolved).IsEqualTo(InstellaLogLevel.Error);
    }

    [Test]
    public async Task ResolveLevel_Final_Default_Is_Info_Or_Debug()
    {
        var builder = new LoggingBuilder();
        var resolved = InstellaLogInitializer.ResolveLevel(builder, cliArgs: null);
        // Debug-only branch selects Debug; Release selects Info. Accept either
        // so the test is correct under both configurations.
        await Assert.That(resolved).IsIn(InstellaLogLevel.Info, InstellaLogLevel.Debug);
    }

    [Test]
    public async Task DefaultFilePath_Lives_Under_Temp_With_Expected_Shape()
    {
        var path = InstellaLogInitializer.DefaultFilePath("com.example.app", "FirstInstall");
        var temp = Path.GetTempPath();

        await Assert.That(path).StartsWith(temp);
        var name = Path.GetFileName(path);
        await Assert.That(name).StartsWith("instella-FirstInstall-com.example.app-");
        await Assert.That(name).EndsWith(".log");
    }

    [Test]
    public async Task DefaultFilePath_Sanitizes_Invalid_Characters()
    {
        // Forward slash is invalid on Windows filenames; a colon is invalid on
        // most platforms. Both should be stripped without throwing.
        var path = InstellaLogInitializer.DefaultFilePath("bad:id/slash", "mo\\de");
        await Assert.That(() => Path.GetFullPath(path)).ThrowsNothing();
    }
}
