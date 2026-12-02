using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Instella.Installer.Runtime.Installation.ExternalFiles;

/// <summary>
/// Opens the bytes of an external file (<c>instella-external.json</c>). The seam between the
/// install step (and the updater) and the network: the host's is <see cref="HttpExternalFileDownloader"/>,
/// the test harness answers from memory and never touches the network.
/// </summary>
internal interface IExternalFileDownloader
{
    /// <summary>
    /// Starts the download of <paramref name="url"/> and returns its body, read forward only.
    /// Throws <see cref="ExternalDownloadException"/> (or an <see cref="IOException"/> /
    /// <see cref="HttpRequestException"/>) when the file cannot be fetched.
    /// </summary>
    Task<Stream> OpenAsync(Uri url, CancellationToken ct);
}

/// <summary>An external file could not be downloaded; the message says why, without the URL.</summary>
internal sealed class ExternalDownloadException(string message) : IOException(message);

/// <summary>
/// Plain HTTP downloads for external files: no Authorization header (the URL is not the update
/// server, so its token never goes there), no overall timeout (the files may be several GB; the
/// caller stops a stalled download), redirects followed as .NET does (never https to http).
/// </summary>
internal sealed class HttpExternalFileDownloader : IExternalFileDownloader, IDisposable
{
    private readonly HttpClient _http;

    /// <summary>The host's downloader.</summary>
    public static HttpExternalFileDownloader Shared { get; } = new();

    /// <param name="handler">The handler to send through (tests); null uses a new <see cref="SocketsHttpHandler"/>.</param>
    public HttpExternalFileDownloader(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = true }, disposeHandler: handler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Instella-Installer/1.0");
    }

    public async Task<Stream> OpenAsync(Uri url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var status = $"{(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd();
            response.Dispose();
            throw new ExternalDownloadException($"the server answered {status}");
        }
        return new ResponseStream(response, await response.Content.ReadAsStreamAsync(ct));
    }

    public void Dispose() => _http.Dispose();

    /// <summary>The body; disposing it releases the response.</summary>
    private sealed class ResponseStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
