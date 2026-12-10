using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TvShowFinder.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TvShowFinder.Api;

/// <summary>
/// API used by the TV Show Finder page. Admins only.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("TvShowFinder")]
[Produces("application/json")]
public class TvShowFinderController : ControllerBase
{
    private readonly ShowGuide _guide;
    private readonly EpisodeSearchService _search;
    private readonly LibraryLookup _library;
    private readonly BatchSearchManager _batches;
    private readonly DownloadManager _downloads;
    private readonly YtDlpLocator _ytDlp;

    /// <summary>
    /// Initializes a new instance of the <see cref="TvShowFinderController"/> class.
    /// </summary>
    /// <param name="guide">Show guide.</param>
    /// <param name="search">Episode search.</param>
    /// <param name="library">Library lookup.</param>
    /// <param name="batches">Batch searches.</param>
    /// <param name="downloads">Downloads.</param>
    /// <param name="ytDlp">yt-dlp.</param>
    public TvShowFinderController(ShowGuide guide, EpisodeSearchService search, LibraryLookup library, BatchSearchManager batches, DownloadManager downloads, YtDlpLocator ytDlp)
    {
        _guide = guide;
        _search = search;
        _library = library;
        _batches = batches;
        _downloads = downloads;
        _ytDlp = ytDlp;
    }

    /// <summary>
    /// Searches TVmaze for shows.
    /// </summary>
    /// <param name="query">Show name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Shows.</returns>
    [HttpGet("Shows")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<List<ShowInfo>>> Shows([FromQuery] string query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest("Type a show name.");
        }

        return await _guide.SearchAsync(query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets a show's episodes and which ones are already in the library.
    /// </summary>
    /// <param name="id">TVmaze id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Show details.</returns>
    [HttpGet("Show/{id}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ShowDetails>> Show([FromRoute] int id, CancellationToken cancellationToken)
    {
        var (show, episodes) = await _guide.GetAsync(id, cancellationToken).ConfigureAwait(false);
        var library = _library.Check(show, episodes);
        return new ShowDetails { Show = show, Episodes = episodes, Library = library };
    }

    /// <summary>
    /// Searches for one episode.
    /// </summary>
    /// <param name="id">TVmaze id.</param>
    /// <param name="season">Season.</param>
    /// <param name="episode">Episode.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Results.</returns>
    [HttpGet("Show/{id}/Search")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<List<VideoResult>>> SearchEpisode([FromRoute] int id, [FromQuery] int season, [FromQuery] int episode, CancellationToken cancellationToken)
    {
        var (show, episodes) = await _guide.GetAsync(id, cancellationToken).ConfigureAwait(false);
        var ep = episodes.FirstOrDefault(e => e.Season == season && e.Number == episode);
        if (ep == null)
        {
            return BadRequest("That episode isn't in the guide.");
        }

        var singleSeason = episodes.Where(e => e.Season > 0).Select(e => e.Season).Distinct().Count() == 1;
        return await _search.SearchAsync(show, ep, singleSeason, false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts searching a season, the whole series, or missing episodes.
    /// </summary>
    /// <param name="request">Request.</param>
    /// <returns>The batch.</returns>
    [HttpPost("BatchSearch")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<BatchSearch>> StartBatch([FromBody] BatchSearchRequest request)
    {
        try
        {
            return await _batches.StartAsync(request).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Gets a batch's progress.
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
    /// Stops a batch.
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
    /// Lists library folders and the last-used one.
    /// </summary>
    /// <returns>Folders.</returns>
    [HttpGet("Folders")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Folders() =>
        Ok(new { Folders = _library.GetLibraryFolders(), Default = Plugin.Instance!.Configuration.DownloadPath, Subfolder = Plugin.Instance.Configuration.LastSubfolder });

    /// <summary>
    /// Lists subfolders of a library folder.
    /// </summary>
    /// <param name="folder">Library folder.</param>
    /// <returns>Names.</returns>
    [HttpGet("Subfolders")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<List<string>> Subfolders([FromQuery] string folder) => Ok(_downloads.GetSubfolders(folder ?? string.Empty));

    /// <summary>
    /// Shows where a download would be saved.
    /// </summary>
    /// <param name="request">Request.</param>
    /// <returns>The path.</returns>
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
    /// Starts a download.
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
    /// Lists downloads.
    /// </summary>
    /// <returns>Jobs.</returns>
    [HttpGet("Jobs")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IEnumerable<DownloadJob>> Jobs() => Ok(_downloads.GetJobs());

    /// <summary>
    /// Clears finished downloads.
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
    /// Updates yt-dlp.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Output.</returns>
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
