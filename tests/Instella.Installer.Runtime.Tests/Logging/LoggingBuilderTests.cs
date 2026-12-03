using System;
using Instella.Core.Logging;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Logging;

/// <summary>
/// <see cref="LoggingBuilder"/> is a pure config object — no side effects, no
/// pipeline interaction — so these tests exercise its fluent surface directly.
/// </summary>
public class LoggingBuilderTests
{
    [Test]
    public async Task Default_State_Matches_Documented_Defaults()
    {
        var b = new LoggingBuilder();

        await Assert.That(b.Level).IsNull();
        await Assert.That(b.EnvironmentVariableName).IsEqualTo("INSTELLA_LOG_LEVEL");
        await Assert.That(b.FileEnabled).IsTrue();
        await Assert.That(b.FilePath).IsNull();
        await Assert.That(b.ConsoleEnabled).IsFalse();
        await Assert.That(b.InternalErrorHandler).IsNull();
        await Assert.That(b.Sinks).IsEmpty();
    }

    [Test]
    public async Task WithLevel_Stores_Explicit_Level()
    {
        var b = new LoggingBuilder().WithLevel(InstellaLogLevel.Warn);
        await Assert.That(b.Level).IsEqualTo(InstellaLogLevel.Warn);
    }

    [Test]
    public async Task LevelFromEnvironment_Sets_Custom_Variable_Name()
    {
        var b = new LoggingBuilder().LevelFromEnvironment("MY_APP_LOG");
        await Assert.That(b.EnvironmentVariableName).IsEqualTo("MY_APP_LOG");
    }

    [Test]
    public async Task DisableEnvironmentLevel_Nulls_Variable_Name()
    {
        var b = new LoggingBuilder().DisableEnvironmentLevel();
        await Assert.That(b.EnvironmentVariableName).IsNull();
    }

    [Test]
    public async Task File_Sets_Path_And_Keeps_File_Enabled()
    {
        var b = new LoggingBuilder().NoFile().File(@"C:\tmp\x.log");
        await Assert.That(b.FilePath).IsEqualTo(@"C:\tmp\x.log");
        await Assert.That(b.FileEnabled).IsTrue();
    }

    [Test]
    public async Task NoFile_Clears_Path_And_Disables()
    {
        var b = new LoggingBuilder().File(@"C:\tmp\x.log").NoFile();
        await Assert.That(b.FileEnabled).IsFalse();
        await Assert.That(b.FilePath).IsNull();
    }

    [Test]
    public async Task Console_Toggles_Flag()
    {
        var b = new LoggingBuilder().Console();
        await Assert.That(b.ConsoleEnabled).IsTrue();
        b.Console(false);
        await Assert.That(b.ConsoleEnabled).IsFalse();
    }

    [Test]
    public async Task AddSink_Accumulates_In_Order()
    {
        var s1 = new CapturingSink();
        var s2 = new CapturingSink();
        var b = new LoggingBuilder().AddSink(s1).AddSink(s2);
        await Assert.That(b.Sinks).IsEquivalentTo(new IInstellaLogSink[] { s1, s2 }, CollectionOrdering.Matching);
    }

    [Test]
    public void AddSink_Null_Throws()
    {
        var b = new LoggingBuilder();
        Assert.ThrowsExactly<ArgumentNullException>(() => b.AddSink(null!));
    }

    [Test]
    public async Task OnInternalError_Stores_Handler()
    {
        Action<Exception> handler = _ => { };
        var b = new LoggingBuilder().OnInternalError(handler);
        await Assert.That(b.InternalErrorHandler).IsSameReferenceAs(handler);
    }

    [Test]
    public void OnInternalError_Null_Throws()
    {
        var b = new LoggingBuilder();
        Assert.ThrowsExactly<ArgumentNullException>(() => b.OnInternalError(null!));
    }

    private sealed class CapturingSink : IInstellaLogSink
    {
        public void Write(in InstellaLogEntry entry) { }
        public System.Threading.Tasks.ValueTask FlushAsync(System.Threading.CancellationToken cancellationToken) => default;
    }
}
