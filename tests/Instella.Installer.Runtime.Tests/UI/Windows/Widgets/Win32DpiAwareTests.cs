using Instella.Installer.Runtime.UI.Windows.Widgets;

namespace Instella.Installer.Runtime.Tests.UI.Windows.Widgets;

public sealed class Win32DpiAwareTests
{
    [Test]
    public async Task EnsureProcessDpiAwareness_isIdempotent()
    {
        // First call may or may not succeed depending on platform; the
        // contract is "does not throw, callable multiple times".
        await Assert.That(() => Win32DpiAware.EnsureProcessDpiAwareness()).ThrowsNothing();
        await Assert.That(() => Win32DpiAware.EnsureProcessDpiAwareness()).ThrowsNothing();
    }

    [Test]
    public async Task Scale_roundTripsAtBaseDpi()
    {
        await Assert.That(Win32DpiAware.Scale(10, Win32DpiAware.BaseDpi)).IsEqualTo(10);
        await Assert.That(Win32DpiAware.Scale(40, Win32DpiAware.BaseDpi)).IsEqualTo(40);
    }

    [Test]
    public async Task Scale_negativeValues_stayNegative()
    {
        // Font heights in Win32 are passed as negative pixels. The scaler
        // preserves sign and clamps to -1 at worst.
        await Assert.That(Win32DpiAware.Scale(-13, 96)).IsEqualTo(-13);
        await Assert.That(Win32DpiAware.Scale(-13, 144)).IsEqualTo(-20);
    }

    [Test]
    public async Task GetDpiForWindowOrDefault_fallsBackToBase_forZeroHwnd()
    {
        var dpi = Win32DpiAware.GetDpiForWindowOrDefault(0);
        // 0 hwnd on non-Windows → BaseDpi. On Windows, GetDpiForWindow(0)
        // returns system DPI (1607+) or 0 (older) → BaseDpi fallback.
        // The only guarantee is "positive".
        await Assert.That(dpi).IsGreaterThan(0);
    }
}
