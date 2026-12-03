using System;
using System.Runtime.InteropServices;
using Instella.Installer.Runtime.UI.Linux.Widgets;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI.Linux.Widgets;

/// <summary>
/// Exercises <see cref="GtkWidgetInstance"/> lifecycle without
/// calling into libgtk. Signal-handler disconnects swallow
/// <see cref="DllNotFoundException"/> on non-Linux hosts so Dispose
/// is safe anywhere; that contract is what matters for portability
/// of the tests.
/// </summary>
public sealed class GtkWidgetInstanceTests
{
    [Test]
    public async Task Dispose_clearsSignalHandleList()
    {
        var widget = new CheckBox("Accept") { Id = "acc" };
        var instance = new GtkWidgetInstance(widget, primaryWidget: 0, rootWidget: 0);

        instance.SignalHandles.Add(GCHandle.Alloc("context-1"));
        instance.SignalHandles.Add(GCHandle.Alloc("context-2"));
        await Assert.That(instance.SignalHandles.Count).IsEqualTo(2);

        instance.Dispose();

        // GCHandle is a struct; freeing a copy doesn't zero the original's
        // internal field, so a direct IsAllocated check on the test's
        // handle reference is unreliable. What we can verify is that
        // Dispose iterated the list and cleared it — the Free() calls on
        // the struct copies do invalidate the underlying GC slots.
        await Assert.That(instance.SignalHandles.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Dispose_isIdempotent()
    {
        var widget = new Heading("Hi");
        var instance = new GtkWidgetInstance(widget, primaryWidget: 0, rootWidget: 0);

        instance.Dispose();
        await Assert.That(() => instance.Dispose()).ThrowsNothing();
    }

    [Test]
    public async Task Properties_exposeConstructorArgs()
    {
        var widget = new TextInput("Name");
        var bindings = new[] { new GtkRadioBinding(42, "a") };
        var instance = new GtkWidgetInstance(
            widget,
            primaryWidget: 10,
            rootWidget: 20,
            browseButtonWidget: 30,
            radioOptions: bindings,
            pixbuf: 40);

        await Assert.That(instance.Widget).IsSameReferenceAs(widget);
        await Assert.That(instance.PrimaryWidget).IsEqualTo((nint)10);
        await Assert.That(instance.RootWidget).IsEqualTo((nint)20);
        await Assert.That(instance.BrowseButtonWidget).IsEqualTo((nint)30);
        await Assert.That(instance.RadioOptions).IsEquivalentTo(bindings);
        await Assert.That(instance.Pixbuf).IsEqualTo((nint)40);

        // Clean up without expecting the pointers to be real.
        instance.Dispose();
    }

    [Test]
    public async Task Default_radioOptions_isEmpty()
    {
        var widget = new Paragraph("Body");
        var instance = new GtkWidgetInstance(widget, 0, 0);

        await Assert.That(instance.RadioOptions.Count).IsEqualTo(0);
        await Assert.That(instance.BrowseButtonWidget).IsEqualTo((nint)0);
        await Assert.That(instance.Pixbuf).IsEqualTo((nint)0);
    }
}
