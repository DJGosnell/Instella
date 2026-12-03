using System.Security.Cryptography;
using System.Text;
using Instella.Server.Data.Entities;
using Instella.Server.Models;
using Instella.Server.Services;
using Instella.Server.Tests.Integration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions.Enums;

namespace Instella.Server.Tests.Services;

/// <summary>
/// Package tags and download links at the service level: key format and storage, regeneration,
/// alias rename/remove, expiry, revoke, password unlock, tag matching, and which installers a link serves.
/// </summary>
public sealed class DownloadLinkServiceTests
{
    private const string Ip = "198.51.100.9";
    private ServerTestFixture _fixture = null!;
    private PackageTagService _tags = null!;
    private DownloadLinkService _links = null!;
    private readonly Clock _clock = new();

    [Before(Test)]
    public void SetUp()
    {
        _fixture = new ServerTestFixture();
        _tags = new PackageTagService(_fixture.Db);
        _links = NewLinkService(SecretProtector.None);
    }

    [After(Test)]
    public void TearDown() => _fixture.Dispose();

    private DownloadLinkService NewLinkService(SecretProtector secrets) =>
        new(_fixture.Db, secrets, new EphemeralDataProtectionProvider(), _fixture.PackageService, new SecurityLogService(_fixture.Db))
        {
            UtcNow = () => _clock.UtcNow,
        };

    [Test]
    public async Task Tags_AreNormalized_Deduplicated_AndValidated()
    {
        var package = await _fixture.SeedPackageAsync();

        await Assert.That(await _tags.AddTagAsync(package.Id, " Partner-A ")).IsEqualTo("partner-a");
        await _tags.AddTagAsync(package.Id, "PARTNER-A");
        await _tags.AddTagAsync(package.Id, "beta");
        await Assert.That(await _tags.GetTagsAsync(package.Id)).IsEquivalentTo(new[] { "beta", "partner-a" }, CollectionOrdering.Matching);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => _tags.AddTagAsync(package.Id, "not a tag"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => _tags.AddTagAsync(package.Id, new string('a', 33)));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => _tags.SetTagsAsync(package.Id, ["ok", "-bad"]));
        await Assert.That(await _tags.GetTagsAsync(package.Id)).IsEquivalentTo(new[] { "beta", "partner-a" }, CollectionOrdering.Matching).Because("a failed set changes nothing");

        await Assert.That(await _tags.SetTagsAsync(package.Id, ["Gamma", "beta", "gamma"])).IsEquivalentTo(new[] { "beta", "gamma" }, CollectionOrdering.Matching);
        await Assert.That(await _tags.RemoveTagAsync(package.Id, "BETA")).IsTrue();
        await Assert.That(await _tags.RemoveTagAsync(package.Id, "beta")).IsFalse();
        await Assert.That(await _tags.GetAllTagNamesAsync()).IsEquivalentTo(new[] { "gamma" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task DeletingAPackage_DeletesItsTags()
    {
        var package = await _fixture.SeedPackageAsync();
        await _tags.AddTagAsync(package.Id, "partner");

        await _fixture.PackageService.DeletePackageAsync(package.Id);

        await Assert.That(await _fixture.Db.PackageTags.CountAsync()).IsZero();
    }

    [Test]
    public async Task Create_IssuesA43CharBase64UrlKey_StoresItsHashAndAProtectedCopy_AndLogs()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var links = NewLinkService(protector);

        var (link, key) = await links.CreateAsync(new DownloadLinkOptions(" Partner A ", ["Partner"], Channel: "Beta"), actor: "admin");

        await Assert.That(key.Length).IsEqualTo(43);
        await Assert.That(DownloadLinkService.LooksLikeKey(key)).IsTrue();
        await Assert.That(link.KeyHash).IsEqualTo(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        await Assert.That(link.KeyProtected).IsNotEqualTo(key).And.DoesNotContain(key);
        await Assert.That(links.GetKey(link)).IsEqualTo(key);
        await Assert.That(link.Name).IsEqualTo("Partner A");
        await Assert.That(link.Channel).IsEqualTo("beta");
        await Assert.That(link.Tags.Select(t => t.Name)).IsEquivalentTo(new[] { "partner" }, CollectionOrdering.Matching);
        await Assert.That((await links.ResolveAsync(key, Ip))?.Id).IsEqualTo(link.Id);

        var logged = await _fixture.Db.SecurityEvents.SingleAsync();
        await Assert.That(logged.EventType).IsEqualTo(SecurityEventType.DownloadLinkCreated);
        await Assert.That(logged.Username).IsEqualTo("admin");
        await Assert.That(logged.Details).DoesNotContain(key);
    }

    [Test]
    public async Task RegenerateKey_KillsTheOldKeyAtOnce_LogsItsUse_KeepsTheAlias_AndEndsUnlockCookies()
    {
        var (link, oldKey) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"], Alias: "partner", Password: "s3cret"));
        var oldCookie = _links.CreateUnlockValue(link);
        await Assert.That(_links.IsUnlocked(link, oldCookie)).IsTrue();

        var newKey = await _links.RegenerateKeyAsync(link.Id, "admin");
        _fixture.Db.ChangeTracker.Clear();

        await Assert.That(newKey).IsNotNull().And.IsNotEqualTo(oldKey);
        await Assert.That(await _links.ResolveAsync(oldKey, Ip)).IsNull().Because("no grace period");
        var current = await _links.ResolveAsync(newKey!, Ip);
        await Assert.That(current?.Id).IsEqualTo(link.Id);
        await Assert.That(current!.KeyGeneration).IsEqualTo(2);
        await Assert.That(_links.GetKey(current)).IsEqualTo(newKey);
        await Assert.That((await _links.ResolveAsync("partner", Ip))?.Id).IsEqualTo(link.Id).Because("the alias is untouched");
        await Assert.That(_links.IsUnlocked(current, oldCookie)).IsFalse().Because("the old generation's cookie is dead");
        await Assert.That(_links.IsUnlocked(current, _links.CreateUnlockValue(current))).IsTrue();

        var events = await _fixture.Db.SecurityEvents.Select(e => e.EventType).ToListAsync();
        await Assert.That(events).Contains(SecurityEventType.DownloadLinkKeyRegenerated);
        await Assert.That(events).Contains(SecurityEventType.DownloadLinkRetiredKeyUsed);
        await Assert.That((await _fixture.Db.RetiredDownloadLinkKeys.SingleAsync()).LinkId).IsEqualTo(link.Id);
    }

    [Test]
    public async Task Alias_RenameAndRemove_DoNotKeepTheOldAlias()
    {
        var (link, key) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"], Alias: "Partner-Downloads"));
        var (other, _) = await _links.CreateAsync(new DownloadLinkOptions("y", ["t"]));
        await Assert.That(link.Alias).IsEqualTo("partner-downloads");
        await Assert.That((await _links.ResolveAsync("PARTNER-Downloads", Ip))?.Id).IsEqualTo(link.Id);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _links.SetAliasAsync(other.Id, "partner-downloads"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => _links.SetAliasAsync(other.Id, "bad alias"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _links.CreateAsync(new DownloadLinkOptions("z", ["t"], Alias: "partner-downloads")));

        await Assert.That(await _links.SetAliasAsync(link.Id, "renamed", "admin")).IsTrue();
        await Assert.That(await _links.ResolveAsync("partner-downloads", Ip)).IsNull();
        await Assert.That((await _links.ResolveAsync("renamed", Ip))?.Id).IsEqualTo(link.Id);

        await Assert.That(await _links.SetAliasAsync(link.Id, null, "admin")).IsTrue();
        await Assert.That(await _links.ResolveAsync("renamed", Ip)).IsNull();
        await Assert.That((await _links.ResolveAsync(key, Ip))?.Id).IsEqualTo(link.Id).Because("the key still works");
        await Assert.That(await _fixture.Db.SecurityEvents.CountAsync(e => e.EventType == SecurityEventType.DownloadLinkAliasChanged)).IsEqualTo(2);
    }

    [Test]
    public async Task ExpiredAndRevokedLinks_DoNotResolve()
    {
        var (link, key) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"], ExpiresAt: _clock.UtcNow.AddHours(1)));
        await Assert.That(await _links.ResolveAsync(key, Ip)).IsNotNull();

        _clock.UtcNow = _clock.UtcNow.AddHours(2);
        await Assert.That(await _links.ResolveAsync(key, Ip)).IsNull().Because("expired");

        await Assert.That(await _links.SetExpiryAsync(link.Id, null)).IsTrue();
        await Assert.That(await _links.ResolveAsync(key, Ip)).IsNotNull().Because("expiry cleared");

        await Assert.That(await _links.RevokeAsync(link.Id, "admin")).IsTrue();
        await Assert.That(await _links.ResolveAsync(key, Ip)).IsNull().Because("revoked");
        await Assert.That(await _fixture.Db.SecurityEvents.CountAsync(e => e.EventType == SecurityEventType.DownloadLinkRevoked)).IsEqualTo(1);
        await Assert.That(await _links.ResolveAsync("unknown-alias", Ip)).IsNull();
        await Assert.That(await _links.ResolveAsync(DownloadLinkService.NewKey(), Ip)).IsNull();
    }

    [Test]
    public async Task Password_SetVerifyClear()
    {
        var (link, _) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"]));
        await Assert.That(_links.IsUnlocked(link, null)).IsTrue().Because("no password, nothing to unlock");

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => _links.SetPasswordAsync(link.Id, " "));
        await _links.SetPasswordAsync(link.Id, "s3cret");
        var locked = (await _links.GetAsync(link.Id))!;
        await Assert.That(locked.PasswordHash).IsNotNull().And.DoesNotContain("s3cret");
        await Assert.That(DownloadLinkService.VerifyPassword(locked, "s3cret")).IsTrue();
        await Assert.That(DownloadLinkService.VerifyPassword(locked, "wrong")).IsFalse();
        await Assert.That(_links.IsUnlocked(locked, null)).IsFalse();
        await Assert.That(_links.IsUnlocked(locked, "garbage")).IsFalse();

        await _links.SetPasswordAsync(link.Id, null);
        await Assert.That(_links.IsUnlocked((await _links.GetAsync(link.Id))!, null)).IsTrue();
    }

    [Test]
    public async Task ChangingOrClearingThePassword_EndsIssuedUnlockCookies()
    {
        var (link, _) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"], Password: "first"));
        var cookie = _links.CreateUnlockValue((await _links.GetAsync(link.Id))!);
        await Assert.That(_links.IsUnlocked((await _links.GetAsync(link.Id))!, cookie)).IsTrue();

        await _links.SetPasswordAsync(link.Id, "second");
        var changed = (await _links.GetAsync(link.Id))!;
        await Assert.That(_links.IsUnlocked(changed, cookie)).IsFalse().Because("a password change ends the old cookie");
        var second = _links.CreateUnlockValue(changed);
        await Assert.That(_links.IsUnlocked(changed, second)).IsTrue();

        // Clearing and setting the password again must not revive either cookie.
        await _links.SetPasswordAsync(link.Id, null);
        await _links.SetPasswordAsync(link.Id, "first");
        var again = (await _links.GetAsync(link.Id))!;
        await Assert.That(_links.IsUnlocked(again, cookie)).IsFalse();
        await Assert.That(_links.IsUnlocked(again, second)).IsFalse();
    }

    [Test]
    public async Task MatchedPackages_AreThoseWithAnyTag_WithUpdateWarningsByAccessMode()
    {
        var open = await Package("com.open", DownloadAccessMode.Open, "a");
        var token = await Package("com.token", DownloadAccessMode.PackageKeyRequired, "b", "a");
        var master = await Package("com.master", DownloadAccessMode.MasterKeyRequired, "b");
        await Package("com.other", DownloadAccessMode.Open, "c");
        await Package("com.untagged", DownloadAccessMode.Open);
        var (link, _) = await _links.CreateAsync(new DownloadLinkOptions("x", ["a", "b"]));

        var matched = await _links.GetMatchedPackagesAsync(link.Id);

        await Assert.That(matched.Select(p => p.PackageId)).IsEquivalentTo(new[] { "com.open", "com.token", "com.master" });
        await Assert.That(matched.Single(p => p.PackageDbId == open.Id).UpdateWarning).IsEqualTo(LinkUpdateWarning.None);
        await Assert.That(matched.Single(p => p.PackageDbId == token.Id).UpdateWarning).IsEqualTo(LinkUpdateWarning.NeedsDownloadToken);
        await Assert.That(matched.Single(p => p.PackageDbId == master.Id).UpdateWarning).IsEqualTo(LinkUpdateWarning.CannotUpdate);

        await _links.UpdateAsync(link.Id, tags: ["c"]);
        await Assert.That((await _links.GetMatchedPackagesAsync(link.Id)).Select(p => p.PackageId)).IsEquivalentTo(new[] { "com.other" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Installer_PrivateTaggedPackageIsServed_UntaggedIsNot()
    {
        await Package("com.private", DownloadAccessMode.MasterKeyRequired, "partner");
        await Package("com.untagged", DownloadAccessMode.Open);
        await Publish("com.private", "1.0.0");
        await Publish("com.untagged", "1.0.0");
        var (link, _) = await _links.CreateAsync(new DownloadLinkOptions("x", ["partner"]));

        await Assert.That(await Installer(link, "com.private", "latest")).IsEqualTo("1.0.0");
        await Assert.That(await Installer(link, "com.untagged", "latest")).IsNull();
        await Assert.That(await Installer(link, "com.unknown", "latest")).IsNull();
    }

    [Test]
    public async Task Installer_Latest_FollowsThePin_AndTheLinkChannel()
    {
        var package = await Package("com.app", DownloadAccessMode.Open, "t");
        await Publish("com.app", "1.0.0");
        await Publish("com.app", "1.1.0");
        await Publish("com.app", "2.0.0", channel: "beta");
        var (stable, _) = await _links.CreateAsync(new DownloadLinkOptions("s", ["t"]));
        var (beta, _) = await _links.CreateAsync(new DownloadLinkOptions("b", ["t"], Channel: "beta"));

        await Assert.That(await Installer(stable, "com.app", "latest")).IsEqualTo("1.1.0");
        await Assert.That(await Installer(beta, "com.app", "latest")).IsEqualTo("2.0.0");

        await _fixture.PackageService.SetChannelPinAsync(package.Id, "stable", "1.0.0");
        await Assert.That(await Installer(stable, "com.app", "latest")).IsEqualTo("1.0.0");
    }

    [Test]
    public async Task Installer_ASpecificVersion_NeedsFullHistory_TheLinkChannel_AndNotDeprecated()
    {
        await Package("com.app", DownloadAccessMode.Open, "t");
        await Publish("com.app", "1.0.0");
        await Publish("com.app", "1.1.0");
        await Publish("com.app", "1.2.0");
        await Publish("com.app", "2.0.0", channel: "beta");
        await _fixture.Db.PackageVersions.Where(v => v.VersionString == "1.1.0")
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.IsDeprecated, true));
        var (latestOnly, _) = await _links.CreateAsync(new DownloadLinkOptions("l", ["t"]));
        var (full, _) = await _links.CreateAsync(new DownloadLinkOptions("f", ["t"], DisplayMode: DownloadLinkDisplayMode.FullHistory));

        await Assert.That(await Installer(latestOnly, "com.app", "1.0.0")).IsNull().Because("LatestOnly serves only latest");
        await Assert.That(await Installer(full, "com.app", "1.0")).IsEqualTo("1.0.0");
        await Assert.That(await Installer(full, "com.app", "1.1.0")).IsNull().Because("deprecated");
        await Assert.That(await Installer(full, "com.app", "2.0.0")).IsNull().Because("another channel");
    }

    [Test]
    public async Task Page_LatestOnlyListsTheNewest_FullHistoryAddsOlderVersions_WithLinkUrls()
    {
        await Package("com.app", DownloadAccessMode.PackageKeyRequired, "t");
        await Package("com.empty", DownloadAccessMode.Open, "t");
        await Publish("com.app", "1.0.0");
        await Publish("com.app", "1.1.0");
        var (latestOnly, key) = await _links.CreateAsync(new DownloadLinkOptions("l", ["t"]));
        var (full, _) = await _links.CreateAsync(new DownloadLinkOptions("f", ["t"], DisplayMode: DownloadLinkDisplayMode.FullHistory));

        var page = await _links.GetPageAsync(latestOnly, key);
        var app = page.Packages.Single(p => p.PackageId == "com.app");
        await Assert.That(app.Versions.Select(v => v.Version)).IsEquivalentTo(new[] { "1.1.0" }, CollectionOrdering.Matching);
        await Assert.That(app.Versions[0].Installers.Single().Url).IsEqualTo($"/get/{key}/installer/com.app/latest/windows/x64/online");
        await Assert.That(page.Packages.Single(p => p.PackageId == "com.empty").Versions).IsEmpty();

        var history = await _links.GetPageAsync(full, "my-alias");
        var versions = history.Packages.Single(p => p.PackageId == "com.app").Versions;
        await Assert.That(versions.Select(v => v.Version)).IsEquivalentTo(new[] { "1.1.0", "1.0.0" }, CollectionOrdering.Matching);
        await Assert.That(versions[1].Installers.Single().Url).IsEqualTo("/get/my-alias/installer/com.app/1.0.0/windows/x64/online");
    }

    private async Task<Package> Package(string packageId, DownloadAccessMode access, params string[] tags)
    {
        var package = await _fixture.SeedPackageAsync(packageId, packageId);
        package.DownloadAccessMode = access;
        await _fixture.Db.SaveChangesAsync();
        foreach (var tag in tags)
            await _tags.AddTagAsync(package.Id, tag);
        return package;
    }

    private async Task<string?> Installer(DownloadLink link, string packageId, string version)
    {
        var tracked = (await _links.GetAsync(link.Id))!;
        var installer = await _links.GetInstallerAsync(tracked, packageId, version, TargetOS.Windows, Architecture.X64, "online");
        return installer?.Build.Version.VersionString;
    }

    private async Task Publish(string packageId, string version, string channel = "stable")
    {
        var upload = _fixture.UploadService;
        var session = await upload.StartSessionAsync(packageId, version, channel, TargetOS.Windows, Architecture.X64);
        var bytes = Encoding.UTF8.GetBytes($"{packageId} {version}");
        await upload.UploadFileAsync(session.Id, "app.bin", Sha(bytes), new MemoryStream(bytes));
        var setup = Encoding.UTF8.GetBytes($"setup {packageId} {version}");
        await upload.UploadInstallerAsync(session.Id, "online", $"Setup-{version}.exe", Sha(setup), new MemoryStream(setup));
        await upload.CompleteSessionAsync(session.Id, null);
        _fixture.Db.ChangeTracker.Clear();
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>The time the link service sees; a test moves it forward.</summary>
    private sealed class Clock
    {
        public DateTime UtcNow { get; set; } = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    }
}
