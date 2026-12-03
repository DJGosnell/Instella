using System.Net;
using Instella.Core.Wire;

namespace Instella.Core.Tests;

/// <summary>The download token goes to the update server itself and nowhere else.</summary>
public sealed class ServerHttpTests
{
    private const string Token = "idt_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Test]
    [Arguments("https://updates.example.com/api/v1/check-update?packageId=x", true)]
    [Arguments("https://UPDATES.example.com/api/v1/packages", true)]
    [Arguments("https://s3.example.com/bucket/ab/cd/blob", false)]
    [Arguments("https://updates.example.com:8443/api/v1/packages", false)]
    [Arguments("http://updates.example.com/api/v1/packages", false)]
    public async Task TheToken_IsSentOnlyToTheServer(string url, bool sent)
    {
        var capture = new Capture();
        using var http = ServerHttp.Create(new Uri("https://updates.example.com/"), Token, "Instella-Test/1.0",
            TimeSpan.FromSeconds(5), capture);

        using var _ = await http.GetAsync(url);

        if (sent)
            await Assert.That(capture.Authorization).IsEqualTo("Bearer " + Token);
        else
            await Assert.That(capture.Authorization).IsNull();
        await Assert.That(capture.UserAgent).IsEqualTo("Instella-Test/1.0");
    }

    [Test]
    public async Task WithoutAToken_NothingIsSent()
    {
        var capture = new Capture();
        using var http = ServerHttp.Create(new Uri("https://updates.example.com/"), null, "Instella-Test/1.0",
            TimeSpan.FromSeconds(5), capture);

        using var _ = await http.GetAsync("https://updates.example.com/api/v1/packages");

        await Assert.That(capture.Authorization).IsNull();
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Authorization { get; private set; }
        public string? UserAgent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Authorization = request.Headers.Authorization?.ToString();
            UserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
