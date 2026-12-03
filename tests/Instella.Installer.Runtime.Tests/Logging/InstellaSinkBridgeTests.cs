using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Logging;
using Instella.Installer.Runtime.Logging;
using Logsmith;

namespace Instella.Installer.Runtime.Tests.Logging;

/// <summary>
/// Exercises the DispatchInfo → InstellaLogEntry conversion in isolation,
/// without touching <c>LogManager</c>. Because <c>DispatchInfo</c> is
/// Logsmith-internal (emitted as internal-to-this-assembly in Standalone
/// mode), these tests compile only with InternalsVisibleTo.
/// </summary>
public class InstellaSinkBridgeTests
{
    [Test]
    public async Task Write_Maps_Level_And_Category_And_Message()
    {
        var sink = new CapturingSink();
        var bridge = new InstellaSinkBridge(sink);

        var info = new DispatchInfo
        {
            Level = LogLevel.Warning,
            Category = "Instella.User.step:extract",
            TimestampTicks = new DateTime(2026, 4, 17, 12, 0, 0, DateTimeKind.Utc).Ticks,
            Utf8Message = "hello world"u8,
        };

        bridge.Write(in info);

        await Assert.That(sink.Entries).Count().IsEqualTo(1);
        var e = sink.Entries[0];
        await Assert.That(e.Level).IsEqualTo(InstellaLogLevel.Warn);
        await Assert.That(e.Category).IsEqualTo("Instella.User.step:extract");
        await Assert.That(e.Message).IsEqualTo("hello world");
        await Assert.That(e.Timestamp.UtcDateTime).IsEqualTo(new DateTime(2026, 4, 17, 12, 0, 0, DateTimeKind.Utc));
        await Assert.That(e.Exception).IsNull();
    }

    [Test]
    public async Task Write_Propagates_Exception()
    {
        var sink = new CapturingSink();
        var bridge = new InstellaSinkBridge(sink);
        var boom = new InvalidOperationException("boom");

        var info = new DispatchInfo
        {
            Level = LogLevel.Error,
            Category = "Instella.User",
            Utf8Message = "failed"u8,
            Exception = boom,
        };

        bridge.Write(in info);

        await Assert.That(sink.Entries[0].Exception).IsSameReferenceAs(boom);
    }

    [Test]
    public async Task Write_Handles_Empty_Utf8_Message()
    {
        var sink = new CapturingSink();
        var bridge = new InstellaSinkBridge(sink);

        var info = new DispatchInfo
        {
            Level = LogLevel.Information,
            Category = "Instella",
            Utf8Message = default,
        };

        bridge.Write(in info);

        await Assert.That(sink.Entries[0].Message).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task IsEnabled_Respects_Minimum_Level()
    {
        var sink = new CapturingSink();
        var bridge = new InstellaSinkBridge(sink, InstellaLogLevel.Warn);

        await Assert.That(bridge.IsEnabled(LogLevel.Trace)).IsFalse();
        await Assert.That(bridge.IsEnabled(LogLevel.Debug)).IsFalse();
        await Assert.That(bridge.IsEnabled(LogLevel.Information)).IsFalse();
        await Assert.That(bridge.IsEnabled(LogLevel.Warning)).IsTrue();
        await Assert.That(bridge.IsEnabled(LogLevel.Error)).IsTrue();
        await Assert.That(bridge.IsEnabled(LogLevel.Critical)).IsTrue();
    }

    [Test]
    public void Constructor_Rejects_Null_Sink()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new InstellaSinkBridge(null!));
    }

    private sealed class CapturingSink : IInstellaLogSink
    {
        public List<InstellaLogEntry> Entries { get; } = new();
        public void Write(in InstellaLogEntry entry) => Entries.Add(entry);
        public ValueTask FlushAsync(CancellationToken cancellationToken) => default;
    }
}
