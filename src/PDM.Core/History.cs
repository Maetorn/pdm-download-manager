using PDM.Core.Models;

namespace PDM.Core;

public sealed class HistoryEntry
{
    public string Url { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Folder { get; set; } = "";
    public long Size { get; set; }
    public DateTime CompletedAt { get; set; }
    public string? Referrer { get; set; }
    public DownloadKind Kind { get; set; }
    /// <summary>Video choices, so "download again" asks for the same quality.</summary>
    public VideoOptions? Video { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string FullPath => Path.Combine(Folder, FileName);
}

public sealed class DayStat
{
    public long Bytes { get; set; }
    public int Files { get; set; }
}

public sealed class HistoryData
{
    /// <summary>Newest first.</summary>
    public List<HistoryEntry> Entries { get; set; } = new();
    public long TotalBytes { get; set; }
    public int TotalFiles { get; set; }
    /// <summary>"yyyy-MM-dd" → that day's finished downloads.</summary>
    public Dictionary<string, DayStat> Days { get; set; } = new();
}

/// <summary>
/// Finished downloads, kept even after they are removed from the list, plus totals per day.
/// Loaded on first use and written in the background: a finished download never makes the window wait for the disk.
/// </summary>
public sealed class History
{
    public const int MaxEntries = 5000;
    public const int MaxDays = 400;

    /// <summary>Held while the file is read, too.</summary>
    private readonly object _lock = new();
    private HistoryData? _data;

    /// <summary>For the rest; taken only for a moment.</summary>
    private readonly object _gate = new();
    private readonly List<HistoryEntry> _new = [];
    private bool _saving;
    private bool _dirty;

    public static string FilePath => Path.Combine(AppPaths.DataDir, "history.json");

    /// <summary>With everything that was recorded so far. Caller holds _lock.</summary>
    private HistoryData Data
    {
        get
        {
            _data ??= Store.LoadHistory() ?? new HistoryData();
            lock (_gate)
            {
                foreach (var entry in _new) Add(_data, entry);
                _new.Clear();
            }
            return _data;
        }
    }

    public void Record(DownloadItem item)
    {
        var entry = new HistoryEntry
        {
            Url = item.Url,
            FileName = item.FileName,
            Folder = item.Folder,
            Size = item.TotalBytes > 0 ? item.TotalBytes : item.DownloadedBytes,
            CompletedAt = item.CompletedAt ?? DateTime.Now,
            Referrer = item.Referrer,
            Kind = item.Kind,
            Video = item.Video,
        };
        lock (_gate) _new.Add(entry);
        SaveSoon();
    }

    private static void Add(HistoryData d, HistoryEntry entry)
    {
        d.Entries.Insert(0, entry);
        if (d.Entries.Count > MaxEntries) d.Entries.RemoveRange(MaxEntries, d.Entries.Count - MaxEntries);
        d.TotalBytes += Math.Max(0, entry.Size);
        d.TotalFiles++;
        var key = entry.CompletedAt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (!d.Days.TryGetValue(key, out var day)) d.Days[key] = day = new DayStat();
        day.Bytes += Math.Max(0, entry.Size);
        day.Files++;
        if (d.Days.Count > MaxDays)
            foreach (var old in d.Days.Keys.Order(StringComparer.Ordinal).Take(d.Days.Count - MaxDays).ToList()) d.Days.Remove(old);
    }

    /// <summary>A copy for the UI.</summary>
    public HistoryData Snapshot()
    {
        lock (_lock)
        {
            var d = Data;
            return new HistoryData
            {
                Entries = d.Entries.ToList(),
                TotalBytes = d.TotalBytes,
                TotalFiles = d.TotalFiles,
                Days = d.Days.ToDictionary(kv => kv.Key, kv => new DayStat { Bytes = kv.Value.Bytes, Files = kv.Value.Files }),
            };
        }
    }

    /// <summary>Forgets the file list and/or the totals.</summary>
    public void Clear(bool entries, bool stats)
    {
        lock (_lock)
        {
            if (entries) Data.Entries.Clear();
            if (stats)
            {
                Data.TotalBytes = 0;
                Data.TotalFiles = 0;
                Data.Days.Clear();
            }
        }
        SaveSoon();
    }

    public void Remove(IEnumerable<HistoryEntry> entries)
    {
        var set = entries.Select(e => (e.Url, e.CompletedAt, e.FileName)).ToHashSet();
        lock (_lock) Data.Entries.RemoveAll(e => set.Contains((e.Url, e.CompletedAt, e.FileName)));
        SaveSoon();
    }

    /// <summary>Writes now (app exit, tests).</summary>
    public void Flush()
    {
        HistoryData copy;
        lock (_lock)
        {
            lock (_gate)
            {
                if (!_dirty) return;
                _dirty = false;
            }
            copy = Snapshot();
        }
        try { Store.SaveHistory(copy); } catch (Exception ex) { Log.Error("Saving history failed", ex); }
    }

    private void SaveSoon()
    {
        lock (_gate)
        {
            _dirty = true;
            if (_saving) return;
            _saving = true;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(2000).ConfigureAwait(false); // several downloads finishing together → one write
            lock (_gate) _saving = false;
            Flush();
        });
    }
}
