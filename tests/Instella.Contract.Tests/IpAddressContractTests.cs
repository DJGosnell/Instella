using System.Net;
using Instella.Core.Wire;
using Instella.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Instella.Contract.Tests;

/// <summary>An IPv4 client seen as IPv4-mapped IPv6 is the same client for bans.</summary>
public sealed class IpAddressContractTests
{
    [Test]
    public async Task ABanOnTheIpv4Address_CoversItsIpv6MappedForm()
    {
        using var server = new ContractServer(IPAddress.Parse("::ffff:198.51.100.7"));
        await BanAsync(server, "198.51.100.7");

        using var response = await server.CreateClient().GetAsync($"{ApiRoutes.Prefix}/{ApiRoutes.Packages}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task ABanEnteredInTheMappedForm_IsStoredAsIpv4()
    {
        using var server = new ContractServer();

        await BanAsync(server, "::ffff:198.51.100.7");

        await Assert.That(await server.QueryAsync(db => db.IpBans.Select(b => b.IpAddress).SingleAsync())).IsEqualTo("198.51.100.7");
        using var response = await server.CreateClient().GetAsync($"{ApiRoutes.Prefix}/{ApiRoutes.Packages}");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden).Because("and it bans the IPv4 client");
    }

    [Test]
    public async Task ABanOnSomethingThatIsNotAnAddress_IsRefused()
    {
        using var server = new ContractServer();

        var ex = await Assert.ThrowsExactlyAsync<ArgumentException>(() => BanAsync(server, "abc"));

        await Assert.That(ex!.Message).StartsWith("'abc' is not an IP address");
    }

    private static async Task BanAsync(ContractServer server, string address)
    {
        using var scope = server.Services.CreateScope();
        var admin = await scope.ServiceProvider.GetRequiredService<AuthService>().CreateAdminUserAsync("admin", "correct horse battery");
        await scope.ServiceProvider.GetRequiredService<IIpBanService>().AddBanAsync(address, "test", admin.Id);
    }
}
