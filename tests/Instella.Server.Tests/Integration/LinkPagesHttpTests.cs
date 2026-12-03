using System.Net;
using System.Text.RegularExpressions;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Enums;

namespace Instella.Server.Tests.Integration;

/// <summary>
/// Download links over HTTP against the real app: <c>/get/{key-or-alias}</c> pages (script-free), the
/// installer route, the identical 404 for unknown/revoked/expired/retired keys, the password form
/// and its unlock cookie, the "links" rate limit and the public error page.
/// </summary>
public sealed partial class LinkPagesHttpTests
{
    private PublicPagesServer _server = null!;
    private HttpClient _client = null!;

    [Before(Test)]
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

    [After(Test)]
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
        await Assert.That(page.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(html).Contains("Secret Tool");
        await Assert.That(html).DoesNotContain("Other Tool");
        var installerUrl = $"/get/{key}/installer/com.test.private/latest/windows/x64/online";
        await Assert.That(html).Contains($"href=\"{installerUrl}\"");
        await Assert.That(page.Headers.CacheControl?.NoStore).IsTrue();
        await AssertNoScripts(html);

        using var download = await _client.GetAsync(installerUrl);
        await Assert.That(download.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await download.Content.ReadAsStringAsync()).IsEqualTo("Secret-1.0.0.exe");
        await Assert.That(await Db(db => db.BuildInstallers.SumAsync(i => i.DownloadCount))).IsEqualTo(1);
    }

    [Test]
    public async Task Installer_OfAnUntaggedPackage_OrAVersionOnALatestOnlyLink_Is404()
    {
        var (_, key) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"]));

        await Assert.That((await Get($"/get/{key}/installer/com.test.untagged/latest/windows/x64/online")).Status).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await Get($"/get/{key}/installer/com.test.private/1.0.0/windows/x64/online")).Status).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await Get($"/get/{key}/installer/com.test.private/latest/windows/x64/nope")).Status).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task UnknownRevokedExpiredAndRetiredKeys_GetTheSame404()
    {
        var (unknownStatus, unknownHtml) = await Get($"/get/{DownloadLinkService.NewKey()}");
        await Assert.That(unknownStatus).IsEqualTo(HttpStatusCode.NotFound);
        await AssertNoScripts(unknownHtml);

        var (revoked, revokedKey) = await CreateLink(new DownloadLinkOptions("r", ["partner"]));
        await Scoped<DownloadLinkService>(l => l.RevokeAsync(revoked.Id));
        var (_, expiredKey) = await CreateLink(new DownloadLinkOptions("e", ["partner"], ExpiresAt: DateTime.UtcNow.AddMinutes(-1)));
        var (regenerated, retiredKey) = await CreateLink(new DownloadLinkOptions("g", ["partner"]));
        await Scoped<DownloadLinkService>(l => l.RegenerateKeyAsync(regenerated.Id));

        foreach (var path in new[] { $"/get/{revokedKey}", $"/get/{expiredKey}", $"/get/{retiredKey}", "/get/no-such-alias",
                     $"/get/{retiredKey}/installer/com.test.private/latest/windows/x64/online" })
        {
            var (status, html) = await Get(path);
            await Assert.That(status).IsEqualTo(HttpStatusCode.NotFound).Because(path);
            await Assert.That(html).IsEqualTo(unknownHtml).Because(path);
        }
        await Assert.That(await Db(db => db.SecurityEvents.AnyAsync(e => e.EventType == SecurityEventType.DownloadLinkRetiredKeyUsed))).IsTrue();
    }

    [Test]
    public async Task Alias_ServesThePage_AndARenameDropsTheOldOne()
    {
        var (link, _) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"], Alias: "partner-downloads"));

        var (status, html) = await Get("/get/partner-downloads");
        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(html).Contains("href=\"/get/partner-downloads/installer/com.test.private/latest/windows/x64/online\"");
        await Assert.That((await Get("/get/partner-downloads/installer/com.test.private/latest/windows/x64/online")).Status).IsEqualTo(HttpStatusCode.OK);

        await Scoped<DownloadLinkService>(l => l.SetAliasAsync(link.Id, "renamed"));
        await Assert.That((await Get("/get/partner-downloads")).Status).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await Get("/get/renamed")).Status).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Password_FormUnlocksWithACookie_AndARegeneratedKeyKillsTheCookie()
    {
        var (link, key) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"], Password: "s3cret"));
        var installerPath = $"/get/{key}/installer/com.test.private/latest/windows/x64/online";

        using var form = await _client.GetAsync($"/get/{key}");
        var formHtml = await form.Content.ReadAsStringAsync();
        await Assert.That(form.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(formHtml).Contains("Password required").And.DoesNotContain("Secret Tool");
        await AssertNoScripts(formHtml);
        await Assert.That((await Get(installerPath)).Status).IsEqualTo(HttpStatusCode.NotFound).Because("no cookie, no installer");

        var antiforgery = Cookies(form);
        var token = Token(formHtml);

        using (var wrong = await Post($"/get/{key}", antiforgery, token, "nope"))
        {
            await Assert.That(wrong.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await wrong.Content.ReadAsStringAsync()).Contains("not right");
        }

        string unlock;
        using (var right = await Post($"/get/{key}", antiforgery, token, "s3cret"))
        {
            await Assert.That(right.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
            await Assert.That(right.Headers.Location?.OriginalString).IsEqualTo($"/get/{key}");
            var setCookie = right.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(DownloadLinkService.UnlockCookieName + "=", StringComparison.Ordinal));
            await Assert.That(setCookie).Contains($"path=/get/{key}").IgnoringCase();
            await Assert.That(setCookie).Contains("secure").IgnoringCase();
            await Assert.That(setCookie).Contains("httponly").IgnoringCase();
            await Assert.That(setCookie).Contains("samesite=lax").IgnoringCase();
            await Assert.That(setCookie).DoesNotContain("expires").IgnoringCase().Because("a session cookie");
            unlock = setCookie.Split(';')[0];
        }

        var (status, html) = await Get($"/get/{key}", unlock);
        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(html).Contains("Secret Tool");
        await Assert.That((await Get(installerPath, unlock)).Status).IsEqualTo(HttpStatusCode.OK);

        var newKey = await Scoped<DownloadLinkService, string?>(l => l.RegenerateKeyAsync(link.Id));
        await Assert.That((await Get($"/get/{key}", unlock)).Status).IsEqualTo(HttpStatusCode.NotFound).Because("the old key is dead");
        var (newStatus, newHtml) = await Get($"/get/{newKey}", unlock);
        await Assert.That(newStatus).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(newHtml).Contains("Password required").Because("the old generation's cookie no longer unlocks");
        await Assert.That((await Get($"/get/{newKey}/installer/com.test.private/latest/windows/x64/online", unlock)).Status).IsEqualTo(HttpStatusCode.NotFound);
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
        await Assert.That((await Get(installerPath, unlock)).Status).IsEqualTo(HttpStatusCode.OK);

        await Scoped<DownloadLinkService>(l => l.SetPasswordAsync(link.Id, "changed"));

        var (status, html) = await Get($"/get/{key}", unlock);
        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(html).Contains("Password required");
        await Assert.That((await Get(installerPath, unlock)).Status).IsEqualTo(HttpStatusCode.NotFound);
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
            await Assert.That(wrong.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        using var blocked = await Post($"/get/{key}", antiforgery, token, "s3cret");
        await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(await blocked.Content.ReadAsStringAsync()).Contains("Too many wrong passwords");
    }

    [Test]
    public async Task Password_PostWithoutAntiforgeryToken_IsRejected()
    {
        var (_, key) = await CreateLink(new DownloadLinkOptions("Partner", ["partner"], Password: "s3cret"));

        using var response = await _client.PostAsync($"/get/{key}", new FormUrlEncodedContent(new Dictionary<string, string> { ["Password"] = "s3cret" }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie")
            .Any(c => c.StartsWith(DownloadLinkService.UnlockCookieName, StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task NoMatchingPackage_SaysNothingIsAvailable()
    {
        var (_, key) = await CreateLink(new DownloadLinkOptions("Empty", ["nobody-has-this"]));

        var (status, html) = await Get($"/get/{key}");

        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(html).Contains("Nothing is available");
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

        await Assert.That(statuses).IsEquivalentTo(new[] { HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.TooManyRequests }, CollectionOrdering.Matching);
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

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(html).Contains("<h1>Error</h1>");
        await AssertNoScripts(html);

        using var direct = await client.GetAsync("/public-error");
        await Assert.That(direct.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await AssertNoScripts(await direct.Content.ReadAsStringAsync());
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

    private static async Task AssertNoScripts(string html)
    {
        await Assert.That(html).DoesNotContain("<script").IgnoringCase();
        await Assert.That(html).DoesNotContain("blazor").IgnoringCase();
    }
}
