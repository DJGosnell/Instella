using AngleSharp.Dom;
using Bunit;
using Instella.Server.Components.Pages;
using Instella.Server.Components.Shared;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Enums;

namespace Instella.Server.Tests.Integration;

/// <summary>
/// The admin UI over tags and download links: the package pane's tag editor, and the Links page
/// (create, copy URL, regenerate behind a confirmation, alias rename/remove, password, expiry,
/// revoke, and the per-package update warnings).
/// </summary>
public sealed class LinksUiTests
{
    private ServerTestFixture _fixture = null!;
    private BunitContext _ctx = null!;
    private PackageTagService _tags = null!;
    private DownloadLinkService _links = null!;

    [Before(Test)]
    public void SetUp()
    {
        _fixture = new ServerTestFixture();
        _tags = new PackageTagService(_fixture.Db);
        _links = new DownloadLinkService(_fixture.Db, SecretProtector.None, new EphemeralDataProtectionProvider(),
            _fixture.PackageService, new SecurityLogService(_fixture.Db));
        _ctx = new BunitContext();
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.AddAuthorization().SetAuthorized("alice");
        _ctx.Services.AddSingleton(_fixture.PackageService);
        _ctx.Services.AddSingleton(_fixture.ReleaseApprovals);
        _ctx.Services.AddSingleton<AppDbContext>(_fixture.Db);
        _ctx.Services.AddSingleton(new DownloadTokenService(_fixture.Db, new MemoryCache(new MemoryCacheOptions())));
        _ctx.Services.AddSingleton(_tags);
        _ctx.Services.AddSingleton(_links);
    }

    [After(Test)]
    public void TearDown()
    {
        _ctx.Dispose();
        _fixture.Dispose();
    }

    private static IElement Button(IRenderedComponent<Links> cut, string text) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == text);

    private async Task<Package> SeedTaggedAsync(string packageId, DownloadAccessMode access, string tag)
    {
        var package = await _fixture.SeedPackageAsync(packageId, packageId + " app");
        package.DownloadAccessMode = access;
        await _fixture.Db.SaveChangesAsync();
        await _tags.AddTagAsync(package.Id, tag);
        return package;
    }

    private async Task<IRenderedComponent<Links>> OpenLinkAsync(long linkId)
    {
        var cut = _ctx.Render<Links>();
        cut.WaitForElement(".links-table");
        var row = cut.FindAll(".links-table tbody tr").Single(r => r.QuerySelector("button") is not null
            && _fixture.Db.DownloadLinks.AsNoTracking().Single(l => l.Id == linkId).Name == r.QuerySelector("td")!.TextContent.Trim());
        await row.QuerySelector("button")!.ClickAsync(new());
        cut.WaitForElement(".link-pane h3");
        return cut;
    }

    private async Task<DownloadLink> LinkAsync(long id)
    {
        _fixture.Db.ChangeTracker.Clear();
        return await _fixture.Db.DownloadLinks.Include(l => l.Tags).SingleAsync(l => l.Id == id);
    }

    [Test]
    public async Task PackagePane_AddsNormalizedTags_RejectsInvalidOnes_AndRemovesThem()
    {
        var seeded = await _fixture.SeedPackageAsync();
        var package = (await _fixture.PackageService.GetPackageByIdAsync(seeded.Id))!;

        var cut = _ctx.Render<PackageProperties>(p => p.Add(x => x.Package, package));
        await Assert.That(cut.Markup).Contains("No tags.");

        cut.Find("#new-tag").Change("Partner-A, beta");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Add tag").ClickAsync(new());
        await Assert.That(await _tags.GetTagsAsync(package.Id)).IsEquivalentTo(new[] { "beta", "partner-a" }, CollectionOrdering.Matching);
        await Assert.That(cut.FindAll(".tag-chip span").Select(s => s.TextContent)).IsEquivalentTo(new[] { "beta", "partner-a" }, CollectionOrdering.Matching);

        cut.Find("#new-tag").Change("-bad");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Add tag").ClickAsync(new());
        await Assert.That(cut.Find(".error").TextContent).Contains("'-bad'").And.Contains(PackageTagService.Rule);
        await Assert.That(await _tags.GetTagsAsync(package.Id)).Count().IsEqualTo(2);

        await cut.Find("button[aria-label='Remove tag beta']").ClickAsync(new());
        await Assert.That(await _tags.GetTagsAsync(package.Id)).IsEquivalentTo(new[] { "partner-a" }, CollectionOrdering.Matching);
        await Assert.That(cut.FindAll(".tag-chip span").Select(s => s.TextContent)).IsEquivalentTo(new[] { "partner-a" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task LinksPage_CreatesALink_ListsIt_AndShowsItsUrlToCopy()
    {
        await SeedTaggedAsync("com.test.app", DownloadAccessMode.Open, "partner");

        var cut = _ctx.Render<Links>();
        cut.Find("#new-link-name").Change("Partner A");
        cut.Find("#new-link-tags").Change("Partner");
        cut.Find("#new-link-alias").Change("partner-a");
        await Button(cut, "Create link").ClickAsync(new());

        var link = await _fixture.Db.DownloadLinks.AsNoTracking().Include(l => l.Tags).SingleAsync();
        await Assert.That(link.Name).IsEqualTo("Partner A");
        await Assert.That(link.Tags.Select(t => t.Name)).IsEquivalentTo(new[] { "partner" }, CollectionOrdering.Matching);
        await Assert.That(link.Alias).IsEqualTo("partner-a");
        await Assert.That((await _fixture.Db.SecurityEvents.SingleAsync()).Username).IsEqualTo("alice");

        cut.WaitForElement(".link-pane h3");
        var urls = cut.FindAll(".copyable-url input").Select(i => i.GetAttribute("value")).ToList();
        await Assert.That(urls).IsEquivalentTo(new string?[] { "http://localhost/get/" + _links.GetKey(link), "http://localhost/get/partner-a" }, CollectionOrdering.Matching);
        await Assert.That(cut.Find(".links-table").TextContent).Contains("Partner A").And.Contains("Active");

        await cut.FindAll(".copyable-url button")[0].ClickAsync(new());
        await Assert.That(_ctx.JSInterop.Invocations.Single(i => i.Identifier == "navigator.clipboard.writeText").Arguments[0]).IsEqualTo("http://localhost/get/" + _links.GetKey(link));
    }

    [Test]
    public async Task LinksPage_InvalidInput_ShowsTheError_AndCreatesNothing()
    {
        var cut = _ctx.Render<Links>();
        cut.Find("#new-link-name").Change("Partner A");
        cut.Find("#new-link-tags").Change("not_a_tag");
        await Button(cut, "Create link").ClickAsync(new());

        await Assert.That(cut.Find(".error").TextContent).Contains("'not_a_tag'");
        await Assert.That(await _fixture.Db.DownloadLinks.CountAsync()).IsZero();
    }

    [Test]
    public async Task RegenerateKey_AsksFirst_ThenKillsTheOldUrl_AndShowsTheNewOne()
    {
        var (created, oldKey) = await _links.CreateAsync(new DownloadLinkOptions("Partner A", ["partner"]));
        var cut = await OpenLinkAsync(created.Id);

        await Button(cut, "Regenerate key…").ClickAsync(new());
        await Assert.That(cut.Find(".confirm-panel").TextContent).Contains("stop working immediately").And.Contains(oldKey);
        await Assert.That(_links.GetKey(await LinkAsync(created.Id))).IsEqualTo(oldKey).Because("nothing happens before the confirmation");

        await Button(cut, "Regenerate key").ClickAsync(new());

        var newKey = _links.GetKey(await LinkAsync(created.Id));
        await Assert.That(newKey).IsNotEqualTo(oldKey);
        await Assert.That(await _links.ResolveAsync(oldKey, "198.51.100.9")).IsNull();
        await Assert.That(cut.Find(".new-key-banner input").GetAttribute("value")).IsEqualTo("http://localhost/get/" + newKey);
        await Assert.That(await _fixture.Db.SecurityEvents.CountAsync(e => e.EventType == SecurityEventType.DownloadLinkKeyRegenerated && e.Username == "alice")).IsEqualTo(1);
    }

    [Test]
    public async Task Alias_CanBeSet_Renamed_AndRemoved()
    {
        var (created, _) = await _links.CreateAsync(new DownloadLinkOptions("Partner A", ["partner"]));
        await _links.CreateAsync(new DownloadLinkOptions("Other", ["other"], Alias: "taken"));
        var cut = await OpenLinkAsync(created.Id);

        cut.Find("#link-alias").Change("First");
        await Button(cut, "Set alias").ClickAsync(new());
        await Assert.That((await LinkAsync(created.Id)).Alias).IsEqualTo("first");
        await Assert.That(cut.FindAll(".copyable-url input").Select(i => i.GetAttribute("value"))).Contains("http://localhost/get/first");

        cut.Find("#link-alias").Change("taken");
        await Button(cut, "Rename").ClickAsync(new());
        await Assert.That(cut.Find(".link-pane .error").TextContent).Contains("taken");
        await Assert.That((await LinkAsync(created.Id)).Alias).IsEqualTo("first");

        cut.Find("#link-alias").Change("second");
        await Button(cut, "Rename").ClickAsync(new());
        await Assert.That((await LinkAsync(created.Id)).Alias).IsEqualTo("second");

        await Button(cut, "Remove alias").ClickAsync(new());
        await Assert.That((await LinkAsync(created.Id)).Alias).IsNull();
        await Assert.That(await _fixture.Db.SecurityEvents.CountAsync(e => e.EventType == SecurityEventType.DownloadLinkAliasChanged)).IsEqualTo(3);
    }

    [Test]
    public async Task Settings_Password_AndExpiry_AreSaved()
    {
        var (created, _) = await _links.CreateAsync(new DownloadLinkOptions("Partner A", ["partner"]));
        var cut = await OpenLinkAsync(created.Id);

        cut.Find("#link-name").Change("Partner B");
        cut.Find("#link-tags").Change("partner, beta");
        cut.Find("#link-channel").Change("Beta");
        cut.Find("#link-mode").Change(DownloadLinkDisplayMode.FullHistory.ToString());
        await Button(cut, "Save").ClickAsync(new());
        var link = await LinkAsync(created.Id);
        await Assert.That((link.Name, link.Channel, link.DisplayMode)).IsEqualTo(("Partner B", "beta", DownloadLinkDisplayMode.FullHistory));
        await Assert.That(link.Tags.Select(t => t.Name).Order()).IsEquivalentTo(new[] { "beta", "partner" }, CollectionOrdering.Matching);

        cut.Find("#link-password").Change("s3cret");
        await Button(cut, "Set password").ClickAsync(new());
        link = await LinkAsync(created.Id);
        await Assert.That((DownloadLinkService.VerifyPassword(link, "s3cret"), link.PasswordGeneration)).IsEqualTo((true, 2));
        await Button(cut, "Remove password").ClickAsync(new());
        link = await LinkAsync(created.Id);
        await Assert.That((link.PasswordHash, link.PasswordGeneration)).IsEqualTo(((string?)null, 3));

        cut.Find("#link-expiry").Change(DateTime.Now.AddDays(10).ToString("yyyy-MM-dd"));
        await Button(cut, "Set expiry").ClickAsync(new());
        await Assert.That((await LinkAsync(created.Id)).ExpiresAt.GetValueOrDefault()).IsGreaterThan(DateTime.UtcNow.AddDays(8));
        await Button(cut, "Never expire").ClickAsync(new());
        await Assert.That((await LinkAsync(created.Id)).ExpiresAt).IsNull();

        cut.Find("#link-expiry").Change(DateTime.Now.AddDays(-2).ToString("yyyy-MM-dd"));
        await Button(cut, "Set expiry").ClickAsync(new());
        await Assert.That(cut.Find(".link-pane .error").TextContent).Contains("future");
    }

    [Test]
    public async Task MatchedPackages_ShowTheUpdateWarningPerAccessMode()
    {
        await SeedTaggedAsync("com.open", DownloadAccessMode.Open, "partner");
        await SeedTaggedAsync("com.token", DownloadAccessMode.PackageKeyRequired, "partner");
        await SeedTaggedAsync("com.master", DownloadAccessMode.MasterKeyRequired, "partner");
        await SeedTaggedAsync("com.untagged", DownloadAccessMode.Open, "elsewhere");
        var (created, _) = await _links.CreateAsync(new DownloadLinkOptions("Partner A", ["partner"]));

        var cut = await OpenLinkAsync(created.Id);

        var rows = cut.FindAll(".matched-packages tbody tr").Select(r => r.TextContent).ToList();
        await Assert.That(rows).Count().IsEqualTo(3);
        await Assert.That(rows.Single(r => r.Contains("com.token"))).Contains(".WithDownloadToken(...)");
        await Assert.That(rows.Single(r => r.Contains("com.master"))).Contains("cannot update");
        await Assert.That(rows.Single(r => r.Contains("com.open"))).Contains("updates as usual");
    }

    [Test]
    public async Task Revoke_AsksFirst_ThenEndsTheLink()
    {
        var (created, key) = await _links.CreateAsync(new DownloadLinkOptions("Partner A", ["partner"]));
        var cut = await OpenLinkAsync(created.Id);

        await Button(cut, "Revoke…").ClickAsync(new());
        await Assert.That((await LinkAsync(created.Id)).IsRevoked).IsFalse().Because("nothing happens before the confirmation");
        await Button(cut, "Revoke").ClickAsync(new());

        await Assert.That((await LinkAsync(created.Id)).IsRevoked).IsTrue();
        await Assert.That(await _links.ResolveAsync(key, "198.51.100.9")).IsNull();
        await Assert.That(cut.Find(".link-pane h3").TextContent).Contains("Revoked");
        await Assert.That(cut.FindAll(".copyable-url")).IsEmpty().Because("a revoked link offers no URL to copy");
    }
}
