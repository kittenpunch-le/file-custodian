using System.IO;
using System.Security.Principal;
using System.Text;

namespace FileCustodian;

/// <summary>One item in the Recycle Bin.</summary>
/// <param name="OriginalPath">Where it was deleted from.</param>
/// <param name="DeletedAt">When, in UTC.</param>
/// <param name="InfoPath">The bin's $I… metadata file.</param>
/// <param name="ContentPath">The bin's $R… file or folder holding the content.</param>
public sealed record BinEntry(string OriginalPath, long Bytes, DateTime DeletedAt, string InfoPath, string ContentPath);

/// <summary>Why an item could or couldn't be put back.</summary>
public enum RestoreResult { Restored, NotInBin, OriginalExists, Failed }

/// <summary>
/// Reads the Recycle Bin's own files and puts items back. Each deleted item is a
/// pair in <c>X:\$Recycle.Bin\{user SID}</c>: $Ixxxxxx (size, date, original
/// path) and $Rxxxxxx (the content). The shell's "Restore" verb is localised
/// and can't be matched reliably, so this moves $R back and removes $I.
/// </summary>
public static class RecycleBinStore
{
    /// <summary>How far a logged deletion may be from the bin's own timestamp.</summary>
    private static readonly TimeSpan MatchTolerance = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The current user's bin on one drive ("C:\"), or null when that bin can't
    /// be read — which must not be mistaken for an empty one.
    /// </summary>
    public static List<BinEntry>? Read(string driveRoot)
    {
        try
        {
            if (!new DriveInfo(driveRoot).IsReady) return null;
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User?.Value is not { } sid) return null;
            var folder = Path.Combine(driveRoot, "$Recycle.Bin", sid);
            return Directory.Exists(folder) ? ReadFolder(folder) : new List<BinEntry>();
        }
        catch
        {
            return null;
        }
    }

    public static List<BinEntry> ReadFolder(string folder)
    {
        var entries = new List<BinEntry>();
        // Bin files are hidden, which the default enumeration options include.
        foreach (var info in Directory.EnumerateFiles(folder, "$I*"))
        {
            try
            {
                var content = Path.Combine(folder, "$R" + Path.GetFileName(info)[2..]);
                if (!File.Exists(content) && !Directory.Exists(content)) continue;
                if (ParseInfo(File.ReadAllBytes(info)) is var (path, bytes, deleted))
                    entries.Add(new BinEntry(path, bytes, deleted, info, content));
            }
            catch { /* unreadable entry */ }
        }
        return entries;
    }

    /// <summary>
    /// Decodes a $I file: version (1 = Vista–8.1, fixed 520-byte path;
    /// 2 = Windows 10+, length-prefixed path), size, deletion FILETIME, path.
    /// </summary>
    public static (string Path, long Bytes, DateTime DeletedAt)? ParseInfo(byte[] data)
    {
        if (data.Length < 28) return null;
        long version = BitConverter.ToInt64(data, 0);
        int offset, length;
        switch (version)
        {
            case 1:
                offset = 24;
                length = Math.Min(520, data.Length - offset);
                break;
            case 2:
                offset = 28;
                int chars = BitConverter.ToInt32(data, 24);
                if (chars <= 0 || chars > (data.Length - offset) / 2) return null;
                length = chars * 2;
                break;
            default:
                return null;
        }

        string path = Encoding.Unicode.GetString(data, offset, length);
        int end = path.IndexOf('\0');
        if (end >= 0) path = path[..end];
        long fileTime = BitConverter.ToInt64(data, 16);
        if (path.Length == 0 || fileTime < 0 || fileTime > DateTime.MaxValue.ToFileTimeUtc()) return null;
        return (path, BitConverter.ToInt64(data, 8), DateTime.FromFileTimeUtc(fileTime));
    }

    /// <summary>The entry for a logged deletion: same path, nearest deletion time.</summary>
    public static BinEntry? Find(IEnumerable<BinEntry> entries, string originalPath, DateTime deletedAtUtc) =>
        entries
            .Where(e => string.Equals(e.OriginalPath, originalPath, StringComparison.OrdinalIgnoreCase)
                        && (e.DeletedAt - deletedAtUtc).Duration() <= MatchTolerance)
            .MinBy(e => (e.DeletedAt - deletedAtUtc).Duration());

    /// <summary>Moves an item back to where it came from. Never overwrites anything.</summary>
    public static RestoreResult Restore(BinEntry entry)
    {
        try
        {
            if (File.Exists(entry.OriginalPath) || Directory.Exists(entry.OriginalPath))
                return RestoreResult.OriginalExists;
            if (Path.GetDirectoryName(entry.OriginalPath) is { Length: > 0 } parent)
                Directory.CreateDirectory(parent);

            if (Directory.Exists(entry.ContentPath))
                Directory.Move(entry.ContentPath, entry.OriginalPath);
            else if (File.Exists(entry.ContentPath))
                File.Move(entry.ContentPath, entry.OriginalPath);
            else
                return RestoreResult.NotInBin;
        }
        catch
        {
            return RestoreResult.Failed;
        }

        // The content is back; a leftover $I is ignored by Windows and by Read.
        try { File.Delete(entry.InfoPath); }
        catch { /* harmless */ }
        return RestoreResult.Restored;
    }
}
