using Instella.Server.Services;
using Instella.Server.Tests.Integration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Instella.Server.Tests.Services;

/// <summary>The sweeper deletes only Instella's own objects; the local folder is Instella's alone.</summary>
public sealed class StorageSafetyTests
{
    private ServerTestFixture _fixture = null!;

    [Before(Test)]
    public void SetUp() => _fixture = new ServerTestFixture();

    [After(Test)]
    public void TearDown() => _fixture.Dispose();

    [Test]
    public async Task TheSweeper_LeavesForeignFiles_AndDeletesOldOrphansOfItsOwn()
    {
        var old = DateTime.UtcNow.AddDays(-3);
        var orphan = "ab/cd/" + new string('e', 64);
        var orphanTemp = "patches/com.x/1.0.0-to-1.1.0/windows-x64/patch.zip." + new string('0', 32) + ".tmp";
        _fixture.Storage.Seed("notes.txt", [1], old);
        _fixture.Storage.Seed("keys/key-1.xml", [1], old);
        _fixture.Storage.Seed("AB/CD/" + new string('E', 64), [1], old);   // not the layout: uppercase
        _fixture.Storage.Seed(orphan, [1], old);
        _fixture.Storage.Seed(orphanTemp, [1], old);

        var removed = await OrphanSweeper.SweepOnceAsync(_fixture.Db, _fixture.Storage, DateTime.UtcNow, NullLogger.Instance, CancellationToken.None);

        await Assert.That(removed).IsEqualTo(2);
        await Assert.That(_fixture.Storage.Files.Keys).IsEquivalentTo(new[] { "notes.txt", "keys/key-1.xml", "AB/CD/" + new string('E', 64) });
    }

    [Test]
    [Arguments("ab/cd/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [Arguments("patches/com.app/1.0.0-to-1.1.0/windows-x64/patch.zip", true)]
    [Arguments("ab/cd/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef.0123456789abcdef0123456789abcdef.tmp", true)]
    [Arguments("__instella_connection_test__/0123", false)]
    [Arguments("backup.tar", false)]
    [Arguments("patches/readme.txt", false)]
    public async Task InstellasLayout(string key, bool ours) => await Assert.That(OrphanSweeper.IsInstellaKey(key)).IsEqualTo(ours);

    [Test]
    public async Task TheLocalFolder_MustBeAbsolute_NotARoot_AndNotHoldTheConfig()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var config = Path.Combine(Path.GetTempPath(), "instella-config");

        await Assert.That(StorageSettingsService.ValidateLocalBasePath("packages", config)).Contains("absolute");
        await Assert.That(StorageSettingsService.ValidateLocalBasePath(root, config)).Contains("root");
        await Assert.That(StorageSettingsService.ValidateLocalBasePath(config, config)).Contains("config");
        await Assert.That(StorageSettingsService.ValidateLocalBasePath(Path.GetTempPath(), config)).Contains("config").Because("contains it");
        await Assert.That(StorageSettingsService.ValidateLocalBasePath(Path.Combine(Path.GetTempPath(), "instella-packages"), config)).IsNull();
    }
}
