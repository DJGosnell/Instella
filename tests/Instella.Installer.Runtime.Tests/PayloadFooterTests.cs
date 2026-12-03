using Instella.Installer.Build.Tasks;
using Instella.Core.Internal;

namespace Instella.Installer.Runtime.Tests;

public sealed class PayloadFooterTests
{
    private string _tempDir = null!;

    [Before(Test)]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"instella-footer-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    [After(Test)]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Test]
    public async Task ReadFooter_RoundTrip_OfflinePayload()
    {
        var (exePath, manifestContent) = CreateOfflinePayload();

        using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var footer = PayloadFooterReader.ReadFooter(stream, stream.Length);

        await Assert.That(footer.IsValid).IsTrue();
        await Assert.That(footer.ManifestLength).IsEqualTo(System.Text.Encoding.UTF8.GetBytes(manifestContent).Length);
        await Assert.That(footer.ConfigLength).IsEqualTo(0);
        await Assert.That(footer.ArchiveLength).IsGreaterThan(0);
    }

    [Test]
    public async Task ReadFooter_RoundTrip_LitePayload()
    {
        var exePath = Path.Combine(_tempDir, "lite.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var configPath = Path.Combine(_tempDir, "instella.config");

        File.WriteAllBytes(exePath, new byte[64]);
        File.WriteAllText(manifestPath, """{"appName":"Test","appId":"com.test"}""");
        File.WriteAllText(configPath, """{"serverUrl":"https://example.com"}""");

        PayloadAppender.AppendLitePayload(exePath, manifestPath, configPath);

        using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var footer = PayloadFooterReader.ReadFooter(stream, stream.Length);

        await Assert.That(footer.IsValid).IsTrue();
        await Assert.That(footer.ConfigLength).IsGreaterThan(0);
        await Assert.That(footer.ArchiveLength).IsEqualTo(0);
        await Assert.That(footer.ArchiveOffset).IsEqualTo(0);
    }

    [Test]
    public async Task ReadFooter_RejectsFileSmallerThanFooter()
    {
        using var stream = new MemoryStream(new byte[50]); // less than 72 bytes
        var footer = PayloadFooterReader.ReadFooter(stream, stream.Length);
        await Assert.That(footer.IsValid).IsFalse();
    }

    [Test]
    public async Task ReadFooter_RejectsMangledMagic()
    {
        var (exePath, _) = CreateOfflinePayload();
        var bytes = File.ReadAllBytes(exePath);

        // Corrupt the magic bytes at offset -8 from end
        bytes[^3] = 0xFF;
        File.WriteAllBytes(exePath, bytes);

        using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var footer = PayloadFooterReader.ReadFooter(stream, stream.Length);
        await Assert.That(footer.IsValid).IsFalse();
    }

    [Test]
    public async Task ReadFooter_RejectsManifestOffsetPastEof()
    {
        var (exePath, _) = CreateOfflinePayload();
        var bytes = File.ReadAllBytes(exePath);

        // Overwrite manifest_offset with a value past EOF
        var hugeOffset = BitConverter.GetBytes((long)(bytes.Length * 2));
        hugeOffset.CopyTo(bytes, bytes.Length - PayloadFooterReader.FooterSize);
        File.WriteAllBytes(exePath, bytes);

        using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var footer = PayloadFooterReader.ReadFooter(stream, stream.Length);
        await Assert.That(footer.IsValid).IsFalse();
    }

    [Test]
    public async Task ReadFooter_RejectsArchiveLengthExceedingStreamLength()
    {
        var (exePath, _) = CreateOfflinePayload();
        var bytes = File.ReadAllBytes(exePath);

        // Overwrite archive_length with a huge value
        var hugeLength = BitConverter.GetBytes((long)(bytes.Length * 10));
        hugeLength.CopyTo(bytes, bytes.Length - PayloadFooterReader.FooterSize + 24);
        File.WriteAllBytes(exePath, bytes);

        using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var footer = PayloadFooterReader.ReadFooter(stream, stream.Length);
        await Assert.That(footer.IsValid).IsFalse();
    }

    [Test]
    [Arguments(0, 100, 0, 0L, 0L, true, DisplayName = "lite: manifest only")]
    [Arguments(0, 100, 20, 120L, 50L, true, DisplayName = "offline: manifest, config, archive in order")]
    [Arguments(-1, 100, 0, 0L, 0L, false, DisplayName = "negative manifest offset")]
    [Arguments(0, 0, 0, 0L, 0L, false, DisplayName = "empty manifest")]
    [Arguments(0, 100, -1, 0L, 0L, false, DisplayName = "negative config length")]
    [Arguments(0, 100, 0, 50L, 10L, false, DisplayName = "archive overlaps manifest")]
    [Arguments(0, 100, 0, 150L, 60L, false, DisplayName = "archive runs into footer")]
    [Arguments(0, 100, 0, 150L, -1L, false, DisplayName = "negative archive length")]
    [Arguments(150, 100, 0, 0L, 0L, false, DisplayName = "manifest runs into footer")]
    [Arguments(0, 100, 0, long.MaxValue, 10L, false, DisplayName = "archive end overflows")]
    [Arguments(long.MaxValue - 10, 100, 0, 0L, 0L, false, DisplayName = "manifest end overflows")]
    public async Task IsLayoutValid_Table(long manifestOffset, int manifestLength, int configLength,
        long archiveOffset, long archiveLength, bool expected)
    {
        await Assert.That(PayloadFooterReader.IsLayoutValid(200, manifestOffset, manifestLength, configLength, archiveOffset, archiveLength)).IsEqualTo(expected);
    }

    [Test]
    public async Task IsLayoutValid_RejectsManifestOverSanityCap()
    {
        await Assert.That(PayloadFooterReader.IsLayoutValid(long.MaxValue / 2, 0, PayloadFooterReader.MaxManifestLength + 1, 0, 0, 0)).IsFalse();
    }

    private (string exePath, string manifestContent) CreateOfflinePayload()
    {
        var exePath = Path.Combine(_tempDir, $"test-{Guid.NewGuid()}.exe");
        var manifestPath = Path.Combine(_tempDir, $"manifest-{Guid.NewGuid()}.json");
        var archivePath = Path.Combine(_tempDir, $"archive-{Guid.NewGuid()}.zip");

        var manifestContent = """{"appName":"Test","appId":"com.test"}""";
        File.WriteAllBytes(exePath, new byte[64]);
        File.WriteAllText(manifestPath, manifestContent);
        File.WriteAllBytes(archivePath, new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x01, 0x02 });

        PayloadAppender.AppendOfflinePayload(exePath, manifestPath, archivePath);
        return (exePath, manifestContent);
    }
}
