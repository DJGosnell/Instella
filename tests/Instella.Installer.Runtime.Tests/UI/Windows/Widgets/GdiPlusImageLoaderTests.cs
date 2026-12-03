using System;
using System.Runtime.Versioning;
using System.Threading;
using Instella.Installer.Runtime.UI.Widgets;
using Instella.Installer.Runtime.UI.Windows.Widgets;
using TUnit.Core.Enums;
using TUnit.Core.Executors;

namespace Instella.Installer.Runtime.Tests.UI.Windows.Widgets;

[STAThreadExecutor]
[RunOn(OS.Windows)]
[SupportedOSPlatform("windows")]
public sealed class GdiPlusImageLoaderTests
{
    // Tiny valid 1x1 RGBA PNG — the smallest we can hand to GDI+ without
    // fighting a codec. Hard-coded (not a fixture file) so tests don't
    // depend on filesystem content. 70 bytes.
    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    [Before(Test)]
    public void SetUp()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Windows-only tests.");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Load_fromBytes_producesBitmapWithExpectedDimensions()
    {
        var bytes = Convert.FromBase64String(TinyPngBase64);
        using var bitmap = GdiPlusImageLoader.Load(ImageSource.FromBytes(bytes));

        await Assert.That(bitmap).IsNotNull();
        await Assert.That(bitmap!.Width).IsEqualTo(1);
        await Assert.That(bitmap.Height).IsEqualTo(1);
        await Assert.That(bitmap.Handle).IsNotEqualTo((nint)0);
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Load_fromEmptyBytes_returnsNull()
    {
        using var bitmap = GdiPlusImageLoader.Load(ImageSource.FromBytes(Array.Empty<byte>()));
        await Assert.That(bitmap).IsNull();
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Load_fromGarbageBytes_returnsNull()
    {
        using var bitmap = GdiPlusImageLoader.Load(ImageSource.FromBytes(new byte[] { 1, 2, 3, 4 }));
        await Assert.That(bitmap).IsNull();
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Load_fromMissingFile_returnsNull()
    {
        using var bitmap = GdiPlusImageLoader.Load(ImageSource.FromFile(@"C:\nonexistent\instella-test.png"));
        await Assert.That(bitmap).IsNull();
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Load_concurrentCalls_succeed()
    {
        // Exercises the refcounted GDI+ startup/shutdown path. If the
        // ref-count was off, one loader would tear down the library
        // underneath another; both should succeed.
        var bytes = Convert.FromBase64String(TinyPngBase64);
        Win32Bitmap? a = null, b = null;
        Exception? failure = null;
        var t1 = new Thread(() => { try { a = GdiPlusImageLoader.Load(ImageSource.FromBytes(bytes)); } catch (Exception ex) { failure = ex; } });
        var t2 = new Thread(() => { try { b = GdiPlusImageLoader.Load(ImageSource.FromBytes(bytes)); } catch (Exception ex) { failure = ex; } });
        t1.SetApartmentState(ApartmentState.STA);
        t2.SetApartmentState(ApartmentState.STA);
        t1.Start(); t2.Start();
        t1.Join(); t2.Join();

        await Assert.That(failure).IsNull();
        await Assert.That(a).IsNotNull();
        await Assert.That(b).IsNotNull();
        a?.Dispose();
        b?.Dispose();
    }
}
