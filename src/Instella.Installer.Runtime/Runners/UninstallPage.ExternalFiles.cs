using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Installer.Runtime.Installation.ExternalFiles;
using Instella.Installer.Runtime.Migrations;

namespace Instella.Installer.Runtime.Runners;

/// <summary>One external file an installation recorded, as uninstall sees it.</summary>
/// <param name="File">The manifest record.</param>
/// <param name="ChoiceId">Its check box id on the uninstall page.</param>
/// <param name="Target">Where it resolves for the user running the uninstall, or why the guard refuses it.</param>
internal sealed record UninstallExternalFile(ManifestExternalFile File, string ChoiceId, ExternalFileTarget Target)
{
    /// <summary>The check box text: name, size and resolved path.</summary>
    public string Label
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(File.Name) ? File.Path[(File.Path.LastIndexOf('/') + 1)..] : File.Name;
            var where = Target.Final ?? $"{File.Folder}/{File.Path}";
            return $"{name} ({UninstallExternalFiles.FormatSize(File.Size)}) - {where}";
        }
    }

    /// <summary>What a silent uninstall (and the page's default) does with it: remove unless shared, or as a flag says.</summary>
    public bool RemoveByDefault(DispatchResult dispatch) =>
        dispatch.RemoveExternalFiles || (!dispatch.KeepExternalFiles && !File.Shared);
}

/// <summary>
/// Uninstall of the files an installation placed outside its folder (issue #12, docs/external-files.md):
/// resolving each record for the uninstall, and removing the chosen ones after the app's own files.
/// </summary>
internal static class UninstallExternalFiles
{
    /// <summary>The prefix of an external file's check box id; the index in the manifest follows.</summary>
    public const string ChoiceIdPrefix = "external-file-";

    /// <summary>
    /// The manifest's external files, resolved for its scope with the install-time guard
    /// (<see cref="ExternalFileTargets.Resolve"/>). A per-user folder resolves for the user running the uninstall.
    /// </summary>
    public static IReadOnlyList<UninstallExternalFile> Resolve(InstalledManifest manifest, KnownFolderResolver folders,
        string installPath, IFileSystem fs)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.ExternalFiles is not { Count: > 0 } files) return [];
        var scope = manifest.InstalledPerUser ? InstallationScope.PerUser : InstallationScope.SystemWide;
        var resolved = new List<UninstallExternalFile>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            ExternalFileTarget target;
            try
            {
                target = ExternalFileTargets.Resolve(files[i].Folder, files[i].Path, folders, scope, installPath, fs);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                target = new ExternalFileTarget(null, null, ex.Message);
            }
            resolved.Add(new UninstallExternalFile(files[i], ChoiceIdPrefix + i.ToString(CultureInfo.InvariantCulture), target));
        }
        return resolved;
    }

    /// <summary>
    /// Removes <paramref name="files"/>: each recorded file, its leftover <c>.instella-partial</c> /
    /// <c>.instella-old</c>, then the empty folders above it up to (not including) its known folder. A file
    /// that is gone already is skipped (logged at Info). Never throws except on cancellation.
    /// </summary>
    /// <returns>One line per file that stays behind (guard refusal, in use, access denied); each is logged as a warning.</returns>
    public static async Task<IReadOnlyList<string>> RemoveAsync(IFileSystem fs, IReadOnlyList<UninstallExternalFile> files,
        IInstellaLogger log, CancellationToken ct)
    {
        var problems = new List<string>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (file.Target.Final is not { } final || file.Target.KnownFolderRoot is not { } root)
            {
                Problem($"{file.File.Folder}/{file.File.Path}", file.Target.Refusal ?? "it cannot be resolved");
                continue;
            }
            try
            {
                if (!fs.Exists(final))
                {
                    log.Info($"uninstall: external file '{final}' is not there; skipped");
                }
                else
                {
                    var deleted = await fs.DeleteFileAsync(final, ct);
                    if (!deleted.Success)
                    {
                        Problem(final, deleted.Error?.Message ?? "it could not be deleted");
                        continue;
                    }
                    log.Info($"uninstall: removed external file '{final}'");
                }
                foreach (var leftover in new[] { ExternalFilePaths.PartialOf(final), ExternalFilePaths.OldOf(final) })
                {
                    if (fs.Exists(leftover) && !(await fs.DeleteFileAsync(leftover, ct)).Success)
                        log.Warn($"uninstall: could not delete '{leftover}'");
                }
                await ExternalFilesJournal.RemoveEmptyParentsAsync(fs, final, root, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Problem(final, ex.Message);
            }
        }
        return problems;

        void Problem(string path, string why)
        {
            log.Warn($"uninstall: external file '{path}' was not removed: {why}");
            problems.Add($"{path}: {why}");
        }
    }

    /// <summary>The end-of-uninstall notice listing <paramref name="problems"/>.</summary>
    public static string NotRemovedMessage(string appName, IReadOnlyList<string> problems) =>
        $"{appName} was uninstalled, but these files could not be removed:\n\n" + string.Join("\n", problems) +
        "\n\nDelete them yourself once nothing uses them.";

    /// <summary><paramref name="bytes"/> for people: KB, MB or GB.</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):F1} GB"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):F1} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, bytes / 1024)} KB"),
    };
}
