using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PDM.Core;

internal static class NativeFile
{
    private const uint FSCTL_SET_SPARSE = 0x000900C4;

    /// <summary>
    /// Marks the file sparse so writing near the end of a large preallocated file does not make NTFS
    /// zero-fill everything before it (which would stall the first far-away segment for a long time).
    /// False when the drive cannot do that (exFAT, FAT32). Set back once the file is complete.
    /// </summary>
    public static bool TrySetSparse(SafeFileHandle handle, bool sparse)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var buf = new byte[] { sparse ? (byte)1 : (byte)0 };
            return DeviceIoControl(handle, FSCTL_SET_SPARSE, buf, 1, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Forces the file to the disk. An error means that something written earlier may be lost, also when a later call succeeds.</summary>
    /// <exception cref="IOException">It did not get there.</exception>
    public static void Flush(SafeFileHandle handle)
    {
        // The engine is Windows-only; the managed flush keeps it testable elsewhere.
        if (!OperatingSystem.IsWindows()) { RandomAccess.FlushToDisk(handle); return; }
        if (FlushFileBuffers(handle)) return;
        var error = Marshal.GetLastPInvokeError();
        if (error is 1 or 50) return; // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED: some network and RAM drives know no such thing
        throw new IOException(Marshal.GetPInvokeErrorMessage(error), unchecked((int)0x80070000) | error);
    }

    /// <summary>How long it is worth waiting for a file: a minute when another program has it open, a moment when Windows says no (it may just
    /// be on its way to be deleted, but most of the time PDM is not allowed to write there), not at all after other errors.</summary>
    public static TimeSpan Patience(Exception ex) => TimeSpan.FromSeconds(!OperatingSystem.IsWindows() ? 0 : (ex, ex.HResult & 0xFFFF) switch
    {
        (IOException, 0x20 or 0x21) => 60, // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        (UnauthorizedAccessException, _) => 2,
        _ => 0,
    });

    public static bool IsDiskFull(Exception ex) =>
        ex is IOException io && ((io.HResult & 0xFFFF) is 0x70 or 0x27); // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, byte[] lpInBuffer, int nInBufferSize,
        IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);
}
