using System.Net;
using System.Net.Http.Headers;
using Instella.Core.Wire;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Instella.Contract.Tests;

/// <summary>8.5 over HTTP: a download token opens its own private package, over the real middleware.</summary>
public sealed class DownloadTokenContractTests
{
    private static ContractServer _server = null!;
    private static string _tokenA = null!;

    [Before(Class)]
    public static async Task SetUp()
    {
        _server = new ContractServer();
        await _server.SeedPackageAndKeyAsync("com.instella.token-a");
        await _server.SeedPackageAndKeyAsync("com.instella.token-b");
        using var scope = _server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Packages.ExecuteUpdateAsync(u => u.SetProperty(p => p.DownloadAccessMode, DownloadAccessMode.PackageKeyRequired));
        var a = await db.Packages.SingleAsync(p => p.PackageId == "com.instella.token-a");
        (_, _tokenA) = await scope.ServiceProvider.GetRequiredService<DownloadTokenService>().CreateAsync(a.Id, "contract", null);
    }

    [After(Class)]
    public static void TearDown() => _server.Dispose();

    [Test]
    public async Task TheToken_ReadsItsPackage()
    {
        using var response = await Get("com.instella.token-a", _tokenA);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await response.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task TheToken_DoesNotReadAnotherPackage()
    {
        using var response = await Get("com.instella.token-b", _tokenA);

        await Assert.That(response.IsSuccessStatusCode).IsFalse();
    }

    private async Task<HttpResponseMessage> Get(string packageId, string token)
    {
        var http = _server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await http.GetAsync($"{ApiRoutes.Prefix}/packages/{packageId}");
    }
}
