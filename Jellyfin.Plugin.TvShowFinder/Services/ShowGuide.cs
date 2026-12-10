using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvShowFinder.Services;

/// <summary>
/// Show and episode information from TVmaze (free, no key): names, seasons, episode numbers, titles, running times.
/// </summary>
public class ShowGuide
{
    private readonly ConcurrentDictionary<int, (DateTime Fetched, ShowInfo Show, List<EpisodeInfo> Episodes)> _cache = new();
    private readonly ILogger<ShowGuide> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ShowGuide"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    public ShowGuide(ILogger<ShowGuide> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Searches for shows by name.
    /// </summary>
    /// <param name="query">What was typed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Up to 10 shows, best match first.</returns>
    public async Task<List<ShowInfo>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var url = "https://api.tvmaze.com/search/shows?q=" + Uri.EscapeDataString(query.Trim());
        using var stream = await Http.Client.GetStreamAsync(url, cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return doc.RootElement.EnumerateArray()
            .Where(r => r.TryGetProperty("show", out _))
            .Select(r => ParseShow(r.GetProperty("show")))
            .Take(10)
            .ToList();
    }

    /// <summary>
    /// Gets a show and all its episodes (cached for a few hours).
    /// </summary>
    /// <param name="id">TVmaze id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The show and episodes, oldest first.</returns>
    public async Task<(ShowInfo Show, List<EpisodeInfo> Episodes)> GetAsync(int id, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(id, out var c) && DateTime.UtcNow - c.Fetched < TimeSpan.FromHours(6))
        {
            return (c.Show, c.Episodes.Select(Copy).ToList());
        }

        var idText = id.ToString(CultureInfo.InvariantCulture);
        ShowInfo show;
        using (var showStream = await Http.Client.GetStreamAsync("https://api.tvmaze.com/shows/" + idText, cancellationToken).ConfigureAwait(false))
        using (var showDoc = await JsonDocument.ParseAsync(showStream, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            show = ParseShow(showDoc.RootElement);
        }

        // specials=1 adds specials; they have no episode number on TVmaze.
        var episodes = new List<EpisodeInfo>();
        using (var epStream = await Http.Client.GetStreamAsync("https://api.tvmaze.com/shows/" + idText + "/episodes?specials=1", cancellationToken).ConfigureAwait(false))
        using (var epDoc = await JsonDocument.ParseAsync(epStream, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var all = epDoc.RootElement.EnumerateArray().ToList();
            episodes.AddRange(all.Where(e => Int(e, "number") > 0).Select(e => ParseEpisode(e, show.Runtime)).Where(e => e != null).Select(e => e!));

            // Number specials in air-date order as season 0, like Jellyfin does.
            var n = 0;
            foreach (var e in all.Where(e => Int(e, "number") <= 0).OrderBy(e => Str(e, "airdate"), StringComparer.Ordinal))
            {
                var ep = ParseEpisode(e, show.Runtime, special: true);
                if (ep != null)
                {
                    ep.Season = 0;
                    ep.Number = ++n;
                    episodes.Add(ep);
                }
            }
        }

        episodes = episodes.OrderBy(e => e.Season == 0 ? int.MaxValue : e.Season).ThenBy(e => e.Number).ToList();
        _cache[id] = (DateTime.UtcNow, show, episodes);
        return (show, episodes.Select(Copy).ToList());
    }

    private static EpisodeInfo Copy(EpisodeInfo e) => new() { Season = e.Season, Number = e.Number, Title = e.Title, AirDate = e.AirDate, Runtime = e.Runtime };

    private static EpisodeInfo? ParseEpisode(JsonElement e, int showRuntime, bool special = false)
    {
        var season = Int(e, "season");
        var number = Int(e, "number");
        if (!special && (season <= 0 || number <= 0))
        {
            return null;
        }

        var runtime = Int(e, "runtime");
        return new EpisodeInfo
        {
            Season = season,
            Number = number,
            Title = Str(e, "name"),
            AirDate = Str(e, "airdate"),
            Runtime = runtime > 0 ? runtime : showRuntime
        };
    }

    private static ShowInfo ParseShow(JsonElement s)
    {
        var premiered = Str(s, "premiered");
        var ended = Str(s, "ended");
        var network = s.TryGetProperty("network", out var n) && n.ValueKind == JsonValueKind.Object ? n
            : s.TryGetProperty("webChannel", out var w) && w.ValueKind == JsonValueKind.Object ? w : default;
        var info = new ShowInfo
        {
            Id = Int(s, "id"),
            Name = Str(s, "name"),
            Year = premiered.Length >= 4 && int.TryParse(premiered[..4], out var y) ? y : 0,
            EndYear = ended.Length >= 4 && int.TryParse(ended[..4], out var ey) ? ey : 0,
            Network = network.ValueKind == JsonValueKind.Object ? Str(network, "name") : string.Empty,
            Country = network.ValueKind == JsonValueKind.Object && network.TryGetProperty("country", out var c) && c.ValueKind == JsonValueKind.Object ? Str(c, "name") : string.Empty,
            Summary = WebUtility.HtmlDecode(Regex.Replace(Str(s, "summary"), "<.*?>", string.Empty)),
            Runtime = Int(s, "runtime") > 0 ? Int(s, "runtime") : Int(s, "averageRuntime"),
            Url = Str(s, "url")
        };
        if (s.TryGetProperty("image", out var img) && img.ValueKind == JsonValueKind.Object)
        {
            info.Image = Str(img, "medium");
        }

        if (s.TryGetProperty("externals", out var ext) && ext.ValueKind == JsonValueKind.Object)
        {
            info.TvdbId = ext.TryGetProperty("thetvdb", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetRawText() : string.Empty;
            info.ImdbId = Str(ext, "imdb");
        }

        return info;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
}
