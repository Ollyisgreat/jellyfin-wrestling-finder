using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TvShowFinder.Services;

/// <summary>
/// Decides whether a video (or a file inside an Internet Archive upload) is a particular episode:
/// right show, right episode (S01E03 / 1x03 / "Season 1 Episode 3" / a "Season 1" folder with "03.mp4" / the episode title),
/// and about the right length.
/// </summary>
public static class EpisodeMatcher
{
    private static readonly HashSet<string> Stop = new() { "the", "a", "an", "and", "of", "in", "on", "to", "for", "part" };

    private static readonly string[] BadWords =
    {
        "trailer", "clip", "clips", "scene", "scenes", "review", "reaction", "recap", "behind the scenes", "opening", "intro",
        "theme song", "theme tune", "promo", "blooper", "bloopers", "commentary", "interview", "making of", "featurette", "shorts", "#shorts"
    };

    /// <summary>
    /// Scores a result and decides whether it's the episode.
    /// </summary>
    /// <param name="r">Result (Title, DurationSeconds already set).</param>
    /// <param name="showName">Show name.</param>
    /// <param name="ep">Episode.</param>
    /// <param name="singleSeason">True if the show has only one season (then "Episode 3" alone is enough).</param>
    /// <param name="minPercent">Minimum length as a percentage of the episode's running time.</param>
    /// <param name="filePath">For Internet Archive: the file's path inside the upload (folders can say the season).</param>
    public static void Rate(VideoResult r, string showName, EpisodeInfo ep, bool singleSeason, int minPercent, string? filePath = null)
    {
        var text = Normalise(r.Title + " " + (filePath ?? string.Empty));
        var textWords = Words(text).ToHashSet();

        var se = SeasonEpisodeIn(text, ep.Season, ep.Number)
                 || (filePath != null && SeasonEpisodeInPath(filePath, ep.Season, ep.Number, singleSeason));
        var otherEpisode = !se && OtherEpisodeIn(text, ep.Season, ep.Number);
        var titleMatch = TitleIn(text, textWords, ep.Title, showName);
        var showMatch = Words(showName).All(textWords.Contains);
        var bad = BadWords.FirstOrDefault(w => Regex.IsMatch(text, @"(^|\s)" + Regex.Escape(w) + @"(\s|$)"));

        var minutes = r.DurationSeconds / 60.0;
        var runtime = ep.Runtime;
        var minMinutes = runtime > 0 ? runtime * minPercent / 100.0 : 10;
        var maxMinutes = runtime > 0 ? (runtime * 3) + 20 : double.MaxValue;
        var tooShort = r.DurationSeconds > 0 && minutes < minMinutes;
        var tooLong = r.DurationSeconds > 0 && minutes > maxMinutes;

        var score = (se ? 50 : 0) + (titleMatch ? 40 : 0) + (showMatch ? 20 : -40) - (otherEpisode ? 60 : 0) - (bad != null ? 30 : 0)
                    + (!tooShort && !tooLong && r.DurationSeconds > 0 ? 10 : 0) + (Math.Min(r.Height, 1080) / 60);
        r.Score = score;
        r.Viable = showMatch && (se || titleMatch) && !otherEpisode && bad == null && !tooShort && !tooLong;

        var notes = new List<string>();
        if (se)
        {
            notes.Add("episode number matches");
        }

        if (titleMatch)
        {
            notes.Add("title matches");
        }

        if (!se && !titleMatch)
        {
            notes.Add(otherEpisode ? "a different episode" : "doesn't say which episode");
        }

        if (!showMatch)
        {
            notes.Add("doesn't mention the show");
        }

        if (bad != null)
        {
            notes.Add($"says \"{bad}\"");
        }

        if (tooShort)
        {
            notes.Add($"only {Math.Round(minutes)} min");
        }

        if (tooLong)
        {
            notes.Add($"{Math.Round(minutes)} min, probably several episodes");
        }

        if (r.DurationSeconds <= 0)
        {
            notes.Add("length unknown");
        }

        r.Note = string.Join(", ", notes);
    }

    /// <summary>
    /// Lower-case, with dots, underscores, dashes and brackets turned into spaces.
    /// </summary>
    /// <param name="s">Text.</param>
    /// <returns>Normalised text.</returns>
    public static string Normalise(string s) =>
        Regex.Replace(Regex.Replace(s.ToLowerInvariant(), @"[._\-()\[\],|:/]", " "), @"\s+", " ").Trim();

    /// <summary>
    /// Meaningful words (no "the", "a", "of"…), apostrophes removed.
    /// </summary>
    /// <param name="s">Text.</param>
    /// <returns>Words.</returns>
    public static IEnumerable<string> Words(string s) =>
        Regex.Matches(s.ToLowerInvariant().Replace("'", string.Empty, StringComparison.Ordinal).Replace("’", string.Empty, StringComparison.Ordinal), "[a-z0-9]+")
            .Select(m => m.Value)
            .Where(w => !Stop.Contains(w));

    private static bool SeasonEpisodeIn(string t, int s, int e) =>
        Regex.IsMatch(t, $@"\bs0*{s} ?e0*{e}\b")
        || Regex.IsMatch(t, $@"\b0*{s}x0*{e}\b")
        || Regex.IsMatch(t, $@"\b(season|series) 0*{s}\D{{0,6}}(episode|ep) 0*{e}\b");

    private static bool SeasonEpisodeInPath(string path, int s, int e, bool singleSeason)
    {
        var parts = path.ToLowerInvariant().Split('/');
        var file = Normalise(parts[^1]);
        var dirs = string.Join(' ', parts[..^1].Select(Normalise));
        var seasonContext = singleSeason
                            || Regex.IsMatch(dirs, $@"\b(season|series|s) ?0*{s}\b")
                            || Regex.IsMatch(file, $@"\b(season|series) ?0*{s}\b");
        return seasonContext && (Regex.IsMatch(file, $@"\b(e|ep|episode) ?0*{e}\b") || Regex.IsMatch(file, $@"^0*{e}\b"));
    }

    private static bool OtherEpisodeIn(string t, int s, int e)
    {
        foreach (Match m in Regex.Matches(t, @"\bs(\d{1,2}) ?e(\d{1,3})\b|\b(\d{1,2})x(\d{1,3})\b"))
        {
            var ms = int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            var me = int.Parse(m.Groups[2].Success ? m.Groups[2].Value : m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (ms != s || me != e)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TitleIn(string text, HashSet<string> textWords, string title, string showName)
    {
        if (string.IsNullOrWhiteSpace(title) || Regex.IsMatch(title, @"^\s*(episode|ep|part|chapter)\s*\d+\s*$", RegexOptions.IgnoreCase))
        {
            return false; // "Episode 3" says nothing
        }

        var showWords = Words(showName).ToHashSet();
        var titleWords = Words(title).Where(w => w.Length >= 3 || w.All(char.IsDigit)).ToList();
        var distinctive = titleWords.Where(w => !showWords.Contains(w)).ToList();
        if (distinctive.Count > 0)
        {
            titleWords = distinctive;
        }

        if (titleWords.Count == 0)
        {
            return false;
        }

        if (titleWords.Count == 1)
        {
            // One-word titles must appear as the whole title phrase ("The Germans"), not just the word.
            return text.Contains(Normalise(title), StringComparison.Ordinal);
        }

        var hits = titleWords.Count(textWords.Contains);
        return hits >= Math.Ceiling(titleWords.Count * 0.7);
    }
}
