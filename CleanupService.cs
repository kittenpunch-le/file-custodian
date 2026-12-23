using System.IO;
using Microsoft.VisualBasic.FileIO;

namespace FileCustodian;

/// <summary>Outcome of a move to the Recycle Bin.</summary>
public sealed record MoveResult(IReadOnlyList<FileItem> Moved, int Failed, long Bytes);

/// <summary>Outcome of undoing a cleanup.</summary>
public sealed record RestoreSummary(int Restored, int NotInBin, int OriginalExists, int Failed);

/// <summary>What became of everything the app has moved to the Recycle Bin.</summary>
/// <param name="Freed">No longer in the bin, so the space really came back.</param>
/// <param name="InBin">Still in the bin (or on a drive that can't be read), still using space.</param>
/// <param name="Untracked">Moved by versions that didn't record individual items.</param>
public sealed record SpaceAccount(long Freed, long InBin, long Restored, long Untracked);

/// <summary>
/// The one place that removes files. Every window hands its confirmed items to
/// <see cref="Move"/>, which only ever uses the Recycle Bin and logs what it
/// moved so <see cref="Restore"/> can put it back.
/// </summary>
public static class CleanupService
{
    /// <summary>Moves items the user has confirmed. Blocking — call from a background thread.</summary>
    /// <param name="describe">Summary of what was moved, for the history.</param>
    /// <param name="files">Files affected, when the caller counted them; otherwise the item count.</param>
    public static MoveResult Move(IReadOnlyList<FileItem> items, string source,
        Func<IReadOnlyList<FileItem>, string> describe, IProgress<(int Done, string Name)>? progress = null,
        long? files = null)
    {
        var moved = new List<FileItem>();
        var log = new List<(string Path, long Bytes, DateTime DeletedAt)>();
        int failed = 0;

        foreach (var item in items)
        {
            progress?.Report((moved.Count + failed, item.Name));
            try
            {
                if ((item.DeleteBlock ?? DeletionGuard.WhyBlocked(item.FullPath)) is not null)
                {
                    failed++;
                    continue;
                }

                // Measured before the move: a folder whose size was still unknown
                // would otherwise count as zero — and might not fit in the bin.
                long size = item.IsDirectory
                    ? item.FolderSizeBytes ?? FolderSizer.Collect(item.FullPath)
                    : new FileInfo(item.FullPath).Length;
                if (!RecycleBin.CanSend(item.FullPath, size))
                {
                    failed++; // Windows would delete it permanently
                    continue;
                }

                // Expands 8.3 names (%TEMP% often has one) to what the bin records.
                string path = Path.GetFullPath(item.FullPath);
                if (item.IsDirectory)
                    FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                else
                    FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);

                moved.Add(item);
                log.Add((path, size, DateTime.UtcNow));
            }
            catch
            {
                failed++; // in use, vanished or access denied
            }
        }

        long bytes = log.Sum(i => i.Bytes);
        if (moved.Count > 0)
        {
            HistoryStore.LogRecovered(bytes, source);
            HistoryStore.LogCleanupAction(source, files ?? moved.Count, describe(moved), log);
            StorageIndex.Forget(log.Select(i => i.Path).ToList());
        }
        return new MoveResult(moved, failed, bytes);
    }

    /// <summary>"3 folder(s), 12 file(s)".</summary>
    public static string DescribeCounts(IReadOnlyList<FileItem> items)
    {
        int folders = items.Count(i => i.IsDirectory);
        return $"{folders} folder(s), {items.Count - folders} file(s)";
    }

    /// <summary>Puts a cleanup's items back where they came from. Never overwrites.</summary>
    public static RestoreSummary Restore(IEnumerable<HistoryStore.CleanupItemRow> items)
    {
        var bins = new BinSnapshot();
        var results = new Dictionary<RestoreResult, int>();

        // Newest first: if a path was removed twice, the latest version wins.
        foreach (var item in items.Where(i => !i.Restored).OrderByDescending(i => i.DeletedAt))
        {
            var result = bins.Find(item) is { } entry
                ? RecycleBinStore.Restore(entry)
                : RestoreResult.NotInBin;
            if (result == RestoreResult.Restored) HistoryStore.MarkRestored(item.Id);
            results[result] = results.GetValueOrDefault(result) + 1;
        }

        int restored = results.GetValueOrDefault(RestoreResult.Restored);
        if (restored > 0) StorageIndex.Invalidate(); // it no longer lists those files
        return new RestoreSummary(restored,
            results.GetValueOrDefault(RestoreResult.NotInBin),
            results.GetValueOrDefault(RestoreResult.OriginalExists),
            results.GetValueOrDefault(RestoreResult.Failed));
    }

    public static SpaceAccount Account(IReadOnlyList<HistoryStore.CleanupItemRow> items, long totalMoved,
        BinSnapshot bins)
    {
        long freed = 0, inBin = 0, restored = 0;
        foreach (var item in items)
        {
            if (item.Restored) restored += item.Bytes;
            else if (!bins.IsReadable(item.Path) || bins.Find(item) is not null) inBin += item.Bytes;
            else freed += item.Bytes;
        }
        return new SpaceAccount(freed, inBin, restored, Math.Max(0, totalMoved - items.Sum(i => i.Bytes)));
    }
}

/// <summary>The Recycle Bins' contents, read once per drive and looked up by path.</summary>
public sealed class BinSnapshot
{
    private readonly Func<string, List<BinEntry>?> _read;
    private readonly Dictionary<string, ILookup<string, BinEntry>?> _drives = new(StringComparer.OrdinalIgnoreCase);

    public BinSnapshot(Func<string, List<BinEntry>?>? read = null) => _read = read ?? RecycleBinStore.Read;

    public bool IsReadable(string path) => Drive(path) is not null;

    public BinEntry? Find(HistoryStore.CleanupItemRow item) =>
        Drive(item.Path) is { } entries
            ? RecycleBinStore.Find(entries[item.Path], item.Path, item.DeletedAt)
            : null;

    private ILookup<string, BinEntry>? Drive(string path)
    {
        string root = path.Length >= 3 ? path[..3] : path; // "C:\"
        if (!_drives.TryGetValue(root, out var entries))
            _drives[root] = entries = _read(root)?.ToLookup(e => e.OriginalPath, StringComparer.OrdinalIgnoreCase);
        return entries;
    }
}
