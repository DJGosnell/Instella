using Instella.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Instella.Server.Pages.Download;

/// <summary>
/// <c>/download</c>: lists every open-access package while the server setting
/// <c>PublicDownloadIndex</c> is on (Settings page); a 404 while it is off.
/// </summary>
[AllowAnonymous]
public sealed class IndexModel(DownloadPageService pages) : PageModel
{
    /// <summary>The packages listed; set when the handler returns the page.</summary>
    public IReadOnlyList<DownloadIndexEntry> Packages { get; private set; } = [];

    /// <summary>Loads the index, or answers 404 when it is off.</summary>
    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await pages.GetIndexAsync(ct) is not { } packages) return NotFound();
        Packages = packages;
        return Page();
    }
}
