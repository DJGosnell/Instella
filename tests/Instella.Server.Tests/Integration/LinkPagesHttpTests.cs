using System.Net;
using System.Text.RegularExpressions;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Instella.Server.Tests.Integration;

/// <summary>
/// Download links over HTTP against the real app: <c>/get/{key-or-alias}</c> pages (script-free), the
/// installer route, the identical 404 for unknown/revoked/expired/retired keys, the password form
/// and its unlock cookie, the "links" rate limit and the public error page.
/// </summary>
[TestFixture]
public sealed partial class LinkPagesHttpTests
{
    private PublicPagesServer _server = null!;
    private HttpClient _client = null!;

    [SetUp]
    public async Task SetUp()
    {
        _server = new PublicPagesServer();
        _client = NewClient(_server);
        await _server.SeedAsync("com.test.private", "Secret Tool", DownloadAccessMode.MasterKeyRequired);
        await _server.SeedAsync("com.test.untagged", "Other Tool", DownloadAccessMode.Open);
        await _server.PublishAsync("com.test.private", "1.0.0", "Secret-1.0.0.exe");
        await _server.PublishAsync("com.test.untagged", "1.0.0", "Other-1.0.0.exe");
        await Scoped<PackageTagService>(t => t.AddTagAsync(PackageDbId("com.test.private"), "partner"));
    }

    [TearDown]
    public void TearDown()
    {
        _client.Dispose();
        _server.Dispose();
    }

    [Test]
    public async Task Page_ListsAPrivateTaggedPackage_WithNoScripts_AndItsInstallerDownloadsAndCounts()
    {
        var (_, key) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"]));

        using var page = await _client.GetAsync($"/get/{key}");
        var html = await page.Content.ReadAsStringAsync();
        Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(html, Does.Contain("Secret Tool"));
        Assert.That(html, Does.Not.Contain("Other Tool"));
        var installerUrl = $"/get/{key}/installer/com.test.private/latest/windows/x64/online";
        Assert.That(html, Does.Contain($"href=\"{installerUrl}\""));
        Assert.That(page.Headers.CacheControl?.NoStore, Is.True);
        AssertNoScripts(html);

        using var download = await _client.GetAsync(installerUrl);
        Assert.That(download.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await download.Content.ReadAsStringAsync(), Is.EqualTo("Secret-1.0.0.exe"));
        Assert.That(await Db(db => db.BuildInstallers.SumAsync(i => i.DownloadCount)), Is.EqualTo(1));
    }

    [Test]
    public async Task Installer_OfAnUntaggedPackage_OrAVersionOnALatestOnlyLink_Is404()
    {
        var (_, key) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"]));

        Assert.That((await Get($"/get/{key}/installer/com.test.untagged/latest/windows/x64/online")).Status, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await Get($"/get/{key}/installer/com.test.private/1.0.0/windows/x64/online")).Status, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await Get($"/get/{key}/installer/com.test.private/latest/windows/x64/nope")).Status, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task UnknownRevokedExpiredAndRetiredKeys_GetTheSame404()
    {
        var (unknownStatus, unknownHtml) = await Get($"/get/{DownloadLinkService.NewKey()}");
        Assert.That(unknownStatus, Is.EqualTo(HttpStatusCode.NotFound));
        AssertNoScripts(unknownHtml);

        var (revoked, revokedKey) = await CreateLink(new DownloadLinkOptions("r", ["partner"]));
        await Scoped<DownloadLinkService>(l => l.RevokeAsync(revoked.Id));
        var (_, expiredKey) = await CreateLink(new DownloadLinkOptions("e", ["partner"], ExpiresAt: DateTime.UtcNow.AddMinutes(-1)));
        var (regenerated, retiredKey) = await CreateLink(new DownloadLinkOptions("g", ["partner"]));
        await Scoped<DownloadLinkService>(l => l.RegenerateKeyAsync(regenerated.Id));

        foreach (var path in new[] { $"/get/{revokedKey}", $"/get/{expiredKey}", $"/get/{retiredKey}", "/get/no-such-alias",
                     $"/get/{retiredKey}/installer/com.test.private/latest/windows/x64/online" })
        {
            var (status, html) = await Get(path);
            Assert.That(status, Is.EqualTo(HttpStatusCode.NotFound), path);
            Assert.That(html, Is.EqualTo(unknownHtml), path);
        }
        Assert.That(await Db(db => db.SecurityEvents.AnyAsync(e => e.EventType == SecurityEventType.DownloadLinkRetiredKeyUsed)), Is.True);
    }

    [Test]
    public async Task Alias_ServesThePage_AndARenameDropsTheOldOne()
    {
        var (link, _) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"], Alias: "partner-downloads"));

        var (status, html) = await Get("/get/partner-downloads");
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(html, Does.Contain("href=\"/get/partner-downloads/installer/com.test.private/latest/windows/x64/online\""));
        Assert.That((await Get("/get/partner-downloads/installer/com.test.private/latest/windows/x64/online")).Status, Is.EqualTo(HttpStatusCode.OK));

        await Scoped<DownloadLinkService>(l => l.SetAliasAsync(link.Id, "renamed"));
        Assert.That((await Get("/get/partner-downloads")).Status, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await Get("/get/renamed")).Status, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Password_FormUnlocksWithACookie_AndARegeneratedKeyKillsTheCookie()
    {
        var (link, key) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"], Password: "s3cret"));
        var installerPath = $"/get/{key}/installer/com.test.private/latest/windows/x64/online";

        using var form = await _client.GetAsync($"/get/{key}");
        var formHtml = await form.Content.ReadAsStringAsync();
        Assert.That(form.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(formHtml, Does.Contain("Password required").And.Not.Contain("Secret Tool"));
        AssertNoScripts(formHtml);
        Assert.That((await Get(installerPath)).Status, Is.EqualTo(HttpStatusCode.NotFound), "no cookie, no installer");

        var antiforgery = Cookies(form);
        var token = Token(formHtml);

        using (var wrong = await Post($"/get/{key}", antiforgery, token, "nope"))
        {
            Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await wrong.Content.ReadAsStringAsync(), Does.Contain("not right"));
        }

        string unlock;
        using (var right = await Post($"/get/{key}", antiforgery, token, "s3cret"))
        {
            Assert.That(right.StatusCode, Is.EqualTo(HttpStatusCode.SeeOther));
            Assert.That(right.Headers.Location?.OriginalString, Is.EqualTo($"/get/{key}"));
            var setCookie = right.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(DownloadLinkService.UnlockCookieName + "=", StringComparison.Ordinal));
            Assert.That(setCookie, Does.Contain($"path=/get/{key}").IgnoreCase);
            Assert.That(setCookie, Does.Contain("secure").IgnoreCase);
            Assert.That(setCookie, Does.Contain("httponly").IgnoreCase);
            Assert.That(setCookie, Does.Contain("samesite=lax").IgnoreCase);
            Assert.That(setCookie, Does.Not.Contain("expires").IgnoreCase, "a session cookie");
            unlock = setCookie.Split(';')[0];
        }

        var (status, html) = await Get($"/get/{key}", unlock);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(html, Does.Contain("Secret Tool"));
        Assert.That((await Get(installerPath, unlock)).Status, Is.EqualTo(HttpStatusCode.OK));

        var newKey = await Scoped<DownloadLinkService, string?>(l => l.RegenerateKeyAsync(link.Id));
        Assert.That((await Get($"/get/{key}", unlock)).Status, Is.EqualTo(HttpStatusCode.NotFound), "the old key is dead");
        var (newStatus, newHtml) = await Get($"/get/{newKey}", unlock);
        Assert.That(newStatus, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(newHtml, Does.Contain("Password required"), "the old generation's cookie no longer unlocks");
        Assert.That((await Get($"/get/{newKey}/installer/com.test.private/latest/windows/x64/online", unlock)).Status,
            Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Password_ChangeEndsTheUnlockCookie()
    {
        var (link, key) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"], Password: "s3cret"));
        using var form = await _client.GetAsync($"/get/{key}");
        var token = Token(await form.Content.ReadAsStringAsync());
        string unlock;
        using (var right = await Post($"/get/{key}", Cookies(form), token, "s3cret"))
            unlock = right.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(DownloadLinkService.UnlockCookieName + "=", StringComparison.Ordinal)).Split(';')[0];
        var installerPath = $"/get/{key}/installer/com.test.private/latest/windows/x64/online";
        Assert.That((await Get(installerPath, unlock)).Status, Is.EqualTo(HttpStatusCode.OK));

        await Scoped<DownloadLinkService>(l => l.SetPasswordAsync(link.Id, "changed"));

        var (status, html) = await Get($"/get/{key}", unlock);
        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(html, Does.Contain("Password required"));
        Assert.That((await Get(installerPath, unlock)).Status, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Password_WrongAttempts_BackOff()
    {
        var (_, key) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"], Password: "s3cret"));
        using var form = await _client.GetAsync($"/get/{key}");
        var antiforgery = Cookies(form);
        var token = Token(await form.Content.ReadAsStringAsync());

        for (var i = 0; i <= DownloadLinkService.FreePasswordFailures; i++)
        {
            using var wrong = await Post($"/get/{key}", antiforgery, token, "nope");
            Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        using var blocked = await Post($"/get/{key}", antiforgery, token, "s3cret");
        Assert.That(blocked.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(await blocked.Content.ReadAsStringAsync(), Does.Contain("Too many wrong passwords"));
    }

    [Test]
    public async Task Password_PostWithoutAntiforgeryToken_IsRejected()
    {
        var (_, key) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"], Password: "s3cret"));

        using var response = await _client.PostAsync($"/get/{key}", new FormUrlEncodedContent(new Dictionary<string, string> { ["Password"] = "s3cret" }));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie")
            .Any(c => c.StartsWith(DownloadLinkService.UnlockCookieName, StringComparison.Ordinal)), Is.False);
    }

    [Test]
    public async Task NoMatchingPackage_SaysNothingIsAvailable()
    {
        var (_, key) = await CreateLink(new DownloadLinkOptions("Empty", ["nobody-has-this"]));

        var (status, html) = await Get($"/get/{key}");

        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(html, Does.Contain("Nothing is available"));
    }

    [Test]
    public async Task Links_AreRateLimited()
    {
        using var server = new PublicPagesServer(settings: new Dictionary<string, string> { ["Links:PermitsPerMinute"] = "2" });
        using var client = NewClient(server);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var response = await client.GetAsync("/get/some-alias");
            statuses.Add(response.StatusCode);
        }

        Assert.That(statuses, Is.EqualTo(new[] { HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.TooManyRequests }));
    }

    [Test]
    public async Task UnhandledException_OnAPublicPage_RendersTheScriptFreeErrorPage()
    {
        using var server = new PublicPagesServer(environment: "Production");
        using var client = NewClient(server);
        using (var scope = server.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync("DROP TABLE DownloadLinkTags; DROP TABLE RetiredDownloadLinkKeys; DROP TABLE DownloadLinks;");

        using var response = await client.GetAsync($"/get/{DownloadLinkService.NewKey()}");
        var html = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(html, Does.Contain("<h1>Error</h1>"));
        AssertNoScripts(html);

        using var direct = await client.GetAsync("/public-error");
        Assert.That(direct.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        AssertNoScripts(await direct.Content.ReadAsStringAsync());
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private static HttpClient NewClient(PublicPagesServer server) =>
        server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

    private async Task<(DownloadLink Link, string Key)> CreateLink(DownloadLinkOptions options) =>
        await Scoped<DownloadLinkService, (DownloadLink, string)>(l => l.CreateAsync(options));

    private long PackageDbId(string packageId) =>
        Db(db => db.Packages.Where(p => p.PackageId == packageId).Select(p => p.Id).SingleAsync()).GetAwaiter().GetResult();

    private async Task Scoped<T>(Func<T, Task> action) where T : notnull
    {
        using var scope = _server.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<T>());
    }

    private async Task<TResult> Scoped<T, TResult>(Func<T, Task<TResult>> action) where T : notnull
    {
        using var scope = _server.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<T>());
    }

    private Task<TResult> Db<TResult>(Func<AppDbContext, Task<TResult>> query) => Scoped(query);

    private async Task<(HttpStatusCode Status, string Html)> Get(string path, string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        using var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private Task<HttpResponseMessage> Post(string path, string cookies, string token, string password)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Password"] = password,
                ["__RequestVerificationToken"] = token,
            }),
        };
        request.Headers.Add("Cookie", cookies);
        return _client.SendAsync(request);
    }

    /// <summary>The response's cookies as a Cookie header value.</summary>
    private static string Cookies(HttpResponseMessage response) =>
        string.Join("; ", response.Headers.TryGetValues("Set-Cookie", out var values) ? values.Select(v => v.Split(';')[0]) : []);

    private static string Token(string html) => TokenPattern().Match(html).Groups[1].Value;

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    private static void AssertNoScripts(string html)
    {
        Assert.That(html, Does.Not.Contain("<script").IgnoreCase);
        Assert.That(html, Does.Not.Contain("blazor").IgnoreCase);
    }
}
