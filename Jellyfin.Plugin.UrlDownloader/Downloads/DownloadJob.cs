using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;

namespace Jellyfin.Plugin.UrlDownloader.Downloads;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DownloadStatus
{
    Queued,
    Downloading,
    Completed,
    Failed,
    Cancelled
}

public class DownloadJob
{
    private const int MaxLogLines = 40;
    private readonly LinkedList<string> _log = new();

    public Guid Id { get; } = Guid.NewGuid();

    public required string Url { get; init; }

    public required string Library { get; init; }

    public required string Folder { get; init; }

    /// <summary>
    /// Gets the file name (without extension) to save as, or null to use the video's title.
    /// </summary>
    public string? FileName { get; init; }

    public DateTime CreatedUtc { get; } = DateTime.UtcNow;

    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;

    public double? Percent { get; set; }

    public string? Speed { get; set; }

    public string? Eta { get; set; }

    public List<string> Files { get; } = new();

    public string? Error { get; set; }

    public string[] Log
    {
        get
        {
            lock (_log)
            {
                return [.. _log];
            }
        }
    }

    [JsonIgnore]
    public CancellationTokenSource Cancellation { get; } = new();

    public void AppendLog(string line)
    {
        lock (_log)
        {
            _log.AddLast(line);
            while (_log.Count > MaxLogLines)
            {
                _log.RemoveFirst();
            }
        }
    }
}
