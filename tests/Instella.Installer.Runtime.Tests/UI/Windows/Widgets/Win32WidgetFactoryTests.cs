using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Instella.Installer.Runtime.UI.Widgets;
using Instella.Installer.Runtime.UI.Windows;
using Instella.Installer.Runtime.UI.Windows.Widgets;
using TUnit.Core.Enums;
using TUnit.Core.Executors;

namespace Instella.Installer.Runtime.Tests.UI.Windows.Widgets;

[STAThreadExecutor]
[RunOn(OS.Windows)]
[SupportedOSPlatform("windows")]
public sealed class Win32WidgetFactoryTests
{
    [Before(Test)]
    public void SetUp()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Windows-only tests.");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Create_heading_producesSingleStaticWithRightText()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var slot = new Win32LayoutSlot(new Heading("Hi there"), 0, 0, 200, 40);
        using var instance = factory.Create(slot.Widget, slot, new PageState());

        await Assert.That(instance.AllHwnds.Count).IsEqualTo(1);
        await Assert.That(instance.PrimaryHwnd).IsNotEqualTo((nint)0);
        await Assert.That(Win32.GetWindowText(instance.PrimaryHwnd)).IsEqualTo("Hi there");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Create_textInput_producesLabelAndEdit()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new TextInput("Name", Default: "Alice") { Id = "name" };
        var slot = new Win32LayoutSlot(widget, 0, 0, 300, 48);
        var state = new PageState();

        using var instance = factory.Create(widget, slot, state);

        await Assert.That(instance.AllHwnds.Count).IsEqualTo(2);
        await Assert.That(Win32.GetWindowText(instance.PrimaryHwnd)).IsEqualTo("Alice");
        await Assert.That(state.Text("name")).IsEqualTo("Alice");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Create_checkBox_writesDefaultToState()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new CheckBox("Accept", Default: true) { Id = "accept" };
        var slot = new Win32LayoutSlot(widget, 0, 0, 200, 22);
        var state = new PageState();

        using var instance = factory.Create(widget, slot, state);

        await Assert.That(state.Bool("accept")).IsTrue();
        var checkState = (int)Win32.SendMessageW(instance.PrimaryHwnd, BM.GETCHECK, 0, 0);
        await Assert.That(checkState).IsEqualTo(BST.CHECKED);
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Create_radioGroup_producesLabelPlusOptionButtons()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new RadioGroup(
            "Flavour",
            new[] { new RadioOption("a", "Vanilla"), new RadioOption("b", "Chocolate") },
            Default: "b")
        { Id = "flavour" };
        var slot = new Win32LayoutSlot(widget, 0, 0, 300, 66);
        var state = new PageState();

        using var instance = factory.Create(widget, slot, state);

        await Assert.That(instance.RadioOptions.Count).IsEqualTo(2);
        await Assert.That(instance.AllHwnds.Count).IsEqualTo(3); // label + 2 radios
        await Assert.That(state.Text("flavour")).IsEqualTo("b");

        // Second radio should be checked per default.
        var checkedState = (int)Win32.SendMessageW(instance.RadioOptions[1].Hwnd, BM.GETCHECK, 0, 0);
        await Assert.That(checkedState).IsEqualTo(BST.CHECKED);
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Create_dropdown_selectsDefaultOption()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new Dropdown("Lang", new[] { "en", "fr", "de" }, Default: "fr") { Id = "lang" };
        var slot = new Win32LayoutSlot(widget, 0, 0, 300, 48);
        var state = new PageState();

        using var instance = factory.Create(widget, slot, state);

        var selected = (int)Win32.SendMessageW(instance.PrimaryHwnd, CB.GETCURSEL, 0, 0);
        await Assert.That(selected).IsEqualTo(1);
        await Assert.That(state.Text("lang")).IsEqualTo("fr");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Create_folderPicker_allocatesBrowseButton()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new FolderPicker("Install to", Default: @"C:\App") { Id = "path" };
        var slot = new Win32LayoutSlot(widget, 0, 0, 400, 50);
        var state = new PageState();

        using var instance = factory.Create(widget, slot, state);

        await Assert.That(instance.BrowseButtonControlId).IsNotNull();
        await Assert.That(instance.AllHwnds.Count).IsEqualTo(3); // label + edit + browse
        await Assert.That(Win32.GetWindowText(instance.PrimaryHwnd)).IsEqualTo(@"C:\App");
        await Assert.That(state.Text("path")).IsEqualTo(@"C:\App");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Create_progress_producesProgressBar()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new Progress();
        var slot = new Win32LayoutSlot(widget, 0, 0, 300, 22);

        using var instance = factory.Create(widget, slot, new PageState());

        await Assert.That(instance.PrimaryHwnd).IsNotEqualTo((nint)0);
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Create_allocatesSequentialControlIds()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0, firstControlId: 2000);
        var heading = factory.Create(new Heading("A"), new Win32LayoutSlot(new Heading("A"), 0, 0, 100, 30), new PageState());
        var textInput = factory.Create(new TextInput("B"), new Win32LayoutSlot(new TextInput("B"), 0, 50, 100, 48), new PageState());

        try
        {
            await Assert.That(heading.PrimaryControlId).IsEqualTo(2000);
            // TextInput consumes two IDs (label at 2001, edit at 2002).
            await Assert.That(textInput.PrimaryControlId).IsEqualTo(2002);
            await Assert.That(factory.PeekNextControlId).IsEqualTo(2003);
        }
        finally
        {
            heading.Dispose();
            textInput.Dispose();
        }
    }
}
