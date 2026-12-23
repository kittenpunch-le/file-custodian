using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace FileCustodian;

/// <summary>
/// Determines whether an item can actually be sent to the Recycle Bin.
/// Some drives (network/USB) have no Recycle Bin at all, and every drive's
/// bin has a maximum size — items bigger than that cannot be recycled.
/// File Custodian never deletes permanently, so anything that can't be recycled
/// is flagged and skipped instead.
///
/// How it works:
///  - SHQueryRecycleBin tells us whether the drive has a Recycle Bin at all
///    (its i64Size/i64NumItems fields are current usage, not capacity).
///  - The bin's capacity comes from the per-volume registry settings under
///    BitBucket\Volume\{guid} (MaxSize in MB, or MaxPercent of the drive;
///    NukeOnDelete means items would be deleted permanently).
/// </summary>
public static class RecycleBin
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;      // bytes currently in the bin
        public long i64NumItems;  // items currently in the bin
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQUERYRBINFO info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindFirstVolumeW(StringBuilder volumeName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool FindNextVolumeW(IntPtr handle, StringBuilder volumeName, int bufferLength);

    [DllImport("kernel32.dll")]
    private static extern bool FindVolumeClose(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetVolumePathNamesForVolumeNameW(
        string volumeName, StringBuilder pathNames, int bufferLength, out int returnLength);

    private static readonly Dictionary<string, (bool Exists, long MaxBytes)> Cache = new();

    /// <summary>
    /// True when the item is recyclable. Items of unknown size (a folder whose
    /// size hasn't been computed yet) are allowed through optimistically — the
    /// shell still makes the final call at delete time.
    /// </summary>
    public static bool CanSend(FileItem item)
    {
        long size = item.IsDirectory ? item.FolderSizeBytes ?? -1 : item.SizeBytes;
        return size < 0 || CanSend(item.FullPath, size);
    }

    public static bool CanSend(string path, long size) =>
        DriveSupports(path, out long max) && size <= max;

    /// <summary>Bytes currently sitting in the Recycle Bins of all drives.</summary>
    public static long CurrentBytes()
    {
        long total = 0;
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
                if (drive.IsReady && SHQueryRecycleBin(drive.Name, ref info) == 0) total += info.i64Size;
            }
            catch { /* drive vanished */ }
        }
        return total;
    }

    private static bool DriveSupports(string path, out long maxBytes)
    {
        var root = Path.GetPathRoot(path) ?? "";
        lock (Cache)
        {
            if (!Cache.TryGetValue(root, out var entry))
            {
                entry = Query(root);
                Cache[root] = entry;
            }
            maxBytes = entry.MaxBytes;
            return entry.Exists;
        }
    }

    private static (bool Exists, long MaxBytes) Query(string root)
    {
        try
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            if (SHQueryRecycleBin(root, ref info) != 0)
                return (false, 0); // the drive has no Recycle Bin

            long total = 0;
            try { total = new DriveInfo(root).TotalSize; } catch { /* keep 0 */ }

            long max = CapacityFromRegistry(root, total);
            return (max > 0, max);
        }
        catch
        {
            return (true, long.MaxValue); // can't tell — let the shell decide
        }
    }

    /// <summary>
    /// The drive's Recycle Bin capacity in bytes, or 0 when the bin can't be
    /// used (NukeOnDelete). Falls back to ~10% of the drive, the Windows
    /// default, when no per-volume setting exists.
    /// </summary>
    private static long CapacityFromRegistry(string root, long driveTotal)
    {
        long fallback = driveTotal > 0 ? driveTotal / 10 : long.MaxValue;
        var guid = FindVolumeGuid(root);
        if (guid is null) return fallback;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + guid);
            if (key is null) return fallback;

            if (key.GetValue("NukeOnDelete") is int nuke && nuke != 0)
                return 0; // items would be deleted permanently — no Recycle Bin

            if (key.GetValue("MaxSize") is int maxMb && maxMb > 0)
                return (long)maxMb * 1024 * 1024;

            if (key.GetValue("MaxPercent") is int pct && pct > 0)
                return driveTotal > 0 ? driveTotal * pct / 100 : long.MaxValue;

            return fallback;
        }
        catch
        {
            return long.MaxValue;
        }
    }

    /// <summary>Maps a drive root ("C:\") to its volume GUID ("{...}").</summary>
    private static string? FindVolumeGuid(string root)
    {
        var name = new StringBuilder(260);
        IntPtr handle = FindFirstVolumeW(name, name.Capacity);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return null;
        try
        {
            while (true)
            {
                if (MountsRoot(handle, name.ToString(), root))
                    return ExtractGuid(name.ToString());

                var next = new StringBuilder(260);
                if (!FindNextVolumeW(handle, next, next.Capacity)) return null;
                name.Clear();
                name.Append(next);
            }
        }
        finally
        {
            FindVolumeClose(handle);
        }
    }

    private static bool MountsRoot(IntPtr handle, string volumeName, string root)
    {
        var paths = new StringBuilder(1024);
        if (!GetVolumePathNamesForVolumeNameW(volumeName, paths, paths.Capacity, out _))
            return false;

        // Multi-sz buffer: each mount point NUL-terminated, list ends with a second NUL.
        foreach (var part in paths.ToString().Split('\0'))
            if (part.Length > 0 && string.Equals(part, root, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static string? ExtractGuid(string volumeName)
    {
        // "\\?\Volume{xxxxxxxx-xxxx-...}\" → "{xxxxxxxx-xxxx-...}"
        int start = volumeName.IndexOf('{');
        int end = volumeName.IndexOf('}');
        return start >= 0 && end > start ? volumeName.Substring(start, end - start + 1) : null;
    }
}