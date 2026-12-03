using Instella.Core.Wire;
using Instella.Server.Auth;
using Instella.Server.Data.Entities;
using Instella.Server.Services;
using Instella.Server.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Instella.Server.Tests.Services;

/// <summary>Download tokens admit their own PackageKeyRequired package, and nothing else.</summary>
public sealed class DownloadTokenTests
{
    private DatabaseFixture _db = null!;
    private MemoryCache _cache = null!;
    private readonly Clock _clock = new();
    private DownloadTokenService _tokens = null!;
    private DownloadAccess _access = null!;
    private Package _a = null!;
    private Package _b = null!;

    [Before(Test)]
    public async Task SetUp()
    {
        _db = new DatabaseFixture();
        _cache = new MemoryCache(new MemoryCacheOptions());
        _clock.UtcNow = new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);
        _tokens = new DownloadTokenService(_db.Context, _cache) { UtcNow = () => _clock.UtcNow };
        _access = new DownloadAccess(new AuthService(_db.Context), _tokens, new SecurityLogService(_db.Context));
        _a = await _db.SeedPackageAsync("com.test.a");
        _b = await _db.SeedPackageAsync("com.test.b");
        await _db.Context.Packages.ExecuteUpdateAsync(u => u.SetProperty(p => p.DownloadAccessMode, DownloadAccessMode.PackageKeyRequired));
        _db.Context.ChangeTracker.Clear();
        _a = await _db.Context.Packages.SingleAsync(p => p.Id == _a.Id);
        _b = await _db.Context.Packages.SingleAsync(p => p.Id == _b.Id);
    }

    [After(Test)]
    public void TearDown()
    {
        _cache.Dispose();
        _db.Dispose();
    }

    [Test]
    public async Task ATokenHasTheDocumentedShape_AndOnlyItsHashIsStored()
    {
        var (token, plain) = await _tokens.CreateAsync(_a.Id, "installers", null);

        await Assert.That(plain.Length).IsEqualTo(47);
        await Assert.That(plain).StartsWith("idt_");
        await Assert.That(DownloadTokens.LooksLikeToken(plain)).IsTrue();
        await Assert.That(token.TokenHash).IsEqualTo(DownloadTokens.Hash(plain)).And.DoesNotContain(plain[4..]);
        await Assert.That(token.DisplayPrefix).IsEqualTo(plain[4..12]);
        await Assert.That(await _db.Context.SecurityEvents.Select(e => e.EventType).SingleAsync()).IsEqualTo(SecurityEventType.DownloadTokenCreated);
    }

    [Test]
    public async Task PackageKeyRequired_WithItsToken_IsAllowed()
    {
        var (_, plain) = await _tokens.CreateAsync(_a.Id, "installers", null);

        await Assert.That(await CheckAsync(_a, plain)).IsNull();
    }

    [Test]
    public async Task AnotherPackagesToken_IsDenied()
    {
        var (_, plain) = await _tokens.CreateAsync(_a.Id, "installers", null);

        await Assert.That(await CheckAsync(_b, plain)).IsNotNull();
    }

    [Test]
    public async Task ARevokedToken_IsDenied_AtOnce()
    {
        var (token, plain) = await _tokens.CreateAsync(_a.Id, "installers", null);
        await Assert.That(await CheckAsync(_a, plain)).IsNull().Because("valid and now cached");

        await _tokens.RevokeAsync(token.Id);

        await Assert.That(await CheckAsync(_a, plain)).IsNotNull().Because("the revoke dropped the cached lookup");
    }

    [Test]
    public async Task AnExpiredToken_IsDenied()
    {
        var (_, plain) = await _tokens.CreateAsync(_a.Id, "installers", _clock.UtcNow.AddDays(1));
        await Assert.That(await CheckAsync(_a, plain)).IsNull();

        _clock.UtcNow = _clock.UtcNow.AddDays(2);

        await Assert.That(await CheckAsync(_a, plain)).IsNotNull();
    }

    [Test]
    public async Task MasterKeyRequired_NeverAcceptsAToken()
    {
        var (_, plain) = await _tokens.CreateAsync(_a.Id, "installers", null);
        _a.DownloadAccessMode = DownloadAccessMode.MasterKeyRequired;

        await Assert.That(await CheckAsync(_a, plain)).IsNotNull();
    }

    [Test]
    public async Task AnOpenPackage_IgnoresEvenAGarbageToken()
    {
        _a.DownloadAccessMode = DownloadAccessMode.Open;

        await Assert.That(await CheckAsync(_a, "idt_" + new string('x', 43))).IsNull();
    }

    [Test]
    public async Task LastUsedAt_IsWrittenAtMostOnceAnHour()
    {
        var (token, plain) = await _tokens.CreateAsync(_a.Id, "installers", null);

        await CheckAsync(_a, plain);
        var first = await LastUsed(token.Id);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(30);
        await CheckAsync(_a, plain);
        var second = await LastUsed(token.Id);
        _clock.UtcNow = _clock.UtcNow.AddMinutes(31);
        await CheckAsync(_a, plain);
        var third = await LastUsed(token.Id);

        await Assert.That(first).IsEqualTo(new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc));
        await Assert.That(second).IsEqualTo(first).Because("not rewritten within the hour");
        await Assert.That(third).IsEqualTo(_clock.UtcNow);
    }

    [Test]
    public async Task AnApiKey_InTheSameHeader_StillWorks()
    {
        var (_, apiKey) = await new AuthService(_db.Context).CreateApiKeyAsync("ci", ApiKeyScope.Admin, canUpload: false, canDownload: true);

        await Assert.That(await CheckAsync(_a, apiKey)).IsNull();
    }

    private async Task<Microsoft.AspNetCore.Mvc.IActionResult?> CheckAsync(Package package, string bearer)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.Authorization = "Bearer " + bearer;
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        return await _access.CheckAsync(http, package, CancellationToken.None);
    }

    private async Task<DateTime?> LastUsed(long id)
    {
        using var db = _db.CreateNewContext();
        return await db.DownloadTokens.Where(t => t.Id == id).Select(t => t.LastUsedAt).SingleAsync();
    }

    /// <summary>The time the token service sees; a test moves it forward.</summary>
    private sealed class Clock
    {
        public DateTime UtcNow { get; set; }
    }
}
