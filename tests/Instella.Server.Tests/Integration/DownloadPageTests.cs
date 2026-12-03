using System.Security.Cryptography;
using System.Text;
using Instella.Core.Wire;
using Instella.Server.Data.Entities;
using Instella.Server.Models;
using Instella.Server.Services;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions.Enums;

namespace Instella.Server.Tests.Integration;

/// <summary>
/// The public download page: open packages only, no sign-in, newest first, deprecated versions
/// hidden, and the newest version per platform linked through <c>latest</c>.
/// </summary>
public sealed class DownloadPageTests
{
    private ServerTestFixture _fixture = null!;

    [Before(Test)]
    public async Task SetUp()
    {
        _fixture = new ServerTestFixture();
        await _fixture.SeedPackageAsync("com.test.app", "Quick Notes");
    }

    [After(Test)]
    public void TearDown() => _fixture.Dispose();

    [Test]
    public async Task Model_ListsVersionsWithInstallers_NewestFirst_LatestLinksForTheNewest()
    {
        await Publish("1.0.0", (InstallerKinds.Online, "Web-1.0.0.exe"), (InstallerKinds.Offline, "Setup-1.0.0.exe"));
        await Publish("1.1.0", (InstallerKinds.Online, "Web-1.1.0.exe"));
        await Publish("1.2.0", (InstallerKinds.Online, "Web-1.2.0.exe"));
        await Publish("1.3.0");   // no installers: not listed
        await Deprecate("1.2.0");

        var model = await new DownloadPageService(_fixture.Db).GetAsync("com.test.app", "stable");

        await Assert.That(model!.Versions.Select(v => v.Version)).IsEquivalentTo(new[] { "1.1.0", "1.0.0" }, CollectionOrdering.Matching).Because("deprecated 1.2.0 and installer-less 1.3.0 are not offered");
        // 1.3.0 is the newest build for windows/x64, so no listed version is "latest" there.
        await Assert.That(model.Versions.SelectMany(v => v.Installers).Select(i => i.Url)).All(url => !url.Contains("/latest/", StringComparison.Ordinal));
        await Assert.That(model.Versions[1].Installers.Single(i => i.Kind == InstallerKinds.Offline).Url).IsEqualTo("/api/v1/installer/com.test.app/1.0.0/windows/x64/offline");
    }

    [Test]
    public async Task Model_NewestVersionPerPlatform_UsesTheLatestLink()
    {
        await Publish("1.0.0", (InstallerKinds.Online, "Web-1.0.0.exe"));
        await Publish("2.0.0", (InstallerKinds.Online, "Web-2.0.0.exe"));

        var model = await new DownloadPageService(_fixture.Db).GetAsync("com.test.app", "stable");

        await Assert.That(model!.Versions[0].Installers.Single().Url).IsEqualTo("/api/v1/installer/com.test.app/latest/windows/x64/online");
        await Assert.That(model.Versions[1].Installers.Single().Url).IsEqualTo("/api/v1/installer/com.test.app/1.0.0/windows/x64/online");
    }

    [Test]
    public async Task Model_ACustomChannel_ListsItsVersions_WithChannelLinks()
    {
        // Channels are free names.
        await Publish("1.0.0", (InstallerKinds.Online, "Web-1.0.0.exe"));
        await PublishOn("rc", "1.1.0", (InstallerKinds.Online, "Web-1.1.0.exe"));

        var model = await new DownloadPageService(_fixture.Db).GetAsync("com.test.app", "RC");

        await Assert.That(model!.Channel).IsEqualTo("rc");
        await Assert.That(model.Versions.Select(v => v.Version)).IsEquivalentTo(new[] { "1.1.0" }, CollectionOrdering.Matching);
        await Assert.That(model.Versions[0].Installers.Single().Url).IsEqualTo("/api/v1/installer/com.test.app/latest/windows/x64/online?channel=rc");
    }

    [Test]
    [Arguments("nope")]
    [Arguments("not a channel")]
    public async Task Model_AChannelThePackageDoesNotHave_LooksLikeAnUnknownPackage(string channel)
    {
        await Publish("1.0.0", (InstallerKinds.Online, "Web-1.0.0.exe"));

        await Assert.That(await new DownloadPageService(_fixture.Db).GetAsync("com.test.app", channel)).IsNull();
    }

    [Test]
    public async Task Model_PrivatePackage_HasNoPage()
    {
        await Publish("1.0.0", (InstallerKinds.Online, "Web-1.0.0.exe"));
        await _fixture.Db.Packages.ExecuteUpdateAsync(u => u.SetProperty(p => p.DownloadAccessMode, DownloadAccessMode.PackageKeyRequired));

        await Assert.That(await new DownloadPageService(_fixture.Db).GetAsync("com.test.app", "stable")).IsNull();
        await Assert.That(await new DownloadPageService(_fixture.Db).GetAsync("com.unknown", "stable")).IsNull();
    }

    [Test]
    public async Task Index_IsNullWhileTheSettingIsOff_ListsOpenPackagesWhenOn()
    {
        await _fixture.SeedPackageAsync("com.test.private", "A Private App");
        await _fixture.Db.Packages.Where(p => p.PackageId == "com.test.private")
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.DownloadAccessMode, DownloadAccessMode.MasterKeyRequired));
        await _fixture.SeedPackageAsync("com.test.other", "Another App");
        var service = new DownloadPageService(_fixture.Db);
        var settings = new StorageSettingsService(_fixture.Db, SecretProtector.None);

        await Assert.That(await service.GetIndexAsync()).IsNull().Because("no settings row: off");
        await Assert.That(await settings.SetPublicDownloadIndexAsync(true)).IsFalse().Because("nothing to save before setup");

        _fixture.Db.ServerSettings.Add(new ServerSettings());
        await _fixture.Db.SaveChangesAsync();
        await Assert.That(await service.GetIndexAsync()).IsNull().Because("default off");

        await Assert.That(await settings.SetPublicDownloadIndexAsync(true)).IsTrue();
        var index = await service.GetIndexAsync();
        await Assert.That(index!.Select(p => p.PackageId)).IsEquivalentTo(new[] { "com.test.other", "com.test.app" }, CollectionOrdering.Matching).Because("open packages by display name; the private one is not listed");
    }

    private Task Publish(string version, params (string Kind, string FileName)[] installers) =>
        PublishOn("stable", version, installers);

    private async Task PublishOn(string channel, string version, params (string Kind, string FileName)[] installers)
    {
        var session = await _fixture.UploadService.StartSessionAsync("com.test.app", version, channel, TargetOS.Windows, Architecture.X64);
        await _fixture.UploadService.UploadFileAsync(session.Id, "app.exe", Sha("app " + version), Stream("app " + version));
        foreach (var (kind, fileName) in installers)
            await _fixture.UploadService.UploadInstallerAsync(session.Id, kind, fileName, Sha(fileName), Stream(fileName));
        await _fixture.UploadService.CompleteSessionAsync(session.Id, "Changes in " + version);
        // Distinct release times, oldest first.
        await _fixture.Db.PackageVersions.Where(v => v.VersionString == version)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.ReleasedAt, DateTime.UtcNow.AddDays(Version.Parse(version).Minor)));
        _fixture.Db.ChangeTracker.Clear();
    }

    private Task Deprecate(string version) =>
        _fixture.Db.PackageVersions.Where(v => v.VersionString == version).ExecuteUpdateAsync(u => u.SetProperty(v => v.IsDeprecated, true));

    private static MemoryStream Stream(string s) => new(Encoding.UTF8.GetBytes(s));
    private static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
}
