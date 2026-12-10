using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvShowFinder.Services;

/// <summary>
/// Finds a show in the Jellyfin library and which episodes it already has.
/// </summary>
public class LibraryLookup
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<LibraryLookup> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryLookup"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="logger">Logger.</param>
    public LibraryLookup(ILibraryManager libraryManager, ILogger<LibraryLookup> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>
    /// Gets every folder of every library.
    /// </summary>
    /// <returns>Library folders.</returns>
    public List<LibraryFolder> GetLibraryFolders() =>
        _libraryManager.GetVirtualFolders()
            .SelectMany(v => (v.Locations ?? Array.Empty<string>()).Select(l => new LibraryFolder { Library = v.Name, Path = l }))
            .OrderBy(f => f.Library, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Finds the show in the library (by TheTVDB/IMDb id, then by name) and marks the episodes it has.
    /// </summary>
    /// <param name="show">Show.</param>
    /// <param name="episodes">Episodes (InLibrary is set on each).</param>
    /// <returns>The library series, or null.</returns>
    public LibrarySeries? Check(ShowInfo show, List<EpisodeInfo> episodes)
    {
        try
        {
            var series = FindSeries(show);
            if (series == null)
            {
                return null;
            }

            var have = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { BaseItemKind.Episode },
                    AncestorIds = new[] { series.Id },
                    Recursive = true,
                    IsVirtualItem = false
                })
                .OfType<Episode>()
                .Where(e => e.ParentIndexNumber.HasValue && e.IndexNumber.HasValue)
                .SelectMany(e => Enumerable.Range(e.IndexNumber!.Value, Math.Max(1, (e.IndexNumberEnd ?? e.IndexNumber.Value) - e.IndexNumber.Value + 1))
                    .Select(n => (Season: e.ParentIndexNumber!.Value, Number: n)))
                .ToHashSet();

            foreach (var ep in episodes)
            {
                ep.InLibrary = have.Contains((ep.Season, ep.Number));
            }

            return new LibrarySeries
            {
                Name = series.Name,
                Path = series.Path,
                EpisodeCount = have.Count,
                SeasonFolderStyle = SeasonStyle(series.Path)
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't check the library for {Show}", show.Name);
            return null;
        }
    }

    private BaseItem? FindSeries(ShowInfo show)
    {
        var all = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Series },
            Recursive = true,
            IsVirtualItem = false
        });

        BaseItem? byId = all.FirstOrDefault(s =>
            (show.TvdbId.Length > 0 && s.ProviderIds.TryGetValue("Tvdb", out var t) && t == show.TvdbId)
            || (show.ImdbId.Length > 0 && s.ProviderIds.TryGetValue("Imdb", out var i) && string.Equals(i, show.ImdbId, StringComparison.OrdinalIgnoreCase))
            || (s.ProviderIds.TryGetValue("TvMaze", out var m) && m == show.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (byId != null)
        {
            return byId;
        }

        var key = Key(show.Name);
        var byName = all.Where(s => Key(s.Name) == key).ToList();
        if (byName.Count == 1)
        {
            return byName[0];
        }

        // Several with the same name: prefer the one from the same year.
        return byName.FirstOrDefault(s => s.ProductionYear == show.Year) ?? byName.FirstOrDefault();
    }

    private static string Key(string name) => Regex.Replace(Regex.Replace(name.ToLowerInvariant(), @"\(\d{4}\)", string.Empty), "[^a-z0-9]", string.Empty);

    /// <summary>
    /// Works out how the series' season folders are named ("Season 01" or "Season 1"), so new ones match.
    /// </summary>
    private static string SeasonStyle(string seriesPath)
    {
        try
        {
            if (!string.IsNullOrEmpty(seriesPath) && Directory.Exists(seriesPath))
            {
                foreach (var dir in Directory.EnumerateDirectories(seriesPath).Select(Path.GetFileName))
                {
                    var m = Regex.Match(dir ?? string.Empty, @"^(Season|Series|S)\s?(\d+)$", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var digits = m.Groups[2].Value.Length >= 2 ? "00" : "0";
                        var space = dir!.Contains(' ', StringComparison.Ordinal) ? " " : string.Empty;
                        return m.Groups[1].Value + space + digits;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return "Season 00";
    }
}
