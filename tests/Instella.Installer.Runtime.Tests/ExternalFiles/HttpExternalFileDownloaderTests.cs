using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instella.Installer.Runtime.Installation.ExternalFiles;
using NUnit.Framework;

namespace Instella.Installer.Runtime.Tests.ExternalFiles;

/// <summary>The host's external-file downloader: no Authorization header, server errors named, the body streamed.</summary>
[TestFixture]
public class HttpExternalFileDownloaderTests
{
    private sealed class Recording(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body), ReasonPhrase = status.ToString() });
        }
    }

    [Test]
    public async Task ADownload_SendsNoAuthorizationHeader_AndStreamsTheBody()
    {
        var handler = new Recording(HttpStatusCode.OK, "model bytes");
        using var downloader = new HttpExternalFileDownloader(handler);

        await using var body = await downloader.OpenAsync(new Uri("https://downloads.example.test/llm.gguf"), CancellationToken.None);
        using var reader = new StreamReader(body, Encoding.UTF8);

        Assert.That(await reader.ReadToEndAsync(), Is.EqualTo("model bytes"));
        Assert.That(handler.Request!.Headers.Authorization, Is.Null);
        Assert.That(handler.Request.Headers.Contains("Authorization"), Is.False);
        Assert.That(handler.Request.Method, Is.EqualTo(HttpMethod.Get));
    }

    [Test]
    public void AServerError_IsAnExternalDownloadException_NamingTheStatus()
    {
        using var downloader = new HttpExternalFileDownloader(new Recording(HttpStatusCode.NotFound, ""));
        var ex = Assert.ThrowsAsync<ExternalDownloadException>(() =>
            downloader.OpenAsync(new Uri("https://downloads.example.test/missing"), CancellationToken.None));
        Assert.That(ex!.Message, Is.EqualTo("the server answered 404 NotFound"));
    }
}
