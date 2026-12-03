using System;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI;

public sealed class PageStateTests
{
    [Test]
    public async Task Set_and_Get_roundTrip()
    {
        var state = new PageState();
        state.Set("name", "Alice");
        await Assert.That(state.Text("name")).IsEqualTo("Alice");
    }

    [Test]
    public async Task Bool_returnsStoredValue()
    {
        var state = new PageState();
        state.Set("accept", true);
        await Assert.That(state.Bool("accept")).IsTrue();
    }

    [Test]
    public async Task Bool_returnsDefault_whenMissing()
    {
        var state = new PageState();
        await Assert.That(state.Bool("missing", @default: true)).IsTrue();
    }

    [Test]
    public async Task Text_returnsDefault_whenMissing()
    {
        var state = new PageState();
        await Assert.That(state.Text("nope", "fallback")).IsEqualTo("fallback");
    }

    [Test]
    public async Task TryGet_returnsFalse_whenMissing()
    {
        var state = new PageState();
        await Assert.That(state.TryGet<int>("x", out var value)).IsFalse();
        await Assert.That(value).IsEqualTo(0);
    }

    [Test]
    public async Task TryGet_returnsFalse_whenTypeMismatch()
    {
        var state = new PageState();
        state.Set("x", "not-an-int");
        await Assert.That(state.TryGet<int>("x", out _)).IsFalse();
    }

    [Test]
    public async Task StateChanged_firesOnInitialSet()
    {
        var state = new PageState();
        var count = 0;
        state.StateChanged += () => count++;
        state.Set("a", 1);
        await Assert.That(count).IsEqualTo(1);
    }

    [Test]
    public async Task StateChanged_doesNotFire_whenValueUnchanged()
    {
        var state = new PageState();
        state.Set("a", 1);
        var count = 0;
        state.StateChanged += () => count++;
        state.Set("a", 1);
        await Assert.That(count).IsEqualTo(0);
    }

    [Test]
    public async Task StateChanged_firesOnDifferentValue()
    {
        var state = new PageState();
        state.Set("a", 1);
        var count = 0;
        state.StateChanged += () => count++;
        state.Set("a", 2);
        await Assert.That(count).IsEqualTo(1);
    }

    [Test]
    public async Task Clear_firesOnce_whenNonEmpty()
    {
        var state = new PageState();
        state.Set("a", 1);
        var count = 0;
        state.StateChanged += () => count++;
        state.Clear();
        await Assert.That(count).IsEqualTo(1);
        await Assert.That(state.Snapshot().Count).IsEqualTo(0);
    }

    [Test]
    public async Task Clear_doesNotFire_whenAlreadyEmpty()
    {
        var state = new PageState();
        var count = 0;
        state.StateChanged += () => count++;
        state.Clear();
        await Assert.That(count).IsEqualTo(0);
    }

    [Test]
    public void Reentry_fromHandler_throws()
    {
        var state = new PageState();
        state.StateChanged += () => state.Set("x", "from-handler");
        Assert.ThrowsExactly<InvalidOperationException>(() => state.Set("a", 1));
    }

    [Test]
    public async Task Snapshot_isIndependent_ofLaterMutation()
    {
        var state = new PageState();
        state.Set("a", 1);
        var snapshot = state.Snapshot();
        state.Set("a", 2);
        await Assert.That(snapshot["a"]).IsEqualTo(1);
    }

    [Test]
    public void Set_rejectsEmptyKey()
    {
        var state = new PageState();
        Assert.ThrowsExactly<ArgumentException>(() => state.Set("", 1));
    }

    [Test]
    public async Task NullValue_isValid()
    {
        var state = new PageState();
        state.Set("a", null);
        await Assert.That(state.Get<string?>("a", "x")).IsNull();
    }
}
