using Instella.Core.Logging;

namespace Instella.Installer.Testing.Tests;

public class RecordingSinkTests
{
    [Test]
    public async Task Write_captures_entries_in_order()
    {
        var sink = new RecordingSink();
        sink.Write(new InstellaLogEntry(DateTimeOffset.UtcNow, InstellaLogLevel.Info, "cat", "first", null));
        sink.Write(new InstellaLogEntry(DateTimeOffset.UtcNow, InstellaLogLevel.Warn, "cat", "second", null));

        await Assert.That(sink.Entries.Count).IsEqualTo(2);
        await Assert.That(sink.Entries[0].Message).IsEqualTo("first");
        await Assert.That(sink.Entries[1].Level).IsEqualTo(InstellaLogLevel.Warn);
    }

    [Test]
    public async Task Clear_drops_entries()
    {
        var sink = new RecordingSink();
        sink.Write(new InstellaLogEntry(DateTimeOffset.UtcNow, InstellaLogLevel.Info, "cat", "msg", null));
        sink.Clear();
        await Assert.That(sink.Entries.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AtOrAbove_filters_by_level()
    {
        var sink = new RecordingSink();
        sink.Write(new InstellaLogEntry(DateTimeOffset.UtcNow, InstellaLogLevel.Debug, "cat", "d", null));
        sink.Write(new InstellaLogEntry(DateTimeOffset.UtcNow, InstellaLogLevel.Info, "cat", "i", null));
        sink.Write(new InstellaLogEntry(DateTimeOffset.UtcNow, InstellaLogLevel.Error, "cat", "e", null));

        var warnPlus = sink.AtOrAbove(InstellaLogLevel.Warn);
        await Assert.That(warnPlus.Count).IsEqualTo(1);
        await Assert.That(warnPlus[0].Level).IsEqualTo(InstellaLogLevel.Error);
    }

    [Test]
    public async Task FlushAsync_is_a_noop_that_completes()
    {
        var sink = new RecordingSink();
        await sink.FlushAsync(default);
    }
}
