using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PDM.Core.Models;

namespace PDM.Core;

/// <summary>JSON files with atomic replace and a .bak copy, so a crash mid-write never loses the list.</summary>
public static class Store
{
    /// <summary>One per file: who saves the settings does not wait until a long list is on a busy disk.</summary>
    private static readonly ConcurrentDictionary<string, object> Gates = new();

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

    /// <summary>May take long when the disk is busy: not for the UI thread.</summary>
    public static void SaveDownloads(List<DownloadItem> items) => Save(DownloadsPath, items, PdmJson.Default.ListDownloadItem);

    public static HistoryData? LoadHistory() => Load(History.FilePath, PdmJson.Default.HistoryData);

    public static void SaveHistory(HistoryData data) => Save(History.FilePath, data, PdmJson.Default.HistoryData);

    private static T? Load<T>(string path, JsonTypeInfo<T> info) where T : class
    {
        foreach (var p in new[] { path, path + ".bak" })
            for (var attempt = 0; File.Exists(p); attempt++)
            {
                try
                {
                    using var fs = File.OpenRead(p);
                    if (JsonSerializer.Deserialize(fs, info) is { } value) return value;
                    break;
                }
                // In use, by a virus scanner for example: a second's patience, the copy only knows what was there before.
                catch (IOException) when (attempt < 10) { Thread.Sleep(100); }
                catch (Exception ex)
                {
                    Log.Warn($"Could not read {Path.GetFileName(p)}: {ex.GetType().Name}");
                    break;
                }
            }
        return null;
    }

    private static void Save<T>(string path, T value, JsonTypeInfo<T> info)
    {
        lock (Gates.GetOrAdd(path, _ => new()))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                JsonSerializer.Serialize(fs, value, info); // piece by piece: 10,000 downloads would be several megabytes at once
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
/// Writes the download list or the settings in the background. The owner thread only makes a copy; one worker turns it into JSON
/// and puts it on the disk, and requests that arrive while it is writing are combined into one write of the newest state.
/// </summary>
/// <param name="what">For the log.</param>
public sealed class BackgroundSaver<T>(string what, Action<T> write) where T : class
{
    private readonly object _gate = new();
    private T? _waiting;
    private TaskCompletionSource<bool>? _waitingDone;
    private bool _writing;

    /// <summary>The returned task completes when this state, or a newer one, is on the disk (false: it could not be written).</summary>
    /// <param name="copy">Nobody changes it any more.</param>
    public Task<bool> Save(T copy)
    {
        lock (_gate)
        {
            _waiting = copy;
            _waitingDone ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_writing)
            {
                _writing = true;
                _ = Task.Run(WriteWaiting);
            }
            return _waitingDone.Task;
        }
    }

    private void WriteWaiting()
    {
        while (true)
        {
            T state;
            TaskCompletionSource<bool> done;
            lock (_gate)
            {
                if (_waiting == null)
                {
                    _writing = false;
                    return;
                }
                (state, done) = (_waiting, _waitingDone!);
                (_waiting, _waitingDone) = (null, null);
            }
            done.SetResult(Write(state));
        }
    }

    /// <summary>A virus scanner or a backup may hold the file for a moment: PDM tries again for about two seconds.</summary>
    private bool Write(T state)
    {
        int[] waits = [100, 400, 1500];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                write(state);
                return true;
            }
            catch (Exception ex) when (attempt < waits.Length && !DiskSpace.IsDiskFull(ex)) { Thread.Sleep(waits[attempt]); }
            catch (Exception ex)
            {
                Log.Error($"Saving the {what} failed", ex);
                return false;
            }
        }
    }
}
