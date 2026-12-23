using System.IO;
using System.Security.Cryptography;

namespace FileCustodian;

/// <summary>One file captured by the index.</summary>
public sealed record IndexFile(string Path, long Bytes, DateTime Modified)
{
    public string Name => Path.Split('\\').Last();
    public string Extension => System.IO.Path.GetExtension(Path).ToLowerInvariant();
    public FileCategory Category => Catalog.GetCategory(Path);
    public string TypeLabel => Catalog.GetLabel(Category);
};

/// <summary>One logical storage unit (app, game, project…) with its sampled files.</summary>
public sealed class IndexUnit
{
    public required SmartFolder Folder { get; init; }
    public string Name => Folder.Path.TrimEnd('\\').Split('\\').Last();
    public string Path => Folder.Path;
    public long Bytes => Folder.Bytes;
    public string KindLabel => Folder.KindLabel;
    /// <summary>Largest files inside the unit (sampled, capped).</summary>
    public List<IndexFile> TopFiles { get; } = new();
    /// <summary>How many files the walk saw before it hit its cap.</summary>
    public long FilesSeen { get; set; }
    /// <summary>True when the file walk was cut short by a budget.</summary>
    public bool Sampled { get; set; }
};

/// <summary>A type histogram entry for the file-type breakdown view.</summary>
public sealed record TypeStat(string Label, long Count, long Bytes);

/// <summary>
/// The shared scan data behind the visualizations and the advanced search:
/// one smart scan, plus a budgeted file walk inside each detected unit
/// (largest files per unit, a global type histogram, and hash-verified
/// duplicate groups). Built once per session and cached, so every view
/// reads the same underlying data instead of re-scanning.
///
/// The walk is deliberately bounded — a full disk has millions of files —
/// and anything cut short is flagged (<see cref="IndexUnit.Sampled"/>) so
/// views can say "sampled" instead of pretending to be exact.
/// </summary>
public sealed class StorageIndex
{
    private const int MaxFilesPerUnit = 1500;
    private const int MaxTotalFiles = 250_000;
    private const int WalkDepth = 8;
    private static readonly TimeSpan WalkBudget = TimeSpan.FromSeconds(100);
    private const int DuplicateHashCap = 3000;

    public IReadOnlyList<IndexUnit> Units { get; private init; } = Array.Empty<IndexUnit>();
    public IReadOnlyList<IndexFile> AllFiles { get; private init; } = Array.Empty<IndexFile>();
    /// <summary>Parallel to <see cref="AllFiles"/>: which unit each file came from.</summary>
    public IReadOnlyList<int> FileOwnerUnits { get; private init; } = Array.Empty<int>();
    public IReadOnlyList<TypeStat> TypeStats { get; private init; } = Array.Empty<TypeStat>();
    /// <summary>Paths that are duplicate extras (a keeper copy exists elsewhere).</summary>
    public HashSet<string> DuplicatePaths { get; private init; } = new();
    /// <summary>Duplicate path → the copy suggested to keep.</summary>
    public IReadOnlyDictionary<string, string> DuplicateKeepers { get; private init; } =
        new Dictionary<string, string>();
    /// <summary>True when the file walk hit a budget (results are samples).</summary>
    public bool Sampled { get; private init; }

    /// <summary>The index built this session, or null until one is ready.</summary>
    public static StorageIndex? Cached { get; private set; }

    /// <summary>Drops the cached index so the next build scans afresh.</summary>
    public static void Invalidate() => Cached = null;

    /// <summary>
    /// The in-flight build, shared so opening two views at once doesn't run
    /// two full scans + file walks. Cleared when the task finishes either way.
    /// </summary>
    private static Task<StorageIndex>? _building;

    /// <summary>
    /// Builds (or returns the cached) index: smart scan + budgeted file walk.
    /// Concurrent callers share one build; only the caller that started it
    /// receives progress callbacks.
    /// </summary>
    public static Task<StorageIndex> BuildAsync(IProgress<string>? progress, CancellationToken ct)
    {
        if (Cached is not null) return Task.FromResult(Cached);
        if (_building is null)
        {
            _building = BuildCoreAsync(progress, ct);
            _ = _building.ContinueWith(
                t =>
                {
                    if (ReferenceEquals(_building, t)) _building = null;
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        return _building;
    }

    private static async Task<StorageIndex> BuildCoreAsync(IProgress<string>? progress, CancellationToken ct)
    {
        IProgress<ScanProgress> scanProgress = progress is null
            ? new Progress<ScanProgress>(_ => { })
            : new Progress<ScanProgress>(p => progress.Report(p.Text));

        scanProgress.Report(new ScanProgress(0, 1, "Scanning drives for logical storage units…"));
        var scan = await SmartScanner.ScanAsync(scanProgress, ct);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var units = new List<IndexUnit>();
        var allFiles = new List<IndexFile>(64 * 1024);
        var owners = new List<int>(64 * 1024);
        bool sampled = false;

        // Biggest units first: if a budget cuts the walk short, the folders
        // that matter most are still fully represented.
        var ordered = scan.Folders.OrderByDescending(f => f.Bytes).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            var unit = new IndexUnit { Folder = ordered[i] };
            units.Add(unit);
            ct.ThrowIfCancellationRequested();
            if (allFiles.Count >= MaxTotalFiles || stopwatch.Elapsed > WalkBudget)
            {
                unit.Sampled = true;
                sampled = true;
                continue; // unit is still listed, just without a file sample
            }
            WalkUnit(ordered[i].Path, unit, allFiles, owners, i, stopwatch, ct);
        }

        scanProgress.Report(new ScanProgress(0, 1, "Building the file-type histogram…"));
        var typeStats = allFiles
            .GroupBy(f => f.TypeLabel)
            .Select(g => new TypeStat(g.Key, g.Count(), g.Sum(f => f.Bytes)))
            .OrderByDescending(t => t.Bytes)
            .ToList();

        scanProgress.Report(new ScanProgress(0, 1, "Checking for duplicate files…"));
        var (duplicates, keepers) = FindDuplicates(allFiles, stopwatch);

        var index = new StorageIndex
        {
            Units = units,
            AllFiles = allFiles,
            FileOwnerUnits = owners,
            TypeStats = typeStats,
            DuplicatePaths = duplicates,
            DuplicateKeepers = keepers,
            Sampled = sampled,
        };
        Cached = index;
        return index;
    }

    /// <summary>Enumerates a unit's files, keeping the largest ones per unit.</summary>
    private static void WalkUnit(string root, IndexUnit unit, List<IndexFile> allFiles,
        List<int> owners, int unitIndex, System.Diagnostics.Stopwatch stopwatch, CancellationToken ct)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((root, 0));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (stopwatch.Elapsed > WalkBudget || allFiles.Count >= MaxTotalFiles)
            {
                unit.Sampled = true;
                return;
            }

            var (dir, depth) = stack.Pop();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); }
            catch { continue; }

            foreach (var entry in entries)
            {
                try
                {
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;

                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        if (depth < WalkDepth) stack.Push((entry, depth + 1));
                    }
                    else
                    {
                        var fi = new FileInfo(entry);
                        unit.FilesSeen++;
                        var file = new IndexFile(entry, fi.Length, fi.LastWriteTime);
                        allFiles.Add(file);
                        owners.Add(unitIndex);

                        // Keep the unit's top files bounded by size.
                        unit.TopFiles.Add(file);
                        if (unit.TopFiles.Count > MaxFilesPerUnit)
                        {
                            unit.TopFiles.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
                            unit.TopFiles.RemoveRange(MaxFilesPerUnit, unit.TopFiles.Count - MaxFilesPerUnit);
                        }
                    }
                }
                catch { /* vanished or unreadable */ }
            }
        }
    }

    /// <summary>
    /// Finds byte-identical files: group by size, then verify with hashes
    /// (bounded). The oldest copy of each group is the keeper; the rest are
    /// marked as review-worthy duplicates.
    /// </summary>
    private static (HashSet<string> Duplicates, Dictionary<string, string> Keepers)
        FindDuplicates(List<IndexFile> files, System.Diagnostics.Stopwatch stopwatch)
    {
        var duplicates = new HashSet<string>();
        var keepers = new Dictionary<string, string>();

        var bySize = files
            .Where(f => f.Bytes >= 1024 && f.Bytes <= 2L * 1024 * 1024 * 1024)
            .GroupBy(f => f.Bytes)
            .Where(g => g.Count() > 1);

        using var sha = SHA256.Create();
        int hashed = 0;

        foreach (var group in bySize)
        {
            if (stopwatch.Elapsed > WalkBudget.Add(TimeSpan.FromSeconds(40))) break;

            var byHash = new Dictionary<string, List<IndexFile>>();
            foreach (var file in group)
            {
                if (++hashed > DuplicateHashCap) break;
                try
                {
                    if (CloudFiles.IsOnlineOnly(File.GetAttributes(file.Path))) continue; // hashing would download it
                    using var stream = File.OpenRead(file.Path);
                    var hash = Convert.ToBase64String(sha.ComputeHash(stream));
                    if (!byHash.TryGetValue(hash, out var list))
                        byHash[hash] = list = new List<IndexFile>();
                    list.Add(file);
                }
                catch { /* locked or vanished */ }
            }

            foreach (var copies in byHash.Values)
            {
                if (copies.Count < 2) continue;
                var keeper = copies
                    .OrderBy(f => f.Modified)
                    .ThenBy(f => f.Path.Length)
                    .First();
                foreach (var copy in copies)
                {
                    if (copy == keeper) continue;
                    duplicates.Add(copy.Path);
                    keepers[copy.Path] = keeper.Path;
                }
            }
        }

        return (duplicates, keepers);
    }
}