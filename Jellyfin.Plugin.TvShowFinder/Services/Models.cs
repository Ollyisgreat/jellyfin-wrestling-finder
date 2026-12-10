using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TvShowFinder.Services;

/// <summary>
/// A TV show from TVmaze.
/// </summary>
public class ShowInfo
{
    /// <summary>Gets or sets the TVmaze id.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the name, e.g. "Fawlty Towers".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the year it started (0 if unknown).</summary>
    public int Year { get; set; }

    /// <summary>Gets or sets the year it ended (0 if still running or unknown).</summary>
    public int EndYear { get; set; }

    /// <summary>Gets or sets the network or channel.</summary>
    public string Network { get; set; } = string.Empty;

    /// <summary>Gets or sets the country.</summary>
    public string Country { get; set; } = string.Empty;

    /// <summary>Gets or sets a short summary.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>Gets or sets the poster URL.</summary>
    public string Image { get; set; } = string.Empty;

    /// <summary>Gets or sets the normal episode length in minutes (0 if unknown).</summary>
    public int Runtime { get; set; }

    /// <summary>Gets or sets the TheTVDB id, if known.</summary>
    public string TvdbId { get; set; } = string.Empty;

    /// <summary>Gets or sets the IMDb id, if known.</summary>
    public string ImdbId { get; set; } = string.Empty;

    /// <summary>Gets or sets the TVmaze page.</summary>
    public string Url { get; set; } = string.Empty;
}

/// <summary>
/// One episode from TVmaze.
/// </summary>
public class EpisodeInfo
{
    /// <summary>Gets or sets the season number (0 = specials).</summary>
    public int Season { get; set; }

    /// <summary>Gets or sets the episode number within the season.</summary>
    public int Number { get; set; }

    /// <summary>Gets or sets the episode title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the air date, yyyy-MM-dd (empty if unknown).</summary>
    public string AirDate { get; set; } = string.Empty;

    /// <summary>Gets or sets the running time in minutes (0 if unknown).</summary>
    public int Runtime { get; set; }

    /// <summary>Gets or sets a value indicating whether this episode is already in the Jellyfin library.</summary>
    public bool InLibrary { get; set; }

    /// <summary>Gets the code, e.g. "S01E03".</summary>
    public string Code => $"S{Season:00}E{Number:00}";
}

/// <summary>
/// A show with its episodes, and what the Jellyfin library already has.
/// </summary>
public class ShowDetails
{
    /// <summary>Gets or sets the show.</summary>
    public ShowInfo Show { get; set; } = new();

    /// <summary>Gets or sets the episodes, in order.</summary>
    public List<EpisodeInfo> Episodes { get; set; } = new();

    /// <summary>Gets or sets the matching series in the library, if any.</summary>
    public LibrarySeries? Library { get; set; }
}

/// <summary>
/// A series that's already in the Jellyfin library.
/// </summary>
public class LibrarySeries
{
    /// <summary>Gets or sets the series name in Jellyfin.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the series folder.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets or sets how many episode files it has.</summary>
    public int EpisodeCount { get; set; }

    /// <summary>Gets or sets how its season folders are named, e.g. "Season 01" or "Season 1" ("Season 01" if unknown).</summary>
    public string SeasonFolderStyle { get; set; } = "Season 00";
}

/// <summary>
/// A video that might be the episode.
/// </summary>
public class VideoResult
{
    /// <summary>Gets or sets the source name.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the title (for Internet Archive: the upload's title and the file name).</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the direct link.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the uploader or collection.</summary>
    public string Uploader { get; set; } = string.Empty;

    /// <summary>Gets or sets the thumbnail URL.</summary>
    public string Thumbnail { get; set; } = string.Empty;

    /// <summary>Gets or sets the length in seconds (0 if unknown).</summary>
    public double DurationSeconds { get; set; }

    /// <summary>Gets or sets the video height (0 if unknown).</summary>
    public int Height { get; set; }

    /// <summary>Gets or sets the match score; higher is better.</summary>
    public int Score { get; set; }

    /// <summary>Gets or sets a value indicating whether it looks like the right, complete episode.</summary>
    public bool Viable { get; set; }

    /// <summary>Gets or sets why it matched or not.</summary>
    public string Note { get; set; } = string.Empty;
}

/// <summary>
/// Request body for starting a download.
/// </summary>
public class DownloadRequest
{
    /// <summary>Gets or sets the video URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the TVmaze show id (used to find another copy if the link is dead).</summary>
    public int ShowId { get; set; }

    /// <summary>Gets or sets the show name used for the folder and file, e.g. "Fawlty Towers".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the season number.</summary>
    public int Season { get; set; }

    /// <summary>Gets or sets the episode number.</summary>
    public int Episode { get; set; }

    /// <summary>Gets or sets the library folder (ignored when <see cref="SeriesPath"/> is set).</summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary>Gets or sets the subfolder inside the library folder (empty = none).</summary>
    public string Subfolder { get; set; } = string.Empty;

    /// <summary>Gets or sets the existing series folder to save into, if the show is already in the library.</summary>
    public string SeriesPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the season folder style, e.g. "Season 01".</summary>
    public string SeasonFolderStyle { get; set; } = "Season 00";
}

/// <summary>
/// A download job.
/// </summary>
public class DownloadJob
{
    /// <summary>Gets or sets the job id.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Gets or sets what's being downloaded, e.g. "Fawlty Towers - S01E01".</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the request (for retrying).</summary>
    public DownloadRequest Request { get; set; } = new();

    /// <summary>Gets or sets the source URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets Queued, Downloading, Completed or Failed.</summary>
    public string Status { get; set; } = "Queued";

    /// <summary>Gets or sets progress 0–100.</summary>
    public double Progress { get; set; }

    /// <summary>Gets or sets the last message.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets the output folder.</summary>
    public string OutputFolder { get; set; } = string.Empty;

    /// <summary>Gets or sets the file name without extension.</summary>
    public string BaseName { get; set; } = string.Empty;

    /// <summary>Gets or sets where it's saved, for display.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>Gets or sets when it started.</summary>
    public DateTime Started { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A folder belonging to a Jellyfin library.
/// </summary>
public class LibraryFolder
{
    /// <summary>Gets or sets the library name.</summary>
    public string Library { get; set; } = string.Empty;

    /// <summary>Gets or sets the folder path.</summary>
    public string Path { get; set; } = string.Empty;
}

/// <summary>
/// Request to search many episodes at once.
/// </summary>
public class BatchSearchRequest
{
    /// <summary>Gets or sets the TVmaze show id.</summary>
    public int ShowId { get; set; }

    /// <summary>Gets or sets "season", "series" or "missing".</summary>
    public string Mode { get; set; } = "season";

    /// <summary>Gets or sets the season (for "season").</summary>
    public int Season { get; set; }

    /// <summary>Gets or sets a value indicating whether specials (season 0) are included in "series" and "missing".</summary>
    public bool IncludeSpecials { get; set; }
}

/// <summary>
/// A running or finished search for many episodes.
/// </summary>
public class BatchSearch
{
    private int _done;

    /// <summary>Gets or sets the id.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Gets or sets the show name.</summary>
    public string Show { get; set; } = string.Empty;

    /// <summary>Gets or sets what's being searched, e.g. "Season 2" or "Missing episodes".</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Gets or sets Searching, Done or Stopped.</summary>
    public string Status { get; set; } = "Searching";

    /// <summary>Gets or sets the number of episodes.</summary>
    public int Total { get; set; }

    /// <summary>Gets the number searched so far.</summary>
    public int Done => _done;

    /// <summary>Gets or sets when it started.</summary>
    public DateTime Started { get; set; } = DateTime.UtcNow;

    /// <summary>Gets or sets the episodes.</summary>
    public List<BatchEpisode> Episodes { get; set; } = new();

    /// <summary>Counts one more episode as searched.</summary>
    public void MarkDone() => System.Threading.Interlocked.Increment(ref _done);
}

/// <summary>
/// One episode in a batch search.
/// </summary>
public class BatchEpisode
{
    /// <summary>Gets or sets the episode.</summary>
    public EpisodeInfo Episode { get; set; } = new();

    /// <summary>Gets or sets Waiting, Searching, Found, Not found, Error or Stopped.</summary>
    public string Status { get; set; } = "Waiting";

    /// <summary>Gets or sets an error message.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets the candidates, best first.</summary>
    public List<VideoResult> Results { get; set; } = new();

    /// <summary>Gets or sets the index of the best match, or -1.</summary>
    public int Best { get; set; } = -1;
}
