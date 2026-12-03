using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Instella.Server.Api;
using Instella.Server.Auth;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Models;
using Instella.Server.Services;
using Instella.Server.Storage;
using Instella.Server.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Instella.Server.Tests.Integration;

/// <summary>
/// The admin file routes (<c>/admin/files/…</c>) over the real HTTP pipeline: a signed-in admin
/// (cookie) gets installers, build ZIPs and patches of every access mode and build state, without
/// counting a download; anonymous and bearer-only requests are sent to the login page.
/// </summary>
public sealed class AdminFilesTests
{
    private const string SignInPath = "/test/admin-sign-in";

    private static AdminFilesServer _server = null!;

    [Before(Class)]
    public static void StartServer()
    {
        _server = new AdminFilesServer();
        // Start the host once here: the tests run in parallel, and a lazy start from several at once races.
        _ = _server.Services;
    }

    [After(Class)]
    public static void StopServer() => _server.Dispose();

    [Test]
    [MatrixDataSource]
    public async Task CookieAdmin_GetsEveryFile_InAnyAccessModeAndBuildState(
        [Matrix] DownloadAccessMode mode,
        [Matrix(BuildState.Published, BuildState.Draft, BuildState.Pending)] BuildState state)
    {
        var seed = await SeedAsync(mode, state);
        using var admin = await AdminClientAsync();

        using (var response = await admin.GetAsync(SiteLinks.AdminInstaller(seed.InstallerId)))
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo(seed.InstallerContent);
            await Assert.That(response.Content.Headers.ContentDisposition?.FileName?.Trim('"')).IsEqualTo("setup.exe");
        }

        using (var response = await admin.GetAsync(SiteLinks.AdminBuild(seed.BuildId)))
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/zip");
            await using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
            var entry = zip.GetEntry("app.txt");
            await Assert.That(entry).IsNotNull();
            using var reader = new StreamReader(entry!.Open());
            await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(seed.FileContent);
        }

        using (var response = await admin.GetAsync(SiteLinks.AdminPatch(seed.PatchId)))
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo(seed.PatchContent);
        }

        await AssertNothingCountedAsync(seed);
    }

    [Test]
    public async Task Anonymous_IsSentToLogin()
    {
        var seed = await SeedAsync(DownloadAccessMode.Open, BuildState.Published);
        using var anonymous = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (var path in Paths(seed))
        {
            using var response = await anonymous.GetAsync(path);
            await AssertSentToLogin(response, path);
        }
        await AssertNothingCountedAsync(seed);
    }

    [Test]
    public async Task BearerOnly_IsSentToLogin()
    {
        var seed = await SeedAsync(DownloadAccessMode.MasterKeyRequired, BuildState.Published);
        string key;
        using (var scope = _server.Services.CreateScope())
        {
            (_, key) = await scope.ServiceProvider.GetRequiredService<AuthService>()
                .CreateApiKeyAsync("admin-files", ApiKeyScope.Admin, canUpload: true, canDownload: true);
        }
        using var bearer = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        foreach (var path in Paths(seed))
        {
            using var response = await bearer.GetAsync(path);
            await AssertSentToLogin(response, path);
        }
        await AssertNothingCountedAsync(seed);
    }

    [Test]
    public async Task CookieAdmin_UnknownIds_AreNotFound()
    {
        using var admin = await AdminClientAsync();
        foreach (var path in new[] { SiteLinks.AdminInstaller(long.MaxValue), SiteLinks.AdminBuild(long.MaxValue), SiteLinks.AdminPatch(long.MaxValue) })
        {
            using var response = await admin.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound).Because(path);
        }
    }

    private static string[] Paths(Seed seed) =>
        [SiteLinks.AdminInstaller(seed.InstallerId), SiteLinks.AdminBuild(seed.BuildId), SiteLinks.AdminPatch(seed.PatchId)];

    private static async Task AssertSentToLogin(HttpResponseMessage response, string path)
    {
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Redirect).Because(path);
        await Assert.That(response.Headers.Location?.OriginalString).Contains("/login").Because(path);
    }

    private async Task<HttpClient> AdminClientAsync()
    {
        var client = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        using var signIn = await client.GetAsync(SignInPath);
        await Assert.That(signIn.StatusCode).IsEqualTo(HttpStatusCode.NoContent).Because("the test sign-in issued an admin cookie");
        return client;
    }

    private async Task AssertNothingCountedAsync(Seed seed)
    {
        using var scope = _server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var build = await db.VersionBuilds.AsNoTracking().SingleAsync(b => b.Id == seed.BuildId);
        await Assert.That(build.DownloadCount).IsZero();
        await Assert.That(build.PatchDownloadCount).IsZero();
        await Assert.That((await db.BuildInstallers.AsNoTracking().SingleAsync(i => i.Id == seed.InstallerId)).DownloadCount).IsZero();
        await Assert.That(await db.DownloadLogs.CountAsync(l => l.BuildId == seed.BuildId)).IsZero();
    }

    private sealed record Seed(long BuildId, long InstallerId, long PatchId, string FileContent, string InstallerContent, string PatchContent);

    /// <summary>A package in <paramref name="mode"/> with a published 1.0.0 and a 2.0.0 build in <paramref name="state"/>,
    /// which has one file, an offline installer and a patch from 1.0.0.</summary>
    private async Task<Seed> SeedAsync(DownloadAccessMode mode, BuildState state)
    {
        var id = $"com.test.adminfiles.{Guid.NewGuid():N}";
        using var scope = _server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var package = new Package { PackageId = id, DisplayName = id, DownloadAccessMode = mode, CreatedAt = DateTime.UtcNow };
        db.Packages.Add(package);
        await db.SaveChangesAsync();

        async Task<VersionBuild> BuildAsync(string version, BuildState buildState)
        {
            var v = new PackageVersion { PackageId = package.Id, VersionString = version, Channel = "stable", Changelog = "", ReleasedAt = DateTime.UtcNow };
            db.PackageVersions.Add(v);
            await db.SaveChangesAsync();
            var b = new VersionBuild
            {
                VersionId = v.Id, OS = TargetOS.Windows, Architecture = Architecture.X64, TotalSize = 1,
                ManifestHash = Guid.NewGuid().ToString("N"), State = buildState, UploadedAt = DateTime.UtcNow,
            };
            db.VersionBuilds.Add(b);
            await db.SaveChangesAsync();
            return b;
        }

        async Task<string> StoreAsync(string content)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var path = $"{hash[..2]}/{hash[2..4]}/{hash}";
            _server.Storage.Seed(path, bytes, DateTime.UtcNow);
            db.StoredFiles.Add(new StoredFile { ContentHash = hash, Size = bytes.Length, StoragePath = path, ReferenceCount = 1, FirstUploadedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return hash;
        }

        var from = await BuildAsync("1.0.0", BuildState.Published);
        var to = await BuildAsync("2.0.0", state);

        var fileContent = $"file of {id}";
        var fileHash = await StoreAsync(fileContent);
        db.BuildFiles.Add(new BuildFile { BuildId = to.Id, RelativePath = "app.txt", ContentHash = fileHash, Size = fileContent.Length });

        var installerContent = $"installer of {id}";
        var installer = new BuildInstaller
        {
            BuildId = to.Id, Kind = Instella.Core.Wire.InstallerKinds.Offline, FileName = "setup.exe",
            ContentHash = await StoreAsync(installerContent), Size = installerContent.Length,
        };
        db.BuildInstallers.Add(installer);

        var patchContent = $"patch of {id}";
        var patchPath = $"patches/{id}.zip";
        _server.Storage.Seed(patchPath, Encoding.UTF8.GetBytes(patchContent), DateTime.UtcNow);
        var patch = new BuildPatch
        {
            FromBuildId = from.Id, ToBuildId = to.Id, PatchSize = patchContent.Length, PatchHash = new string('0', 64),
            StoragePath = patchPath, ManifestJson = "{}",
        };
        db.BuildPatches.Add(patch);
        await db.SaveChangesAsync();

        return new Seed(to.Id, installer.Id, patch.Id, fileContent, installerContent, patchContent);
    }

    /// <summary>
    /// The real server on a temp SQLite file with in-memory blob storage, plus one test-only route,
    /// <see cref="SignInPath"/>, that issues the same admin cookie the login form does.
    /// </summary>
    private sealed class AdminFilesServer : WebApplicationFactory<Program>
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"instella-adminfiles-{Guid.NewGuid():N}");

        public TestStorageProvider Storage { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_root);
            builder.UseEnvironment("Development");
            builder.UseSetting("Instella:ConfigDir", _root);
            builder.UseSetting("Database:ConnectionString", $"Data Source={Path.Combine(_root, "instella.db")};Pooling=False");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStorageProvider>(Storage);
                services.AddSingleton<IStartupFilter>(new SignInFilter());
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                try { Directory.Delete(_root, recursive: true); }
                catch (IOException) { /* best effort; SQLite may still hold the file briefly */ }
            }
        }
    }

    private sealed class SignInFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path == SignInPath)
                {
                    await context.SignInAsync(1, "admin");
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
                await nextMiddleware(context);
            });
            next(app);
        };
    }
}
