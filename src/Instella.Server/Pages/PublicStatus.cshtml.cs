using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Instella.Server.Pages;

/// <summary>
/// The error page of the public pages (<see cref="PublicPages.StatusPath"/>): error responses under
/// a public prefix re-execute here. Requested directly, it is a 404.
/// </summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public sealed class PublicStatusModel : PageModel
{
    /// <summary>The status code shown: the original response's when re-executed, otherwise 404.</summary>
    public int Code => PublicPages.IsReExecuted(HttpContext) ? Response.StatusCode : StatusCodes.Status404NotFound;

    /// <summary>A direct request is answered as not found.</summary>
    public void OnGet()
    {
        if (!PublicPages.IsReExecuted(HttpContext))
            Response.StatusCode = StatusCodes.Status404NotFound;
    }
}
