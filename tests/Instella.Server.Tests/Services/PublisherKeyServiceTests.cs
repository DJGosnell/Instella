using Instella.Core.Trust;
using Instella.Server.Services;
using Instella.Server.Tests.Infrastructure;
using TUnit.Assertions.Enums;

namespace Instella.Server.Tests.Services;

public class PublisherKeyServiceTests
{
    private DatabaseFixture _dbFixture = null!;
    private TestStorageProvider _storage = null!;
    private PackageService _service = null!;

    [Before(Test)]
    public void SetUp()
    {
        _dbFixture = new DatabaseFixture();
        _storage = new TestStorageProvider();
        var content = new ContentStorageService(_dbFixture.Context, _storage, new TestLogger<ContentStorageService>());
        _service = new PackageService(_dbFixture.Context, content);
    }

    [After(Test)]
    public void TearDown()
    {
        _dbFixture.Dispose();
        _storage.Clear();
    }

    [Test]
    public async Task AddPublisherKey_StoresCanonicalKeyAndId()
    {
        var package = await _dbFixture.SeedPackageAsync();
        using var ecdsa = ReleaseKeys.Generate();
        var expected = ReleaseKeys.PublicKeyOf(ecdsa);

        var added = await _service.AddPublisherKeyAsync(package.Id, "  " + expected.PublicKey + "\n", " CI key ");

        await Assert.That(added.KeyId).IsEqualTo(expected.KeyId);
        await Assert.That(added.PublicKey).IsEqualTo(expected.PublicKey);
        await Assert.That(added.Label).IsEqualTo("CI key");
        await Assert.That(await _service.GetPublisherKeysAsync(package.Id)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task AddPublisherKey_RejectsGarbageAndDuplicates()
    {
        var package = await _dbFixture.SeedPackageAsync();
        using var ecdsa = ReleaseKeys.Generate();
        var key = ReleaseKeys.PublicKeyOf(ecdsa).PublicKey;

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => _service.AddPublisherKeyAsync(package.Id, "not-a-key", null));
        await _service.AddPublisherKeyAsync(package.Id, key, null);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _service.AddPublisherKeyAsync(package.Id, key, null));
    }

    [Test]
    public async Task RemovePublisherKey_DeletesOnlyThatKey()
    {
        var package = await _dbFixture.SeedPackageAsync();
        using var a = ReleaseKeys.Generate();
        using var b = ReleaseKeys.Generate();
        var keyA = await _service.AddPublisherKeyAsync(package.Id, ReleaseKeys.PublicKeyOf(a).PublicKey, "a");
        await _service.AddPublisherKeyAsync(package.Id, ReleaseKeys.PublicKeyOf(b).PublicKey, "b");

        await Assert.That(await _service.RemovePublisherKeyAsync(keyA.Id)).IsTrue();
        var remaining = await _service.GetPublisherKeysAsync(package.Id);
        await Assert.That(remaining.Select(k => k.Label)).IsEquivalentTo(new string?[] { "b" }, CollectionOrdering.Matching);
        await Assert.That(await _service.RemovePublisherKeyAsync(keyA.Id)).IsFalse();
    }
}
