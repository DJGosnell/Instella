using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instella.Installer.Runtime.Installation.ExternalFiles;

namespace Instella.Installer.Runtime.Tests.ExternalFiles;

/// <summary>The host's external-file downloader: no Authorization header, server errors named, the body streamed.</summary>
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

        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("model bytes");
        await Assert.That(handler.Request!.Headers.Authorization).IsNull();
        await Assert.That(handler.Request.Headers.Contains("Authorization")).IsFalse();
        await Assert.That(handler.Request.Method).IsEqualTo(HttpMethod.Get);
    }

    [Test]
    public async Task AServerError_IsAnExternalDownloadException_NamingTheStatus()
    {
        using var downloader = new HttpExternalFileDownloader(new Recording(HttpStatusCode.NotFound, ""));
        var ex = await Assert.ThrowsExactlyAsync<ExternalDownloadException>(() =>
            downloader.OpenAsync(new Uri("https://downloads.example.test/missing"), CancellationToken.None));
        await Assert.That(ex!.Message).IsEqualTo("the server answered 404 NotFound");
    }
}
