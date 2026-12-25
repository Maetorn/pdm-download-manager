using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PDM.Core.Engine;
using PDM.Core.Models;
using PDM.Core.Relay;
using PDM.Core.Security;

namespace PDM.Core.Video;

public sealed class VideoInfo
{
    public string Title { get; init; } = "";
    public double? Duration { get; init; }
    public List<int> Heights { get; init; } = new();
    public bool HasAudio { get; init; }
    public bool IsPlaylist { get; init; }
    public int PlaylistCount { get; init; }
    public string? Extractor { get; init; }
    /// <summary>Approximate size per height (best video of that height + best audio), when known.</summary>
    public Dictionary<int, long> ApproxSizes { get; init; } = new();
}

/// <summary>Runs yt-dlp for one video job. Arguments are passed as a list (no shell), config files are ignored.</summary>
public sealed partial class YtDlpRunner
{
    private readonly ToolManager _tools;
    private readonly string _url;
    private readonly string _folder;
    private readonly VideoOptions _options;
    private readonly string? _referrer;
    private long _downloaded;
    private long _total = -1;
    private long _base;          // bytes of earlier files in the same job (video + audio)
    private long _lastFileBytes;
    private double? _speed;

    public YtDlpRunner(ToolManager tools, string url, string folder, VideoOptions options, string? referrer)
    {
        _tools = tools;
        _url = url;
        _folder = folder;
        _options = options;
        _referrer = referrer;
    }

    public long Downloaded => DirectDownloaded ?? Interlocked.Read(ref _downloaded);
    public long TotalBytes => DirectTotal ?? Interlocked.Read(ref _total);
    /// <summary>yt-dlp's own speed figure; null while PDM's engine downloads (the manager measures it then).</summary>
    public double? ReportedSpeed => IsDirect ? null : _speed;
    public string? Stage { get; private set; }
    public string? OutputPath { get; private set; }
    /// <summary>Every file the job produced (a playlist gives several); the last one is <see cref="OutputPath"/>.</summary>
    public List<string> OutputPaths { get; } = new();
    public Action<string>? FileNameChanged { get; set; }

    /// <summary>Browser cookies for sites that need a login (Instagram, Facebook, …). Given to yt-dlp as a cookies.txt
    /// in the job's temp folder (under %LOCALAPPDATA%\PDM) only while it runs, then deleted.</summary>
    public List<CookieData>? BrowserCookies { get; set; }

    /// <summary>Speed limit for yt-dlp's own downloader, bytes/s (0 = none). PDM's engine uses Limiters instead.</summary>
    public long RateLimitBytes { get; set; }

    /// <summary>The browser's name for itself. Only sent when a stream found by the browser is fetched: some servers hand
    /// a stream only to the program that asked for it first. For pages yt-dlp chooses its own.</summary>
    public string? UserAgent { get; set; }

    /// <summary>The browser that can fetch what PDM's own connection cannot; null = own connection only.</summary>
    public RelayRoute? Route { get; init; }

    private RelayProxy? _proxy;
    /// <summary>What yt-dlp has to go through; null = PDM's own connection.</summary>
    private RelayProxy? ToolProxy => Route is { InUse: true } ? _proxy ??= new RelayProxy(Route) : null;

    /// <summary>The page did not work and this run takes the stream the browser found there (<see cref="VideoOptions.StreamUrl"/>).</summary>
    private bool _useStream;
    private string Source => _useStream ? _options.StreamUrl! : _url;

    /// <summary>yt-dlp's answer for this page, kept so that its own downloader does not read the page a second time.</summary>
    private string? _infoFile;

    private string CookieFile => Path.Combine(TempDir, "cookies.txt");

    /// <summary>Whether this attempt gives yt-dlp the browser cookies (see <see cref="CookiesFirst"/>).</summary>
    private bool _withCookies;

    /// <summary>
    /// Whether to try a site with the browser cookies first. Not on YouTube: signed-in requests make yt-dlp use
    /// player clients that need a JavaScript runtime, and without one every format is dropped ("Requested format
    /// is not available"). There the cookies are only used when the plain attempt fails (age limit, members only).
    /// </summary>
    public static bool CookiesFirst(string url) => !IsYouTube(url);

    /// <summary>The app's display language and English, e.g. "de,en".</summary>
    public static string DefaultSubtitleLangs()
    {
        var lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
        return lang is "en" or "iv" || lang.Length != 2 ? "en" : lang + ",en";
    }

    public static bool IsYouTube(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var h = u.Host.ToLowerInvariant();
        return h is "youtube.com" or "youtu.be" or "youtube-nocookie.com" or "www.youtube-nocookie.com" || h.EndsWith(".youtube.com", StringComparison.Ordinal);
    }

    private bool WriteCookieFile()
    {
        if (BrowserCookies is not { Count: > 0 } list) return false;
        File.WriteAllText(CookieFile, Cookies.ToNetscape(list, DateTimeOffset.UtcNow.AddDays(1)), new UTF8Encoding(false));
        return true;
    }

    private void DeleteCookieFile()
    {
        try { if (File.Exists(CookieFile)) File.Delete(CookieFile); } catch { }
    }

    /// <summary>Temp folder for .part files, so a job can be resumed or cleaned up.</summary>
    public static string TempDirFor(string url) =>
        Path.Combine(AppPaths.DataRoot, "vtemp", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16]);

    /// <summary>The download this runner works for; part of the temp folder name.</summary>
    public Guid JobId { get; init; }

    /// <summary>Temp folder of this job: two jobs never share .part files or resume state, even for the same video.</summary>
    private string TempDir => JobTempDir(_url, _options, JobId);

    /// <summary>Temp folder of a video job (parts, resume state); deleted when the job finishes or is removed.
    /// Keyed by the job's id, so the same video added twice (e.g. into two folders) gets two folders and removing one
    /// job cannot delete the other's progress.</summary>
    public static string JobTempDir(string url, VideoOptions o, Guid jobId) => TempDirFor(OptionsKey(url, o) + "|" + jobId.ToString("N"));

    /// <summary>
    /// Versions before 1.2.13 kept one id-less folder per video and options. The first job that starts takes it over by
    /// renaming it to its own folder (a rename is atomic: only one job can win), so progress is kept and no two jobs
    /// ever share it. Called before the job uses its folder.
    /// </summary>
    public static void AdoptLegacyTempDir(string url, VideoOptions o, Guid jobId)
    {
        var dir = JobTempDir(url, o, jobId);
        var legacy = LegacyJobTempDir(url, o);
        if (Directory.Exists(dir) || !Directory.Exists(legacy)) return;
        try { Directory.Move(legacy, dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Folder name used before job ids were part of it (same video + same options = same folder).</summary>
    public static string LegacyJobTempDir(string url, VideoOptions o) => TempDirFor(OptionsKey(url, o));

    private static string OptionsKey(string url, VideoOptions o) =>
        url + "|" + o.Format + "|" + o.AudioOnly + "|" + o.AudioFormat + "|" + o.Container + "|" + o.Playlist;

    /// <summary>yt-dlp appends the final path here (UTF-8). Unlike --print, --print-to-file keeps progress output on.</summary>
    private string ResultFile => Path.Combine(TempDir, "pdm-result.txt");

    /// <summary>" 1080p" for video (yt-dlp templates cannot contain parentheses here) so different qualities of one video get different files; nothing for audio.</summary>
    private string QualitySuffix => _options.AudioOnly ? "" : "%(height& {}p|)s";

    /// <summary>Where yt-dlp puts its finished files while the job runs (inside the job's temp folder).</summary>
    private string OutDir => Path.Combine(TempDir, "out");

    /// <summary>PDM names the file itself: the user typed a title, or a stream found by the browser has none.</summary>
    private bool OwnName => !_options.Playlist && !string.IsNullOrWhiteSpace(_options.Title) && (_options.OwnTitle || _useStream || FoundMedia.IsPlaylist(_url));

    /// <summary>In place of such a title. It can come from a web page and yt-dlp would expand %(…)s, $NAME and "~" in it,
    /// so it never gets into the template; <see cref="FinalName"/> puts it into the finished file's name.</summary>
    private const string NoTitle = "video";

    private string SingleTemplate => (OwnName ? NoTitle : "%(title).150B") + QualitySuffix + ".%(ext)s";

    /// <summary>The name PDM gives a file that yt-dlp called <paramref name="name"/>.</summary>
    private string FinalName(string name)
    {
        if (!OwnName || !name.StartsWith(NoTitle, StringComparison.Ordinal)) return name;
        var title = FileNames.FromTitle(_options.Title, NoTitle);
        var ext = Path.GetExtension(name);
        if (ext.Length > 1 && title.Length > ext.Length && title.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) title = title[..^ext.Length];
        if (title.Length > 150) title = title[..(char.IsHighSurrogate(title[149]) ? 149 : 150)].TrimEnd(' ', '.');
        var rest = name[NoTitle.Length..];
        return title + (_options.OwnTitle ? QualityPart().Replace(rest, "") : rest); // a typed name stays as it was typed
    }

    [GeneratedRegex(@"^ \d+p(?=\.)")]
    private static partial Regex QualityPart();

    public List<string> BuildArguments()
    {
        var a = new List<string>
        {
            "--ignore-config", "--no-colors", "--newline", "--no-mtime", "--windows-filenames",
            "--encoding", "utf-8",
            "--progress", "--progress-template", "download:PDMPROG %(progress.downloaded_bytes)s %(progress.total_bytes)s %(progress.total_bytes_estimate)s %(progress.speed)s",
            "--print-to-file", "after_move:%(filepath)s", ResultFile,
            "--paths", "temp:" + TempDir,
            // yt-dlp writes into the job's own folder; the finished files are moved into the target folder afterwards under a
            // name that is free there. (With the target folder as "home", yt-dlp saw another video's file of the same
            // title and quality as "already downloaded" and PDM took it as this job's result.)
            "--paths", "home:" + OutDir,
        };
        if (_tools.HasFfmpeg) { a.Add("--ffmpeg-location"); a.Add(_tools.Dir); }
        AddJsRuntime(a, _tools);
        AddRequestHeaders(a);
        if (_withCookies && BrowserCookies is { Count: > 0 }) { a.Add("--cookies"); a.Add(CookieFile); }
        if (RateLimitBytes > 0) { a.Add("--limit-rate"); a.Add(RateLimitBytes.ToString(CultureInfo.InvariantCulture)); }
        if (ParallelPieces > 1) { a.Add("--concurrent-fragments"); a.Add(ParallelPieces.ToString(CultureInfo.InvariantCulture)); }

        if (_options.Playlist)
        {
            a.Add("--yes-playlist");
            a.Add("-o"); a.Add("%(playlist_title).80B/%(playlist_index)03d - %(title).120B" + QualitySuffix + ".%(ext)s");
        }
        else
        {
            a.Add("--no-playlist");
            a.Add("-o"); a.Add(SingleTemplate);
        }

        if (_options.AudioOnly)
        {
            // AAC first: converting it to m4a needs no re-encode.
            a.Add("-f"); a.Add("ba[acodec^=mp4a]/ba/b");
            if (_tools.HasFfmpeg)
            {
                a.Add("-x");
                a.Add("--audio-format"); a.Add(_options.AudioFormat is "mp3" or "m4a" or "opus" ? _options.AudioFormat : "m4a");
            }
        }
        else
        {
            a.Add("-f"); a.Add(string.IsNullOrWhiteSpace(_options.Format) ? "bv*+ba/b" : _options.Format);
            if (_tools.HasFfmpeg && _options.Container is "mp4" or "mkv" or "webm")
            {
                a.Add("--merge-output-format"); a.Add(_options.Container);
            }
        }

        if (_options.Subtitles && _tools.HasFfmpeg)
        {
            a.Add("--write-subs");
            a.Add("--sub-langs"); a.Add(string.IsNullOrWhiteSpace(_options.SubtitleLangs) ? DefaultSubtitleLangs() : _options.SubtitleLangs);
            if (!_options.AudioOnly) a.Add("--embed-subs");
        }
        if (_infoFile != null)
        {
            // yt-dlp reads the page again by itself when these addresses do not work any more.
            a.Add("--load-info-json");
            a.Add(_infoFile);
            return a;
        }
        a.Add("--");
        a.Add(Source);
        return a;
    }

    /// <summary>HLS and DASH videos come in hundreds of small pieces; several are fetched at once, as PDM's own engine does
    /// with files. With a speed limit one at a time: yt-dlp applies the limit to every piece by itself.</summary>
    private int ParallelPieces => RateLimitBytes > 0 ? 1 : Math.Clamp(Engine?.Connections ?? 8, 1, Route is { InUse: true } ? RelayRoute.MaxConnections : 16);

    /// <summary>The page the request comes from; for a stream found by the browser also what the browser sent when the
    /// page's player asked for it, because some servers check that.</summary>
    private void AddRequestHeaders(IList<string> a)
    {
        var referrer = _useStream ? _url : _referrer;
        if (FileNames.IsHttpUrl(referrer, out var page)) { a.Add("--referer"); a.Add(referrer!); }
        var playlist = FoundMedia.IsPlaylist(Source);
        if (!_useStream && !playlist) return;
        if (playlist && page != null && referrer != Source) { a.Add("--add-headers"); a.Add("Origin:" + page.GetLeftPart(UriPartial.Authority)); }
        if (!string.IsNullOrWhiteSpace(UserAgent)) { a.Add("--user-agent"); a.Add(UserAgent!); }
    }

    /// <summary>
    /// yt-dlp format selector. For mp4 the result must play in Windows' own players: H.264 + AAC is preferred up to
    /// 1080p (sites only offer VP9/AV1 above that), and AV1 is avoided whenever anything else exists, because Windows
    /// needs an extra Store extension for AV1. mkv/webm just take the best streams.
    /// </summary>
    public static string FormatFor(int? maxHeight, string? container = "mp4")
    {
        var h = maxHeight is > 0 ? $"[height<={maxHeight}]" : "";
        if (container is "mkv" or "webm")
            return h.Length > 0 ? $"bv*{h}+ba/b{h}/bv*+ba/b" : "bv*+ba/b";
        const string h264 = "[vcodec^=avc]";
        const string aac = "[acodec^=mp4a]";
        const string notAv1 = "[vcodec!^=av01]";
        var parts = new List<string>();
        if (maxHeight is > 0 and <= 1080)
        {
            parts.Add($"bv*{h}{h264}+ba{aac}");
            parts.Add($"bv*{h}{h264}+ba");
        }
        parts.Add($"bv*{h}{notAv1}+ba{aac}");
        parts.Add($"bv*{h}{notAv1}+ba");
        parts.Add($"bv*{h}+ba");
        if (h.Length > 0) parts.Add($"b{h}");
        parts.Add("bv*+ba/b");
        return string.Join("/", parts);
    }

    public async Task<DownloadOutcome> RunAsync(CancellationToken ct)
    {
        try { return await (Route == null ? RunCoreAsync(ct) : RunWithRouteAsync(Route, ct)).ConfigureAwait(false); }
        finally
        {
            DeleteCookieFile();
            DropInfo();
            _proxy?.Dispose();
        }
    }

    /// <summary>Over PDM's own connection first; when the site does not serve that, everything once more through the browser.</summary>
    private async Task<DownloadOutcome> RunWithRouteAsync(RelayRoute route, CancellationToken ct)
    {
        try
        {
            await ChooseWayAsync(route, _url, ct).ConfigureAwait(false);
            var byBrowser = route.InUse;
            var outcome = await RunCoreAsync(ct).ConfigureAwait(false);
            if (byBrowser || !VideoErrors.BrowserMayHelp(outcome) || !await route.CanTakeOverAsync(ct).ConfigureAwait(false)) return Seen(outcome);

            Log.Info("Video: trying again through the browser");
            route.Use();
            StartOver();
            TryDelete(StreamMarker);
            var other = Seen(await RunCoreAsync(ct).ConfigureAwait(false));
            if (other.Completed || other.Cancelled || other.Error == DownloadErrorKind.Browser || Downloaded > 0) return other;
            route.GiveBack();
            return other.Error == DownloadErrorKind.Network ? outcome : other;
        }
        catch (BrowserGoneException) { return DownloadOutcome.Fail(DownloadErrorKind.Browser); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return DownloadOutcome.Stopped; }

        DownloadOutcome Seen(DownloadOutcome o) =>
            !o.Completed && !o.Cancelled && route.InUse && _proxy is { BrowserGone: true } ? DownloadOutcome.Fail(DownloadErrorKind.Browser) : o;
    }

    /// <summary>A site this PC cannot reach at all is left to the browser from the start: yt-dlp would wait for one time-out
    /// after the other before it gives up.</summary>
    private static async Task ChooseWayAsync(RelayRoute route, string url, CancellationToken ct)
    {
        route.Start();
        if (route.InUse) await route.WaitAsync(ct).ConfigureAwait(false);
        else if (route.MayTakeOver && !await HttpDownloader.IsReachableAsync(new Uri(url), ct).ConfigureAwait(false)
                 && await route.CanTakeOverAsync(ct).ConfigureAwait(false)) route.Use();
    }

    private async Task<DownloadOutcome> RunCoreAsync(CancellationToken ct)
    {
        if (!_tools.HasYtDlp) return DownloadOutcome.Fail(DownloadErrorKind.Unknown, 0, "ytdlp-missing");
        Directory.CreateDirectory(_folder);
        AdoptLegacyTempDir(_url, _options, JobId);
        Directory.CreateDirectory(TempDir);
        var hasCookies = WriteCookieFile();
        var stream = FileNames.IsHttpUrl(_options.StreamUrl, out _) ? _options.StreamUrl : null;
        _useStream = false;
        DownloadOutcome? page = null;
        if (stream == null || !File.Exists(StreamMarker)) // after a pause: do not ask a page again that did not work
        {
            _withCookies = hasCookies && CookiesFirst(_url);
            page = await RunAttemptAsync(ct).ConfigureAwait(false);
            // A page yt-dlp does not know stays unknown with a login; the found stream is the better next step then.
            if (hasCookies && VideoErrors.WorthAnotherTry(page) && !(stream != null && page.Detail == VideoErrors.Unsupported))
            {
                _withCookies = !_withCookies;
                Log.Info("Video: trying again " + (_withCookies ? "with" : "without") + " the browser cookies");
                StartOver();
                page = await RunAttemptAsync(ct).ConfigureAwait(false);
            }
            if (stream == null || !VideoErrors.WorthAnotherTry(page)) return page;
            Log.Info("Video: the page did not work, taking the stream the browser found on it");
            StartOver();
            try { File.WriteAllText(StreamMarker, ""); } catch { }
        }
        _useStream = true;
        _withCookies = hasCookies;
        var found = await RunAttemptAsync(ct).ConfigureAwait(false);
        if (VideoErrors.WorthAnotherTry(found)) TryDelete(StreamMarker); // its address may have expired: begin with the page next time
        // What the page said explains more than what a guessed stream says.
        return found.Completed || found.Cancelled || page == null || found.Error is DownloadErrorKind.Network or DownloadErrorKind.Browser or DownloadErrorKind.DiskFull or DownloadErrorKind.FileSystem ? found : page;
    }

    private string StreamMarker => Path.Combine(TempDir, "use-stream");

    private void StartOver()
    {
        ResetDirect();
        DropInfo();
        _base = _lastFileBytes = 0;
        Interlocked.Exchange(ref _downloaded, 0);
        Interlocked.Exchange(ref _total, 0);
    }

    private async Task<DownloadOutcome> RunAttemptAsync(CancellationToken ct)
    {
        // First choice: yt-dlp only finds the stream addresses, PDM's multi-connection engine downloads them and
        // FFmpeg joins them. Anything unexpected falls back to yt-dlp's own downloader below.
        if (Engine != null && !_options.AudioOnly && !_options.Playlist && !_options.Subtitles)
        {
            var direct = await TryDirectAsync(ct).ConfigureAwait(false);
            if (direct != null) return direct;
            ResetDirect();
            Log.Info("Video: using yt-dlp's own downloader");
        }

        try { File.Delete(ResultFile); } catch { }
        var started = DateTime.UtcNow;

        var psi = new ProcessStartInfo(_tools.YtDlpPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = _folder,
        };
        foreach (var arg in BuildArguments()) psi.ArgumentList.Add(arg);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        ApplyNetwork(psi, ToolProxy);

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var lastError = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) OnLine(e.Data); };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            OnLine(e.Data); // progress goes to stderr when yt-dlp is quiet
            if (e.Data.StartsWith("ERROR", StringComparison.Ordinal)) { lastError.Clear(); lastError.Append(e.Data); }
            else if (e.Data.StartsWith("WARNING", StringComparison.Ordinal) && lastError.Length == 0) { }
        };

        Stage = "start";
        proc.Start();
        using var job = ToolJob.Contain(proc, singleProcess: false); // yt-dlp starts FFmpeg/Deno itself; all end with PDM
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            return DownloadOutcome.Stopped;
        }

        if (proc.ExitCode == 0)
        {
            ReadResult(started);
            MoveToFolder();
        }
        if (proc.ExitCode == 0 && OutputPath != null)
        {
            try { Directory.Delete(TempDir, recursive: true); } catch { }
            if (_total <= 0 && File.Exists(OutputPath)) Interlocked.Exchange(ref _total, new FileInfo(OutputPath).Length);
            return DownloadOutcome.Done;
        }
        var err = lastError.ToString();
        if (err.Length == 0) return DownloadOutcome.Fail(DownloadErrorKind.Unknown, 0, $"yt-dlp exit {proc.ExitCode}");
        Log.Warn("yt-dlp: " + VideoErrors.ForLog(err));
        return VideoErrors.Read(err);
    }

    /// <summary>Final path from the result file; if yt-dlp wrote none, the newest new media file in the folder.</summary>
    private void ReadResult(DateTime startedUtc)
    {
        try
        {
            if (File.Exists(ResultFile))
            {
                foreach (var line in File.ReadAllLines(ResultFile, Encoding.UTF8))
                {
                    var path = line.Trim();
                    if (path.Length > 0 && File.Exists(path) && !OutputPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) OutputPaths.Add(path);
                }
                if (OutputPaths.Count > 0) OutputPath = OutputPaths[^1];
            }
            if (OutputPath == null && Directory.Exists(OutDir))
            {
                OutputPath = new DirectoryInfo(OutDir).EnumerateFiles("*", SearchOption.AllDirectories)
                    .Where(f => f.LastWriteTimeUtc >= startedUtc.AddSeconds(-5) && f.Extension is not (".part" or ".ytdl" or ".tmp") && !f.Name.Contains(".part-"))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault()?.FullName;
            }
        }
        catch (Exception ex) { Log.Warn("yt-dlp result: " + ex.GetType().Name); }
    }

    /// <summary>Moves what yt-dlp produced from the job folder into the target folder, never over an existing file
    /// (a name that is taken gets " (1)"), and points <see cref="OutputPath"/> / <see cref="OutputPaths"/> at the new places.</summary>
    private void MoveToFolder()
    {
        try
        {
            if (!Directory.Exists(OutDir)) return;
            var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(OutDir, "*", SearchOption.AllDirectories)
                         .Where(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                var relative = Path.GetRelativePath(OutDir, file); // inside OutDir by construction (it was enumerated there)
                var dir = Path.GetFullPath(Path.Combine(_folder, Path.GetDirectoryName(relative) ?? ""));
                Directory.CreateDirectory(dir);
                var target = Path.Combine(dir, FileNames.MakeUnique(dir, FinalName(Path.GetFileName(relative))));
                File.Move(file, target);
                moved[file] = target;
            }
            string Remap(string p) => moved.TryGetValue(p, out var t) ? t : p;
            var paths = OutputPaths.Select(Remap).ToList();
            OutputPaths.Clear();
            OutputPaths.AddRange(paths);
            if (OutputPath != null) OutputPath = Remap(OutputPath);
            if (OutputPath != null) FileNameChanged?.Invoke(Path.GetFileName(OutputPath));
        }
        catch (Exception ex)
        {
            Log.Warn("Moving the video into its folder failed: " + ex.GetType().Name);
            OutputPath = null; // reported as a failure rather than pointing at a file that is not there
        }
    }

    private void OnLine(string line)
    {
        if (line.StartsWith("PDMPROG ", StringComparison.Ordinal))
        {
            var p = line.Split(' ');
            if (p.Length < 5) return;
            var done = ParseLong(p[1]);
            var total = ParseLong(p[2]);
            if (total <= 0) total = ParseLong(p[3]);
            var speed = ParseDouble(p[4]);
            if (done < _lastFileBytes / 2 && _lastFileBytes > 0)
            {
                // A new file started (e.g. audio after video): keep earlier bytes in the total.
                _base += _lastFileBytes;
            }
            _lastFileBytes = Math.Max(0, done);
            Interlocked.Exchange(ref _downloaded, _base + Math.Max(0, done));
            if (total > 0) Interlocked.Exchange(ref _total, _base + total);
            _speed = speed > 0 ? speed : null;
            Stage = "download";
        }
        else if (line.StartsWith("[Merger]", StringComparison.Ordinal) || line.StartsWith("[VideoRemuxer]", StringComparison.Ordinal))
        {
            Stage = "merge";
            _speed = null;
        }
        else if (line.StartsWith("[ExtractAudio]", StringComparison.Ordinal) || line.StartsWith("[VideoConvertor]", StringComparison.Ordinal))
        {
            Stage = "convert";
            _speed = null;
        }
        else if (line.StartsWith("[download] Destination:", StringComparison.Ordinal))
        {
            var name = Path.GetFileName(line["[download] Destination:".Length..].Trim());
            // "Title 1080p.f137.mp4" is only the picture; the finished file has no format number in its name.
            if (!string.IsNullOrEmpty(name)) FileNameChanged?.Invoke(FinalName(FormatPart().Replace(name, "")));
        }
    }

    [GeneratedRegex(@"\.f[\w-]+(?=\.\w{2,5}$)")]
    private static partial Regex FormatPart();

    private static long ParseLong(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (long)d : -1;

    private static double ParseDouble(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : -1;

    /// <summary>Asks yt-dlp for the title and available qualities without downloading.
    /// Cookies are tried first or only after a failure, as for downloads (<see cref="CookiesFirst"/>).
    /// With a <paramref name="route"/> the browser answers what PDM's own connection cannot, as for downloads.
    /// Throws <see cref="VideoException"/> when yt-dlp says why it cannot.</summary>
    public static async Task<VideoInfo> GetInfoAsync(ToolManager tools, string url, bool playlist, CancellationToken ct, List<CookieData>? cookies = null, string? referrer = null,
        RelayRoute? route = null)
    {
        if (!tools.HasYtDlp) throw new InvalidOperationException("ytdlp-missing");
        if (route == null) return await GetInfoWayAsync(tools, url, playlist, cookies, referrer, null, ct).ConfigureAwait(false);
        try
        {
            await ChooseWayAsync(route, url, ct).ConfigureAwait(false);
            VideoException? own = null;
            if (!route.InUse)
            {
                try { return await GetInfoWayAsync(tools, url, playlist, cookies, referrer, null, ct).ConfigureAwait(false); }
                catch (VideoException ex) when (VideoErrors.BrowserMayHelp(ex.Outcome)) { own = ex; }
                if (!await route.CanTakeOverAsync(ct).ConfigureAwait(false)) throw own;
                route.Use();
            }
            using var proxy = new RelayProxy(route);
            try { return await GetInfoWayAsync(tools, url, playlist, cookies, referrer, proxy, ct).ConfigureAwait(false); }
            catch (VideoException ex)
            {
                if (proxy.BrowserGone) throw new BrowserGoneException();
                if (own == null) throw;
                route.GiveBack();
                throw ex.Outcome.Error == DownloadErrorKind.Network ? own : ex;
            }
        }
        catch (BrowserGoneException) { throw new VideoException(DownloadOutcome.Fail(DownloadErrorKind.Browser)); }
    }

    private static async Task<VideoInfo> GetInfoWayAsync(ToolManager tools, string url, bool playlist, List<CookieData>? cookies, string? referrer, RelayProxy? proxy, CancellationToken ct)
    {
        string? cookieFile = null;
        if (cookies is { Count: > 0 })
        {
            var dir = Path.Combine(AppPaths.DataRoot, "vtemp");
            Directory.CreateDirectory(dir);
            cookieFile = Path.Combine(dir, "info-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(cookieFile, Cookies.ToNetscape(cookies, DateTimeOffset.UtcNow.AddDays(1)), new UTF8Encoding(false));
        }
        try
        {
            var first = cookieFile != null && CookiesFirst(url) ? cookieFile : null;
            try
            {
                return await GetInfoCoreAsync(tools, url, playlist, first, referrer, proxy, ct).ConfigureAwait(false);
            }
            catch (VideoException ex) when (cookieFile != null && VideoErrors.WorthAnotherTry(ex.Outcome))
            {
                Log.Info("Video info: trying again " + (first == null ? "with" : "without") + " the browser cookies");
                return await GetInfoCoreAsync(tools, url, playlist, first == null ? cookieFile : null, referrer, proxy, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (cookieFile != null) try { File.Delete(cookieFile); } catch { }
        }
    }

    /// <summary>Deno for YouTube's JavaScript challenges (all formats, signed-in requests); yt-dlp runs it sandboxed.</summary>
    internal static void AddJsRuntime(IList<string> args, ToolManager tools)
    {
        if (!tools.HasDeno) return;
        args.Add("--js-runtimes");
        args.Add("deno:" + tools.DenoPath);
    }

    /// <summary>PDM's proxy setting for yt-dlp: the custom proxy through the environment (its login stays off the
    /// command line), or "--proxy ''" for a direct connection. Placed first, before the "--" that ends the options.
    /// With <paramref name="relay"/> everything goes through the browser instead, which checks the certificates.</summary>
    internal static void ApplyNetwork(ProcessStartInfo psi, RelayProxy? relay)
    {
        if (relay != null)
        {
            foreach (var (k, v) in relay.ToolEnvironment()) psi.Environment[k] = v;
            psi.ArgumentList.Insert(0, "--no-check-certificates");
            return;
        }
        foreach (var (k, v) in PDM.Core.Engine.NetConfig.ToolEnvironment()) psi.Environment[k] = v;
        if (PDM.Core.Engine.NetConfig.ToolProxyArgument() is { } proxy)
        {
            psi.ArgumentList.Insert(0, proxy);
            psi.ArgumentList.Insert(0, "--proxy");
        }
    }

    private static async Task<VideoInfo> GetInfoCoreAsync(ToolManager tools, string url, bool playlist, string? cookieFile, string? referrer, RelayProxy? proxy, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(tools.YtDlpPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "--ignore-config", "--no-colors", "-J", playlist ? "--flat-playlist" : "--no-playlist" })
            psi.ArgumentList.Add(a);
        AddJsRuntime(psi.ArgumentList, tools);
        if (FileNames.IsHttpUrl(referrer, out _)) { psi.ArgumentList.Add("--referer"); psi.ArgumentList.Add(referrer!); }
        if (cookieFile != null) { psi.ArgumentList.Add("--cookies"); psi.ArgumentList.Add(cookieFile); }
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(url);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        ApplyNetwork(psi, proxy);
        using var p = Process.Start(psi)!;
        using var job = ToolJob.Contain(p, singleProcess: false);
        var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = p.StandardError.ReadToEndAsync(ct);
        try
        {
            await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        }
        catch
        {
            try { p.Kill(true); } catch { }
            throw;
        }
        var json = await stdoutTask.ConfigureAwait(false);
        if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(json)) throw Failed(p.ExitCode, await stderrTask.ConfigureAwait(false));
        return ParseInfo(json);
    }

    /// <summary>The exception for a yt-dlp run that gave no answer: with its reason if it printed one.</summary>
    private static Exception Failed(int exitCode, string stderr)
    {
        var err = stderr.Split('\n').LastOrDefault(l => l.StartsWith("ERROR", StringComparison.Ordinal))?.Trim();
        if (err == null) return new InvalidOperationException("yt-dlp exit " + exitCode);
        Log.Warn("yt-dlp: " + VideoErrors.ForLog(err));
        return new VideoException(VideoErrors.Read(err));
    }

    public static VideoInfo ParseInfo(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 });
        var root = doc.RootElement;
        var title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        var isPlaylist = root.TryGetProperty("_type", out var ty) && ty.GetString() == "playlist";
        var count = isPlaylist && root.TryGetProperty("entries", out var en) && en.ValueKind == JsonValueKind.Array ? en.GetArrayLength() : 0;
        double? duration = root.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number ? du.GetDouble() : null;
        var heights = new SortedSet<int>();
        var sizes = new Dictionary<int, long>();
        long bestAudio = 0;
        var hasAudio = false;
        if (root.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in formats.EnumerateArray())
            {
                var vcodec = f.TryGetProperty("vcodec", out var vc) ? vc.GetString() : null;
                var acodec = f.TryGetProperty("acodec", out var ac) ? ac.GetString() : null;
                long size = 0;
                if (f.TryGetProperty("filesize", out var fs) && fs.ValueKind == JsonValueKind.Number) size = fs.GetInt64();
                else if (f.TryGetProperty("filesize_approx", out var fa) && fa.ValueKind == JsonValueKind.Number) size = (long)fa.GetDouble();
                if (acodec is not null and not "none") hasAudio = true;
                if (vcodec is null or "none")
                {
                    if (acodec is not null and not "none") bestAudio = Math.Max(bestAudio, size);
                    continue;
                }
                if (f.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number)
                {
                    var height = h.GetInt32();
                    if (height <= 0) continue;
                    heights.Add(height);
                    if (size > 0) sizes[height] = Math.Max(sizes.GetValueOrDefault(height), size);
                }
            }
        }
        foreach (var k in sizes.Keys.ToList()) sizes[k] += bestAudio;
        return new VideoInfo
        {
            Title = title,
            Duration = duration,
            Heights = heights.Reverse().ToList(),
            HasAudio = hasAudio,
            IsPlaylist = isPlaylist,
            PlaylistCount = count,
            Extractor = root.TryGetProperty("extractor_key", out var ek) ? ek.GetString() : null,
            ApproxSizes = sizes,
        };
    }
}
