using System.Security.Cryptography;
using System.Text;
using Instella.Server.Models;
using Instella.Server.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Instella.Server.Tests.Integration;

public class EndToEndUploadTests
{
    private ServerTestFixture _fixture = null!;

    [Before(Test)]
    public async Task SetUp()
    {
        _fixture = new ServerTestFixture();
        await _fixture.SeedPackageAsync("com.test.app", "Test App");
    }

    [After(Test)]
    public void TearDown()
    {
        _fixture.Dispose();
    }

    [Test]
    public async Task StartSession_ChannelsAreFreeNames_ButFollowTheRule()
    {
        // Any name that follows ChannelNames is a channel ("canary", even "1"); others are refused.
        foreach (var channel in new[] { "", "beta_2", "-rc", "nightly-" })
            await Assert.That(() => _fixture.UploadService.StartSessionAsync(
                "com.test.app", "1.0.0", channel, TargetOS.Windows, Architecture.X64)).ThrowsExactly<InvalidOperationException>().Because(channel);
        var session = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "1.0.0", "canary", TargetOS.Windows, Architecture.X64);
        await Assert.That(session.Channel).IsEqualTo("canary");
    }

    [Test]
    public async Task StartSession_StoresTheCanonicalChannelName()
    {
        var session = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "7.0.0", "Beta", TargetOS.Windows, Architecture.X64);
        await Assert.That(session.Channel).IsEqualTo("beta");
    }

    [Test]
    public async Task FullUploadWorkflow_CreatesVersionBuildAndFiles()
    {
        // Arrange - files to upload
        var files = new Dictionary<string, byte[]>
        {
            ["MyApp.exe"] = Encoding.UTF8.GetBytes("exe content here"),
            ["MyApp.dll"] = Encoding.UTF8.GetBytes("dll content here"),
            ["lib/dependency.dll"] = Encoding.UTF8.GetBytes("dependency content")
        };

        // Act - Start session
        var session = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "1.0.0", "stable", TargetOS.Windows, Architecture.X64);

        // Upload each file
        foreach (var (path, content) in files)
        {
            var hash = ComputeHash(content);
            using var stream = new MemoryStream(content);
            await _fixture.UploadService.UploadFileAsync(session.Id, path, hash, stream);
        }

        // Complete session
        var result = await _fixture.UploadService.CompleteSessionAsync(session.Id, "Initial release");

        // Assert
        using (Assert.Multiple())
        {
            await Assert.That(result.Success).IsTrue();
            await Assert.That(result.FileCount).IsEqualTo(3);
            await Assert.That(result.TotalSize).IsEqualTo(files.Values.Sum(f => f.Length));
        }

        // Verify database state
        var version = await _fixture.Db.PackageVersions
            .Include(v => v.Builds)
            .ThenInclude(b => b.Files)
            .FirstOrDefaultAsync(v => v.VersionString == "1.0.0");

        await Assert.That(version).IsNotNull();
        await Assert.That(version!.Changelog).IsEqualTo("Initial release");
        await Assert.That(version.Builds).Count().IsEqualTo(1);

        var build = version.Builds.First();
        await Assert.That(build.Files).Count().IsEqualTo(3);

        // Verify storage has files
        foreach (var (path, content) in files)
        {
            var hash = ComputeHash(content);
            var storedFile = await _fixture.Db.StoredFiles.FindAsync(hash);
            await Assert.That(storedFile).IsNotNull();
            await Assert.That(_fixture.Storage.Files.ContainsKey(storedFile!.StoragePath)).IsTrue();
        }
    }

    [Test]
    public async Task UploadWithDeduplication_SharesContent()
    {
        // Arrange - upload v1.0.0 first
        var sharedContent = Encoding.UTF8.GetBytes("shared library content");
        var sharedHash = ComputeHash(sharedContent);

        var v1Files = new Dictionary<string, byte[]>
        {
            ["MyApp.exe"] = Encoding.UTF8.GetBytes("exe v1"),
            ["shared.dll"] = sharedContent
        };

        var session1 = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "1.0.0", "stable", TargetOS.Windows, Architecture.X64);

        foreach (var (path, content) in v1Files)
        {
            using var stream = new MemoryStream(content);
            await _fixture.UploadService.UploadFileAsync(session1.Id, path, ComputeHash(content), stream);
        }

        await _fixture.UploadService.CompleteSessionAsync(session1.Id, null);

        // Act - upload v2.0.0 with same shared.dll
        var v2Files = new Dictionary<string, byte[]>
        {
            ["MyApp.exe"] = Encoding.UTF8.GetBytes("exe v2 updated"),
            ["shared.dll"] = sharedContent // Same content
        };

        var session2 = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "2.0.0", "stable", TargetOS.Windows, Architecture.X64);

        var deduplicatedCount = 0;
        foreach (var (path, content) in v2Files)
        {
            using var stream = new MemoryStream(content);
            var result = await _fixture.UploadService.UploadFileAsync(
                session2.Id, path, ComputeHash(content), stream);
            if (result.Deduplicated)
                deduplicatedCount++;
        }

        var completeResult = await _fixture.UploadService.CompleteSessionAsync(session2.Id, null);

        // Assert
        await Assert.That(deduplicatedCount).IsEqualTo(1); // shared.dll was deduplicated
        await Assert.That(completeResult.DeduplicatedCount).IsEqualTo(1);

        // Verify shared file has reference count of 2
        var storedFile = await _fixture.Db.StoredFiles.FindAsync(sharedHash);
        await Assert.That(storedFile!.ReferenceCount).IsEqualTo(2);

        // Verify storage only has one copy
        var storageFileCount = _fixture.Storage.Files.Count(f =>
            f.Value.Data.SequenceEqual(sharedContent));
        await Assert.That(storageFileCount).IsEqualTo(1);
    }

    [Test]
    public async Task UploadMultiplePlatforms_CreatesSeparateBuilds()
    {
        // Arrange
        var files = new Dictionary<string, byte[]>
        {
            ["app"] = Encoding.UTF8.GetBytes("app content")
        };

        // Act - Upload for Windows
        var winSession = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "1.0.0", "stable", TargetOS.Windows, Architecture.X64);

        foreach (var (path, content) in files)
        {
            using var stream = new MemoryStream(content);
            await _fixture.UploadService.UploadFileAsync(winSession.Id, path, ComputeHash(content), stream);
        }

        await _fixture.UploadService.CompleteSessionAsync(winSession.Id, "Multi-platform release");

        // Upload for Linux
        var linuxSession = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "1.0.0", "stable", TargetOS.Linux, Architecture.X64);

        foreach (var (path, content) in files)
        {
            using var stream = new MemoryStream(content);
            await _fixture.UploadService.UploadFileAsync(linuxSession.Id, path, ComputeHash(content), stream);
        }

        await _fixture.UploadService.CompleteSessionAsync(linuxSession.Id, null);

        // Assert
        var version = await _fixture.Db.PackageVersions
            .Include(v => v.Builds)
            .FirstOrDefaultAsync(v => v.VersionString == "1.0.0");

        await Assert.That(version).IsNotNull();
        await Assert.That(version!.Builds).Count().IsEqualTo(2);
        await Assert.That(version.Builds.Any(b => b.OS == TargetOS.Windows)).IsTrue();
        await Assert.That(version.Builds.Any(b => b.OS == TargetOS.Linux)).IsTrue();
    }

    [Test]
    public async Task CancelledSession_CleansUpFiles()
    {
        // Arrange
        var content = Encoding.UTF8.GetBytes("content to be cancelled");
        var hash = ComputeHash(content);

        var session = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "1.0.0", "stable", TargetOS.Windows, Architecture.X64);

        using var stream = new MemoryStream(content);
        await _fixture.UploadService.UploadFileAsync(session.Id, "test.dll", hash, stream);

        // Verify file was stored
        var storedBefore = await _fixture.Db.StoredFiles.FindAsync(hash);
        await Assert.That(storedBefore).IsNotNull();

        // Act
        await _fixture.UploadService.CancelSessionAsync(session.Id);

        // Assert - the content was never counted; the sweeper removes it after the grace period
        _fixture.Db.ChangeTracker.Clear();
        var storedAfter = await _fixture.Db.StoredFiles.FindAsync(hash);
        await Assert.That(storedAfter!.ReferenceCount).IsZero();
        await Instella.Server.Services.OrphanSweeper.SweepOnceAsync(_fixture.Db, _fixture.Storage,
            DateTime.UtcNow + Instella.Server.Services.OrphanSweeper.Grace + TimeSpan.FromMinutes(1),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        await Assert.That(await _fixture.Db.StoredFiles.AnyAsync(f => f.ContentHash == hash)).IsFalse();
        await Assert.That(_fixture.Storage.Files).IsEmpty();

        // Verify no version/build created
        var version = await _fixture.Db.PackageVersions.FirstOrDefaultAsync(v => v.VersionString == "1.0.0");
        await Assert.That(version).IsNull();
    }

    [Test]
    public async Task UploadWithHashMismatch_FailsGracefully()
    {
        // Arrange
        var session = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "1.0.0", "stable", TargetOS.Windows, Architecture.X64);

        var content = Encoding.UTF8.GetBytes("actual content");
        var wrongHash = ComputeHash(Encoding.UTF8.GetBytes("different content"));

        // Act & Assert
        using var stream = new MemoryStream(content);
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await _fixture.UploadService.UploadFileAsync(session.Id, "test.dll", wrongHash, stream));

        await Assert.That(ex!.Message).Contains("Hash mismatch");

        // Session should still be active
        var sessionStillActive = _fixture.UploadService.GetSession(session.Id);
        await Assert.That(sessionStillActive).IsNotNull();
    }

    [Test]
    public async Task LargeUpload_HandlesMultipleFiles()
    {
        // Arrange - simulate larger upload with many files
        var files = new Dictionary<string, byte[]>();
        for (int i = 0; i < 50; i++)
        {
            files[$"lib/file{i:D3}.dll"] = Encoding.UTF8.GetBytes($"content of file {i}");
        }

        var session = await _fixture.UploadService.StartSessionAsync(
            "com.test.app", "1.0.0", "stable", TargetOS.Windows, Architecture.X64);

        // Act
        foreach (var (path, content) in files)
        {
            using var stream = new MemoryStream(content);
            await _fixture.UploadService.UploadFileAsync(session.Id, path, ComputeHash(content), stream);
        }

        var result = await _fixture.UploadService.CompleteSessionAsync(session.Id, "Large release");

        // Assert
        using (Assert.Multiple())
        {
            await Assert.That(result.Success).IsTrue();
            await Assert.That(result.FileCount).IsEqualTo(50);
        }

        var build = await _fixture.Db.VersionBuilds
            .Include(b => b.Files)
            .FirstOrDefaultAsync(b => b.Version.VersionString == "1.0.0");

        await Assert.That(build!.Files).Count().IsEqualTo(50);
    }

    private static string ComputeHash(byte[] content)
    {
        var hashBytes = SHA256.HashData(content);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }
}
