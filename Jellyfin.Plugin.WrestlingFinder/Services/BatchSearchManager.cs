using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WrestlingFinder.Services;

/// <summary>
/// Searches for every episode of a show in a month or a year, in the background, a couple at a time.
/// </summary>
public class BatchSearchManager
{
    private readonly ConcurrentDictionary<string, BatchSearch> _batches = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancel = new();
    private readonly ILogger<BatchSearchManager> _logger;
    private readonly EpisodeGuide _guide;
    private readonly VideoSearchService _search;

    /// <summary>
    /// Initializes a new instance of the <see cref="BatchSearchManager"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="guide">Episode guide.</param>
    /// <param name="search">Video search.</param>
    public BatchSearchManager(ILogger<BatchSearchManager> logger, EpisodeGuide guide, VideoSearchService search)
    {
        _logger = logger;
        _guide = guide;
        _search = search;
    }

    /// <summary>
    /// Starts searching for every episode of a show in a year, or one month of it.
    /// </summary>
    /// <param name="request">Show, year and optional month.</param>
    /// <returns>The batch (fills in as it runs).</returns>
    public async Task<BatchSearch> StartAsync(BatchSearchRequest request)
    {
        if (request.Year < 1980 || request.Year > DateTime.UtcNow.Year)
        {
            throw new ArgumentException("Pick a valid year.");
        }

        if (request.Month is < 0 or > 12)
        {
            throw new ArgumentException("Pick a valid month.");
        }

        var show = ShowNames.Resolve(request.Show ?? string.Empty);
        if (string.IsNullOrWhiteSpace(show))
        {
            throw new ArgumentException("Type a show name.");
        }

        var from = request.Month > 0 ? new DateTime(request.Year, request.Month, 1) : new DateTime(request.Year, 1, 1);
        var to = request.Month > 0 ? from.AddMonths(1).AddDays(-1) : new DateTime(request.Year, 12, 31);
        var label = request.Month > 0 ? from.ToString("MMMM yyyy", CultureInfo.InvariantCulture) : request.Year.ToString(CultureInfo.InvariantCulture);

        var (episodes, source) = await _guide.GetEpisodesAsync(show, from, to, CancellationToken.None).ConfigureAwait(false);
        if (episodes.Count == 0)
        {
            throw new InvalidOperationException(string.IsNullOrEmpty(source)
                ? $"Couldn't find {show}'s air dates. Search one date at a time instead."
                : $"No {show} episodes aired in {label}.");
        }

        // Only one batch at a time, so we don't hammer YouTube.
        foreach (var running in _batches.Values.Where(b => b.Status == "Searching"))
        {
            Cancel(running.Id);
        }

        var batch = new BatchSearch
        {
            Show = show,
            Label = label,
            DateSource = source,
            Total = episodes.Count,
            Episodes = episodes.Select(e => new BatchEpisode
            {
                Date = e.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Title = e.Title
            }).ToList()
        };
        _batches[batch.Id] = batch;
        var cts = new CancellationTokenSource();
        _cancel[batch.Id] = cts;

        // Keep only the last few batches.
        foreach (var old in _batches.Values.OrderByDescending(b => b.Started).Skip(5).ToList())
        {
            _batches.TryRemove(old.Id, out _);
        }

        _ = Task.Run(() => RunAsync(batch, cts.Token));
        return batch;
    }

    /// <summary>
    /// Gets a batch.
    /// </summary>
    /// <param name="id">Batch id.</param>
    /// <returns>The batch, or null.</returns>
    public BatchSearch? Get(string id) => _batches.TryGetValue(id, out var b) ? b : null;

    /// <summary>
    /// Stops a batch.
    /// </summary>
    /// <param name="id">Batch id.</param>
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

    private async Task RunAsync(BatchSearch batch, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(2, 2);
        var tasks = batch.Episodes.Select(async ep =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                ep.Status = "Searching";
                var date = DateTime.ParseExact(ep.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var results = await _search.SearchEpisodeAsync(batch.Show, date, ct, Plugin.Instance?.Configuration.CatalogueOnlyWhenFound ?? true).ConfigureAwait(false);

                // Keep the matches plus a few near-misses, so you can still pick by hand.
                ep.Results = results.Where(r => r.Viable).Take(6)
                    .Concat(results.Where(r => !r.Viable).Take(3))
                    .ToList();
                ep.Best = ep.Results.FindIndex(r => r.Viable);
                ep.Status = ep.Best >= 0 ? "Found" : "Not found";
            }
            catch (OperationCanceledException)
            {
                ep.Status = "Stopped";
            }
            catch (Exception ex)
            {
                ep.Status = "Error";
                ep.Message = ex.Message;
                _logger.LogWarning(ex, "Batch search failed for {Show} {Date}", batch.Show, ep.Date);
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

        foreach (var ep in batch.Episodes.Where(e => e.Status is "Waiting" or "Searching"))
        {
            ep.Status = "Stopped";
        }

        if (batch.Status == "Searching")
        {
            batch.Status = "Done";
        }

        _cancel.TryRemove(batch.Id, out _);
    }
}
