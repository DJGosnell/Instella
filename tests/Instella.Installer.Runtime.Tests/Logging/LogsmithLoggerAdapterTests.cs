using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Logging;
using Instella.Installer.Runtime.Logging;

namespace Instella.Installer.Runtime.Tests.Logging;

/// <summary>
/// End-to-end test of <see cref="LogsmithLoggerAdapter"/> against a real
/// initialized Logsmith pipeline. <c>LogManager</c> is process-global, so the
/// class is kept out of parallel runs and owns initialization / teardown.
/// </summary>
[NotInParallel("Statics")]
public class LogsmithLoggerAdapterTests
{
    private static CapturingSink _sink = null!;
    private static LogsmithLoggerAdapter _adapter = null!;

    [Before(Class)]
    public static void ClassSetUp()
    {
        _sink = new CapturingSink();
        var builder = new LoggingBuilder()
            .WithLevel(InstellaLogLevel.Trace)
            .NoFile()
            .DisableEnvironmentLevel()
            .AddSink(_sink);
        InstellaLogInitializer.Initialize(builder, cliArgs: null, appId: "test.app", modeName: "Unit");
        _adapter = new LogsmithLoggerAdapter();
    }

    [After(Class)]
    public static async Task ClassTearDown()
    {
        await InstellaLogInitializer.ShutdownAsync();
    }

    [Before(Test)]
    public void ResetSink() => _sink.Clear();

    [Test]
    public async Task Info_Emits_Entry_Under_User_Category()
    {
        _adapter.Info("hello");

        var match = await FindEntryEndingInMessage("hello");
        await Assert.That(match.Level).IsEqualTo(InstellaLogLevel.Info);
        await Assert.That(match.Category).StartsWith("Instella.User");
    }

    [Test]
    public async Task Error_With_Exception_Attaches_It()
    {
        var boom = new InvalidOperationException("nope");
        _adapter.Error("things fell apart", boom);

        var match = await FindEntryEndingInMessage("things fell apart");
        await Assert.That(match.Level).IsEqualTo(InstellaLogLevel.Error);
        await Assert.That(match.Exception).IsSameReferenceAs(boom);
    }

    [Test]
    public async Task Scope_Prefixes_Message_While_Active()
    {
        using (_adapter.Scope("extract"))
        {
            _adapter.Info("inside-scope");
        }
        _adapter.Info("outside-scope");

        var inside = await FindEntryEndingInMessage("[extract] inside-scope");
        var outside = await FindEntryEndingInMessage("outside-scope");

        await Assert.That(inside.Message).IsEqualTo("[extract] inside-scope");
        await Assert.That(outside.Message).IsEqualTo("outside-scope");
    }

    [Test]
    public async Task Nested_Scopes_Join_With_Slash_In_Order()
    {
        using (_adapter.Scope("step:extract"))
        using (_adapter.Scope("file:payload.zip"))
        {
            _adapter.Warn("slow read");
        }

        var match = await FindEntryEndingInMessage("[step:extract/file:payload.zip] slow read");
        await Assert.That(match.Level).IsEqualTo(InstellaLogLevel.Warn);
    }

    [Test]
    public async Task Scope_State_Is_Restored_After_Disposal()
    {
        _adapter.Info("pre");
        using (_adapter.Scope("inner"))
        {
            _adapter.Info("during");
        }
        _adapter.Info("post");

        await Assert.That((await FindEntryEndingInMessage("pre")).Message).IsEqualTo("pre");
        await Assert.That((await FindEntryEndingInMessage("[inner] during")).Message).IsEqualTo("[inner] during");
        await Assert.That((await FindEntryEndingInMessage("post")).Message).IsEqualTo("post");
    }

    [Test]
    public async Task IsEnabled_Honors_MinimumLevel_Set_At_Init()
    {
        // The class setup configured Trace; all levels must report enabled.
        await Assert.That(_adapter.IsEnabled(InstellaLogLevel.Trace)).IsTrue();
        await Assert.That(_adapter.IsEnabled(InstellaLogLevel.Critical)).IsTrue();
    }

    [Test]
    public void Scope_Rejects_Empty_Segment()
    {
        Assert.ThrowsExactly<ArgumentException>(() => _adapter.Scope(string.Empty));
    }

    private static async Task<InstellaLogEntry> FindEntryEndingInMessage(string message)
    {
        var entries = _sink.Snapshot();
        var match = entries.LastOrDefault(e => e.Message == message);
        await Assert.That(match.Message).IsEqualTo(message).Because($"no entry with message '{message}' in {entries.Count} captured entries");
        return match;
    }

    private sealed class CapturingSink : IInstellaLogSink
    {
        private readonly List<InstellaLogEntry> _entries = new();
        private readonly Lock _gate = new();

        public void Write(in InstellaLogEntry entry)
        {
            lock (_gate) _entries.Add(entry);
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken) => default;

        public void Clear()
        {
            lock (_gate) _entries.Clear();
        }

        public IReadOnlyList<InstellaLogEntry> Snapshot()
        {
            lock (_gate) return _entries.ToArray();
        }
    }
}
