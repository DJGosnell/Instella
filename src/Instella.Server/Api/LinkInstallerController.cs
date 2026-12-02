using Instella.Core.Wire;
using Instella.Server.Data.Entities;
using Instella.Server.Extensions;
using Instella.Server.Models;
using Instella.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Instella.Server.Api;

/// <summary>
/// Installer downloads through a download link:
/// <c>/get/{key-or-alias}/installer/{packageId}/{version|latest}/{os}/{arch}/{kind}</c>. The link is
/// the credential (the package's access mode is ignored); the package must carry one of the link's
/// tags, and a password-protected link needs its unlock cookie. Every refusal is an empty 404, which
/// the public status page renders, the same as an unknown key. Counted like any installer download.
/// </summary>
/// <remarks>Not an <c>[ApiController]</c>: its 404s must stay bodiless so the public status page renders them.</remarks>
[AllowAnonymous]
[EnableRateLimiting(LinkRateLimit.Policy)]
public sealed class LinkInstallerController(
    DownloadLinkService links,
    PackageService packageService,
    ContentStorageService contentStorage,
    StorageSettingsService storageSettingsService) : ControllerBase
{
    /// <summary>The route template.</summary>
    public const string Route = "get/{key}/installer/{packageId}/{version}/{os}/{arch}/{kind}";

    /// <summary>Streams (or redirects to) the installer, or answers 404.</summary>
    [HttpGet(Route)]
    public async Task<IActionResult> Download(string key, string packageId, string version, string os, string arch, string kind,
        CancellationToken ct)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        if (!PlatformMapping.TryParseOs(os, out var targetOs) || !PlatformMapping.TryParseArch(arch, out var targetArch)
            || !InstallerKinds.IsValid(kind))
            return NotFound();
        var link = await links.ResolveAsync(key, HttpContext.GetClientIpAddress(), ct);
        if (link is null || !links.IsUnlocked(link, Request.Cookies[DownloadLinkService.UnlockCookieName]))
            return NotFound();
        var installer = await links.GetInstallerAsync(link, packageId, version, targetOs, targetArch, kind, ct);
        if (installer is null)
            return NotFound();

        await packageService.IncrementInstallerDownloadCountAsync(installer.Id, ct);

        var settings = await storageSettingsService.GetSettingsAsync();
        if (settings.StorageProvider == StorageProviderType.S3)
        {
            var expiry = TimeSpan.FromMinutes(settings.S3UrlExpiryMinutes > 0 ? settings.S3UrlExpiryMinutes : 60);
            var url = await contentStorage.GetPresignedUrlAsync(installer.ContentHash, expiry, installer.FileName, ct);
            if (url != null)
                return Redirect(url);
        }

        var stream = await contentStorage.RetrieveAsync(installer.ContentHash, ct);
        if (stream == null)
            return NotFound();
        return File(stream, "application/octet-stream", installer.FileName);
    }
}
