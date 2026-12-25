using System.Text.Json;

namespace PDM.Tests;

/// <summary>
/// Stands in for yt-dlp in the tests: a copy of this test program under yt-dlp's name. It answers by address, in the words
/// of the real one, and writes down how it was called. (Real sites cannot be used in automatic tests.)
/// </summary>
internal static class FakeYtDlp
{
    public static bool IsThisProcess => Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "yt-dlp";

    /// <summary>One run: what it was asked for and all its arguments.</summary>
    public sealed record Call(bool Cookies, bool Json, string[] Args)
    {
        /// <summary>"C" or "N" (with or without cookies), "J" or "D" (formats only, or download).</summary>
        public override string ToString() => (Cookies ? "C " : "N ") + (Json ? "J" : "D");
        public string? After(string option) => Array.IndexOf(Args, option) is >= 0 and var i && i + 1 < Args.Length ? Args[i + 1] : null;
    }

    public static string Install(string dir)
    {
        Directory.CreateDirectory(dir);
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "PDM.*").Where(f => Path.GetExtension(f) is ".dll" or ".json"))
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);
        // The starter looks for PDM.Tests.dll next to itself, whatever it is called.
        File.Copy(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "PDM.Tests.exe" : "PDM.Tests"), Path.Combine(dir, "yt-dlp.exe"), overwrite: true);
        return dir;
    }

    public static List<Call> Calls(string dir)
    {
        var log = LogFile(dir);
        if (!File.Exists(log)) return [];
        var calls = File.ReadAllLines(log).Select(l => JsonSerializer.Deserialize<string[]>(l)!).Select(a => new Call(a.Contains("--cookies"), a.Contains("-J"), a)).ToList();
        File.Delete(log);
        return calls;
    }

    private static string LogFile(string dir) => Path.Combine(dir, "calls.log");

    /// <summary>These pages are really asked for, over the way PDM gave this process; what goes wrong is told as yt-dlp does.</summary>
    private static string? Fetch(string url, bool checkCertificate)
    {
        using var handler = new HttpClientHandler();
        if (!checkCertificate) handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        if (Environment.GetEnvironmentVariable("HTTPS_PROXY") is { Length: > 0 } proxy && new Uri(proxy) is { UserInfo.Length: > 0 } address)
            handler.Proxy = new System.Net.WebProxy(address.GetLeftPart(UriPartial.Authority).Replace(address.UserInfo + "@", "")) { Credentials = new System.Net.NetworkCredential(address.UserInfo.Split(':')[0], address.UserInfo.Split(':')[1]) };
        else handler.UseProxy = false;
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        try
        {
            using var answer = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).Result;
            return answer.IsSuccessStatusCode ? null : $"[generic] Unable to download webpage: HTTP Error {(int)answer.StatusCode}: {answer.ReasonPhrase} (caused by <HTTPError {(int)answer.StatusCode}: {answer.ReasonPhrase}>)";
        }
        catch (AggregateException ex) { return $"[generic] Unable to download webpage: {ex.InnerException!.Message} (caused by TransportError('{ex.InnerException.Message}'))"; }
    }

    public static int Run(string[] args)
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath)!;
        File.AppendAllText(LogFile(dir), JsonSerializer.Serialize(args) + "\n");
        var call = new Call(args.Contains("--cookies"), args.Contains("-J"), args);
        var url = args[^1];
        if (call.After("--load-info-json") is { } info)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(info));
            url = doc.RootElement.GetProperty("webpage_url").GetString()!;
        }

        string? error = null;
        if (url.Contains("youtube.com"))
        {
            if (url.Contains("v=age")) error = call.Cookies ? null : "[youtube] age: Sign in to confirm your age. This video may be inappropriate for some users.";
            else if (call.Cookies) error = "[youtube] abc: Requested format is not available. Use --list-formats for a list of available formats";
        }
        else if (url.Contains("instagram.com") && !call.Cookies) error = "[Instagram] abc: Requested content is not available, rate-limit reached or login required";
        else if (url.Contains("down.example")) error = "[generic] Unable to download webpage: [WinError 10061] No connection could be made because the target machine actively refused it (caused by TransportError('[WinError 10061] …'))";
        else if (url.Contains("geo.example") || url.Contains("needs=country")) error = "[site] 1: This video is not available from your location due to geo restriction";
        else if (url.Contains("unknown.example")) error = "Unsupported URL: " + url;
        else if (url.Contains("needs=login")) error = "[site] 1: Sign in to watch this video";
        else if (url.Contains(".test/") || url.Contains("mode=vpn")) error = Fetch(url, checkCertificate: !args.Contains("--no-check-certificates"));
        if (error != null)
        {
            Console.Error.WriteLine("ERROR: " + error);
            return 1;
        }

        var ownName = call.After("-o")?.StartsWith("video", StringComparison.Ordinal) == true;
        if (call.Json)
        {
            var direct = url.StartsWith("http://127.0.0.1", StringComparison.Ordinal) || url.StartsWith("http://blocked.test", StringComparison.Ordinal);
            Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["_type"] = "video", ["title"] = "video", ["duration"] = 5, ["extractor_key"] = "X", ["webpage_url"] = url, ["height"] = 720,
                ["filename"] = ownName ? "video 720p.mp4" : "video.mp4", ["url"] = url, ["ext"] = "mp4", ["format_id"] = "1",
                ["protocol"] = direct ? "http" : "m3u8_native", ["vcodec"] = "avc1", ["acodec"] = "mp4a",
                ["formats"] = new[] { new Dictionary<string, object?> { ["format_id"] = "1", ["vcodec"] = "avc1", ["acodec"] = "mp4a", ["height"] = 720 } },
            }));
            return 0;
        }
        var home = args.First(a => a.StartsWith("home:", StringComparison.Ordinal))[5..];
        Directory.CreateDirectory(home);
        var file = Path.Combine(home, ownName ? "video 720p.mp4" : "video.mp4");
        Console.WriteLine("[download] Destination: " + Path.ChangeExtension(file, ".f1.mp4"));
        Console.WriteLine("PDMPROG 500 1000 NA 1000.0");
        File.WriteAllBytes(file, new byte[1000]);
        File.AppendAllText(args[Array.IndexOf(args, "--print-to-file") + 2], file + "\n");
        return 0;
    }
}
