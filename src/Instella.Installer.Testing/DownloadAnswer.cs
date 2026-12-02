using Instella.Installer.Runtime.Installation.ExternalFiles;

namespace Instella.Installer.Testing;

/// <summary>
/// How the harness answers the download of an external file (<c>instella-external.json</c>) during
/// <see cref="InstellaTestHarness.RunFullAsync"/>. Set with <see cref="InstellaTestHarness.AnswerDownload"/>;
/// a download with no answer fails the install. Nothing is ever fetched from the network.
/// </summary>
public sealed class DownloadAnswer
{
    private DownloadAnswer() { }

    internal byte[]? Content { get; private init; }
    internal string? Failure { get; private init; }
    internal bool Stalls { get; private init; }

    /// <summary>The download delivers <paramref name="content"/>.</summary>
    public static DownloadAnswer Bytes(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return new DownloadAnswer { Content = content };
    }

    /// <summary>The download fails with <paramref name="message"/> (as a server error or a dropped connection would).</summary>
    public static DownloadAnswer Fail(string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);
        return new DownloadAnswer { Failure = message };
    }

    /// <summary>
    /// The download starts and then never delivers a byte, so the installer's stall timeout
    /// (<see cref="InstellaTestHarness.DownloadStallTimeout"/>) fails it.
    /// </summary>
    public static DownloadAnswer Stall() => new() { Stalls = true };
}

/// <summary>The harness's download seam: answers from <see cref="InstellaTestHarness.AnswerDownload"/>, records each request.</summary>
internal sealed class HarnessDownloader : IExternalFileDownloader
{
    private readonly Dictionary<string, DownloadAnswer> _answers = new(StringComparer.Ordinal);
    private readonly List<Uri> _requests = [];

    public IReadOnlyList<Uri> Requests { get { lock (_requests) return [.. _requests]; } }

    public void Set(string url, DownloadAnswer answer)
    {
        lock (_answers) _answers[Key(url)] = answer;
    }

    public Task<Stream> OpenAsync(Uri url, CancellationToken ct)
    {
        lock (_requests) _requests.Add(url);
        DownloadAnswer? answer;
        lock (_answers) _answers.TryGetValue(Key(url.AbsoluteUri), out answer);
        if (answer is null)
            throw new ExternalDownloadException($"the test harness has no answer for {url}; use AnswerDownload");
        if (answer.Failure is { } failure)
            throw new ExternalDownloadException(failure);
        if (answer.Stalls)
            return Task.FromResult<Stream>(new StallingStream());
        return Task.FromResult<Stream>(new MemoryStream(answer.Content!, writable: false));
    }

    private static string Key(string url) => new Uri(url, UriKind.Absolute).AbsoluteUri;

    /// <summary>Never delivers a byte; only cancellation ends a read.</summary>
    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("read it asynchronously");
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
