using System.IO;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.QuickEditor.Api;

/// <summary>
/// Serves the editor page at /QuickEditor. The page itself is static; every API call it
/// makes is authenticated with the signed-in user's own Jellyfin token.
/// </summary>
[ApiController]
[Route("QuickEditor")]
public class QuickEditorController : ControllerBase
{
    private static string? _html;

    [HttpGet]
    [AllowAnonymous]
    [Produces("text/html")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ContentResult GetEditor()
    {
        if (_html is null)
        {
            using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.QuickEditor.Web.editor.html")!;
            using var reader = new StreamReader(stream);
            _html = reader.ReadToEnd();
        }

        Response.Headers.CacheControl = "no-cache";
        return Content(_html, "text/html; charset=utf-8");
    }
}
