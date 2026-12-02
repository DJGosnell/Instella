using Instella.Core.Wire;
using Instella.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Instella.Server.Pages.Download;

/// <summary>
/// <c>/download/{packageId}[?channel=]</c>: the public download page of an open-access package.
/// A private or unknown package, or a channel the package does not have, is a 404.
/// </summary>
[AllowAnonymous]
public sealed class PackageModel(DownloadPageService pages) : PageModel
{
    /// <summary>What the page shows; set when the handler returns the page.</summary>
    public DownloadPageModel Listing { get; private set; } = null!;

    /// <summary>Loads the package's page, or answers 404.</summary>
    public async Task<IActionResult> OnGetAsync(string packageId, [FromQuery] string? channel, CancellationToken ct)
    {
        var listing = await pages.GetAsync(packageId, channel ?? ChannelNames.Stable, ct);
        if (listing is null) return NotFound();
        Listing = listing;
        return Page();
    }
}
