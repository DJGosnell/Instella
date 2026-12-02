using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Models;
using Instella.Server.Services;
using Instella.Server.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Instella.Server.Api;

/// <summary>
/// File downloads for the admin UI, by row id: a build's installers, the full build as a ZIP and a
/// patch. Signed-in admins (cookie) only; every package access mode and every build state
/// (draft and pending included). Nothing is counted and no download log is written.
/// </summary>
[Route(Route)]
[Authorize(Policy = "Admin")]
public class AdminFilesController(
    AppDbContext db,
    ContentStorageService contentStorage,
    StorageSettingsService storageSettingsService,
    IStorageProvider storage,
    BuildArchiveService buildArchive) : ControllerBase
{
    /// <summary>Route prefix of the admin file routes.</summary>
    public const string Route = "admin/files";

    /// <summary>One installer, by <see cref="BuildInstaller.Id"/>. S3 → presigned redirect, else streamed.</summary>
    [HttpGet("installer/{installerId:long}")]
    public async Task<IActionResult> Installer(long installerId, CancellationToken ct)
    {
        var installer = await db.BuildInstallers.AsNoTracking().FirstOrDefaultAsync(i => i.Id == installerId, ct);
        if (installer is null)
            return NotFound();

        if (await PresignedUrlAsync(expiry => contentStorage.GetPresignedUrlAsync(installer.ContentHash, expiry, installer.FileName, ct)) is { } url)
            return Redirect(url);

        var stream = await contentStorage.RetrieveAsync(installer.ContentHash, ct);
        return stream is null ? NotFound() : File(stream, "application/octet-stream", installer.FileName);
    }

    /// <summary>A full build as a ZIP archive, by <see cref="VersionBuild.Id"/>.</summary>
    [HttpGet("build/{buildId:long}")]
    public async Task<IActionResult> Build(long buildId, CancellationToken ct)
    {
        var build = await db.VersionBuilds.AsNoTracking()
            .Include(b => b.Version).ThenInclude(v => v.Package)
            .Include(b => b.Files)
            .FirstOrDefaultAsync(b => b.Id == buildId, ct);
        if (build is null)
            return NotFound();

        var fileName = $"{build.Version.Package.PackageId}-{build.Version.VersionString}-{PlatformMapping.ToWire(build.OS)}-{PlatformMapping.ToWire(build.Architecture)}.zip";
        return await buildArchive.WriteZipAsync(HttpContext, build, fileName, ct);
    }

    /// <summary>A patch archive, by <see cref="BuildPatch.Id"/>. S3 → presigned redirect, else streamed.</summary>
    [HttpGet("patch/{patchId:long}")]
    public async Task<IActionResult> Patch(long patchId, CancellationToken ct)
    {
        var patch = await db.BuildPatches.AsNoTracking()
            .Include(p => p.FromBuild).ThenInclude(b => b.Version)
            .Include(p => p.ToBuild).ThenInclude(b => b.Version).ThenInclude(v => v.Package)
            .FirstOrDefaultAsync(p => p.Id == patchId, ct);
        if (patch is null)
            return NotFound();

        var to = patch.ToBuild;
        var fileName = $"{to.Version.Package.PackageId}-{patch.FromBuild.Version.VersionString}-to-{to.Version.VersionString}-{PlatformMapping.ToWire(to.OS)}-{PlatformMapping.ToWire(to.Architecture)}.patch.zip";

        if (await PresignedUrlAsync(expiry => storage.GetPresignedUrlAsync(patch.StoragePath, expiry, fileName, ct)) is { } url)
            return Redirect(url);

        var stream = await storage.DownloadAsync(patch.StoragePath, ct);
        return stream is null ? NotFound() : File(stream, "application/zip", fileName);
    }

    /// <summary>With S3 storage, the presigned URL <paramref name="presign"/> returns; otherwise null.</summary>
    private async Task<string?> PresignedUrlAsync(Func<TimeSpan, Task<string?>> presign)
    {
        var settings = await storageSettingsService.GetSettingsAsync();
        if (settings.StorageProvider != StorageProviderType.S3)
            return null;
        return await presign(TimeSpan.FromMinutes(settings.S3UrlExpiryMinutes > 0 ? settings.S3UrlExpiryMinutes : 60));
    }
}
