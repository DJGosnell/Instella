using Instella.Installer.Runtime.UI.MacOS.Widgets;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI.MacOS.Widgets;

/// <summary>
/// Exercises the pure-managed state-write helpers on
/// <see cref="CocoaEventPump"/> without calling into AppKit. The
/// target/action wiring and ObjC-runtime class registration are
/// covered on Apple CI only.
/// </summary>
public sealed class CocoaEventPumpTests
{
    [Test]
    public async Task WriteCheckBox_writesBoolToState()
    {
        var state = new PageState();
        var pump = new CocoaEventPump(state);
        var widget = new CheckBox("Accept") { Id = "accept" };
        var instance = new CocoaWidgetInstance(widget, primaryView: 0, rootView: 0);

        pump.WriteCheckBox(instance, isChecked: true);
        await Assert.That(state.Bool("accept")).IsTrue();
    }

    [Test]
    public async Task WriteEditText_writesTextForTextInput()
    {
        var state = new PageState();
        var pump = new CocoaEventPump(state);
        var widget = new TextInput("Name") { Id = "name" };
        var instance = new CocoaWidgetInstance(widget, 0, 0);

        pump.WriteEditText(instance, "Ada");
        await Assert.That(state.Text("name")).IsEqualTo("Ada");
    }

    [Test]
    public async Task WriteEditText_writesTextForFolderPicker()
    {
        var state = new PageState();
        var pump = new CocoaEventPump(state);
        var widget = new FolderPicker("Install to") { Id = "path" };
        var instance = new CocoaWidgetInstance(widget, 0, 0);

        pump.WriteEditText(instance, "/Applications");
        await Assert.That(state.Text("path")).IsEqualTo("/Applications");
    }

    [Test]
    public async Task WriteDropdownSelection_writesSelectedOption()
    {
        var state = new PageState();
        var pump = new CocoaEventPump(state);
        var widget = new Dropdown("Lang", new[] { "en", "fr", "de" }) { Id = "lang" };
        var instance = new CocoaWidgetInstance(widget, 0, 0);

        pump.WriteDropdownSelection(instance, selectedIndex: 2);
        await Assert.That(state.Text("lang")).IsEqualTo("de");
    }

    [Test]
    public async Task WriteDropdownSelection_outOfRange_writesNull()
    {
        var state = new PageState();
        var pump = new CocoaEventPump(state);
        var widget = new Dropdown("Lang", new[] { "en" }) { Id = "lang" };
        var instance = new CocoaWidgetInstance(widget, 0, 0);

        pump.WriteDropdownSelection(instance, -1);
        await Assert.That(state.TryGet<string>("lang", out var value)).IsTrue();
        await Assert.That(value).IsNull();
    }

    [Test]
    public async Task WriteRadioSelection_writesOptionValue()
    {
        var state = new PageState();
        var pump = new CocoaEventPump(state);
        var widget = new RadioGroup("Pick",
            new[] { new RadioOption("a", "A"), new RadioOption("b", "B") }) { Id = "pick" };
        var bindings = new[] { new CocoaRadioBinding(0, "a"), new CocoaRadioBinding(0, "b") };
        var instance = new CocoaWidgetInstance(widget, 0, 0, radioOptions: bindings);

        pump.WriteRadioSelection(instance, optionIndex: 1);
        await Assert.That(state.Text("pick")).IsEqualTo("b");
    }

    [Test]
    public async Task RaiseBrowseRequested_invokesSubscribers()
    {
        var state = new PageState();
        var pump = new CocoaEventPump(state);
        var widget = new FolderPicker("P") { Id = "p" };
        var instance = new CocoaWidgetInstance(widget, 0, 0);

        CocoaWidgetInstance? raised = null;
        pump.BrowseRequested += inst => raised = inst;
        pump.RaiseBrowseRequested(instance);

        await Assert.That(raised).IsSameReferenceAs(instance);
    }

    [Test]
    public async Task UnregisterControl_isSafeForZeroPointer()
    {
        var pump = new CocoaEventPump(new PageState());
        await Assert.That(() => pump.UnregisterControl(0)).ThrowsNothing();
    }
}
