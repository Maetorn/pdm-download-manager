using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PDM.Core.Models;

namespace PDM.Core;

/// <summary>JSON files with atomic replace and a .bak copy, so a crash mid-write never loses the list.</summary>
public static class Store
{
    private static readonly object Gate = new();

    public static string SettingsPath => Path.Combine(AppPaths.DataDir, "settings.json");
    public static string DownloadsPath => Path.Combine(AppPaths.DataDir, "downloads.json");

    public static AppSettings LoadSettings()
    {
        var s = Load(SettingsPath, PdmJson.Default.AppSettings) ?? new AppSettings();
        s.Normalize();
        return s;
    }

    public static void SaveSettings(AppSettings settings) => Save(SettingsPath, settings, PdmJson.Default.AppSettings);

    public static List<DownloadItem> LoadDownloads() => Load(DownloadsPath, PdmJson.Default.ListDownloadItem) ?? new List<DownloadItem>();

    public static void SaveDownloads(List<DownloadItem> items) => WriteDownloads(SerializeDownloads(items));

    /// <summary>The list as JSON. Fast, in memory only: may run on the UI thread.</summary>
    public static byte[] SerializeDownloads(List<DownloadItem> items) => JsonSerializer.SerializeToUtf8Bytes(items, PdmJson.Default.ListDownloadItem);

    /// <summary>Puts the list on the disk. May take long when the disk is busy: not for the UI thread.</summary>
    public static void WriteDownloads(byte[] json) => Write(DownloadsPath, json);

    public static HistoryData? LoadHistory() => Load(History.FilePath, PdmJson.Default.HistoryData);

    public static void SaveHistory(HistoryData data) => Save(History.FilePath, data, PdmJson.Default.HistoryData);

    private static T? Load<T>(string path, JsonTypeInfo<T> info) where T : class
    {
        foreach (var p in new[] { path, path + ".bak" })
        {
            try
            {
                if (!File.Exists(p)) continue;
                using var fs = File.OpenRead(p);
                var value = JsonSerializer.Deserialize(fs, info);
                if (value != null) return value;
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not read {Path.GetFileName(p)}: {ex.GetType().Name}");
            }
        }
        return null;
    }

    private static void Save<T>(string path, T value, JsonTypeInfo<T> info) => Write(path, JsonSerializer.SerializeToUtf8Bytes(value, info));

    private static void Write(string path, byte[] json)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
            {
                fs.Write(json);
                fs.Flush(true);
            }
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true); return; }
                catch (IOException) { }
            }
            File.Move(tmp, path, overwrite: true);
        }
    }
}

/// <summary>
/// Writes the download list in the background. The owner thread only turns the list into JSON; one worker puts it on
/// the disk, and requests that arrive while it is writing are combined into one write of the newest state.
/// </summary>
public sealed class ListSaver
{
    private readonly object _gate = new();
    private byte[]? _waiting;
    private TaskCompletionSource<bool>? _waitingDone;
    private Task<bool> _last = Task.FromResult(true);
    private bool _writing;

    /// <summary>Completes when everything asked for so far is on the disk (false: it could not be written).</summary>
    public Task<bool> WhenSaved { get { lock (_gate) return _last; } }

    /// <summary>The returned task completes when this state, or a newer one, is on the disk.</summary>
    public Task<bool> Save(byte[] json)
    {
        lock (_gate)
        {
            _waiting = json;
            _waitingDone ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _last = _waitingDone.Task;
            if (!_writing)
            {
                _writing = true;
                _ = Task.Run(WriteWaiting);
            }
            return _last;
        }
    }

    private void WriteWaiting()
    {
        while (true)
        {
            byte[] json;
            TaskCompletionSource<bool> done;
            lock (_gate)
            {
                if (_waiting == null)
                {
                    _writing = false;
                    return;
                }
                (json, done) = (_waiting, _waitingDone!);
                (_waiting, _waitingDone) = (null, null);
            }
            var ok = true;
            try { Store.WriteDownloads(json); }
            catch (Exception ex)
            {
                ok = false;
                Log.Error("Saving list failed", ex);
            }
            done.SetResult(ok);
        }
    }
}
