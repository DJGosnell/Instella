using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Installation.ExternalFiles;

namespace Instella.Installer.Runtime.Installation.BuiltIn;

/// <summary>
/// Downloads, verifies and places the external files the version being installed declares in
/// <c>instella-external.json</c>, before the install commits. Runs in the Extract stage right after
/// <c>extract-payload</c>. Each file is downloaded to <c>{final}.instella-partial</c> (capped at the
/// declared size, hashed while written, flushed), then swapped in: the previous file moves to
/// <c>{final}.instella-old</c> and the partial file takes the final name. A journal under
/// <c>.instella/external-files</c> is written first, so a crash is finished or reversed by the next run
/// (<see cref="ExternalFilesRecovery"/>). A rollback puts the previous files back; once the install is
/// final the previous copies, and the files the previous version recorded that this one no longer
/// declares (unless shared), are deleted. Any failure fails the install (exit 10).
/// </summary>
internal sealed class ExternalFilesStep : IInstallStepExecution
{
    public const string StepName = "external-files";

    private ExternalFilesJournalFile? _journal;

    public string Name => StepName;
    public InstallStage Stage => InstallStage.Extract;
    public int Weight => 4;

    /// <summary>Whether the files being installed carry a declaration.</summary>
    public static bool IsDeclared(InstallContext context) =>
        context.ExtractedFiles.Any(f => string.Equals(f.RelativePath.Replace('\\', '/'),
            ExternalFilesDeclarations.FileName, StringComparison.OrdinalIgnoreCase));

    /// <summary>A declaration to act on, or recorded files the new version may drop.</summary>
    public bool ShouldRun(InstallContext context) =>
        IsDeclared(context) || context.ExistingInstallation?.ExternalFiles is { Count: > 0 };

    public async Task<StepResult> ExecuteAsync(InstallContext context, IStepProgress progress, CancellationToken cancellationToken)
    {
        var fs = context.FileSystem;
        var log = context.Log;

        // 1. The declaration of the version being installed (none: every recorded file is dropped).
        IReadOnlyList<ExternalFileEntry> declared = [];
        if (IsDeclared(context))
        {
            if (context.Transaction is not { } txn)
                return StepResult.Fail("external files: the payload was not staged (extract-payload did not run)");
            var bytes = await fs.ReadAllBytesAsync(txn.StagedPathOf(ExternalFilesDeclarations.FileName), cancellationToken);
            if (!bytes.Success || bytes.Value is null)
                return StepResult.Fail($"{ExternalFilesDeclarations.FileName} cannot be read: {bytes.Error?.Message}");
            switch (ExternalFilesDeclarations.Parse(bytes.Value))
            {
                case ExternalFilesDeclarationRead.Refused refused:
                    return StepResult.Fail(refused.Reason);
                case ExternalFilesDeclarationRead.Valid valid:
                    declared = valid.Declaration.Files;
                    break;
            }
        }

        // 2. Where each goes, refused before anything is downloaded.
        var folders = context.Migrations.Folders;
        var targets = new List<(ExternalFileEntry Entry, string Final, string Root)>();
        foreach (var entry in declared)
        {
            var target = ExternalFileTargets.Resolve(entry.Folder, entry.Path, folders, context.Scope, context.InstallPath, fs);
            if (target.Refusal is { } refusal)
                return StepResult.Fail($"{Describe(entry)}: {refusal}");
            targets.Add((entry, target.Final!, target.KnownFolderRoot!));
        }

        // 3. What needs downloading.
        var existing = context.ExistingInstallation?.ExternalFiles ?? [];
        var downloads = new List<(ExternalFileEntry Entry, string Final, string Root)>();
        foreach (var (entry, final, root) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await TidyLeftoversAsync(context, entry, final, cancellationToken);
            if (await IsInPlaceAsync(context, entry, final, existing, progress, cancellationToken))
            {
                log.Info($"external-files: {Describe(entry)} is already in place");
                continue;
            }
            downloads.Add((entry, final, root));
        }

        // 4. What the previous version recorded and this one no longer declares.
        var drops = new List<ExternalDrop>();
        foreach (var old in existing)
        {
            if (declared.Any(e => SameEntry(e.Folder, e.Path, old.Folder, old.Path))) continue;
            if (old.Shared)
            {
                log.Info($"external-files: '{old.Name}' ({old.Folder}/{old.Path}) is no longer declared; it is shared, so it is kept");
                continue;
            }
            var target = ExternalFileTargets.Resolve(old.Folder, old.Path, folders, context.Scope, context.InstallPath, fs);
            if (target.Refusal is { } refusal)
            {
                log.Warn($"external-files: '{old.Name}' ({old.Folder}/{old.Path}) is no longer declared but is kept: {refusal}");
                continue;
            }
            drops.Add(new ExternalDrop(target.Final!, target.KnownFolderRoot!));
        }

        context.ExternalFilesRecord = declared.Select(e => e.ToManifest()).ToList();
        if (downloads.Count == 0 && drops.Count == 0)
        {
            progress.Report(1.0);
            return StepResult.Ok;
        }

        // 5. Write-ahead: the journal names every change before the first one.
        var swaps = downloads.Select(d => new ExternalSwap(d.Entry.Name, d.Final, fs.Exists(d.Final),
            ExternalFileTargets.MissingFolders(fs, d.Root, Path.GetDirectoryName(d.Final)!))).ToList();
        var journal = ExternalFilesJournal.Create(context.InstallPath, context.AppVersion, swaps, drops);
        try
        {
            await ExternalFilesJournal.WriteAsync(fs, journal, cancellationToken);
        }
        catch (IOException ex)
        {
            return StepResult.Fail($"external files: {ex.Message}");
        }
        _journal = journal;
        RegisterCompletion(context, journal);

        // 6. Download each, then swap it in.
        var downloader = context.ExternalDownloader ?? HttpExternalFileDownloader.Shared;
        var total = Math.Max(1, downloads.Sum(d => d.Entry.Size));
        long before = 0;
        foreach (var (entry, final, _) in downloads)
        {
            var current = entry;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folder = Path.GetDirectoryName(final)!;
                if (!fs.DirectoryExists(folder))
                    Check(await fs.CreateDirectoryAsync(folder, cancellationToken), $"create '{folder}'");
                var start = before;
                log.Info($"external-files: downloading {Describe(entry)} ({entry.Size} bytes)");
                progress.Report((double)start / total, Status(entry, 0));
                await ExternalFileDownload.DownloadAsync(fs, downloader, entry.Url, entry.Size, entry.Sha256,
                    ExternalFilePaths.PartialOf(final), context.ExternalStallTimeout,
                    received => progress.Report((double)(start + received) / total, Status(current, received)),
                    cancellationToken);
                before += entry.Size;

                // The swap: from here the journal is what makes it reversible.
                if (fs.Exists(final))
                    Check(await fs.MoveFileAsync(final, ExternalFilePaths.OldOf(final), overwrite: false, CancellationToken.None),
                        $"move the previous '{final}' aside");
                Check(await fs.MoveFileAsync(ExternalFilePaths.PartialOf(final), final, overwrite: false, CancellationToken.None),
                    $"move the new file to '{final}'");
            }
            catch (OperationCanceledException)
            {
                await UndoAsync(context);
                throw;
            }
            catch (Exception ex)
            {
                await UndoAsync(context);
                return StepResult.Fail($"{Describe(current)}: {ex.Message}");
            }
        }

        progress.Report(1.0);
        return StepResult.Ok;
    }

    /// <summary>Puts the previous files back and removes the journal.</summary>
    public Task RollbackAsync(InstallContext context, CancellationToken cancellationToken) => UndoAsync(context);

    private async Task UndoAsync(InstallContext context)
    {
        if (_journal is not { } journal) return;
        var problems = await ExternalFilesJournal.RevertAsync(context.FileSystem, journal, CancellationToken.None);
        foreach (var problem in problems)
            context.Log.Warn($"external-files: could not put back {problem}");
        if (problems.Count == 0)
        {
            try
            {
                await ExternalFilesJournal.DeleteAsync(context.FileSystem, context.InstallPath, CancellationToken.None);
            }
            catch (IOException ex)
            {
                context.Log.Warn($"external-files: {ex.Message}");
            }
        }
        _journal = null;
    }

    /// <summary>Once the install is final: the previous copies and the dropped files go, then the journal.</summary>
    private void RegisterCompletion(InstallContext context, ExternalFilesJournalFile journal)
    {
        context.CompletionActions.Add(async () =>
        {
            if (!ReferenceEquals(_journal, journal)) return;   // rolled back
            var problems = await ExternalFilesJournal.FinishAsync(context.FileSystem, journal, CancellationToken.None);
            foreach (var problem in problems)
                context.Log.Warn($"external-files: could not delete {problem}");
            if (problems.Count == 0)
                await ExternalFilesJournal.DeleteAsync(context.FileSystem, context.InstallPath, CancellationToken.None);
            _journal = null;
        });
    }

    /// <summary>
    /// Whether the file is already right. The recorded hash is trusted when the size matches (hashing
    /// several GB on every upgrade is too slow), except in a repair, which re-hashes. A file with the
    /// declared size and no matching record is hashed.
    /// </summary>
    private static async Task<bool> IsInPlaceAsync(InstallContext context, ExternalFileEntry entry, string final,
        IReadOnlyList<ManifestExternalFile> existing, IStepProgress progress, CancellationToken ct)
    {
        var fs = context.FileSystem;
        if (!fs.Exists(final) || fs.GetFileSize(final) != entry.Size) return false;
        var record = existing.FirstOrDefault(r => SameEntry(r.Folder, r.Path, entry.Folder, entry.Path));
        if (record is not null && record.Size == entry.Size
            && string.Equals(record.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase)
            && context.Mode != InstallerMode.Repair)
            return true;
        progress.Report(0.0, $"Checking {entry.Name}…");
        var actual = await fs.ComputeSha256Async(final, ct);
        if (string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase)) return true;
        context.Log.Info($"external-files: {Describe(entry)} on disk does not match; downloading it again");
        return false;
    }

    /// <summary>
    /// Leftovers of a run with no journal (recovery already handled journaled ones): a partial file is
    /// never the real one, so it goes; a previous copy goes when the file is there, else it is the file.
    /// </summary>
    private static async Task TidyLeftoversAsync(InstallContext context, ExternalFileEntry entry, string final, CancellationToken ct)
    {
        var fs = context.FileSystem;
        var partial = ExternalFilePaths.PartialOf(final);
        if (fs.Exists(partial))
        {
            context.Log.Warn($"external-files: deleting the leftover '{partial}'");
            Check(await fs.DeleteFileAsync(partial, ct), $"delete '{partial}'");
        }
        var old = ExternalFilePaths.OldOf(final);
        if (fs.Exists(old))
        {
            if (fs.Exists(final))
            {
                context.Log.Warn($"external-files: deleting the leftover '{old}'");
                Check(await fs.DeleteFileAsync(old, ct), $"delete '{old}'");
            }
            else
            {
                context.Log.Warn($"external-files: '{old}' is the only copy of {Describe(entry)}; moving it back");
                Check(await fs.MoveFileAsync(old, final, overwrite: false, ct), $"move '{old}' back");
            }
        }
    }

    private static bool SameEntry(string folderA, string pathA, string folderB, string pathB) =>
        string.Equals(folderA, folderB, StringComparison.OrdinalIgnoreCase)
        && string.Equals(pathA.Replace('\\', '/'), pathB.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>"external file 'Example LLM' (LocalAppData/ExampleCorp/models/llm.gguf)".</summary>
    internal static string Describe(ExternalFileEntry entry) => $"external file '{entry.Name}' ({entry.Folder}/{entry.Path})";

    /// <summary>The wizard's line while a file downloads: "Downloading Example LLM… (1.2 GB of 4.0 GB)".</summary>
    internal static string Status(ExternalFileEntry entry, long received) =>
        $"Downloading {entry.Name}… ({Bytes(received)} of {Bytes(entry.Size)})";

    internal static string Bytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0
            ? $"{bytes.ToString(CultureInfo.InvariantCulture)} bytes"
            : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    private static void Check(Instella.Core.FileSystem.FileSystemResult result, string what)
    {
        if (!result.Success) throw new IOException($"could not {what}: {result.Error?.Message ?? "file system error"}");
    }
}
