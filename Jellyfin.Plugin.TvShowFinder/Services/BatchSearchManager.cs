using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvShowFinder.Services;

/// <summary>
/// Searches for many episodes in the background (a season, the whole series, or the ones missing from the library).
/// </summary>
public class BatchSearchManager
{
    private readonly ConcurrentDictionary<string, BatchSearch> _batches = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancel = new();
    private readonly ILogger<BatchSearchManager> _logger;
    private readonly ShowGuide _guide;
    private readonly EpisodeSearchService _search;
    private readonly LibraryLookup _library;

    /// <summary>
    /// Initializes a new instance of the <see cref="BatchSearchManager"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="guide">Show guide.</param>
    /// <param name="search">Episode search.</param>
    /// <param name="library">Library lookup.</param>
    public BatchSearchManager(ILogger<BatchSearchManager> logger, ShowGuide guide, EpisodeSearchService search, LibraryLookup library)
    {
        _logger = logger;
        _guide = guide;
        _search = search;
        _library = library;
    }

    /// <summary>
    /// Starts a batch search.
    /// </summary>
    /// <param name="request">What to search.</param>
    /// <returns>The batch; poll it for progress.</returns>
    public async Task<BatchSearch> StartAsync(BatchSearchRequest request)
    {
        var (show, episodes) = await _guide.GetAsync(request.ShowId, CancellationToken.None).ConfigureAwait(false);
        _library.Check(show, episodes);
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var aired = episodes.Where(e => e.AirDate.Length == 0 || string.CompareOrdinal(e.AirDate, today) <= 0).ToList();

        List<EpisodeInfo> wanted;
        string label;
        switch ((request.Mode ?? "season").ToLowerInvariant())
        {
            case "series":
                wanted = aired.Where(e => request.IncludeSpecials || e.Season > 0).ToList();
                label = "Whole series";
                break;
            case "missing":
                wanted = aired.Where(e => !e.InLibrary && (request.IncludeSpecials || e.Season > 0)).ToList();
                label = "Missing episodes";
                break;
            default:
                wanted = aired.Where(e => e.Season == request.Season).ToList();
                label = request.Season == 0 ? "Specials" : "Season " + request.Season;
                break;
        }

        if (wanted.Count == 0)
        {
            throw new InvalidOperationException(request.Mode == "missing" ? "You're not missing any episodes of " + show.Name + "." : "No episodes to search.");
        }

        // One batch at a time, so we don't hammer the sites.
        foreach (var running in _batches.Values.Where(b => b.Status == "Searching"))
        {
            Cancel(running.Id);
        }

        var batch = new BatchSearch
        {
            Show = show.Name,
            Label = label,
            Total = wanted.Count,
            Episodes = wanted.Select(e => new BatchEpisode { Episode = e }).ToList()
        };
        _batches[batch.Id] = batch;
        var cts = new CancellationTokenSource();
        _cancel[batch.Id] = cts;
        foreach (var old in _batches.Values.OrderByDescending(b => b.Started).Skip(5).ToList())
        {
            _batches.TryRemove(old.Id, out _);
        }

        var singleSeason = episodes.Where(e => e.Season > 0).Select(e => e.Season).Distinct().Count() == 1;
        _ = Task.Run(() => RunAsync(batch, show, singleSeason, cts.Token));
        return batch;
    }

    /// <summary>
    /// Gets a batch.
    /// </summary>
    /// <param name="id">Id.</param>
    /// <returns>The batch or null.</returns>
    public BatchSearch? Get(string id) => _batches.TryGetValue(id, out var b) ? b : null;

    /// <summary>
    /// Stops a batch.
    /// </summary>
    /// <param name="id">Id.</param>
    public void Cancel(string id)
    {
        if (_cancel.TryRemove(id, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }

        if (_batches.TryGetValue(id, out var b) && b.Status == "Searching")
        {
            b.Status = "Stopped";
        }
    }

    private async Task RunAsync(BatchSearch batch, ShowInfo show, bool singleSeason, CancellationToken ct)
    {
        var archiveOnly = Plugin.Instance?.Configuration.ArchiveOnlyWhenFound ?? true;
        using var gate = new SemaphoreSlim(2, 2);
        var tasks = batch.Episodes.Select(async item =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                item.Status = "Searching";
                var results = await _search.SearchAsync(show, item.Episode, singleSeason, archiveOnly, ct).ConfigureAwait(false);
                item.Results = results.Where(r => r.Viable).Take(6).Concat(results.Where(r => !r.Viable).Take(3)).ToList();
                item.Best = item.Results.FindIndex(r => r.Viable);
                item.Status = item.Best >= 0 ? "Found" : "Not found";
            }
            catch (OperationCanceledException)
            {
                item.Status = "Stopped";
            }
            catch (Exception ex)
            {
                item.Status = "Error";
                item.Message = ex.Message;
                _logger.LogWarning(ex, "Batch search failed for {Show} {Code}", show.Name, item.Episode.Code);
            }
            finally
            {
                batch.MarkDone();
                gate.Release();
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        foreach (var e in batch.Episodes.Where(e => e.Status is "Waiting" or "Searching"))
        {
            e.Status = "Stopped";
        }

        if (batch.Status == "Searching")
        {
            batch.Status = "Done";
        }

        _cancel.TryRemove(batch.Id, out _);
    }
}
