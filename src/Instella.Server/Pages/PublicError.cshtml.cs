using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Instella.Server.Pages;

/// <summary>
/// The script-free error page of the public pages (<see cref="PublicPages.ErrorPath"/>): outside
/// Development, an unhandled exception under a public prefix re-executes here (any method) and
/// answers 500. Requested directly, it is a 404.
/// </summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public sealed class PublicErrorModel : PageModel
{
    /// <summary>Renders the error, or 404 when requested directly.</summary>
    public IActionResult OnGet() => Render();

    /// <summary>The same for a failed POST (the exception handler keeps the method).</summary>
    public IActionResult OnPost() => Render();

    private IActionResult Render()
    {
        if (HttpContext.Features.Get<IExceptionHandlerPathFeature>() is null)
            return NotFound();
        Response.StatusCode = StatusCodes.Status500InternalServerError;
        return Page();
    }
}
