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

/// <summary>
/// <see cref="PasswordInput"/> renders as a label and a Win32 EDIT with <c>ES_PASSWORD</c>, and
/// writes nothing to <see cref="PageState"/>.
/// </summary>
[STAThreadExecutor]
[RunOn(OS.Windows)]
[SupportedOSPlatform("windows")]
public sealed partial class Win32PasswordInputTests
{
    private const int GWL_STYLE = -16;
    private const uint ES_PASSWORD = 0x0020;

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowLong(nint hWnd, int index);

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Create_passwordInput_producesLabelAndMaskedEdit_AndLeavesPageStateEmpty()
    {
        using var testHost = Win32TestHost.OpenParent();
        var factory = new Win32WidgetFactory(testHost.Parent, testHost.HInstance, 0, 0);
        var widget = new PasswordInput("Password:") { Id = "pw" };
        var slot = new Win32LayoutSlot(widget, 0, 0, 300, 48);
        var state = new PageState();

        using var instance = factory.Create(widget, slot, state);

        await Assert.That(instance.AllHwnds.Count).IsEqualTo(2).Because("a label and an EDIT");
        var style = (uint)GetWindowLong(instance.PrimaryHwnd, GWL_STYLE);
        await Assert.That(style & ES_PASSWORD).IsEqualTo(ES_PASSWORD).Because("the EDIT masks what is typed");
        await Assert.That(state.Snapshot()).IsEmpty().Because("a password field writes nothing to PageState");
    }
}
