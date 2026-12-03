using System;
using System.Runtime.Versioning;
using Instella.Installer.Runtime.UI.MacOS.Widgets;
using Instella.Installer.Runtime.UI.Widgets;
using TUnit.Core.Enums;

namespace Instella.Installer.Runtime.Tests.UI.MacOS.Widgets;

[RunOn(OS.MacOs)]
public sealed class NSImageLoaderTests
{
    // Same tiny 1x1 PNG used by other loader tests.
    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    [Before(Test)]
    public void SetUp()
    {
        if (!OperatingSystem.IsMacOS()) Skip.Test("macOS-only tests.");
    }

    [SupportedOSPlatform("macos")]
    [Test]
    public async Task Load_fromBytes_returnsNonZeroImage()
    {
        var bytes = Convert.FromBase64String(TinyPngBase64);
        var image = NSImageLoader.Load(ImageSource.FromBytes(bytes));

        await Assert.That(image).IsNotEqualTo((nint)0);
        Instella.Installer.Runtime.UI.MacOS.NS.Release(image);
    }

    [SupportedOSPlatform("macos")]
    [Test]
    public async Task Load_fromEmptyBytes_returnsZero()
    {
        await Assert.That(NSImageLoader.Load(ImageSource.FromBytes(Array.Empty<byte>()))).IsEqualTo((nint)0);
    }

    [SupportedOSPlatform("macos")]
    [Test]
    public async Task Load_fromMissingFile_returnsZero()
    {
        await Assert.That(NSImageLoader.Load(ImageSource.FromFile("/tmp/instella-nonexistent.png"))).IsEqualTo((nint)0);
    }
}
