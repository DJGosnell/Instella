using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Utilities;
using Instella.Installer.Runtime.Runners;

namespace Instella.Installer.Runtime.Installation.ExternalFiles;

/// <summary>
/// One external file an install puts in place: the new bytes go to <see cref="ExternalFilePaths.PartialOf"/>,
/// the file there before (when <see cref="HadOld"/>) moves to <see cref="ExternalFilePaths.OldOf"/>, then
/// the partial file is renamed to <see cref="Final"/>. <see cref="CreatedFolders"/> are the folders the
/// install creates for it, outermost first.
/// </summary>
internal sealed record ExternalSwap(string Name, string Final, bool HadOld, IReadOnlyList<string> CreatedFolders);

/// <summary>
/// A file the previous version recorded that this version no longer declares and that is not shared:
/// deleted once the install is committed, then its empty parent folders up to, not including,
/// <see cref="KnownFolderRoot"/>.
/// </summary>
internal sealed record ExternalDrop(string Path, string KnownFolderRoot);

/// <summary>
/// <c>{install root}/.instella/external-files/journal.json</c>: what an install (or update) is doing to
/// external files, written before the first change (write-ahead). After a crash,
/// <see cref="ExternalFilesRecovery"/> reads it and either finishes the job (the run was committed) or
/// reverses it (it was not).
/// </summary>
internal sealed record ExternalFilesJournalFile(
    int FormatVersion,
    string InstallPath,
    string TargetVersion,
    DateTime CreatedAt,
    IReadOnlyList<ExternalSwap> Swaps,
    IReadOnlyList<ExternalDrop> Drops)
{
    public const int CurrentFormatVersion = 1;
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ExternalFilesJournalFile))]
internal partial class ExternalFilesJournalJsonContext : JsonSerializerContext;

/// <summary>The sibling names used while an external file is replaced.</summary>
internal static class ExternalFilePaths
{
    /// <summary>Suffix of the file being downloaded; never the final name until size and hash match.</summary>
    public const string PartialSuffix = ".instella-partial";

    /// <summary>Suffix of the previous file while the install can still be rolled back.</summary>
    public const string OldSuffix = ".instella-old";

    public static string PartialOf(string final) => final + PartialSuffix;

    public static string OldOf(string final) => final + OldSuffix;
}

/// <summary>Writes, reads, reverses and finishes <see cref="ExternalFilesJournalFile"/>s. Usable without an install context.</summary>
internal static class ExternalFilesJournal
{
    /// <summary>The journal's folder under the install root.</summary>
    public static string FolderOf(string installRoot) =>
        Path.Combine(installRoot, InstellaOwnedPaths.StateDirectory, "external-files");

    /// <summary>The journal of <paramref name="installRoot"/>.</summary>
    public static string PathOf(string installRoot) => Path.Combine(FolderOf(installRoot), "journal.json");

    /// <summary>A journal for a run that installs <paramref name="target"/> into <paramref name="installRoot"/>, created now.</summary>
    public static ExternalFilesJournalFile Create(string installRoot, Version target,
        IReadOnlyList<ExternalSwap> swaps, IReadOnlyList<ExternalDrop> drops) =>
        new(ExternalFilesJournalFile.CurrentFormatVersion, installRoot, AppVersions.ToCanonicalString(target),
            DateTime.UtcNow, swaps, drops);

    /// <summary>Writes the journal atomically (temp file + rename). Throws <see cref="IOException"/> when it cannot.</summary>
    public static async Task WriteAsync(IFileSystem fs, ExternalFilesJournalFile journal, CancellationToken ct)
    {
        var path = PathOf(journal.InstallPath);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(journal, ExternalFilesJournalJsonContext.Default.ExternalFilesJournalFile);
        Check(await fs.CreateDirectoryAsync(Path.GetDirectoryName(path)!, ct), "create the journal folder");
        Check(await fs.WriteAllBytesAsync(path + ".tmp", bytes, ct), "write the journal");
        Check(await fs.MoveFileAsync(path + ".tmp", path, overwrite: true, ct), "write the journal");
    }

    /// <summary>The journal left in <paramref name="installRoot"/>, or null when there is none. Throws <see cref="InvalidDataException"/> when it cannot be read.</summary>
    public static async Task<ExternalFilesJournalFile?> ReadAsync(IFileSystem fs, string installRoot, CancellationToken ct)
    {
        var path = PathOf(installRoot);
        if (!fs.Exists(path)) return null;
        var read = await fs.ReadAllBytesAsync(path, ct);
        if (!read.Success || read.Value is null)
            throw new InvalidDataException($"'{path}' cannot be read: {read.Error?.Message}");
        try
        {
            var journal = JsonSerializer.Deserialize(read.Value, ExternalFilesJournalJsonContext.Default.ExternalFilesJournalFile);
            if (journal is null || journal.FormatVersion != ExternalFilesJournalFile.CurrentFormatVersion)
                throw new InvalidDataException($"'{path}' is not an external-files journal this installer can read");
            return journal;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"'{path}' is not valid: {ex.Message}");
        }
    }

    /// <summary>Removes the journal and its folder.</summary>
    public static async Task DeleteAsync(IFileSystem fs, string installRoot, CancellationToken ct)
    {
        var folder = FolderOf(installRoot);
        if (fs.DirectoryExists(folder))
            Check(await fs.DeleteDirectoryAsync(folder, recursive: true, ct), "delete the journal");
    }

    /// <summary>
    /// The run was committed (the installed manifest names its version, written at or after the journal):
    /// its new files stand. Recovery runs after the install transaction's own recovery, so a held or
    /// interrupted commit has already been rolled back to the previous manifest by then.
    /// </summary>
    public static bool IsCommitted(ExternalFilesJournalFile journal, InstalledManifest? installed) =>
        installed is not null
        && AppVersions.TryParse(journal.TargetVersion, out var target)
        && AppVersions.Equal(installed.Version, target)
        && installed.InstalledAt >= journal.CreatedAt;

    /// <summary>
    /// Puts back what the run replaced, newest first: partial files deleted, each previous file moved back
    /// over the new one (or the new one deleted when there was none), the folders the run created removed
    /// when empty. Idempotent. Returns the problems it could not fix; empty when everything was put back.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RevertAsync(IFileSystem fs, ExternalFilesJournalFile journal, CancellationToken ct)
    {
        var problems = new List<string>();
        for (var i = journal.Swaps.Count - 1; i >= 0; i--)
        {
            var swap = journal.Swaps[i];
            try
            {
                await DeleteFileIfPresentAsync(fs, ExternalFilePaths.PartialOf(swap.Final), ct);
                var old = ExternalFilePaths.OldOf(swap.Final);
                if (fs.Exists(old))
                {
                    await DeleteFileIfPresentAsync(fs, swap.Final, ct);
                    Check(await fs.MoveFileAsync(old, swap.Final, overwrite: false, ct), $"move '{old}' back");
                }
                else if (!swap.HadOld)
                {
                    await DeleteFileIfPresentAsync(fs, swap.Final, ct);
                }
                for (var f = swap.CreatedFolders.Count - 1; f >= 0; f--)
                    if (!await DeleteFolderIfEmptyAsync(fs, swap.CreatedFolders[f], ct)) break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                problems.Add($"'{swap.Final}' ({swap.Name}): {ex.Message}");
            }
        }
        return problems;
    }

    /// <summary>
    /// Finishes a committed run: deletes the previous copies and any partial file, then the dropped files
    /// and their empty parent folders. Idempotent. Returns the problems; a file that cannot be deleted
    /// is only left behind.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FinishAsync(IFileSystem fs, ExternalFilesJournalFile journal, CancellationToken ct)
    {
        var problems = new List<string>();
        foreach (var swap in journal.Swaps)
        {
            try
            {
                await DeleteFileIfPresentAsync(fs, ExternalFilePaths.OldOf(swap.Final), ct);
                await DeleteFileIfPresentAsync(fs, ExternalFilePaths.PartialOf(swap.Final), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                problems.Add($"'{swap.Final}' ({swap.Name}): {ex.Message}");
            }
        }
        foreach (var drop in journal.Drops)
        {
            try
            {
                await DeleteFileIfPresentAsync(fs, drop.Path, ct);
                await RemoveEmptyParentsAsync(fs, drop.Path, drop.KnownFolderRoot, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                problems.Add($"'{drop.Path}': {ex.Message}");
            }
        }
        return problems;
    }

    /// <summary>Deletes the empty folders above <paramref name="file"/>, stopping at the first that is not empty and never deleting <paramref name="stopAt"/>.</summary>
    public static async Task RemoveEmptyParentsAsync(IFileSystem fs, string file, string stopAt, CancellationToken ct)
    {
        for (var dir = Path.GetDirectoryName(file);
             !string.IsNullOrEmpty(dir) && Core.PathGuards.IsSameOrInside(dir, stopAt)
             && !InstallPaths.SameFolder(dir.TrimEnd('\\', '/'), stopAt.TrimEnd('\\', '/'));
             dir = Path.GetDirectoryName(dir))
        {
            if (!await DeleteFolderIfEmptyAsync(fs, dir, ct)) return;
        }
    }

    private static async Task<bool> DeleteFolderIfEmptyAsync(IFileSystem fs, string dir, CancellationToken ct)
    {
        if (!fs.DirectoryExists(dir)) return true;
        if (fs.EnumerateFiles(dir, "*", recursive: true).Any()) return false;
        return (await fs.DeleteDirectoryAsync(dir, recursive: false, ct)).Success;
    }

    private static async Task DeleteFileIfPresentAsync(IFileSystem fs, string path, CancellationToken ct)
    {
        if (fs.Exists(path))
            Check(await fs.DeleteFileAsync(path, ct), $"delete '{path}'");
    }

    private static void Check(FileSystemResult result, string what)
    {
        if (!result.Success) throw new IOException($"could not {what}: {result.Error?.Message ?? "file system error"}");
    }
}

/// <summary>
/// Finishes or reverses an external-files journal an interrupted run left behind. Called by
/// <see cref="Core.Services.ServiceRecovery.RecoverAsync"/> right after the install transaction's
/// recovery, so every site that recovers an installation (install over an existing one, the wizard,
/// uninstall, the updater, <c>--recover</c>, manage) recovers external files too.
/// </summary>
internal static class ExternalFilesRecovery
{
    /// <summary>
    /// Reads <paramref name="installRoot"/>'s journal; when the run was committed keeps its new files and
    /// deletes the previous copies and dropped files, otherwise puts the previous files back. The journal
    /// goes once nothing is left to do; otherwise it stays for the next run. Never throws (except on cancellation).
    /// </summary>
    /// <returns>True when a journal was found and handled completely.</returns>
    public static async Task<bool> RecoverAsync(IFileSystem fs, string installRoot, IInstellaLogger log, CancellationToken ct)
    {
        try
        {
            var journal = await ExternalFilesJournal.ReadAsync(fs, installRoot, ct);
            if (journal is null) return false;
            if (!InstallPaths.TryNormalize(journal.InstallPath, requireRooted: false, out var journalRoot, out _)
                || !InstallPaths.TryNormalize(installRoot, requireRooted: false, out var here, out _)
                || !InstallPaths.SameFolder(journalRoot, here))
            {
                log.Warn($"recover: the external-files journal in '{installRoot}' names '{journal.InstallPath}'; left in place");
                return false;
            }

            var installed = await new InstallManifestWriter(fs).ReadAsync(installRoot, ct);
            IReadOnlyList<string> problems;
            if (ExternalFilesJournal.IsCommitted(journal, installed))
            {
                log.Info("recover: the run that replaced external files completed; removing the previous copies");
                problems = await ExternalFilesJournal.FinishAsync(fs, journal, ct);
            }
            else
            {
                log.Warn("recover: an earlier run stopped before it completed; putting the previous external files back");
                problems = await ExternalFilesJournal.RevertAsync(fs, journal, ct);
            }
            foreach (var problem in problems)
                log.Warn($"recover: external file {problem}");
            if (problems.Count > 0)
            {
                log.Warn("recover: the external-files journal stays; the next installer run tries again");
                return false;
            }
            await ExternalFilesJournal.DeleteAsync(fs, installRoot, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn($"recover: could not recover external files in '{installRoot}': {ex.Message}");
            return false;
        }
    }
}

/// <summary>Downloads one external file to its partial name, capped at the declared size and hashed while it is written.</summary>
internal static class ExternalFileDownload
{
    /// <summary>How long a download may go without receiving a byte before it fails.</summary>
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Downloads <paramref name="url"/> into <paramref name="partial"/> and checks it: no more than
    /// <paramref name="size"/> bytes, exactly that many, with SHA-256 <paramref name="sha256"/>. The file is
    /// flushed before this returns. On any failure the partial file is deleted and
    /// <see cref="ExternalDownloadException"/> (or <see cref="OperationCanceledException"/>) is thrown.
    /// <paramref name="onBytes"/> is called with the bytes received so far; a download that receives
    /// nothing for <paramref name="stallTimeout"/> fails.
    /// </summary>
    public static async Task DownloadAsync(IFileSystem fs, IExternalFileDownloader downloader, Uri url, long size, string sha256,
        string partial, TimeSpan stallTimeout, Action<long>? onBytes, CancellationToken ct)
    {
        try
        {
            await DownloadCoreAsync(fs, downloader, url, size, sha256, partial, stallTimeout, onBytes, ct);
        }
        catch
        {
            if (fs.Exists(partial)) await fs.DeleteFileAsync(partial, CancellationToken.None);
            throw;
        }
    }

    private static async Task DownloadCoreAsync(IFileSystem fs, IExternalFileDownloader downloader, Uri url, long size, string sha256,
        string partial, TimeSpan stallTimeout, Action<long>? onBytes, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(stallTimeout);
        Stream body;
        try
        {
            body = await downloader.OpenAsync(url, stall.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Stalled(stallTimeout);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException || (ex is IOException && ex is not ExternalDownloadException))
        {
            throw new ExternalDownloadException($"the download failed: {ex.Message}");
        }

        await using (body)
        {
            var opened = await fs.OpenWriteAsync(partial, ct);
            if (!opened.Success || opened.Value is null)
                throw new ExternalDownloadException($"'{partial}' cannot be written: {opened.Error?.Message}");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            await using (var file = opened.Value)
            {
                var buffer = new byte[81920];
                while (true)
                {
                    stall.CancelAfter(stallTimeout);
                    int read;
                    try
                    {
                        read = await body.ReadAsync(buffer, stall.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw Stalled(stallTimeout);
                    }
                    catch (Exception ex) when (ex is System.Net.Http.HttpRequestException || (ex is IOException && ex is not ExternalDownloadException))
                    {
                        throw new ExternalDownloadException($"the download failed after {received} bytes: {ex.Message}");
                    }
                    if (read == 0) break;
                    if (received + read > size)
                        throw new ExternalDownloadException($"the download is larger than the declared size of {size} bytes");
                    try
                    {
                        await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    catch (IOException ex)
                    {
                        throw new ExternalDownloadException($"'{partial}' cannot be written: {ex.Message}");
                    }
                    hash.AppendData(buffer, 0, read);
                    received += read;
                    onBytes?.Invoke(received);
                }
                try
                {
                    await file.FlushAsync(ct);
                    if (file is FileStream real) real.Flush(flushToDisk: true);
                }
                catch (IOException ex)
                {
                    throw new ExternalDownloadException($"'{partial}' cannot be written: {ex.Message}");
                }
            }
            if (received != size)
                throw new ExternalDownloadException($"the download ended after {received} of the declared {size} bytes");
            var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                throw new ExternalDownloadException($"its SHA-256 is {actual}, not the declared {sha256}");
        }
    }

    private static ExternalDownloadException Stalled(TimeSpan timeout) =>
        new($"no data arrived for {(timeout.TotalSeconds >= 60 ? $"{timeout.TotalMinutes:0.#} minutes" : $"{timeout.TotalSeconds:0.#} seconds")}");
}
