using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PDM.Core;

/// <summary>
/// Keeps the rest of the PC responsive while PDM downloads: a lower CPU priority for PDM and the tools it starts, low
/// memory priority (when RAM runs short Windows takes PDM's pages first, and the cached copy of a downloaded file before
/// the pages of other programs) and low disk priority for the files being written.
/// </summary>
/// <remarks>
/// Windows' own "background mode" (PROCESS_MODE_BACKGROUND_BEGIN) looks like the tool for this and was used in 1.2.23. It
/// is not used any more because it also limits the whole process to about 32 MB of RAM, which PDM's window does not fit
/// in: pages are then taken away and fetched back all the time. The test "Gentle mode" measures both.
/// </remarks>
public static class GentleMode
{
    private static volatile bool _on;

    public static bool IsOn => _on;

    /// <summary>Switches the whole process. Returns false when Windows refused the CPU priority.</summary>
    public static bool Set(bool on)
    {
        if (!OperatingSystem.IsWindows())
        {
            _on = on;
            return true;
        }
        try
        {
            // Tools started from now on (yt-dlp, FFmpeg) inherit the below-normal priority.
            if (!SetPriorityClass(GetCurrentProcess(), on ? BelowNormalPriorityClass : NormalPriorityClass)) return false;
            var memory = on ? MemoryPriorityLow : MemoryPriorityNormal;
            SetProcessInformation(GetCurrentProcess(), ProcessMemoryPriority, ref memory, sizeof(uint));
            _on = on;
            return true;
        }
        catch { return false; }
    }

    /// <summary>Low disk priority for one open file while gentle mode is on: other programs' reads and writes go first.</summary>
    public static void ApplyTo(SafeFileHandle file)
    {
        if (!_on || !OperatingSystem.IsWindows()) return;
        try
        {
            long hint = IoPriorityHintLow; // the structure is one 4-byte value, but 8 bytes long and aligned to 8
            SetFileInformationByHandle(file, FileIoPriorityHintInfo, ref hint, sizeof(long));
        }
        catch { }
    }

    /// <summary>
    /// Runs disk work (forcing a partial file to the disk) at the lowest disk priority of the calling thread. Only for
    /// synchronous work: the thread must be the same at the end.
    /// </summary>
    public static void RunInBackground(Action work)
    {
        var lowered = false;
        if (_on && OperatingSystem.IsWindows())
        {
            try { lowered = SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin); } catch { }
        }
        try { work(); }
        finally
        {
            if (lowered) SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundEnd);
        }
    }

    private const uint NormalPriorityClass = 0x20, BelowNormalPriorityClass = 0x4000;
    private const int ThreadModeBackgroundBegin = 0x10000, ThreadModeBackgroundEnd = 0x20000;
    private const int ProcessMemoryPriority = 0;
    private const uint MemoryPriorityLow = 2, MemoryPriorityNormal = 5;
    private const int FileIoPriorityHintInfo = 12;
    private const long IoPriorityHintLow = 1;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref uint info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref long info, uint size);
}
