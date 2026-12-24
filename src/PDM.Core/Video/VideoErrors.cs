using System.Text.RegularExpressions;
using PDM.Core.Engine;
using PDM.Core.Security;

namespace PDM.Core.Video;

/// <summary>
/// Why yt-dlp could not fetch a video, read from its "ERROR: …" line. PDM can then say it in the user's language, and it
/// knows whether another try (with or without the browser's cookies, or with the stream the browser found) can help.
/// </summary>
public static partial class VideoErrors
{
    /// <summary>Not shown in this country.</summary>
    public const string Geo = "video:geo";
    /// <summary>The site wants a signed-in (or older, or paying) user.</summary>
    public const string Login = "video:login";
    /// <summary>yt-dlp finds no video on the page.</summary>
    public const string Unsupported = "video:unsupported";
    /// <summary>Removed or never there.</summary>
    public const string Gone = "video:gone";
    /// <summary>HTTP 403: the site does not want to serve this program.</summary>
    public const string Refused = "video:refused";
    private const string Drm = "unknown:drm";

    public static DownloadOutcome Read(string error)
    {
        static DownloadOutcome Video(string code) => DownloadOutcome.Fail(DownloadErrorKind.Video, 0, code);
        if (NetworkPattern().IsMatch(error)) return DownloadOutcome.Fail(DownloadErrorKind.Network, 0, Clean(error));
        if (GeoPattern().IsMatch(error)) return Video(Geo);
        if (error.Contains("DRM", StringComparison.OrdinalIgnoreCase)) return Video(Drm);
        // "Requested format is not available. Use --list-formats …" looks like several of the others but is none of them.
        if (error.Contains("Requested format", StringComparison.OrdinalIgnoreCase)) return Video("unknown:" + Clean(error));
        if (LoginPattern().IsMatch(error)) return Video(Login);
        if (HttpPattern().Match(error) is { Success: true } http)
        {
            var status = int.Parse(http.Groups[1].Value);
            return status switch
            {
                401 => Video(Login),
                403 => Video(Refused),
                404 or 410 => Video(Gone),
                451 => Video(Geo),
                _ => DownloadOutcome.Fail(DownloadErrorKind.HttpStatus, status),
            };
        }
        if (UnsupportedPattern().IsMatch(error)) return Video(Unsupported);
        if (GonePattern().IsMatch(error)) return Video(Gone);
        return Video("unknown:" + Clean(error));
    }

    /// <summary>Another way to ask may work: the site answered, but not with the video. Not when it cannot be reached at
    /// all (the next try would only wait for the same time-outs), is blocked for this country or protected.</summary>
    public static bool WorthAnotherTry(DownloadOutcome o) =>
        !o.Completed && !o.Cancelled && (o.Error == DownloadErrorKind.HttpStatus || o.Error == DownloadErrorKind.Video && o.Detail is not (Geo or Drm));

    /// <summary>The site cannot be reached from this PC or does not serve its address: through the browser, with its VPN, it
    /// may work.</summary>
    public static bool BrowserMayHelp(DownloadOutcome o) =>
        !o.Completed && !o.Cancelled && (o.Error == DownloadErrorKind.Network || o.Error == DownloadErrorKind.Video && o.Detail is Geo or Refused or Gone);

    /// <summary>yt-dlp's message without its prefix, the request to report a bug and the Python class names.</summary>
    public static string Clean(string error)
    {
        var s = error.Trim();
        if (s.StartsWith("ERROR:", StringComparison.Ordinal)) s = s[6..].TrimStart();
        s = BugReport().Replace(s, "");
        s = CausedBy().Replace(s, "");
        return s.Length > 300 ? s[..300] + "…" : s;
    }

    /// <summary>For the log: the whole reason, addresses without their query (it can hold login data).</summary>
    public static string ForLog(string error)
    {
        var s = FileNames.RedactUrlsIn(BugReport().Replace(error.Trim(), ""));
        return s.Length > 600 ? s[..600] + "…" : s;
    }

    // yt-dlp names its network errors in "(caused by TransportError(…))"; while downloading only the system's own text is
    // there, which Windows translates, so its error numbers count (WinError 10054 = connection reset, 11001 = no such host).
    [GeneratedRegex(@"\b(Transport|SSL|CertificateVerify|Proxy)Error\b|IncompleteRead|timed out|getaddrinfo|\[SSL:|CERTIFICATE_VERIFY_FAILED|handshake|UNEXPECTED_EOF" +
        @"|(WinError|Errno) (100(5[0-4]|6[0-5])|1100[1-4])\b|Connection (was )?(reset|refused|aborted)|Remote end closed|Name or service not known|name resolution|Network is unreachable|No route to host",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NetworkPattern();

    [GeneratedRegex(@"(not |un)available (in|from|for) (your|this) (country|region|location)|geo.?(restrict|block)|(blocked|restricted|allowed) (it )?(in|from) (your|this) (country|region|location)" +
        @"|video available in your country|unavailable in your|is available in [\w ,]{2,60} only",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GeoPattern();

    [GeneratedRegex(@"\bsign in\b|\blog.?in\b|logged in|registered users|--cookies|--username|members.only|join this channel|private video|video is private|subscri(be|ber|ption)|confirm your age|age.restrict|your account",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginPattern();

    [GeneratedRegex(@"HTTP Error (\d{3})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpPattern();

    [GeneratedRegex(@"Unsupported URL|No video formats found|\bno (downloadable |playable )?(video|media)s?\b|Unable to extract|no longer supported",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnsupportedPattern();

    [GeneratedRegex(@"\bunavailable\b|(has been|was|been) (removed|deleted|taken down)|no longer (available|exists)|(does not|doesn't) exist|not found|\bexpired\b|not available",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GonePattern();

    [GeneratedRegex(@"[;.]?\s*please report this issue on\b.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex BugReport();

    [GeneratedRegex(@"\s*\(caused by .*$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex CausedBy();
}

/// <summary>yt-dlp could not read a page; <see cref="Outcome"/> says why.</summary>
public sealed class VideoException(DownloadOutcome outcome) : Exception(outcome.ErrorCode)
{
    public DownloadOutcome Outcome { get; } = outcome;
}
