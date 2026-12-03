using System;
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
public sealed class Win32EventPumpTests
{
    [Before(Test)]
    public void SetUp()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Windows-only tests.");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task HandleCommand_checkBoxClicked_writesBoolToState()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new CheckBox("Accept", Default: false) { Id = "accept" };
        var state = new PageState();
        using var instance = factory.Create(widget, new Win32LayoutSlot(widget, 0, 0, 200, 22), state);

        // Programmatically check the box, then drive BN_CLICKED.
        Win32.SendMessageW(instance.PrimaryHwnd, BM.SETCHECK, (nuint)BST.CHECKED, 0);

        var bindings = new System.Collections.Generic.Dictionary<int, Win32ControlBinding>
        {
            [instance.PrimaryControlId] = new(instance, Win32ControlRole.Primary),
        };
        var pump = new Win32EventPump(bindings, state);

        var wParam = MakeCommandWParam(instance.PrimaryControlId, BN.CLICKED);
        await Assert.That(pump.HandleCommand(wParam, instance.PrimaryHwnd)).IsTrue();
        await Assert.That(state.Bool("accept")).IsTrue();
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task HandleCommand_editChange_writesTextToState()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new TextInput("Name") { Id = "name" };
        var state = new PageState();
        using var instance = factory.Create(widget, new Win32LayoutSlot(widget, 0, 0, 200, 48), state);

        Win32.SetWindowTextW(instance.PrimaryHwnd, "Bob");

        var bindings = new System.Collections.Generic.Dictionary<int, Win32ControlBinding>
        {
            [instance.PrimaryControlId] = new(instance, Win32ControlRole.Primary),
        };
        var pump = new Win32EventPump(bindings, state);

        var wParam = MakeCommandWParam(instance.PrimaryControlId, EN.CHANGE);
        await Assert.That(pump.HandleCommand(wParam, instance.PrimaryHwnd)).IsTrue();
        await Assert.That(state.Text("name")).IsEqualTo("Bob");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task HandleCommand_dropdownSelectionChange_writesOptionText()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new Dropdown("Lang", new[] { "en", "fr", "de" }) { Id = "lang" };
        var state = new PageState();
        using var instance = factory.Create(widget, new Win32LayoutSlot(widget, 0, 0, 200, 48), state);

        Win32.SendMessageW(instance.PrimaryHwnd, CB.SETCURSEL, 2, 0);

        var bindings = new System.Collections.Generic.Dictionary<int, Win32ControlBinding>
        {
            [instance.PrimaryControlId] = new(instance, Win32ControlRole.Primary),
        };
        var pump = new Win32EventPump(bindings, state);

        var wParam = MakeCommandWParam(instance.PrimaryControlId, CBN.SELCHANGE);
        await Assert.That(pump.HandleCommand(wParam, instance.PrimaryHwnd)).IsTrue();
        await Assert.That(state.Text("lang")).IsEqualTo("de");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task HandleCommand_radioOptionClick_writesValueToState()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new RadioGroup("Flavour",
            new[] { new RadioOption("a", "A"), new RadioOption("b", "B") },
            Default: "a")
        { Id = "flavour" };
        var state = new PageState();
        using var instance = factory.Create(widget, new Win32LayoutSlot(widget, 0, 0, 300, 66), state);

        var bindings = new System.Collections.Generic.Dictionary<int, Win32ControlBinding>
        {
            [instance.PrimaryControlId] = new(instance, Win32ControlRole.Primary),
            [instance.RadioOptions[0].ControlId] = new(instance, Win32ControlRole.RadioOption, 0),
            [instance.RadioOptions[1].ControlId] = new(instance, Win32ControlRole.RadioOption, 1),
        };
        var pump = new Win32EventPump(bindings, state);

        var wParam = MakeCommandWParam(instance.RadioOptions[1].ControlId, BN.CLICKED);
        await Assert.That(pump.HandleCommand(wParam, instance.RadioOptions[1].Hwnd)).IsTrue();
        await Assert.That(state.Text("flavour")).IsEqualTo("b");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task HandleCommand_browseButton_raisesBrowseRequested()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new FolderPicker("Install to") { Id = "path" };
        var state = new PageState();
        using var instance = factory.Create(widget, new Win32LayoutSlot(widget, 0, 0, 400, 50), state);
        Skip.Unless(instance.BrowseButtonControlId is not null, "the folder picker has no browse button");

        var bindings = new System.Collections.Generic.Dictionary<int, Win32ControlBinding>
        {
            [instance.PrimaryControlId] = new(instance, Win32ControlRole.Primary),
            [instance.BrowseButtonControlId!.Value] = new(instance, Win32ControlRole.Browse),
        };
        var pump = new Win32EventPump(bindings, state);

        Win32WidgetInstance? raised = null;
        pump.BrowseRequested += inst => raised = inst;

        var wParam = MakeCommandWParam(instance.BrowseButtonControlId.Value, BN.CLICKED);
        await Assert.That(pump.HandleCommand(wParam, 0)).IsTrue();
        await Assert.That(raised).IsSameReferenceAs(instance);
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task HandleCommand_unknownControlId_returnsFalse()
    {
        var bindings = new System.Collections.Generic.Dictionary<int, Win32ControlBinding>();
        var pump = new Win32EventPump(bindings, new PageState());

        await Assert.That(pump.HandleCommand(MakeCommandWParam(99999, BN.CLICKED), 0)).IsFalse();
    }

    private static nuint MakeCommandWParam(int controlId, int notifCode)
        => (nuint)((notifCode << 16) | (controlId & 0xFFFF));
}
