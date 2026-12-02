using System;
using System.Collections.Generic;
using System.IO;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Migrations;

namespace Instella.Installer.Runtime.Installation.ExternalFiles;

/// <summary>Where an external file goes: its full path and the known folder it is under; or why it may not go there.</summary>
internal readonly record struct ExternalFileTarget(string? Final, string? KnownFolderRoot, string? Refusal);

/// <summary>
/// Resolves an external file's folder and path for the install scope and applies the migration folder
/// safety rules (<see cref="MigrationFolderGuard"/>) to the folder that holds it, which also holds its
/// <c>.instella-partial</c> and <c>.instella-old</c> siblings: a per-user folder in a machine-wide install,
/// the install folder (inside or above), a protected folder or known-folder root, a link on the way, or a
/// folder of an Instella installation are refused. Needs no install context, so the updater and
/// uninstall can use it.
/// </summary>
internal static class ExternalFileTargets
{
    /// <summary>Resolves <paramref name="folder"/> (a <see cref="ManifestExternalFile"/> folder name) + <paramref name="path"/> (canonical, '/').</summary>
    public static ExternalFileTarget Resolve(string folder, string path, KnownFolderResolver folders,
        InstallationScope scope, string installPath, IFileSystem fs)
    {
        if (!ExternalFilesDeclarations.Folders.Contains(folder, StringComparer.Ordinal)
            || !Enum.TryParse<KnownFolder>(folder, ignoreCase: false, out var known))
            return new(null, null, $"'{folder}' is not a known folder");
        var slash = path.LastIndexOf('/');
        if (slash <= 0)
            return new(null, null, $"'{path}' has no folder before the file name");
        var resolved = MigrationFolderGuard.Resolve(known, path[..slash], folders, scope, installPath, fs, forAction: true);
        if (resolved.Refusal is { } refusal) return new(null, null, refusal);
        var root = folders.Resolve(known, scope, installPath)!;
        var final = Path.Combine(resolved.Path!, path[(slash + 1)..]);
        if (fs.DirectoryExists(final))
            return new(null, null, $"'{final}' is a folder");
        if (fs.IsLink(final))
            return new(null, null, $"'{final}' is a symbolic link, which may lead anywhere");
        return new(final, root, null);
    }

    /// <summary>The folders between <paramref name="root"/> (excluded) and <paramref name="folder"/> (included) that do not exist yet, outermost first.</summary>
    public static IReadOnlyList<string> MissingFolders(IFileSystem fs, string root, string folder)
    {
        var missing = new List<string>();
        for (var dir = folder;
             !string.IsNullOrEmpty(dir) && Core.PathGuards.IsSameOrInside(dir, root)
             && !Runners.InstallPaths.SameFolder(dir.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'))
             && !fs.DirectoryExists(dir);
             dir = Path.GetDirectoryName(dir))
            missing.Add(dir);
        missing.Reverse();
        return missing;
    }
}
