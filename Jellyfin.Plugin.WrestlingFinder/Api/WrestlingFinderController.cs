using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.WrestlingFinder.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WrestlingFinder.Api;

/// <summary>
/// API used by the Wrestling Finder page. Admins only.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("WrestlingFinder")]
[Produces("application/json")]
public class WrestlingFinderController : ControllerBase
{
    private readonly EventResolver _resolver;
    private readonly VideoSearchService _search;
    private readonly DownloadManager _downloads;
    private readonly YtDlpLocator _ytDlp;
    private readonly BatchSearchManager _batches;
    private readonly CatalogueScanner _scanner;
    private readonly CatalogueService _catalogue;

    /// <summary>
    /// Initializes a new instance of the <see cref="WrestlingFinderController"/> class.
    /// </summary>
    /// <param name="resolver">Event resolver.</param>
    /// <param name="search">Video search.</param>
    /// <param name="downloads">Download manager.</param>
    /// <param name="ytDlp">yt-dlp locator.</param>
    /// <param name="batches">Batch search manager.</param>
    /// <param name="scanner">Catalogue scanner.</param>
    /// <param name="catalogue">Catalogue.</param>
    public WrestlingFinderController(EventResolver resolver, VideoSearchService search, DownloadManager downloads, YtDlpLocator ytDlp, BatchSearchManager batches, CatalogueScanner scanner, CatalogueService catalogue)
    {
        _scanner = scanner;
        _catalogue = catalogue;
        _batches = batches;
        _resolver = resolver;
        _search = search;
        _downloads = downloads;
        _ytDlp = ytDlp;
    }

    /// <summary>
    /// Works out the proper event name from what was typed.
    /// </summary>
    /// <param name="query">What the user typed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Candidate event names.</returns>
    [HttpGet("Resolve")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<List<EventCandidate>>> Resolve([FromQuery] string query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest("query is required");
        }

        return await _resolver.ResolveAsync(query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Searches the video sites for an event.
    /// </summary>
    /// <param name="eventName">Resolved event name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Results.</returns>
    [HttpGet("Search")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<List<VideoResult>>> Search([FromQuery] string eventName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(eventName))
        {
            return BadRequest("eventName is required");
        }

        return await _search.SearchAsync(eventName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Works out a weekly show's full name from what was typed ("raw" → "WWE Raw").
    /// </summary>
    /// <param name="query">What the user typed.</param>
    /// <returns>The show name and the list of known shows.</returns>
    [HttpGet("ResolveShow")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> ResolveShow([FromQuery] string? query) =>
        Ok(new { Name = string.IsNullOrWhiteSpace(query) ? string.Empty : ShowNames.Resolve(query), Known = ShowNames.All });

    /// <summary>
    /// Searches the video sites for one episode of a weekly show.
    /// </summary>
    /// <param name="show">Show name, e.g. "WWE Raw".</param>
    /// <param name="date">Air date, yyyy-MM-dd.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Results.</returns>
    [HttpGet("SearchEpisode")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<List<VideoResult>>> SearchEpisode([FromQuery] string show, [FromQuery] string date, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(show))
        {
            return BadRequest("Type a show name.");
        }

        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return BadRequest("Pick the episode's date.");
        }

        return await _search.SearchEpisodeAsync(ShowNames.Resolve(show), d, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts finding every episode of a show in a year or a month.
    /// </summary>
    /// <param name="request">Show, year, month (0 = whole year).</param>
    /// <returns>The batch; poll it with GET BatchSearch/{id}.</returns>
    [HttpPost("BatchSearch")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<BatchSearch>> StartBatch([FromBody] BatchSearchRequest request)
    {
        try
        {
            return await _batches.StartAsync(request).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Gets a batch search's progress and results.
    /// </summary>
    /// <param name="id">Batch id.</param>
    /// <returns>The batch.</returns>
    [HttpGet("BatchSearch/{id}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<BatchSearch> GetBatch([FromRoute] string id)
    {
        var b = _batches.Get(id);
        return b is null ? NotFound() : b;
    }

    /// <summary>
    /// Stops a batch search.
    /// </summary>
    /// <param name="id">Batch id.</param>
    /// <returns>No content.</returns>
    [HttpPost("BatchSearch/{id}/Stop")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult StopBatch([FromRoute] string id)
    {
        _batches.Cancel(id);
        return NoContent();
    }

    /// <summary>
    /// Gets the catalogue scan's progress and the catalogue's size.
    /// </summary>
    /// <returns>Status.</returns>
    [HttpGet("CatalogueScan")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<ScanStatus> CatalogueScanStatus() => _scanner.Status();

    /// <summary>
    /// Starts, pauses, resumes or cancels the catalogue scan.
    /// </summary>
    /// <param name="command">Start, Pause, Resume, Cancel or ClearFound.</param>
    /// <returns>Status.</returns>
    [HttpPost("CatalogueScan/{command}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<ScanStatus> CatalogueScanAction([FromRoute] string command)
    {
        // Note: a route value can't be called "action"; ASP.NET reserves that name and the request 404s.
        switch ((command ?? string.Empty).ToLowerInvariant())
        {
            case "start": _scanner.Start(); break;
            case "pause": _scanner.Pause(); break;
            case "resume": _scanner.Resume(); break;
            case "cancel": _scanner.Cancel(); break;
            case "clearfound": _catalogue.ClearFound(); break;
            default: return BadRequest("Unknown action.");
        }

        return _scanner.Status();
    }

    /// <summary>
    /// Lists the subfolders inside a library folder.
    /// </summary>
    /// <param name="folder">Library folder path.</param>
    /// <returns>Subfolder names.</returns>
    [HttpGet("Subfolders")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<List<string>> Subfolders([FromQuery] string folder) => Ok(_downloads.GetSubfolders(folder ?? string.Empty));

    /// <summary>
    /// Shows where a download would be saved, without starting it.
    /// </summary>
    /// <param name="request">Request (Url not needed).</param>
    /// <returns>The path relative to the library folder.</returns>
    [HttpPost("Preview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Preview([FromBody] DownloadRequest request)
    {
        try
        {
            var (_, _, relative) = _downloads.PlanPath(request);
            return Ok(new { Path = relative + ".mkv" });
        }
        catch (ArgumentException ex)
        {
            return Ok(new { Path = string.Empty, Error = ex.Message });
        }
    }

    /// <summary>
    /// Starts downloading the chosen video.
    /// </summary>
    /// <param name="request">Request.</param>
    /// <returns>The job.</returns>
    [HttpPost("Download")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<DownloadJob> Download([FromBody] DownloadRequest request)
    {
        try
        {
            return _downloads.Start(request);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Lists the folders of all Jellyfin libraries, plus the last-used folder.
    /// </summary>
    /// <returns>Folders and the default.</returns>
    [HttpGet("Folders")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Folders() =>
        Ok(new
        {
            Folders = _downloads.GetLibraryFolders(),
            Default = Plugin.Instance!.Configuration.DownloadPath,
            EventFolder = Plugin.Instance.Configuration.DownloadPath,
            EventSubfolder = Plugin.Instance.Configuration.LastEventSubfolder,
            EpisodeFolder = Plugin.Instance.Configuration.EpisodeDownloadPath,
            EpisodeSubfolder = Plugin.Instance.Configuration.LastEpisodeSubfolder
        });

    /// <summary>
    /// Lists download jobs.
    /// </summary>
    /// <returns>Jobs.</returns>
    [HttpGet("Jobs")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IEnumerable<DownloadJob>> Jobs() => Ok(_downloads.GetJobs());

    /// <summary>
    /// Clears finished jobs.
    /// </summary>
    /// <returns>No content.</returns>
    [HttpPost("Jobs/Clear")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult ClearJobs()
    {
        _downloads.ClearFinished();
        return NoContent();
    }

    /// <summary>
    /// Updates yt-dlp to the latest version.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>yt-dlp output.</returns>
    [HttpPost("UpdateYtDlp")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<string>> UpdateYtDlp(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _ytDlp.UpdateAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BadRequest(ex.Message);
        }
    }
}
