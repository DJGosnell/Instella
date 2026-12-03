using Instella.Installer.Runtime.UI.Linux.Widgets;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI.Linux.Widgets;

/// <summary>
/// Exercises the pure-managed state-write helpers on
/// <see cref="GtkEventPump"/> without calling into libgtk. The
/// <c>Wire</c> path that actually connects GTK signals is covered by
/// integration tests on Linux CI only.
/// </summary>
public sealed class GtkEventPumpTests
{
    [Test]
    public async Task WriteCheckBox_writesBoolToState()
    {
        var state = new PageState();
        var pump = new GtkEventPump(state);
        var widget = new CheckBox("Accept") { Id = "accept" };
        var instance = new GtkWidgetInstance(widget, primaryWidget: 0, rootWidget: 0);

        pump.WriteCheckBox(instance, isActive: true);
        await Assert.That(state.Bool("accept")).IsTrue();

        pump.WriteCheckBox(instance, isActive: false);
        await Assert.That(state.Bool("accept")).IsFalse();
    }

    [Test]
    public async Task WriteCheckBox_onWidgetWithoutId_isNoOp()
    {
        var state = new PageState();
        var pump = new GtkEventPump(state);
        var widget = new CheckBox("Accept"); // no Id
        var instance = new GtkWidgetInstance(widget, 0, 0);

        await Assert.That(() => pump.WriteCheckBox(instance, isActive: true)).ThrowsNothing();
        await Assert.That(state.Snapshot().Count).IsEqualTo(0);
    }

    [Test]
    public async Task WriteEntryText_writesStringToState_forTextInput()
    {
        var state = new PageState();
        var pump = new GtkEventPump(state);
        var widget = new TextInput("Name") { Id = "name" };
        var instance = new GtkWidgetInstance(widget, 0, 0);

        pump.WriteEntryText(instance, "Bob");
        await Assert.That(state.Text("name")).IsEqualTo("Bob");
    }

    [Test]
    public async Task WriteEntryText_writesToState_forFolderPicker()
    {
        var state = new PageState();
        var pump = new GtkEventPump(state);
        var widget = new FolderPicker("Install to") { Id = "path" };
        var instance = new GtkWidgetInstance(widget, 0, 0);

        pump.WriteEntryText(instance, "/opt/app");
        await Assert.That(state.Text("path")).IsEqualTo("/opt/app");
    }

    [Test]
    public async Task WriteDropdownSelection_writesSelectedOption()
    {
        var state = new PageState();
        var pump = new GtkEventPump(state);
        var widget = new Dropdown("Lang", new[] { "en", "fr", "de" }) { Id = "lang" };
        var instance = new GtkWidgetInstance(widget, 0, 0);

        pump.WriteDropdownSelection(instance, selectedIndex: 2);
        await Assert.That(state.Text("lang")).IsEqualTo("de");
    }

    [Test]
    public async Task WriteDropdownSelection_outOfRange_writesNull()
    {
        var state = new PageState();
        var pump = new GtkEventPump(state);
        var widget = new Dropdown("Lang", new[] { "en" }) { Id = "lang" };
        var instance = new GtkWidgetInstance(widget, 0, 0);

        pump.WriteDropdownSelection(instance, selectedIndex: -1);
        // Per PageState contract: stored null is observable via TryGet<T>
        // for reference/nullable T — the key is present, the value is null.
        await Assert.That(state.TryGet<string>("lang", out var value)).IsTrue();
        await Assert.That(value).IsNull();
    }

    [Test]
    public async Task WriteRadioSelection_writesOptionValue()
    {
        var state = new PageState();
        var pump = new GtkEventPump(state);
        var widget = new RadioGroup("Flavour",
            new[] { new RadioOption("a", "A"), new RadioOption("b", "B") }) { Id = "flavour" };
        var bindings = new[] { new GtkRadioBinding(0, "a"), new GtkRadioBinding(0, "b") };
        var instance = new GtkWidgetInstance(widget, 0, 0, radioOptions: bindings);

        pump.WriteRadioSelection(instance, optionIndex: 1);
        await Assert.That(state.Text("flavour")).IsEqualTo("b");
    }

    [Test]
    public async Task WriteRadioSelection_outOfRange_isNoOp()
    {
        var state = new PageState();
        var pump = new GtkEventPump(state);
        var widget = new RadioGroup("X", new[] { new RadioOption("a", "A") }) { Id = "x" };
        var bindings = new[] { new GtkRadioBinding(0, "a") };
        var instance = new GtkWidgetInstance(widget, 0, 0, radioOptions: bindings);

        await Assert.That(() => pump.WriteRadioSelection(instance, optionIndex: 99)).ThrowsNothing();
        // State should remain as whatever the default was (unset here).
        await Assert.That(state.TryGet<string>("x", out _)).IsFalse();
    }

    [Test]
    public async Task RaiseBrowseRequested_invokesSubscribers()
    {
        var state = new PageState();
        var pump = new GtkEventPump(state);
        var widget = new FolderPicker("Install") { Id = "path" };
        var instance = new GtkWidgetInstance(widget, 0, 0);

        GtkWidgetInstance? raised = null;
        pump.BrowseRequested += inst => raised = inst;
        pump.RaiseBrowseRequested(instance);

        await Assert.That(raised).IsSameReferenceAs(instance);
    }
}
