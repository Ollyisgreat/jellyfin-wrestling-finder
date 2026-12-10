using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WrestlingFinder.Services;

/// <summary>
/// Finds the air dates of a weekly show's episodes, using TVmaze (free, no key).
/// Falls back to the show's usual weekday if TVmaze doesn't know the show.
/// </summary>
public class EpisodeGuide
{
    private static readonly Dictionary<string, DayOfWeek> UsualDay = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WWE Raw"] = DayOfWeek.Monday,
        ["WWE SmackDown"] = DayOfWeek.Friday,
        ["WWE NXT"] = DayOfWeek.Tuesday,
        ["WWE Main Event"] = DayOfWeek.Thursday,
        ["AEW Dynamite"] = DayOfWeek.Wednesday,
        ["AEW Collision"] = DayOfWeek.Saturday,
        ["AEW Rampage"] = DayOfWeek.Friday,
        ["WCW Monday Nitro"] = DayOfWeek.Monday,
        ["WCW Thunder"] = DayOfWeek.Thursday,
        ["TNA iMPACT!"] = DayOfWeek.Thursday,
        ["WWE Heat"] = DayOfWeek.Sunday,
        ["WWE Velocity"] = DayOfWeek.Saturday,
        ["ECW on Sci Fi"] = DayOfWeek.Tuesday
    };

    private readonly ConcurrentDictionary<string, (DateTime Fetched, List<GuideEpisode> Episodes, string ShowName)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<EpisodeGuide> _logger;
    private readonly CatalogueService _catalogue;

    /// <summary>
    /// Initializes a new instance of the <see cref="EpisodeGuide"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="catalogue">Built-in catalogue.</param>
    public EpisodeGuide(ILogger<EpisodeGuide> logger, CatalogueService catalogue)
    {
        _logger = logger;
        _catalogue = catalogue;
    }

    /// <summary>
    /// Gets the episodes that aired between two dates (inclusive), oldest first, never in the future.
    /// </summary>
    /// <param name="show">Full show name, e.g. "WWE Raw".</param>
    /// <param name="from">First date.</param>
    /// <param name="to">Last date.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Episodes and where the dates came from.</returns>
    public async Task<(List<GuideEpisode> Episodes, string Source)> GetEpisodesAsync(string show, DateTime from, DateTime to, CancellationToken cancellationToken)
    {
        var today = DateTime.UtcNow.Date;
        if (to > today)
        {
            to = today;
        }

        // Dates the built-in catalogue has (these are known to have a video).
        var catalogue = _catalogue.EpisodeDates(show, from, to);

        var (all, tvmazeName) = await GetTvMazeAsync(show, cancellationToken).ConfigureAwait(false);
        if (all.Count > 0 || catalogue.Count > 0)
        {
            var merged = all.Where(e => e.Date >= from && e.Date <= to)
                .Concat(catalogue)
                .GroupBy(e => e.Date)
                .Select(g => g.FirstOrDefault(x => x.Title.Length > 0) ?? g.First())
                .OrderBy(e => e.Date).ToList();
            var source = all.Count > 0 && catalogue.Count > 0 ? "TVmaze (" + tvmazeName + ") + catalogue"
                : all.Count > 0 ? "TVmaze (" + tvmazeName + ")"
                : "the catalogue";
            return (merged, source);
        }

        if (UsualDay.TryGetValue(show, out var day))
        {
            var list = new List<GuideEpisode>();
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                if (d.DayOfWeek == day)
                {
                    list.Add(new GuideEpisode { Date = d });
                }
            }

            return (list, "every " + day + " (TVmaze didn't have this show, so dates are a guess)");
        }

        return (new List<GuideEpisode>(), string.Empty);
    }

    private async Task<(List<GuideEpisode> Episodes, string ShowName)> GetTvMazeAsync(string show, CancellationToken ct)
    {
        if (_cache.TryGetValue(show, out var cached) && DateTime.UtcNow - cached.Fetched < TimeSpan.FromHours(12))
        {
            return (cached.Episodes, cached.ShowName);
        }

        var episodes = new List<GuideEpisode>();
        var name = string.Empty;
        try
        {
            var url = "https://api.tvmaze.com/singlesearch/shows?embed=episodes&q=" + Uri.EscapeDataString(show);
            using var response = await Http.Client.GetAsync(url, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                var root = doc.RootElement;
                name = root.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;

                // Make sure TVmaze found the same show, not something with a similar name.
                if (SameShow(show, name)
                    && root.TryGetProperty("_embedded", out var emb)
                    && emb.TryGetProperty("episodes", out var eps))
                {
                    foreach (var e in eps.EnumerateArray())
                    {
                        var air = e.TryGetProperty("airdate", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                        if (DateTime.TryParseExact(air, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        {
                            episodes.Add(new GuideEpisode
                            {
                                Date = date,
                                Title = e.TryGetProperty("name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? string.Empty : string.Empty
                            });
                        }
                    }
                }
                else
                {
                    _logger.LogInformation("TVmaze returned {Name} for {Show}; not using it", name, show);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "TVmaze lookup failed for {Show}", show);
        }

        _cache[show] = (DateTime.UtcNow, episodes, name);
        return (episodes, name);
    }

    private static bool SameShow(string ours, string theirs)
    {
        static HashSet<string> Words(string s) => Regex.Matches(s.ToLowerInvariant(), "[a-z0-9]+").Select(m => m.Value)
            .Where(w => w is not ("wwe" or "wwf" or "aew" or "tna" or "wcw" or "the" or "monday" or "friday" or "night" or "on"))
            .ToHashSet();

        var a = Words(ours);
        var b = Words(theirs);
        return a.Count > 0 && a.All(b.Contains);
    }
}

/// <summary>
/// One episode from the episode guide.
/// </summary>
public class GuideEpisode
{
    /// <summary>Gets or sets the air date.</summary>
    public DateTime Date { get; set; }

    /// <summary>Gets or sets the episode title, if known.</summary>
    public string Title { get; set; } = string.Empty;
}
