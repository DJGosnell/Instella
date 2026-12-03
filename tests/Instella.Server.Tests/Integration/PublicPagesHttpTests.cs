using System.Net;
using System.Security.Cryptography;
using System.Text;
using Instella.Core.Wire;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Models;
using Instella.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Instella.Server.Tests.Integration;

/// <summary>
/// The public pages over HTTP against the real app: plain Razor Pages with no script tags, 404s
/// (also script-free) for private and unknown packages, and the index behind its setting.
/// </summary>
public sealed class PublicPagesHttpTests
{
    private PublicPagesServer _server = null!;
    private HttpClient _client = null!;

    [Before(Test)]
    public async Task SetUp()
    {
        _server = new PublicPagesServer();
        _client = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await _server.SeedAsync("com.test.app", "Quick Notes", DownloadAccessMode.Open);
        await _server.SeedAsync("com.test.private", "Secret Tool", DownloadAccessMode.PackageKeyRequired);
        await _server.PublishAsync("com.test.app", "1.0.0", "Web-1.0.0.exe");
        await _server.PublishAsync("com.test.private", "1.0.0", "Secret-1.0.0.exe");
    }

    [After(Test)]
    public void TearDown()
    {
        _client.Dispose();
        _server.Dispose();
    }

    [Test]
    public async Task PackagePage_RendersPlainHtml_WithNoScripts()
    {
        var (status, html) = await Get("/download/com.test.app");

        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(html).Contains("<h1>Quick Notes</h1>");
        await Assert.That(html).Contains("href=\"/api/v1/installer/com.test.app/latest/windows/x64/online\"");
        await Assert.That(html).Contains("download=\"Web-1.0.0.exe\"");
        await Assert.That(html).Contains("/css/public.css");
        await AssertNoScripts(html);
    }

    [Test]
    [Arguments("/download/com.test.private")]
    [Arguments("/download/com.unknown")]
    [Arguments("/download/com.test.app?channel=nope")]
    [Arguments("/download/com.test.app/extra")]
    [Arguments("/download")]   // the index is off by default
    public async Task PrivateUnknownOrOff_Is404_WithAScriptFreePage(string path)
    {
        var (status, html) = await Get(path);

        await Assert.That(status).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(html).Contains("Not found");
        await Assert.That(html).DoesNotContain("Secret Tool");
        await AssertNoScripts(html);
    }

    [Test]
    public async Task StatusPage_RequestedDirectly_Is404()
    {
        var (status, html) = await Get("/public-status");

        await Assert.That(status).IsEqualTo(HttpStatusCode.NotFound);
        await AssertNoScripts(html);
    }

    [Test]
    public async Task Index_WhenOn_ListsOpenPackagesOnly_WithNoScripts()
    {
        await _server.SetIndexAsync(true);

        var (status, html) = await Get("/download");

        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(html).Contains("href=\"/download/com.test.app\"");
        await Assert.That(html).Contains("Quick Notes");
        await Assert.That(html).DoesNotContain("com.test.private");
        await Assert.That(html).DoesNotContain("Secret Tool");
        await AssertNoScripts(html);

        await _server.SetIndexAsync(false);
        await Assert.That((await Get("/download")).Status).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task AdminUi404_StillUsesTheBlazorNotFoundPage()
    {
        var (status, html) = await Get("/no-such-admin-page");

        await Assert.That(status).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(html).Contains("Page not found");
    }

    private async Task<(HttpStatusCode Status, string Html)> Get(string path)
    {
        using var response = await _client.GetAsync(path);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task AssertNoScripts(string html)
    {
        await Assert.That(html).DoesNotContain("<script").IgnoringCase();
        await Assert.That(html).DoesNotContain("blazor").IgnoringCase();
    }
}

/// <summary>The real server, in-process, on a temp config directory (SQLite database and local storage).</summary>
/// <param name="environment">Host environment (Production turns on the exception handlers).</param>
/// <param name="settings">Extra configuration settings.</param>
internal sealed class PublicPagesServer(string environment = "Development", IReadOnlyDictionary<string, string>? settings = null)
    : WebApplicationFactory<Instella.Server.Api.PackagesController>
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"instella-public-{Guid.NewGuid():N}");

    private string StoragePath => Path.Combine(_root, "packages");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(_root);
        builder.UseEnvironment(environment);
        builder.UseSetting("Instella:ConfigDir", _root);
        builder.UseSetting("Database:ConnectionString", $"Data Source={Path.Combine(_root, "instella.db")};Pooling=False");
        builder.UseSetting("Storage:Local:BasePath", StoragePath);
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            builder.UseSetting(key, value);
        // A fixed client address: bans and rate limits partition by it.
        builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new FixedClientAddress()));
    }

    public async Task SeedAsync(string packageId, string displayName, DownloadAccessMode access)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Packages.Add(new Package { PackageId = packageId, DisplayName = displayName, DownloadAccessMode = access });
        await db.SaveChangesAsync();
    }

    public async Task PublishAsync(string packageId, string version, string installerFileName)
    {
        using var scope = Services.CreateScope();
        var uploads = scope.ServiceProvider.GetRequiredService<UploadService>();
        var session = await uploads.StartSessionAsync(packageId, version, "stable", TargetOS.Windows, Architecture.X64);
        await uploads.UploadFileAsync(session.Id, "app.exe", Sha(packageId + version), Stream(packageId + version));
        await uploads.UploadInstallerAsync(session.Id, InstallerKinds.Online, installerFileName, Sha(installerFileName), Stream(installerFileName));
        await uploads.CompleteSessionAsync(session.Id, "Changes in " + version);
    }

    /// <summary>Saves a settings row (same local storage as the fallback) and sets the index flag.</summary>
    public async Task SetIndexAsync(bool enabled)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!await db.ServerSettings.AnyAsync())
        {
            db.ServerSettings.Add(new ServerSettings { LocalBasePath = StoragePath });
            await db.SaveChangesAsync();
        }
        await Assert.That(await scope.ServiceProvider.GetRequiredService<StorageSettingsService>().SetPublicDownloadIndexAsync(enabled)).IsTrue();
    }

    private static MemoryStream Stream(string s) => new(Encoding.UTF8.GetBytes(s));
    private static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { /* best effort; SQLite may still hold the file briefly */ }
        }
    }

    private sealed class FixedClientAddress : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.8");
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
