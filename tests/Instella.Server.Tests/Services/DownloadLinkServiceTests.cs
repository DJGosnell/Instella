using System.Security.Cryptography;
using System.Text;
using Instella.Server.Data.Entities;
using Instella.Server.Models;
using Instella.Server.Services;
using Instella.Server.Tests.Integration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Instella.Server.Tests.Services;

/// <summary>
/// Package tags and download links at the service level: key format and storage, regeneration,
/// alias rename/remove, expiry, revoke, password unlock, tag matching, and which installers a link serves.
/// </summary>
[TestFixture]
public sealed class DownloadLinkServiceTests
{
    private const string Ip = "198.51.100.9";
    private ServerTestFixture _fixture = null!;
    private PackageTagService _tags = null!;
    private DownloadLinkService _links = null!;
    private DateTime _now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [SetUp]
    public void SetUp()
    {
        _fixture = new ServerTestFixture();
        _tags = new PackageTagService(_fixture.Db);
        _links = NewLinkService(SecretProtector.None);
    }

    [TearDown]
    public void TearDown() => _fixture.Dispose();

    private DownloadLinkService NewLinkService(SecretProtector secrets) =>
        new(_fixture.Db, secrets, new EphemeralDataProtectionProvider(), _fixture.PackageService, new SecurityLogService(_fixture.Db))
        {
            UtcNow = () => _now,
        };

    [Test]
    public async Task Tags_AreNormalized_Deduplicated_AndValidated()
    {
        var package = await _fixture.SeedPackageAsync();

        Assert.That(await _tags.AddTagAsync(package.Id, " Partner-A "), Is.EqualTo("partner-a"));
        await _tags.AddTagAsync(package.Id, "PARTNER-A");
        await _tags.AddTagAsync(package.Id, "beta");
        Assert.That(await _tags.GetTagsAsync(package.Id), Is.EqualTo(new[] { "beta", "partner-a" }));

        Assert.ThrowsAsync<ArgumentException>(() => _tags.AddTagAsync(package.Id, "not a tag"));
        Assert.ThrowsAsync<ArgumentException>(() => _tags.AddTagAsync(package.Id, new string('a', 33)));
        Assert.ThrowsAsync<ArgumentException>(() => _tags.SetTagsAsync(package.Id, ["ok", "-bad"]));
        Assert.That(await _tags.GetTagsAsync(package.Id), Is.EqualTo(new[] { "beta", "partner-a" }), "a failed set changes nothing");

        Assert.That(await _tags.SetTagsAsync(package.Id, ["Gamma", "beta", "gamma"]), Is.EqualTo(new[] { "beta", "gamma" }));
        Assert.That(await _tags.RemoveTagAsync(package.Id, "BETA"), Is.True);
        Assert.That(await _tags.RemoveTagAsync(package.Id, "beta"), Is.False);
        Assert.That(await _tags.GetAllTagNamesAsync(), Is.EqualTo(new[] { "gamma" }));
    }

    [Test]
    public async Task DeletingAPackage_DeletesItsTags()
    {
        var package = await _fixture.SeedPackageAsync();
        await _tags.AddTagAsync(package.Id, "partner");

        await _fixture.PackageService.DeletePackageAsync(package.Id);

        Assert.That(await _fixture.Db.PackageTags.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task Create_IssuesA43CharBase64UrlKey_StoresItsHashAndAProtectedCopy_AndLogs()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var links = NewLinkService(protector);

        var (link, key) = await links.CreateAsync(new DownloadLinkOptions(" Partner A ", ["Partner"], Channel: "Beta"), actor: "admin");

        Assert.That(key, Has.Length.EqualTo(43));
        Assert.That(DownloadLinkService.LooksLikeKey(key), Is.True);
        Assert.That(link.KeyHash, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))));
        Assert.That(link.KeyProtected, Is.Not.EqualTo(key).And.Not.Contain(key));
        Assert.That(links.GetKey(link), Is.EqualTo(key));
        Assert.That(link.Name, Is.EqualTo("Partner A"));
        Assert.That(link.Channel, Is.EqualTo("beta"));
        Assert.That(link.Tags.Select(t => t.Name), Is.EqualTo(new[] { "partner" }));
        Assert.That((await links.ResolveAsync(key, Ip))?.Id, Is.EqualTo(link.Id));

        var logged = await _fixture.Db.SecurityEvents.SingleAsync();
        Assert.That(logged.EventType, Is.EqualTo(SecurityEventType.DownloadLinkCreated));
        Assert.That(logged.Username, Is.EqualTo("admin"));
        Assert.That(logged.Details, Does.Not.Contain(key));
    }

    [Test]
    public async Task RegenerateKey_KillsTheOldKeyAtOnce_LogsItsUse_KeepsTheAlias_AndEndsUnlockCookies()
    {
        var (link, oldKey) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"], Alias: "partner", Password: "s3cret"));
        var oldCookie = _links.CreateUnlockValue(link);
        Assert.That(_links.IsUnlocked(link, oldCookie), Is.True);

        var newKey = await _links.RegenerateKeyAsync(link.Id, "admin");
        _fixture.Db.ChangeTracker.Clear();

        Assert.That(newKey, Is.Not.Null.And.Not.EqualTo(oldKey));
        Assert.That(await _links.ResolveAsync(oldKey, Ip), Is.Null, "no grace period");
        var current = await _links.ResolveAsync(newKey!, Ip);
        Assert.That(current?.Id, Is.EqualTo(link.Id));
        Assert.That(current!.KeyGeneration, Is.EqualTo(2));
        Assert.That(_links.GetKey(current), Is.EqualTo(newKey));
        Assert.That((await _links.ResolveAsync("partner", Ip))?.Id, Is.EqualTo(link.Id), "the alias is untouched");
        Assert.That(_links.IsUnlocked(current, oldCookie), Is.False, "the old generation's cookie is dead");
        Assert.That(_links.IsUnlocked(current, _links.CreateUnlockValue(current)), Is.True);

        var events = await _fixture.Db.SecurityEvents.Select(e => e.EventType).ToListAsync();
        Assert.That(events, Does.Contain(SecurityEventType.DownloadLinkKeyRegenerated));
        Assert.That(events, Does.Contain(SecurityEventType.DownloadLinkRetiredKeyUsed));
        Assert.That(await _fixture.Db.RetiredDownloadLinkKeys.SingleAsync(), Has.Property(nameof(RetiredDownloadLinkKey.LinkId)).EqualTo(link.Id));
    }

    [Test]
    public async Task Alias_RenameAndRemove_DoNotKeepTheOldAlias()
    {
        var (link, key) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"], Alias: "Partner-Downloads"));
        var (other, _) = await _links.CreateAsync(new DownloadLinkOptions("y", ["t"]));
        Assert.That(link.Alias, Is.EqualTo("partner-downloads"));
        Assert.That((await _links.ResolveAsync("PARTNER-Downloads", Ip))?.Id, Is.EqualTo(link.Id));

        Assert.ThrowsAsync<InvalidOperationException>(() => _links.SetAliasAsync(other.Id, "partner-downloads"));
        Assert.ThrowsAsync<ArgumentException>(() => _links.SetAliasAsync(other.Id, "bad alias"));
        Assert.ThrowsAsync<InvalidOperationException>(() => _links.CreateAsync(new DownloadLinkOptions("z", ["t"], Alias: "partner-downloads")));

        Assert.That(await _links.SetAliasAsync(link.Id, "renamed", "admin"), Is.True);
        Assert.That(await _links.ResolveAsync("partner-downloads", Ip), Is.Null);
        Assert.That((await _links.ResolveAsync("renamed", Ip))?.Id, Is.EqualTo(link.Id));

        Assert.That(await _links.SetAliasAsync(link.Id, null, "admin"), Is.True);
        Assert.That(await _links.ResolveAsync("renamed", Ip), Is.Null);
        Assert.That((await _links.ResolveAsync(key, Ip))?.Id, Is.EqualTo(link.Id), "the key still works");
        Assert.That(await _fixture.Db.SecurityEvents.CountAsync(e => e.EventType == SecurityEventType.DownloadLinkAliasChanged), Is.EqualTo(2));
    }

    [Test]
    public async Task ExpiredAndRevokedLinks_DoNotResolve()
    {
        var (link, key) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"], ExpiresAt: _now.AddHours(1)));
        Assert.That(await _links.ResolveAsync(key, Ip), Is.Not.Null);

        _now = _now.AddHours(2);
        Assert.That(await _links.ResolveAsync(key, Ip), Is.Null, "expired");

        Assert.That(await _links.SetExpiryAsync(link.Id, null), Is.True);
        Assert.That(await _links.ResolveAsync(key, Ip), Is.Not.Null, "expiry cleared");

        Assert.That(await _links.RevokeAsync(link.Id, "admin"), Is.True);
        Assert.That(await _links.ResolveAsync(key, Ip), Is.Null, "revoked");
        Assert.That(await _fixture.Db.SecurityEvents.CountAsync(e => e.EventType == SecurityEventType.DownloadLinkRevoked), Is.EqualTo(1));
        Assert.That(await _links.ResolveAsync("unknown-alias", Ip), Is.Null);
        Assert.That(await _links.ResolveAsync(DownloadLinkService.NewKey(), Ip), Is.Null);
    }

    [Test]
    public async Task Password_SetVerifyClear()
    {
        var (link, _) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"]));
        Assert.That(_links.IsUnlocked(link, null), Is.True, "no password, nothing to unlock");

        Assert.ThrowsAsync<ArgumentException>(() => _links.SetPasswordAsync(link.Id, " "));
        await _links.SetPasswordAsync(link.Id, "s3cret");
        var locked = (await _links.GetAsync(link.Id))!;
        Assert.That(locked.PasswordHash, Is.Not.Null.And.Not.Contain("s3cret"));
        Assert.That(DownloadLinkService.VerifyPassword(locked, "s3cret"), Is.True);
        Assert.That(DownloadLinkService.VerifyPassword(locked, "wrong"), Is.False);
        Assert.That(_links.IsUnlocked(locked, null), Is.False);
        Assert.That(_links.IsUnlocked(locked, "garbage"), Is.False);

        await _links.SetPasswordAsync(link.Id, null);
        Assert.That(_links.IsUnlocked((await _links.GetAsync(link.Id))!, null), Is.True);
    }

    [Test]
    public async Task ChangingOrClearingThePassword_EndsIssuedUnlockCookies()
    {
        var (link, _) = await _links.CreateAsync(new DownloadLinkOptions("x", ["t"], Password: "first"));
        var cookie = _links.CreateUnlockValue((await _links.GetAsync(link.Id))!);
        Assert.That(_links.IsUnlocked((await _links.GetAsync(link.Id))!, cookie), Is.True);

        await _links.SetPasswordAsync(link.Id, "second");
        var changed = (await _links.GetAsync(link.Id))!;
        Assert.That(_links.IsUnlocked(changed, cookie), Is.False, "a password change ends the old cookie");
        var second = _links.CreateUnlockValue(changed);
        Assert.That(_links.IsUnlocked(changed, second), Is.True);

        // Clearing and setting the password again must not revive either cookie.
        await _links.SetPasswordAsync(link.Id, null);
        await _links.SetPasswordAsync(link.Id, "first");
        var again = (await _links.GetAsync(link.Id))!;
        Assert.That(_links.IsUnlocked(again, cookie), Is.False);
        Assert.That(_links.IsUnlocked(again, second), Is.False);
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

        Assert.That(matched.Select(p => p.PackageId), Is.EquivalentTo(new[] { "com.open", "com.token", "com.master" }));
        Assert.That(matched.Single(p => p.PackageDbId == open.Id).UpdateWarning, Is.EqualTo(LinkUpdateWarning.None));
        Assert.That(matched.Single(p => p.PackageDbId == token.Id).UpdateWarning, Is.EqualTo(LinkUpdateWarning.NeedsDownloadToken));
        Assert.That(matched.Single(p => p.PackageDbId == master.Id).UpdateWarning, Is.EqualTo(LinkUpdateWarning.CannotUpdate));

        await _links.UpdateAsync(link.Id, tags: ["c"]);
        Assert.That((await _links.GetMatchedPackagesAsync(link.Id)).Select(p => p.PackageId), Is.EqualTo(new[] { "com.other" }));
    }

    [Test]
    public async Task Installer_PrivateTaggedPackageIsServed_UntaggedIsNot()
    {
        await Package("com.private", DownloadAccessMode.MasterKeyRequired, "partner");
        await Package("com.untagged", DownloadAccessMode.Open);
        await Publish("com.private", "1.0.0");
        await Publish("com.untagged", "1.0.0");
        var (link, _) = await _links.CreateAsync(new DownloadLinkOptions("x", ["partner"]));

        Assert.That(await Installer(link, "com.private", "latest"), Is.EqualTo("1.0.0"));
        Assert.That(await Installer(link, "com.untagged", "latest"), Is.Null);
        Assert.That(await Installer(link, "com.unknown", "latest"), Is.Null);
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

        Assert.That(await Installer(stable, "com.app", "latest"), Is.EqualTo("1.1.0"));
        Assert.That(await Installer(beta, "com.app", "latest"), Is.EqualTo("2.0.0"));

        await _fixture.PackageService.SetChannelPinAsync(package.Id, "stable", "1.0.0");
        Assert.That(await Installer(stable, "com.app", "latest"), Is.EqualTo("1.0.0"));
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

        Assert.That(await Installer(latestOnly, "com.app", "1.0.0"), Is.Null, "LatestOnly serves only latest");
        Assert.That(await Installer(full, "com.app", "1.0"), Is.EqualTo("1.0.0"));
        Assert.That(await Installer(full, "com.app", "1.1.0"), Is.Null, "deprecated");
        Assert.That(await Installer(full, "com.app", "2.0.0"), Is.Null, "another channel");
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
        Assert.That(app.Versions.Select(v => v.Version), Is.EqualTo(new[] { "1.1.0" }));
        Assert.That(app.Versions[0].Installers.Single().Url, Is.EqualTo($"/get/{key}/installer/com.app/latest/windows/x64/online"));
        Assert.That(page.Packages.Single(p => p.PackageId == "com.empty").Versions, Is.Empty);

        var history = await _links.GetPageAsync(full, "my-alias");
        var versions = history.Packages.Single(p => p.PackageId == "com.app").Versions;
        Assert.That(versions.Select(v => v.Version), Is.EqualTo(new[] { "1.1.0", "1.0.0" }));
        Assert.That(versions[1].Installers.Single().Url, Is.EqualTo("/get/my-alias/installer/com.app/1.0.0/windows/x64/online"));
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
}
