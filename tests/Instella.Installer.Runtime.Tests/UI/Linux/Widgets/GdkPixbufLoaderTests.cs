using System;
using System.Runtime.Versioning;
using Instella.Installer.Runtime.UI.Linux.Widgets;
using Instella.Installer.Runtime.UI.Widgets;
using TUnit.Core.Enums;

namespace Instella.Installer.Runtime.Tests.UI.Linux.Widgets;

[RunOn(OS.Linux)]
public sealed class GdkPixbufLoaderTests
{
    // Same tiny 1x1 PNG used by the Win32 image loader tests.
    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    [Before(Test)]
    public void SetUp()
    {
        if (!OperatingSystem.IsLinux()) Skip.Test("Linux-only tests.");
    }

    [SupportedOSPlatform("linux")]
    [Test]
    public async Task Load_fromBytes_returnsNonZeroPixbuf()
    {
        var bytes = Convert.FromBase64String(TinyPngBase64);
        var pixbuf = GdkPixbufLoader.Load(ImageSource.FromBytes(bytes));

        await Assert.That(pixbuf).IsNotEqualTo((nint)0);

        // Width/height are 1 for the sample.
        await Assert.That(Instella.Installer.Runtime.UI.Linux.Gtk.gdk_pixbuf_get_width(pixbuf)).IsEqualTo(1);
        await Assert.That(Instella.Installer.Runtime.UI.Linux.Gtk.gdk_pixbuf_get_height(pixbuf)).IsEqualTo(1);

        // Release the pixbuf ref that Load handed us.
        Instella.Installer.Runtime.UI.Linux.Gtk.g_object_unref(pixbuf);
    }

    [SupportedOSPlatform("linux")]
    [Test]
    public async Task Load_fromEmptyBytes_returnsZero()
    {
        await Assert.That(GdkPixbufLoader.Load(ImageSource.FromBytes(Array.Empty<byte>()))).IsEqualTo((nint)0);
    }

    [SupportedOSPlatform("linux")]
    [Test]
    public async Task Load_fromMissingFile_returnsZero()
    {
        await Assert.That(GdkPixbufLoader.Load(ImageSource.FromFile("/tmp/instella-nonexistent.png"))).IsEqualTo((nint)0);
    }
}
