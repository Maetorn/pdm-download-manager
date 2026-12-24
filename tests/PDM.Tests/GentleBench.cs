using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using PDM.Core;
using PDM.Core.Engine;

namespace PDM.Tests;

/// <summary>
/// Measures what "keep the PC responsive" costs and gives. A child process (this same program) downloads a large file
/// with the real engine while it keeps using a block of memory the size of PDM's window, once per mode. Windows only.
/// </summary>
internal static class GentleBench
{
    public const string ChildArgument = "--gentle-child";
    private const int WindowMemoryMB = 120;

    public sealed record Result(double Seconds, double CpuSeconds, long PageFaults, long WorkingSetMB, double WorstTouchMs)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"{Seconds:0.0} s, CPU {CpuSeconds:0.00} s, {PageFaults} page faults, RAM in use {WorkingSetMB} MB, slowest pass over the window's memory {WorstTouchMs:0} ms");

        public string Serialize() => string.Join(';', new[] { Seconds, CpuSeconds, PageFaults, WorkingSetMB, WorstTouchMs }.Select(v => v.ToString(CultureInfo.InvariantCulture)));

        public static Result Parse(string line)
        {
            var p = line.Split(';').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
            return new Result(p[0], p[1], (long)p[2], (long)p[3], p[4]);
        }
    }

    public static async Task<Result> MeasureAsync(string mode, string url, string folder)
    {
        var exe = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(typeof(GentleBench).Assembly.Location);
        foreach (var a in new[] { ChildArgument, mode, url, folder }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = await p.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromMinutes(2));
        await p.WaitForExitAsync();
        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("RESULT ", StringComparison.Ordinal))
            ?? throw new Exception($"no result from the {mode} run (exit {p.ExitCode}): {output}");
        return Result.Parse(line["RESULT ".Length..]);
    }

    /// <summary>The child: applies the mode, downloads, touches its "window memory" ten times a second, prints one line.</summary>
    public static async Task<int> RunChildAsync(string[] args)
    {
        var (mode, url, folder) = (args[1], args[2], args[3]);
        switch (mode)
        {
            case "background": SetPriorityClass(GetCurrentProcess(), 0x00100000); break; // PROCESS_MODE_BACKGROUND_BEGIN (1.2.23)
            case "gentle": GentleMode.Set(true); break;
        }
        var window = new byte[WindowMemoryMB * 1024 * 1024];
        double worst = 0;
        void Touch()
        {
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < window.Length; i += 4096) window[i]++;
            worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds);
        }
        Touch();
        worst = 0; // the first pass brings the memory in and is always slow
        using var stop = new CancellationTokenSource();
        long lowest = long.MaxValue;
        var ui = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                Touch();
                using (var me = Process.GetCurrentProcess()) lowest = Math.Min(lowest, me.WorkingSet64);
                await Task.Delay(100);
            }
        });

        var before = Counters();
        var clock = Stopwatch.StartNew();
        var file = Path.Combine(folder, "gentle-" + mode + ".bin");
        var job = new DownloadJob { Url = new Uri(url), TempPath = file };
        var outcome = await new HttpDownloader(job, new EngineOptions()).RunAsync(CancellationToken.None);
        clock.Stop();
        var after = Counters();
        stop.Cancel();
        await ui;
        try { File.Delete(file); } catch { }
        if (!outcome.Completed) { Console.WriteLine("failed: " + outcome); return 1; }
        Console.WriteLine("RESULT " + new Result(clock.Elapsed.TotalSeconds, (after.Cpu - before.Cpu).TotalSeconds, after.Faults - before.Faults, lowest / (1024 * 1024), worst).Serialize());
        return 0;
    }

    private static (TimeSpan Cpu, long Faults) Counters()
    {
        using var me = Process.GetCurrentProcess();
        long faults = 0;
        if (OperatingSystem.IsWindows())
        {
            var m = new ProcessMemoryCounters { Size = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
            if (K32GetProcessMemoryInfo(GetCurrentProcess(), ref m, m.Size)) faults = m.PageFaultCount;
        }
        return (me.TotalProcessorTime, faults);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);
}
