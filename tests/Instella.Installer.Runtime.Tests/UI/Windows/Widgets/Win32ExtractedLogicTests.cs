using System.Linq;
using Instella.Installer.Runtime.UI.Windows;
using Instella.Installer.Runtime.UI.Windows.Widgets;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.UI.Windows.Widgets;

/// <summary>
/// Covers the pure helpers extracted from the
/// native Win32 widget host so the accelerator-entry mapping and the progress
/// clamp/scale are verified without a live window. The remaining native surface
/// (message loop, DPI rebuild, icon extraction) stays integration-tested.
/// </summary>
public sealed class Win32ExtractedLogicTests
{
    [Test]
    public async Task BuildAcceleratorEntries_fourAltMnemonics_finishSharesContinue()
    {
        var accels = Win32WidgetHost.BuildAcceleratorEntries();

        await Assert.That(accels).Count().IsEqualTo(4);

        var expectedVirt = (byte)(FVIRT.VIRTKEY | FVIRT.ALT);
        await Assert.That(accels.Select(a => a.fVirt)).All(v => v == expectedVirt);

        // Alt+C / Alt+B / Alt+N / Alt+F in order.
        await Assert.That(accels.Select(a => a.key).ToArray()).IsEquivalentTo(new ushort[] { VK.C, VK.B, VK.N, VK.F }, CollectionOrdering.Matching);

        // Finish (Alt+F) routes to the same control id as Continue (Alt+N).
        await Assert.That(accels[3].cmd).IsEqualTo(accels[2].cmd);
        // Cancel / Back / Continue are three distinct control ids.
        await Assert.That(new[] { accels[0].cmd, accels[1].cmd, accels[2].cmd }.Distinct().Count()).IsEqualTo(3);
    }

    [Test]
    [Arguments(0.0, 0)]
    [Arguments(1.0, 1000)]
    [Arguments(0.5, 500)]
    [Arguments(0.25, 250)]
    [Arguments(-0.3, 0)]
    [Arguments(2.0, 1000)]
    public async Task ProgressBarPosition_clampsAndScales(double fraction, int expected)
    {
        await Assert.That(Win32PagePanel.ProgressBarPosition(fraction)).IsEqualTo(expected);
    }
}
