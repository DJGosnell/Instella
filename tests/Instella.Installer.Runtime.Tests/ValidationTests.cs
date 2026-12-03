using Instella.Core.Manifest;
using Instella.Installer.Runtime.Core;

namespace Instella.Installer.Runtime.Tests;

public sealed class ValidationTests
{
    [Test]
    public async Task Manifest_Validate_ValidManifest_DoesNotThrow()
    {
        var manifest = new InstellaManifest
        {
            AppName = "TestApp",
            AppId = "com.test.app",
            Version = new Version(1, 0, 0),
            ServerUrl = "https://example.com"
        };

        await Assert.That(() => manifest.Validate()).ThrowsNothing();
    }

    [Test]
    public async Task Manifest_Validate_EmptyAppName_Throws()
    {
        var manifest = new InstellaManifest
        {
            AppName = "",
            AppId = "com.test.app",
            Version = new Version(1, 0, 0),
            ServerUrl = "https://example.com"
        };

        var ex = Assert.ThrowsExactly<InvalidManifestException>(() => manifest.Validate());
        await Assert.That(ex!.FieldName).IsEqualTo("AppName");
    }

    [Test]
    public async Task Manifest_Validate_WhitespaceAppId_Throws()
    {
        var manifest = new InstellaManifest
        {
            AppName = "TestApp",
            AppId = "   ",
            Version = new Version(1, 0, 0),
            ServerUrl = "https://example.com"
        };

        var ex = Assert.ThrowsExactly<InvalidManifestException>(() => manifest.Validate());
        await Assert.That(ex!.FieldName).IsEqualTo("AppId");
    }

    [Test]
    public async Task Manifest_Validate_EmptyServerUrl_Throws()
    {
        var manifest = new InstellaManifest
        {
            AppName = "TestApp",
            AppId = "com.test.app",
            Version = new Version(1, 0, 0),
            ServerUrl = ""
        };

        var ex = Assert.ThrowsExactly<InvalidManifestException>(() => manifest.Validate());
        await Assert.That(ex!.FieldName).IsEqualTo("ServerUrl");
    }

    [Test]
    public void BoundedStream_NonSeekableInner_ThrowsArgumentException()
    {
        using var nonSeekable = new NonSeekableStream();
        Assert.ThrowsExactly<ArgumentException>(() =>
            new EmbeddedResources.BoundedStream(nonSeekable, 100, ownsStream: false));
    }

    [Test]
    public async Task BoundedStream_SeekableInner_Succeeds()
    {
        using var seekable = new MemoryStream(new byte[100]);
        using var bounded = new EmbeddedResources.BoundedStream(seekable, 50, ownsStream: false);
        await Assert.That(bounded.Length).IsEqualTo(50);
        await Assert.That(bounded.CanSeek).IsTrue();
    }

    private sealed class NonSeekableStream : MemoryStream
    {
        public override bool CanSeek => false;
    }
}
