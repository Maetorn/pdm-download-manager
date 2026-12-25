using System.Text;

namespace PDM.Core;

/// <summary>
/// Minimal file logger. Callers must never pass cookies, headers or full URLs (use FileNames.Redact);
/// as a second line of defence, lines are scrubbed for obvious secrets before they are written.
/// Lines are written in the background: a busy disk or a virus scanner must not hold up the window.
/// </summary>
public static class Log
{
    private const int MostWaiting = 1_000_000;

    /// <summary>For the lines that wait; taken only for a moment.</summary>
    private static readonly object Gate = new();
    /// <summary>Held while the file is written, so that lines keep their order.</summary>
    private static readonly object FileGate = new();
    private static readonly StringBuilder Waiting = new();
    private static bool _writing;
    private static string? _dir;

    public static void Init(string directory)
    {
        if (_dir == null) AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
        _dir = directory;
        try
        {
            Directory.CreateDirectory(directory);
            foreach (var f in Directory.GetFiles(directory, "pdm-*.log"))
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-7)) File.Delete(f);
        }
        catch { }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex.GetType().Name}: {Scrub(ex.Message)}");

    private static void Write(string level, string message)
    {
        if (_dir == null) return;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {Scrub(message)}{Environment.NewLine}";
        lock (Gate)
        {
            if (Waiting.Length > MostWaiting) return; // the disk does not take them
            Waiting.Append(line);
            if (_writing) return;
            _writing = true;
        }
        ThreadPool.UnsafeQueueUserWorkItem(static _ =>
        {
            while (true)
            {
                Flush();
                lock (Gate)
                {
                    if (Waiting.Length > 0) continue;
                    _writing = false;
                    return;
                }
            }
        }, null);
    }

    /// <summary>Returns when everything logged so far is in the file (or could not be written): before PDM ends.</summary>
    public static void Flush()
    {
        lock (FileGate)
        {
            string text;
            lock (Gate)
            {
                text = Waiting.ToString();
                Waiting.Clear();
            }
            if (_dir == null || text.Length == 0) return;
            for (var attempt = 0; attempt < 20; attempt++)
                try
                {
                    File.AppendAllText(Path.Combine(_dir, $"pdm-{DateTime.Now:yyyyMMdd}.log"), text, Encoding.UTF8);
                    return;
                }
                catch (DirectoryNotFoundException) { return; } // PDM has just been uninstalled
                catch (IOException) { Thread.Sleep(50); } // setup, another PDM or a virus scanner has it open
                catch { return; }
        }
    }

    private static string Scrub(string s)
    {
        foreach (var key in new[] { "cookie", "authorization", "token=", "sig=", "signature=", "key=", "password" })
        {
            var i = s.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (i >= 0) s = s[..i] + key + "[redacted]";
        }
        return s.Replace('\r', ' ').Replace('\n', ' ');
    }
}
