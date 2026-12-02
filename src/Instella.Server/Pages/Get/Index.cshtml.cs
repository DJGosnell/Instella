using Instella.Server.Extensions;
using Instella.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Instella.Server.Pages.Get;

/// <summary>
/// <c>/get/{key-or-alias}</c>: a download link's page (<see cref="DownloadLinkService"/>). Unknown,
/// revoked, expired and retired keys are the same 404. A password-protected link shows a plain
/// HTML form first; a right password sets the unlock cookie (path <c>/get/{key-or-alias}</c>) and
/// redirects back here. Wrong passwords back off per link and address (<c>link:{id}@{ip}</c>).
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(LinkRateLimit.Policy)]
public sealed class IndexModel(DownloadLinkService links, IRateLimitService backoff) : PageModel
{
    /// <summary>What the page lists; null while the password form is shown.</summary>
    public DownloadLinkPage? Listing { get; private set; }

    /// <summary>Whether the password form is shown.</summary>
    public bool NeedsPassword { get; private set; }

    /// <summary>Why the last password was not accepted, if it was not.</summary>
    public string? Error { get; private set; }

    /// <summary>The posted password.</summary>
    [BindProperty]
    public string? Password { get; set; }

    /// <summary>Shows the link's packages, the password form, or 404.</summary>
    public async Task<IActionResult> OnGetAsync(string key, CancellationToken ct)
    {
        NoLeaks();
        var link = await links.ResolveAsync(key, HttpContext.GetClientIpAddress(), ct);
        if (link is null) return NotFound();
        if (!links.IsUnlocked(link, Request.Cookies[DownloadLinkService.UnlockCookieName]))
        {
            NeedsPassword = true;
            return Page();
        }
        Listing = await links.GetPageAsync(link, key, ct);
        return Page();
    }

    /// <summary>Checks the password; on success sets the unlock cookie and redirects (303) to the page.</summary>
    public async Task<IActionResult> OnPostAsync(string key, CancellationToken ct)
    {
        NoLeaks();
        var ip = HttpContext.GetClientIpAddress();
        var link = await links.ResolveAsync(key, ip, ct);
        if (link is null) return NotFound();
        if (DownloadLinkService.HasPassword(link))
        {
            var backoffKey = DownloadLinkService.PasswordBackoffKey(link, ip);
            var (allowed, delay) = backoff.CheckRequest(backoffKey);
            if (!allowed)
            {
                NeedsPassword = true;
                Error = $"Too many wrong passwords. Try again in {delay} seconds.";
                Response.StatusCode = StatusCodes.Status429TooManyRequests;
                Response.Headers.RetryAfter = delay.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Page();
            }
            if (!DownloadLinkService.VerifyPassword(link, Password))
            {
                backoff.RecordFailure(backoffKey, DownloadLinkService.FreePasswordFailures);
                NeedsPassword = true;
                Error = "That password is not right.";
                return Page();
            }
            backoff.RecordSuccess(backoffKey);
            Response.Cookies.Append(DownloadLinkService.UnlockCookieName, links.CreateUnlockValue(link),
                DownloadLinkService.UnlockCookieOptions(key));
        }
        Response.Headers.Location = DownloadLinkService.PageUrl(key);
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    /// <summary>The URL is the credential: keep it out of caches and Referer headers.</summary>
    private void NoLeaks()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }
}
