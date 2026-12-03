using Instella.Installer.Build.Tasks;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Build.Tests;

public sealed class PayloadAppenderTests
{
    private string _tempDir = null!;

    [Before(Test)]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"instella-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    [After(Test)]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Test]
    public async Task AppendOfflinePayload_AppendsDataCorrectly()
    {
        // Arrange
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "archive.zip");

        var originalExeContent = new byte[] { 0x4D, 0x5A, 0x90, 0x00 }; // MZ header
        var manifestContent = """{"appName":"Test","appId":"com.test"}""";
        var archiveContent = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x01, 0x02, 0x03 }; // PK header + data

        File.WriteAllBytes(exePath, originalExeContent);
        File.WriteAllText(manifestPath, manifestContent);
        File.WriteAllBytes(archivePath, archiveContent);

        // Act
        PayloadAppender.AppendOfflinePayload(exePath, manifestPath, archivePath);

        // Assert
        await Assert.That(PayloadAppender.HasPayload(exePath)).IsTrue();

        // Verify the file structure
        var finalContent = File.ReadAllBytes(exePath);
        var manifestBytes = System.Text.Encoding.UTF8.GetBytes(manifestContent);
        var unpadded = originalExeContent.Length + manifestBytes.Length + archiveContent.Length + PayloadAppender.FooterSize;
        await Assert.That(finalContent.Length).IsEqualTo(RoundUpTo8(unpadded)).Because("padded so signtool adds no padding (11.1)");

        // Verify original exe content is preserved
        await Assert.That(finalContent.Take(originalExeContent.Length).ToArray()).IsEquivalentTo(originalExeContent, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AppendLitePayload_AppendsDataCorrectly()
    {
        // Arrange
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var configPath = Path.Combine(_tempDir, "instella.config");

        var originalExeContent = new byte[] { 0x4D, 0x5A, 0x90, 0x00 };
        var manifestContent = """{"appName":"Test","appId":"com.test"}""";
        var configContent = """{"serverUrl":"https://example.com","packageId":"com.test"}""";

        File.WriteAllBytes(exePath, originalExeContent);
        File.WriteAllText(manifestPath, manifestContent);
        File.WriteAllText(configPath, configContent);

        // Act
        PayloadAppender.AppendLitePayload(exePath, manifestPath, configPath);

        // Assert
        await Assert.That(PayloadAppender.HasPayload(exePath)).IsTrue();

        var finalContent = File.ReadAllBytes(exePath);
        var manifestBytes = System.Text.Encoding.UTF8.GetBytes(manifestContent);
        var configBytes = System.Text.Encoding.UTF8.GetBytes(configContent);
        var unpadded = originalExeContent.Length + manifestBytes.Length + configBytes.Length + PayloadAppender.FooterSize;
        await Assert.That(finalContent.Length).IsEqualTo(RoundUpTo8(unpadded));
    }

    [Test]
    public async Task HasPayload_ReturnsFalse_ForFileWithoutPayload()
    {
        // Arrange
        var exePath = Path.Combine(_tempDir, "plain.exe");
        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

        // Act & Assert
        await Assert.That(PayloadAppender.HasPayload(exePath)).IsFalse();
    }

    [Test]
    public async Task HasPayload_ReturnsFalse_ForNonexistentFile()
    {
        // Arrange
        var nonexistent = Path.Combine(_tempDir, "nonexistent.exe");

        // Act & Assert
        await Assert.That(PayloadAppender.HasPayload(nonexistent)).IsFalse();
    }

    [Test]
    public async Task RemovePayload_RemovesAppendedData()
    {
        // Arrange
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "archive.zip");

        var originalContent = new byte[] { 0x4D, 0x5A, 0x90, 0x00 };

        File.WriteAllBytes(exePath, originalContent);
        File.WriteAllText(manifestPath, """{"appName":"Test"}""");
        File.WriteAllBytes(archivePath, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
        PayloadAppender.AppendOfflinePayload(exePath, manifestPath, archivePath);

        // Act
        var result = PayloadAppender.RemovePayload(exePath);

        // Assert
        await Assert.That(result).IsTrue();
        await Assert.That(PayloadAppender.HasPayload(exePath)).IsFalse();

        var restoredContent = File.ReadAllBytes(exePath);
        await Assert.That(restoredContent).IsEquivalentTo(originalContent, CollectionOrdering.Matching);
    }

    [Test]
    public async Task RemovePayload_ReturnsFalse_WhenNoPayload()
    {
        // Arrange
        var exePath = Path.Combine(_tempDir, "plain.exe");
        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

        // Act & Assert
        await Assert.That(PayloadAppender.RemovePayload(exePath)).IsFalse();
    }

    [Test]
    public void AppendOfflinePayload_ThrowsForNonexistentExe()
    {
        // Arrange
        var nonexistent = Path.Combine(_tempDir, "nonexistent.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "archive.zip");
        File.WriteAllText(manifestPath, "{}");
        File.WriteAllBytes(archivePath, new byte[] { 0x50, 0x4B });

        // Act & Assert
        Assert.ThrowsExactly<FileNotFoundException>(() =>
            PayloadAppender.AppendOfflinePayload(nonexistent, manifestPath, archivePath));
    }

    [Test]
    public void AppendOfflinePayload_ThrowsForNonexistentManifest()
    {
        // Arrange
        var exePath = Path.Combine(_tempDir, "test.exe");
        var nonexistent = Path.Combine(_tempDir, "nonexistent.json");
        var archivePath = Path.Combine(_tempDir, "archive.zip");
        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A });
        File.WriteAllBytes(archivePath, new byte[] { 0x50, 0x4B });

        // Act & Assert
        Assert.ThrowsExactly<FileNotFoundException>(() =>
            PayloadAppender.AppendOfflinePayload(exePath, nonexistent, archivePath));
    }

    [Test]
    public void AppendOfflinePayload_ThrowsForNonexistentArchive()
    {
        // Arrange
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var nonexistent = Path.Combine(_tempDir, "nonexistent.zip");
        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A });
        File.WriteAllText(manifestPath, "{}");

        // Act & Assert
        Assert.ThrowsExactly<FileNotFoundException>(() =>
            PayloadAppender.AppendOfflinePayload(exePath, manifestPath, nonexistent));
    }

    [Test]
    public async Task FooterRoundTrip_VerifiesV3Layout()
    {
        // Arrange
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "archive.zip");

        var exeContent = new byte[100];
        var manifestContent = "manifest-test-data";
        var archiveContent = new byte[200];
        new Random(42).NextBytes(archiveContent);

        File.WriteAllBytes(exePath, exeContent);
        File.WriteAllText(manifestPath, manifestContent);
        File.WriteAllBytes(archivePath, archiveContent);

        // Act
        PayloadAppender.AppendOfflinePayload(exePath, manifestPath, archivePath);

        // Assert - read the v3 footer manually (80 bytes)
        var allBytes = File.ReadAllBytes(exePath);
        var footer = allBytes.AsSpan(allBytes.Length - PayloadAppender.FooterSize);

        var manifestOffset = BitConverter.ToInt64(footer[..8]);
        var manifestLength = BitConverter.ToInt32(footer[8..12]);
        var configLength = BitConverter.ToInt32(footer[12..16]);
        var archiveOffset = BitConverter.ToInt64(footer[16..24]);
        var archiveLength = BitConverter.ToInt64(footer[24..32]);
        var payloadHash = footer[32..64].ToArray();
        var formatVersion = BitConverter.ToInt32(footer[64..68]);
        var flags = BitConverter.ToInt32(footer[68..72]);
        var magic = System.Text.Encoding.ASCII.GetString(footer[72..80]);

        await Assert.That(manifestOffset).IsEqualTo(exeContent.Length);
        await Assert.That(manifestLength).IsEqualTo(System.Text.Encoding.UTF8.GetBytes(manifestContent).Length);
        await Assert.That(configLength).IsEqualTo(0);
        await Assert.That(archiveOffset).IsEqualTo(exeContent.Length + manifestLength);
        await Assert.That(archiveLength).IsEqualTo(archiveContent.Length);
        await Assert.That(formatVersion).IsEqualTo(3);
        await Assert.That(flags).IsEqualTo(1).Because("has archive, no config");
        await Assert.That(magic).IsEqualTo("INSTELLA");
        await Assert.That(allBytes.Length % 8).IsEqualTo(0);

        // SHA256 hash should be non-zero (actually computed)
        await Assert.That(payloadHash).Contains(b => b != 0);
    }

    private static int RoundUpTo8(int length) => (length + 7) / 8 * 8;
}
