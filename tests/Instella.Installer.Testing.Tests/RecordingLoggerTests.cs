using Instella.Core.Logging;

namespace Instella.Installer.Testing.Tests;

public class RecordingLoggerTests
{
    [Test]
    public async Task Info_writes_entry_with_level_and_category()
    {
        var sink = new RecordingSink();
        var logger = new RecordingLogger(sink, "Instella.Test.Cat");

        logger.Info("hello");

        await Assert.That(sink.Entries.Count).IsEqualTo(1);
        await Assert.That(sink.Entries[0].Level).IsEqualTo(InstellaLogLevel.Info);
        await Assert.That(sink.Entries[0].Category).IsEqualTo("Instella.Test.Cat");
        await Assert.That(sink.Entries[0].Message).IsEqualTo("hello");
    }

    [Test]
    public async Task Error_carries_exception()
    {
        var sink = new RecordingSink();
        var logger = new RecordingLogger(sink);
        var ex = new InvalidOperationException("boom");

        logger.Error("failed", ex);

        await Assert.That(sink.Entries[0].Exception).IsEqualTo(ex);
    }

    [Test]
    public async Task Scope_prefixes_messages_with_bracket_segments()
    {
        var sink = new RecordingSink();
        var logger = new RecordingLogger(sink);

        using (logger.Scope("outer"))
        using (logger.Scope("inner"))
        {
            logger.Info("msg");
        }

        await Assert.That(sink.Entries[0].Message).IsEqualTo("[outer/inner] msg");
    }

    [Test]
    public async Task Scope_pop_restores_parent_prefix()
    {
        var sink = new RecordingSink();
        var logger = new RecordingLogger(sink);

        using (logger.Scope("outer"))
        {
            using (logger.Scope("inner"))
                logger.Info("nested");
            logger.Info("bare");
        }

        await Assert.That(sink.Entries[0].Message).IsEqualTo("[outer/inner] nested");
        await Assert.That(sink.Entries[1].Message).IsEqualTo("[outer] bare");
    }

    [Test]
    public async Task IsEnabled_always_true()
    {
        var logger = new RecordingLogger(new RecordingSink());
        await Assert.That(logger.IsEnabled(InstellaLogLevel.Trace)).IsTrue();
        await Assert.That(logger.IsEnabled(InstellaLogLevel.Critical)).IsTrue();
    }
}
