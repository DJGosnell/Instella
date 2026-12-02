using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Instella.Server.Pages;

/// <summary>
/// The public, sign-in-free pages: plain Razor Pages (<c>Pages/</c>, shared layout
/// <c>Shared/_PublicLayout.cshtml</c>, stylesheet <c>wwwroot/css/public.css</c>) that ship no
/// scripts. They are not Blazor components, because <c>App.razor</c> makes every routed component
/// interactive and so loads <c>blazor.web.js</c>.
/// </summary>
public static class PublicPages
{
    /// <summary>
    /// Error responses under a public prefix re-execute here instead of the Blazor
    /// <c>/not-found</c> page, so they stay script-free too.
    /// </summary>
    public const string StatusPath = "/public-status";

    /// <summary>
    /// Unhandled exceptions under a public prefix re-execute here (outside Development) instead of the
    /// Blazor <c>/Error</c> page. Requested directly, it is a 404.
    /// </summary>
    public const string ErrorPath = "/public-error";

    // A new public page family adds its prefix here.
    private static readonly PathString[] Prefixes = ["/download", "/get", ErrorPath];

    /// <summary>Whether <paramref name="path"/> belongs to a public page family (case-insensitive, whole segments).</summary>
    public static bool IsPublicPath(PathString path)
    {
        foreach (var prefix in Prefixes)
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Whether this request is the re-execution of an error response (as opposed to a direct request).</summary>
    internal static bool IsReExecuted(HttpContext context) =>
        context.Features.Get<IStatusCodeReExecuteFeature>() is not null;
}
