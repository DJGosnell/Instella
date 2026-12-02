using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Installation.BuiltIn;
using Instella.Installer.Runtime.Installation.ExternalFiles;
using Instella.Installer.Runtime.Migrations;

namespace Instella.Installer.Runtime.Core.Update;

/// <summary>
/// An update's external files (<c>instella-external.json</c> of the target release): what to download,
/// what to drop, and the swap with its journal. The updater downloads before it closes the app
/// (<see cref="DownloadAsync"/>), swaps after the app is closed and before commit (<see cref="SwapAsync"/>),
/// reverses the swap on every rollback (<see cref="RevertAsync"/>) and deletes the previous copies and the
/// dropped files once the update is complete (<see cref="FinishAsync"/>). The journal is the one the
/// install step writes, so a crash is finished or reversed by <see cref="ExternalFilesRecovery"/>.
/// </summary>
internal sealed class UpdaterExternalFiles
{
    private readonly IFileSystem _fs;
    private readonly string _installRoot;
    private readonly Action<string> _log;
    private readonly List<(ExternalFileEntry Entry, string Final)> _downloads;
    private ExternalFilesJournalFile? _journal;

    private UpdaterExternalFiles(IFileSystem fs, string installRoot, Action<string> log,
        List<(ExternalFileEntry Entry, string Final)> downloads, ExternalFilesJournalFile? journal,
        IReadOnlyList<ManifestExternalFile>? record)
    {
        _fs = fs;
        _installRoot = installRoot;
        _log = log;
        _downloads = downloads;
        _journal = journal;
        Record = record;
    }

    /// <summary>The installed manifest's <c>externalFiles</c> after the update: the target declaration; null when it is empty.</summary>
    public IReadOnlyList<ManifestExternalFile>? Record { get; }

    /// <summary>The files to download, in order.</summary>
    public IReadOnlyList<ExternalFileEntry> Downloads => _downloads.Select(d => d.Entry).ToList();

    /// <summary>Total bytes to download.</summary>
    public long TotalBytes => _downloads.Sum(d => d.Entry.Size);

    /// <summary>
    /// Works out what the update does to external files. Every target is resolved (and refused) before
    /// anything is downloaded. A file is skipped when the record names the same folder, path and SHA-256
    /// and the file has the recorded size; a repair re-hashes it instead. Unjournaled leftovers of an earlier
    /// run are tidied first. Throws <see cref="InvalidOperationException"/> on a refused target.
    /// </summary>
    public static async Task<UpdaterExternalFiles> PlanAsync(IFileSystem fs, string installRoot, InstalledManifest installed,
        Version target, IReadOnlyList<ExternalFileEntry> declared, KnownFolderResolver folders, bool repair,
        Action<string> log, CancellationToken ct)
    {
        var scope = installed.InstalledPerUser ? InstallationScope.PerUser : InstallationScope.SystemWide;
        var targets = new List<(ExternalFileEntry Entry, string Final, string Root)>();
        foreach (var entry in declared)
        {
            var resolved = ExternalFileTargets.Resolve(entry.Folder, entry.Path, folders, scope, installRoot, fs);
            if (resolved.Refusal is { } refusal)
                throw new InvalidOperationException($"{ExternalFilesStep.Describe(entry)}: {refusal}");
            targets.Add((entry, resolved.Final!, resolved.KnownFolderRoot!));
        }

        var existing = installed.ExternalFiles ?? [];
        var downloads = new List<(ExternalFileEntry Entry, string Final)>();
        var swaps = new List<ExternalSwap>();
        foreach (var (entry, final, root) in targets)
        {
            ct.ThrowIfCancellationRequested();
            await TidyLeftoversAsync(fs, entry, final, log, ct);
            if (await IsInPlaceAsync(fs, entry, final, existing, repair, log, ct))
            {
                log($"External file {Describe(entry)}: skipped, already in place");
                continue;
            }
            downloads.Add((entry, final));
            swaps.Add(new ExternalSwap(entry.Name, final, fs.Exists(final),
                ExternalFileTargets.MissingFolders(fs, root, Path.GetDirectoryName(final)!)));
        }

        var drops = new List<ExternalDrop>();
        foreach (var old in existing)
        {
            if (declared.Any(e => SameEntry(e.Folder, e.Path, old.Folder, old.Path))) continue;
            if (old.Shared)
            {
                log($"External file '{old.Name}' ({old.Folder}/{old.Path}) is no longer declared; it is shared, so it is kept");
                continue;
            }
            var resolved = ExternalFileTargets.Resolve(old.Folder, old.Path, folders, scope, installRoot, fs);
            if (resolved.Refusal is { } refusal)
            {
                log($"Warning: external file '{old.Name}' ({old.Folder}/{old.Path}) is no longer declared but is kept: {refusal}");
                continue;
            }
            drops.Add(new ExternalDrop(resolved.Final!, resolved.KnownFolderRoot!));
        }

        var journal = swaps.Count == 0 && drops.Count == 0 ? null : ExternalFilesJournal.Create(installRoot, target, swaps, drops);
        var record = declared.Count == 0 ? null : declared.Select(e => e.ToManifest()).ToList();
        return new UpdaterExternalFiles(fs, installRoot, log, downloads, journal, record);
    }

    /// <summary>
    /// Writes the journal (write-ahead), then downloads each file to its <c>.instella-partial</c> name. A failure
    /// throws <see cref="ExternalFileUpdateException"/> (or <see cref="OperationCanceledException"/>); the caller
    /// reverts, which deletes every partial file. <paramref name="onBytes"/> gets the file and the bytes
    /// received so far, across all files.
    /// </summary>
    public async Task DownloadAsync(IExternalFileDownloader downloader, TimeSpan stallTimeout,
        Action<ExternalFileEntry, long, long> onBytes, CancellationToken ct)
    {
        if (_journal is not { } journal) return;
        try
        {
            await ExternalFilesJournal.WriteAsync(_fs, journal, ct);
        }
        catch (IOException ex)
        {
            throw new ExternalFileUpdateException($"external files: {ex.Message}", unreachable: false);
        }

        var tracking = new TrackingDownloader(downloader);
        long before = 0;
        foreach (var (entry, final) in _downloads)
        {
            ct.ThrowIfCancellationRequested();
            var start = before;
            var reported = -1L;
            try
            {
                var folder = Path.GetDirectoryName(final)!;
                if (!_fs.DirectoryExists(folder))
                {
                    var created = await _fs.CreateDirectoryAsync(folder, ct);
                    if (!created.Success)
                        throw new ExternalFileUpdateException(
                            $"{ExternalFilesStep.Describe(entry)}: could not create '{folder}': {created.Error?.Message}", unreachable: false);
                }
                tracking.TransportFailed = false;
                onBytes(entry, 0, start);
                await ExternalFileDownload.DownloadAsync(_fs, tracking, entry.Url, entry.Size, entry.Sha256,
                    ExternalFilePaths.PartialOf(final), stallTimeout,
                    received =>
                    {
                        // At most one report per MiB, and the last one.
                        if (received != entry.Size && received - reported < 1024 * 1024) return;
                        reported = received;
                        onBytes(entry, received, start + received);
                    },
                    ct);
            }
            catch (ExternalDownloadException ex)
            {
                _log($"External file {Describe(entry)}: failed: {ex.Message}");
                throw new ExternalFileUpdateException($"{ExternalFilesStep.Describe(entry)}: {ex.Message}", tracking.TransportFailed);
            }
            catch (ExternalFileUpdateException ex)
            {
                _log($"External file {Describe(entry)}: failed: {ex.Message}");
                throw;
            }
            _log($"External file {Describe(entry)}: downloaded ({entry.Size} bytes)");
            before += entry.Size;
        }
    }

    /// <summary>
    /// Puts the downloaded files in place: the current file moves to <c>.instella-old</c>, the partial file
    /// takes the final name. Throws <see cref="IOException"/>; the caller reverts.
    /// </summary>
    public async Task SwapAsync()
    {
        if (_journal is null) return;
        foreach (var (entry, final) in _downloads)
        {
            if (_fs.Exists(final))
                Check(await _fs.MoveFileAsync(final, ExternalFilePaths.OldOf(final), overwrite: false, CancellationToken.None),
                    $"move the previous '{final}' aside");
            Check(await _fs.MoveFileAsync(ExternalFilePaths.PartialOf(final), final, overwrite: false, CancellationToken.None),
                $"move the new {ExternalFilesStep.Describe(entry)} to '{final}'");
        }
    }

    /// <summary>
    /// The update did not happen: deletes the partial files, puts every previous file back byte for byte,
    /// removes the folders the update created, then the journal. A problem is logged and the journal stays
    /// for the next run's recovery. Never throws.
    /// </summary>
    public async Task RevertAsync()
    {
        if (_journal is not { } journal) return;
        _journal = null;
        try
        {
            var problems = await ExternalFilesJournal.RevertAsync(_fs, journal, CancellationToken.None);
            foreach (var problem in problems)
                _log($"Warning: could not put back external file {problem}");
            if (problems.Count == 0)
                await ExternalFilesJournal.DeleteAsync(_fs, _installRoot, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log($"Warning: could not put back the external files ({ex.Message}); the next run recovers them");
        }
    }

    /// <summary>
    /// The update is complete: deletes the previous copies and the dropped files (and their empty folders),
    /// then the journal. A file that cannot be deleted is a logged warning. Never throws.
    /// </summary>
    public async Task FinishAsync()
    {
        if (_journal is not { } journal) return;
        _journal = null;
        try
        {
            var problems = await ExternalFilesJournal.FinishAsync(_fs, journal, CancellationToken.None);
            foreach (var problem in problems)
                _log($"Warning: could not delete external file {problem}");
            foreach (var drop in journal.Drops)
                if (!_fs.Exists(drop.Path))
                    _log($"External file '{drop.Path}' is no longer declared; deleted");
            if (problems.Count == 0)
                await ExternalFilesJournal.DeleteAsync(_fs, _installRoot, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log($"Warning: could not clean up the external files ({ex.Message}); the next run tries again");
        }
    }

    private static async Task<bool> IsInPlaceAsync(IFileSystem fs, ExternalFileEntry entry, string final,
        IReadOnlyList<ManifestExternalFile> existing, bool repair, Action<string> log, CancellationToken ct)
    {
        if (!fs.Exists(final) || fs.GetFileSize(final) != entry.Size) return false;
        var record = existing.FirstOrDefault(r => SameEntry(r.Folder, r.Path, entry.Folder, entry.Path));
        if (!repair && record is not null && record.Size == entry.Size
            && string.Equals(record.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            return true;
        var actual = await fs.ComputeSha256Async(final, ct);
        if (string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase)) return true;
        log($"External file {Describe(entry)} on disk does not match; downloading it again");
        return false;
    }

    /// <summary>Leftovers of a run with no journal: a partial file goes; a previous copy goes when the file is there, else it is the file.</summary>
    private static async Task TidyLeftoversAsync(IFileSystem fs, ExternalFileEntry entry, string final, Action<string> log, CancellationToken ct)
    {
        var partial = ExternalFilePaths.PartialOf(final);
        if (fs.Exists(partial))
        {
            log($"Deleting the leftover '{partial}'");
            Check(await fs.DeleteFileAsync(partial, ct), $"delete '{partial}'");
        }
        var old = ExternalFilePaths.OldOf(final);
        if (!fs.Exists(old)) return;
        if (fs.Exists(final))
        {
            log($"Deleting the leftover '{old}'");
            Check(await fs.DeleteFileAsync(old, ct), $"delete '{old}'");
        }
        else
        {
            log($"'{old}' is the only copy of {ExternalFilesStep.Describe(entry)}; moving it back");
            Check(await fs.MoveFileAsync(old, final, overwrite: false, ct), $"move '{old}' back");
        }
    }

    private static string Describe(ExternalFileEntry entry) => $"'{entry.Name}' ({entry.Folder}/{entry.Path})";

    private static bool SameEntry(string folderA, string pathA, string folderB, string pathB) =>
        string.Equals(folderA, folderB, StringComparison.OrdinalIgnoreCase)
        && string.Equals(pathA.Replace('\\', '/'), pathB.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static void Check(FileSystemResult result, string what)
    {
        if (!result.Success) throw new IOException($"could not {what}: {result.Error?.Message ?? "file system error"}");
    }

    /// <summary>Remembers whether the transport failed (open or read), as opposed to a size or hash mismatch.</summary>
    private sealed class TrackingDownloader(IExternalFileDownloader inner) : IExternalFileDownloader
    {
        public bool TransportFailed { get; set; }

        public async Task<Stream> OpenAsync(Uri url, CancellationToken ct)
        {
            try
            {
                return new TrackingStream(this, await inner.OpenAsync(url, ct));
            }
            catch
            {
                TransportFailed = true;
                throw;
            }
        }

        private sealed class TrackingStream(TrackingDownloader owner, Stream inner) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                try { return inner.Read(buffer, offset, count); }
                catch { owner.TransportFailed = true; throw; }
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                try { return await inner.ReadAsync(buffer, cancellationToken); }
                catch { owner.TransportFailed = true; throw; }
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }

            public override async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync();
                await base.DisposeAsync();
            }
        }
    }
}

/// <summary>An external file could not be fetched or placed; <see cref="Unreachable"/> when its server could not be reached (exit 21), else exit 20.</summary>
internal sealed class ExternalFileUpdateException(string message, bool unreachable) : Exception(message)
{
    /// <summary>The download failed in transit (connection, server answer, stall), not on size or hash.</summary>
    public bool Unreachable { get; } = unreachable;
}
