using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.UrlDownloader.Downloads;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.UrlDownloader.Api;

/// <summary>
/// Admin-only API used by the plugin page.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("UrlDownloader")]
[Produces(MediaTypeNames.Application.Json)]
public class UrlDownloaderController : ControllerBase
{
    private readonly DownloadManager _downloads;
    private readonly YtDlpLocator _locator;
    private readonly ILibraryManager _libraryManager;

    public UrlDownloaderController(DownloadManager downloads, YtDlpLocator locator, ILibraryManager libraryManager)
    {
        _downloads = downloads;
        _locator = locator;
        _libraryManager = libraryManager;
    }

    /// <summary>Lists every library and the folders it reads from.</summary>
    [HttpGet("Libraries")]
    public ActionResult<IEnumerable<LibraryDto>> GetLibraries()
    {
        return Ok(_libraryManager.GetVirtualFolders()
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new LibraryDto(f.Name, f.CollectionType?.ToString(), f.Locations ?? Array.Empty<string>())));
    }

    [HttpGet("Jobs")]
    public ActionResult<IEnumerable<DownloadJob>> GetJobs() => Ok(_downloads.Jobs);

    [HttpPost("Jobs")]
    public ActionResult<DownloadJob> StartJob([FromBody] StartDownloadRequest request)
    {
        if (!Uri.TryCreate(request.Url?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return BadRequest("Please enter a full http(s) link.");
        }

        // Only allow writing inside a folder that actually belongs to a library.
        var library = _libraryManager.GetVirtualFolders()
            .FirstOrDefault(f => string.Equals(f.Name, request.Library, StringComparison.Ordinal));
        var root = library?.Locations?.FirstOrDefault(l => string.Equals(l, request.Location, StringComparison.Ordinal));
        if (library is null || root is null)
        {
            return BadRequest("That library folder no longer exists.");
        }

        var target = Path.GetFullPath(root);
        if (!string.IsNullOrWhiteSpace(request.Subfolder))
        {
            var rootFull = Path.TrimEndingDirectorySeparator(target);
            target = Path.GetFullPath(Path.Combine(rootFull, request.Subfolder.Trim()));
            if (!target.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return BadRequest("Subfolder must stay inside the library folder.");
            }
        }

        return Ok(_downloads.Enqueue(uri.AbsoluteUri, library.Name, target, CleanFileName(request.FileName)));
    }

    [HttpDelete("Jobs/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult CancelJob([FromRoute] Guid id) => _downloads.Cancel(id) ? NoContent() : NotFound();

    [HttpPost("Jobs/ClearFinished")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult ClearFinished()
    {
        _downloads.ClearFinished();
        return NoContent();
    }

    /// <summary>Downloads (or updates) yt-dlp and Deno. Sites change often, so updating fixes most failures.</summary>
    [HttpPost("InstallYtDlp")]
    public async Task<ActionResult<string>> InstallYtDlp(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _locator.InstallLatestAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Problem("Could not install yt-dlp / Deno: " + ex.Message);
        }
    }

    [HttpGet("Status")]
    public ActionResult<object> GetStatus() => Ok(new
    {
        YtDlp = _locator.ResolveYtDlp(),
        Ffmpeg = _locator.ResolveFfmpeg(),
        Deno = _locator.FindDeno()
    });

    /// <summary>
    /// Turns a typed name into a safe file name: no folders, no characters Windows/Linux reject, no duplicate extension.
    /// </summary>
    private static string? CleanFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
        var cleaned = new string(name.Trim().Select(c => invalid.Contains(c) || char.IsControl(c) ? ' ' : c).ToArray());

        var ext = Path.GetExtension(cleaned);
        if (ext.Length > 0 && new[] { ".mp4", ".mkv", ".webm", ".mov", ".avi", ".ts", ".m4v" }.Contains(ext.ToLowerInvariant()))
        {
            cleaned = cleaned[..^ext.Length];
        }

        cleaned = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (cleaned.Length > 180)
        {
            cleaned = cleaned[..180].TrimEnd('.', ' ');
        }

        return cleaned.Length == 0 ? null : cleaned;
    }
}

public record LibraryDto(string Name, string? CollectionType, string[] Locations);

public class StartDownloadRequest
{
    public string? Url { get; set; }

    public string? Library { get; set; }

    public string? Location { get; set; }

    public string? Subfolder { get; set; }

    public string? FileName { get; set; }
}
