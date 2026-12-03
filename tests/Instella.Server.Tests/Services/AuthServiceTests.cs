using Instella.Server.Data.Entities;
using Instella.Server.Services;
using Instella.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using OtpNet;

namespace Instella.Server.Tests.Services;

public class AuthServiceTests
{
    private DatabaseFixture _dbFixture = null!;
    private AuthService _service = null!;

    [Before(Test)]
    public void SetUp()
    {
        _dbFixture = new DatabaseFixture();
        _service = new AuthService(_dbFixture.Context);
    }

    [After(Test)]
    public void TearDown()
    {
        _dbFixture.Dispose();
    }

    #region Setup Tests

    [Test]
    public async Task IsSetupCompleteAsync_ReturnsFalse_WhenNoAdminUsers()
    {
        // Act
        var result = await _service.IsSetupCompleteAsync();

        // Assert
        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task IsSetupCompleteAsync_ReturnsTrue_WhenAdminUserExists()
    {
        // Arrange
        await _service.CreateAdminUserAsync("admin", "password123");

        // Act
        var result = await _service.IsSetupCompleteAsync();

        // Assert
        await Assert.That(result).IsTrue();
    }

    #endregion

    #region Admin User Tests

    [Test]
    public async Task CreateAdminUserAsync_CreatesUser()
    {
        // Act
        var user = await _service.CreateAdminUserAsync("testadmin", "SecurePass123!");

        // Assert
        using (Assert.Multiple())
        {
            await Assert.That(user.Id).IsGreaterThan(0);
            await Assert.That(user.Username).IsEqualTo("testadmin");
            await Assert.That(user.PasswordHash).IsNotEmpty();
            await Assert.That(user.PasswordHash).IsNotEqualTo("SecurePass123!");
        }
    }

    [Test]
    public async Task ValidateCredentialsAsync_ReturnsUser_WithValidCredentials()
    {
        // Arrange
        await _service.CreateAdminUserAsync("admin", "password123");

        // Act
        var result = await _service.ValidateCredentialsAsync("admin", "password123");

        // Assert
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Username).IsEqualTo("admin");
    }

    [Test]
    public async Task ValidateCredentialsAsync_ReturnsNull_WithInvalidPassword()
    {
        // Arrange
        await _service.CreateAdminUserAsync("admin", "password123");

        // Act
        var result = await _service.ValidateCredentialsAsync("admin", "wrongpassword");

        // Assert
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ValidateCredentialsAsync_ReturnsNull_WithNonExistentUser()
    {
        // Act
        var result = await _service.ValidateCredentialsAsync("nonexistent", "password");

        // Assert
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task GetAdminUserAsync_ReturnsUser_WhenExists()
    {
        // Arrange
        var created = await _service.CreateAdminUserAsync("admin", "password123");

        // Act
        var result = await _service.GetAdminUserAsync(created.Id);

        // Assert
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Username).IsEqualTo("admin");
    }

    [Test]
    public async Task GetAdminUserAsync_ReturnsNull_WhenNotExists()
    {
        // Act
        var result = await _service.GetAdminUserAsync(999);

        // Assert
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ChangePasswordAsync_ReturnsTrueAndUpdates_WithValidCurrentPassword()
    {
        // Arrange
        var user = await _service.CreateAdminUserAsync("admin", "oldpassword");

        // Act
        var result = await _service.ChangePasswordAsync(user.Id, "oldpassword", "newpassword");

        // Assert
        await Assert.That(result).IsTrue();

        // Verify new password works
        var validated = await _service.ValidateCredentialsAsync("admin", "newpassword");
        await Assert.That(validated).IsNotNull();
    }

    [Test]
    public async Task ChangePasswordAsync_ReturnsFalse_WithInvalidCurrentPassword()
    {
        // Arrange
        var user = await _service.CreateAdminUserAsync("admin", "oldpassword");

        // Act
        var result = await _service.ChangePasswordAsync(user.Id, "wrongpassword", "newpassword");

        // Assert
        await Assert.That(result).IsFalse();

        // Verify old password still works
        var validated = await _service.ValidateCredentialsAsync("admin", "oldpassword");
        await Assert.That(validated).IsNotNull();
    }

    [Test]
    public async Task ChangePasswordAsync_ReturnsFalse_WhenUserNotFound()
    {
        // Act
        var result = await _service.ChangePasswordAsync(999, "old", "new");

        // Assert
        await Assert.That(result).IsFalse();
    }

    #endregion

    #region TOTP Tests

    [Test]
    public async Task SetupTotpAsync_GeneratesSecret()
    {
        // Arrange
        var user = await _service.CreateAdminUserAsync("admin", "password");

        // Act
        var secret = await _service.SetupTotpAsync(user.Id);

        // Assert
        await Assert.That(secret).IsNotEmpty();
        await Assert.That(secret.Length).IsGreaterThan(10);

        // Verify user has secret but TOTP not enabled
        var updated = await _service.GetAdminUserAsync(user.Id);
        await Assert.That(updated!.TotpSecret).IsEqualTo(secret);
        await Assert.That(updated.TotpEnabled).IsFalse();
    }

    [Test]
    public async Task SetupTotpAsync_ThrowsException_WhenUserNotFound()
    {
        // Act & Assert
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await _service.SetupTotpAsync(999));

        await Assert.That(ex!.Message).Contains("not found");
    }

    [Test]
    public async Task VerifyAndEnableTotpAsync_EnablesWithValidCode()
    {
        // Arrange
        var user = await _service.CreateAdminUserAsync("admin", "password");
        var secret = await _service.SetupTotpAsync(user.Id);

        // Generate valid TOTP code
        var secretBytes = Base32Encoding.ToBytes(secret);
        var totp = new Totp(secretBytes);
        var code = totp.ComputeTotp();

        // Act
        var result = await _service.VerifyAndEnableTotpAsync(user.Id, code);

        // Assert
        await Assert.That(result).IsTrue();

        var updated = await _service.GetAdminUserAsync(user.Id);
        await Assert.That(updated!.TotpEnabled).IsTrue();
    }

    [Test]
    public async Task VerifyAndEnableTotpAsync_ReturnsFalse_WithInvalidCode()
    {
        // Arrange
        var user = await _service.CreateAdminUserAsync("admin", "password");
        await _service.SetupTotpAsync(user.Id);

        // Act
        var result = await _service.VerifyAndEnableTotpAsync(user.Id, "000000");

        // Assert
        await Assert.That(result).IsFalse();

        var updated = await _service.GetAdminUserAsync(user.Id);
        await Assert.That(updated!.TotpEnabled).IsFalse();
    }

    [Test]
    public async Task ValidateTotpAndAdvanceStep_AcceptsAFreshCode_ThenRefusesItsReplay()
    {
        var user = await _service.CreateAdminUserAsync("admin", "password");
        var secret = await _service.SetupTotpAsync(user.Id);
        var totp = new Totp(Base32Encoding.ToBytes(secret));

        // Enabling consumed the current time step, so replaying that same code must fail.
        var enableCode = totp.ComputeTotp();
        await Assert.That(await _service.VerifyAndEnableTotpAsync(user.Id, enableCode)).IsTrue();
        var enabled = (await _service.GetAdminUserAsync(user.Id))!;
        await Assert.That(await _service.ValidateTotpAndAdvanceStepAsync(enabled, enableCode)).IsFalse().Because("a code is never accepted twice");

        // A code from the next time step is fresh.
        var next = totp.ComputeTotp(DateTime.UtcNow.AddSeconds(30));
        await Assert.That(await _service.ValidateTotpAndAdvanceStepAsync(enabled, next)).IsTrue();
        await Assert.That(await _service.ValidateTotpAndAdvanceStepAsync(enabled, next)).IsFalse();
    }

    [Test]
    public async Task ValidateTotpAndAdvanceStep_ReturnsFalse_WhenNotEnabled()
    {
        var user = await _service.CreateAdminUserAsync("admin", "password");
        await _service.SetupTotpAsync(user.Id);

        await Assert.That(await _service.ValidateTotpAndAdvanceStepAsync(user, "123456")).IsFalse();
    }

    [Test]
    public async Task TotpSecret_IsStoredProtected()
    {
        var protectedService = new AuthService(_dbFixture.Context,
            new SecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var user = await protectedService.CreateAdminUserAsync("admin2", "password");

        var secret = await protectedService.SetupTotpAsync(user.Id);

        var stored = (await _service.GetAdminUserAsync(user.Id))!.TotpSecret;
        await Assert.That(stored).IsNotEqualTo(secret).Because("the database never holds the plaintext secret (10.10)");
        var totp = new Totp(Base32Encoding.ToBytes(secret));
        await Assert.That(await protectedService.VerifyAndEnableTotpAsync(user.Id, totp.ComputeTotp())).IsTrue();
    }

    [Test]
    public async Task DisableTotpAsync_DisablesTotp()
    {
        // Arrange
        var user = await _service.CreateAdminUserAsync("admin", "password");
        var secret = await _service.SetupTotpAsync(user.Id);
        var totp = new Totp(Base32Encoding.ToBytes(secret));
        await _service.VerifyAndEnableTotpAsync(user.Id, totp.ComputeTotp());

        // Act
        var result = await _service.DisableTotpAsync(user.Id);

        // Assert
        await Assert.That(result).IsTrue();

        var updated = await _service.GetAdminUserAsync(user.Id);
        await Assert.That(updated!.TotpEnabled).IsFalse();
        await Assert.That(updated.TotpSecret).IsNull();
    }

    [Test]
    public async Task GenerateTotpUri_CreatesValidUri()
    {
        // Arrange
        var secret = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));

        // Act
        var uri = _service.GenerateTotpUri(secret, "testuser", "TestApp");

        // Assert
        await Assert.That(uri).StartsWith("otpauth://totp/");
        await Assert.That(uri).Contains("TestApp");
        await Assert.That(uri).Contains("testuser");
    }

    #endregion

    #region API Key Tests

    [Test]
    public async Task CreateApiKeyAsync_CreatesKeyWithHash()
    {
        // Act
        var (key, plainKey) = await _service.CreateApiKeyAsync("Test Key", ApiKeyScope.Admin);

        // Assert
        using (Assert.Multiple())
        {
            await Assert.That(key.Id).IsGreaterThan(0);
            await Assert.That(key.Name).IsEqualTo("Test Key");
            await Assert.That(key.KeyHash).IsNotEmpty();
            await Assert.That(key.KeyHash).IsNotEqualTo(plainKey);
            await Assert.That(plainKey).IsNotEmpty();
        }
    }

    [Test]
    public async Task CreateApiKeyAsync_SetsCorrectPermissions()
    {
        // Act
        var (key, _) = await _service.CreateApiKeyAsync(
            "Test Key", ApiKeyScope.Package, canUpload: true, canDownload: false);

        // Assert
        using (Assert.Multiple())
        {
            await Assert.That(key.Scope).IsEqualTo(ApiKeyScope.Package);
            await Assert.That(key.CanUpload).IsTrue();
            await Assert.That(key.CanDownload).IsFalse();
        }
    }

    [Test]
    public async Task CreateApiKeyAsync_LinksToPackage()
    {
        // Arrange
        var package = await _dbFixture.SeedPackageAsync();

        // Act
        var (key, _) = await _service.CreateApiKeyAsync(
            "Package Key", ApiKeyScope.Package, packageId: package.Id);

        // Assert
        await Assert.That(key.PackageId).IsEqualTo(package.Id);
    }

    [Test]
    public async Task ValidateApiKeyAsync_ReturnsKey_WhenValid()
    {
        // Arrange
        var (_, plainKey) = await _service.CreateApiKeyAsync("Test Key", ApiKeyScope.Admin);

        // Act
        var result = await _service.ValidateApiKeyAsync(plainKey);

        // Assert
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Name).IsEqualTo("Test Key");
    }

    [Test]
    public async Task ValidateApiKeyAsync_ReturnsNull_WhenKeyNotFound()
    {
        // Act
        var result = await _service.ValidateApiKeyAsync("invalid-key");

        // Assert
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ValidateApiKeyAsync_ReturnsNull_WhenKeyRevoked()
    {
        // Arrange
        var (key, plainKey) = await _service.CreateApiKeyAsync("Test Key", ApiKeyScope.Admin);
        await _service.RevokeApiKeyAsync(key.Id);

        // Act
        var result = await _service.ValidateApiKeyAsync(plainKey);

        // Assert
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ValidateApiKeyAsync_UpdatesLastUsedAt()
    {
        // Arrange
        var (key, plainKey) = await _service.CreateApiKeyAsync("Test Key", ApiKeyScope.Admin);
        var createdAt = key.CreatedAt;

        // Wait a bit to ensure timestamp difference
        await Task.Delay(10);

        // Act
        var result = await _service.ValidateApiKeyAsync(plainKey);

        // Assert
        await Assert.That(result!.LastUsedAt).IsNotNull();
        await Assert.That(result.LastUsedAt.GetValueOrDefault()).IsGreaterThanOrEqualTo(createdAt);
    }

    [Test]
    public async Task RevokeApiKeyAsync_RevokesKey()
    {
        // Arrange
        var (key, _) = await _service.CreateApiKeyAsync("Test Key", ApiKeyScope.Admin);

        // Act
        var result = await _service.RevokeApiKeyAsync(key.Id);

        // Assert
        await Assert.That(result).IsTrue();

        using var db = _dbFixture.CreateNewContext();
        var revoked = db.ApiKeys.Find(key.Id);
        await Assert.That(revoked!.IsRevoked).IsTrue();
    }

    [Test]
    public async Task RevokeApiKeyAsync_ReturnsFalse_WhenKeyNotFound()
    {
        // Act
        var result = await _service.RevokeApiKeyAsync(999);

        // Assert
        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task DeleteApiKeyAsync_DeletesKey()
    {
        // Arrange
        var (key, _) = await _service.CreateApiKeyAsync("Test Key", ApiKeyScope.Admin);

        // Act
        var result = await _service.DeleteApiKeyAsync(key.Id);

        // Assert
        await Assert.That(result).IsTrue();

        using var db = _dbFixture.CreateNewContext();
        var deleted = db.ApiKeys.Find(key.Id);
        await Assert.That(deleted).IsNull();
    }

    [Test]
    public async Task GetApiKeysAsync_ReturnsAllKeys()
    {
        // Arrange
        await _service.CreateApiKeyAsync("Key 1", ApiKeyScope.Admin);
        await _service.CreateApiKeyAsync("Key 2", ApiKeyScope.Admin);
        await _service.CreateApiKeyAsync("Key 3", ApiKeyScope.Admin);

        // Act
        var keys = await _service.GetApiKeysAsync();

        // Assert
        await Assert.That(keys).Count().IsEqualTo(3);
    }

    #endregion

    #region Permission Tests

    [Test]
    [Arguments(ApiKeyScope.Admin, true, false, "Upload", true)]
    [Arguments(ApiKeyScope.Admin, false, true, "Upload", false)]
    [Arguments(ApiKeyScope.Admin, false, true, "ManageVersions", false)]
    [Arguments(ApiKeyScope.Admin, true, false, "ManageVersions", false)]
    [Arguments(ApiKeyScope.Admin, false, true, "Download", true)]
    [Arguments(ApiKeyScope.Admin, true, false, "Download", false)]
    [Arguments(ApiKeyScope.Package, true, true, "Upload", true)]
    public async Task PermissionMatrix(ApiKeyScope scope, bool canUpload, bool canDownload, string permission, bool expected)
    {
        var package = await _dbFixture.SeedPackageAsync("com.test.app");
        var (key, _) = await _service.CreateApiKeyAsync("k", scope, canUpload, canDownload,
            packageId: scope == ApiKeyScope.Package ? package.Id : null);

        await Assert.That(Instella.Server.Auth.ApiPermissions.Allows(key, package, Enum.Parse<Instella.Server.Auth.ApiPermission>(permission))).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public async Task PermissionMatrix_ManageVersions_FollowsItsOwnFlag(bool canManageVersions, bool expected)
    {
        // Managing versions follows its own flag, whatever the upload permission.
        var package = await _dbFixture.SeedPackageAsync("com.test.app");
        var (key, _) = await _service.CreateApiKeyAsync("k", ApiKeyScope.Admin, canUpload: true, canDownload: true,
            canManageVersions: canManageVersions);

        await Assert.That(key.CanManageVersions).IsEqualTo(canManageVersions);
        await Assert.That(Instella.Server.Auth.ApiPermissions.Allows(key, package, Instella.Server.Auth.ApiPermission.ManageVersions)).IsEqualTo(expected);
    }

    [Test]
    public async Task PermissionMatrix_PackageKey_IsLimitedToItsPackage_AndRevokedKeysNothing()
    {
        var mine = await _dbFixture.SeedPackageAsync("com.test.mine");
        var other = await _dbFixture.SeedPackageAsync("com.test.other");
        var (key, _) = await _service.CreateApiKeyAsync("k", ApiKeyScope.Package, canUpload: true, canDownload: true, packageId: mine.Id);

        await Assert.That(Instella.Server.Auth.ApiPermissions.Allows(key, mine, Instella.Server.Auth.ApiPermission.Upload)).IsTrue();
        await Assert.That(Instella.Server.Auth.ApiPermissions.Allows(key, other, Instella.Server.Auth.ApiPermission.Upload)).IsFalse();

        key.IsRevoked = true;
        await Assert.That(Instella.Server.Auth.ApiPermissions.Allows(key, mine, Instella.Server.Auth.ApiPermission.Download)).IsFalse();
    }

    #endregion
}
