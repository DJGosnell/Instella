using System.Security.Cryptography;
using System.Text;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Models;
using Instella.Server.Services;
using Instella.Server.Tests.Infrastructure;
using Instella.Server.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Instella.Server.Tests.Services;

/// <summary>
/// Deleting and uploading the same content at the same time never loses its blob.
/// Runs over a SQLite file, so the purge and the upload use separate connections, as in production.
/// </summary>
public sealed class ContentRaceTests
{
    private string _dbPath = null!;
    private DbContextOptions<AppDbContext> _options = null!;
    private TestStorageProvider _storage = null!;

    [Before(Test)]
    public void SetUp()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"instella-race-{Guid.NewGuid():N}.db");
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_dbPath};Pooling=False").Options;
        using var db = new AppDbContext(_options);
        db.Database.Migrate();
        db.Packages.Add(new Package { PackageId = "com.test.race", DisplayName = "Race" });
        db.SaveChanges();
        _storage = new TestStorageProvider();
    }

    [After(Test)]
    public void TearDown()
    {
        _storage.Clear();
        File.Delete(_dbPath);
    }

    [Test]
    [NotInParallel] // reads the process-wide ContentLocks.Shared, which every upload and purge in the assembly takes
    public async Task AnUploadDuringAPurgeOfTheSameContent_KeepsTheBlob()
    {
        var content = Encoding.UTF8.GetBytes("shared content");
        var blob = BlobPath(content);
        var versionId = await PublishAsync("1.0.0", content);
        Task? racingUpload = null;
        _storage.BeforeDelete = async key =>
        {
            if (key != blob || racingUpload is not null) return;
            // The purge has committed and is about to delete the blob: upload the same content now.
            racingUpload = Task.Run(() => PublishAsync("1.1.0", content));
            await Task.WhenAny(racingUpload, Task.Delay(500));
        };

        await using (var db = new AppDbContext(_options))
            await Assert.That(await Packages(db).DeleteVersionAsync(versionId)).IsTrue();
        await racingUpload!;

        await Assert.That(_storage.Files.Keys).Contains(blob).Because("the new build's content is still in storage");
        await using var check = new AppDbContext(_options);
        await Assert.That((await check.StoredFiles.SingleAsync()).ReferenceCount).IsEqualTo(1);
        await Assert.That(ContentLocks.Shared.ActiveCount).IsZero().Because("every lock was released");
    }

    [Test]
    public async Task AReusedRowWithAMissingBlob_PutsTheBlobBack()
    {
        var content = Encoding.UTF8.GetBytes("lost content");
        await PublishAsync("1.0.0", content);
        _storage.Clear();   // the blob is gone; the row stays

        await PublishAsync("1.1.0", content);

        await Assert.That(_storage.Files.Keys).Contains(BlobPath(content));
    }

    [Test]
    public async Task TheSweeper_KeepsContentASessionStartedToUseAfterItsQuery()
    {
        var content = Encoding.UTF8.GetBytes("pending content");
        var hash = Sha(content);
        await using (var db = new AppDbContext(_options))
        {
            db.StoredFiles.Add(new StoredFile
            {
                ContentHash = hash, Size = content.Length, StoragePath = BlobPath(content), ReferenceCount = 0,
                PendingSince = DateTime.UtcNow.AddDays(-2), FirstUploadedAt = DateTime.UtcNow.AddDays(-2),
            });
            await db.SaveChangesAsync();
        }
        await _storage.UploadAsync(BlobPath(content), new MemoryStream(content));

        await using (var db = new AppDbContext(_options))
        {
            var removed = await OrphanSweeper.SweepOnceAsync(db, _storage, DateTime.UtcNow, NullLogger.Instance, CancellationToken.None,
                afterCandidateQuery: async () =>
                {
                    // An upload session starts to reuse the content between the query and the delete.
                    await using var other = new AppDbContext(_options);
                    var upload = Uploads(other);
                    var session = await upload.StartSessionAsync("com.test.race", "2.0.0", "stable", TargetOS.Windows, Architecture.X64);
                    await upload.UploadFileAsync(session.Id, "app.exe", hash, new MemoryStream(content));
                });

            await Assert.That(removed).IsZero();
        }
        await Assert.That(_storage.Files.Keys).Contains(BlobPath(content));
        await using var check = new AppDbContext(_options);
        await Assert.That(await check.StoredFiles.AnyAsync(f => f.ContentHash == hash)).IsTrue();
    }

    [Test]
    public async Task Locks_OnSeveralHashes_AreTakenInOrder_AndReleased()
    {
        var locks = new ContentLocks();
        var first = await locks.AcquireAsync(["b", "a"]);
        var second = locks.AcquireAsync(["a", "c"]);
        await Task.Delay(50);
        await Assert.That(second.IsCompleted).IsFalse().Because("'a' is held");

        await first.DisposeAsync();
        await (await second).DisposeAsync();

        await Assert.That(locks.ActiveCount).IsZero();
    }

    private async Task<long> PublishAsync(string version, byte[] content)
    {
        await using var db = new AppDbContext(_options);
        var upload = Uploads(db);
        var session = await upload.StartSessionAsync("com.test.race", version, "stable", TargetOS.Windows, Architecture.X64);
        await upload.UploadFileAsync(session.Id, "app.exe", Sha(content), new MemoryStream(content));
        var result = await upload.CompleteSessionAsync(session.Id, null);
        return result.VersionId;
    }

    private UploadService Uploads(AppDbContext db) =>
        new(db, new ContentStorageService(db, _storage, NullLogger<ContentStorageService>.Instance), NullLogger<UploadService>.Instance);

    private PackageService Packages(AppDbContext db) =>
        new(db, new ContentStorageService(db, _storage, NullLogger<ContentStorageService>.Instance));

    private static string BlobPath(byte[] content)
    {
        var hash = Sha(content);
        return $"{hash[..2]}/{hash[2..4]}/{hash}";
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
