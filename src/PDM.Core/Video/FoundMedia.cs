using PDM.Core.Ipc;
using PDM.Core.Security;

namespace PDM.Core.Video;

/// <summary>The media files and streams the browser loaded on a page (collected by the extension).</summary>
public static class FoundMedia
{
    /// <summary>HLS (.m3u8) or DASH (.mpd): a list of small pieces, not a file; yt-dlp fetches and joins them.</summary>
    public static bool IsPlaylist(string url, string? mime = null)
    {
        var ext = Path.GetExtension(FileNames.FromUrl(url) ?? "").ToLowerInvariant();
        mime = (mime ?? "").ToLowerInvariant();
        return ext is ".m3u8" or ".mpd" || mime.Contains("mpegurl", StringComparison.Ordinal) || mime.Contains("dash+xml", StringComparison.Ordinal);
    }

    /// <summary>
    /// The stream to take when yt-dlp cannot read the page itself: the file of the video that was clicked; else the first
    /// playlist (players load the one that lists all qualities first). Null when nothing clearly belongs to this
    /// video, for example in a feed, where the browser has loaded the streams of its neighbours too.
    /// </summary>
    public static string? StreamFor(VideoMessage v)
    {
        if (v.Media.FirstOrDefault(m => m.Clicked) is { } clicked) return clicked.Url;
        return v.FromFeed ? null : v.Media.FirstOrDefault(m => IsPlaylist(m.Url, m.Mime))?.Url;
    }
}
