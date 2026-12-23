using System.IO;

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
    /// <summary>True when the file walk was cut short by a budget.</summary>
    public bool Sampled { get; set; }
};

/// <summary>A type histogram entry for the file-type breakdown view.</summary>
public sealed record TypeStat(string Label, long Count, long Bytes);

/// <summary>
/// The shared scan data behind the visualizations and the advanced search:
/// one smart scan, plus a budgeted file walk inside each detected unit
/// (a global type histogram and hash-verified duplicates). Cached in memory
/// and on disk, so every view reads the same underlying data and reopening
/// one doesn't re-scan.
///
/// The walk is deliberately bounded — a full disk has millions of files —
/// and anything cut short is flagged (<see cref="IndexUnit.Sampled"/>) so
/// views can say "sampled" instead of pretending to be exact.
/// </summary>
public sealed class StorageIndex
{
    private const int MaxTotalFiles = 250_000;
    private const int WalkDepth = 8;
    private static readonly TimeSpan WalkBudget = TimeSpan.FromSeconds(100);
    private const int DuplicateHashCap = 3000;
    private const long MaxDuplicateBytes = 2L * 1024 * 1024 * 1024;
    private static readonly TimeSpan DuplicateBudget = TimeSpan.FromSeconds(40);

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
    /// <summary>When the drives were scanned.</summary>
    public DateTime BuiltAt { get; private init; }

    /// <summary>"scanned 14:05" / "scanned 3 Dec 14:05" for status lines.</summary>
    public string AgeText => BuiltAt.Date == DateTime.Today
        ? $"scanned today at {BuiltAt:HH:mm}" : $"scanned {BuiltAt:d MMM HH:mm}";

    /// <summary>The index built this session, or null until one is ready.</summary>
    public static StorageIndex? Cached { get; private set; }

    /// <summary>Drops the cached index so the next build scans afresh.</summary>
    public static void Invalidate()
    {
        Cached = null;
        _skipSaved = true;
    }

    /// <summary>Set once a re-scan was asked for: the saved index is then stale too.</summary>
    private static bool _skipSaved;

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

        // A recent index from an earlier run opens the view at once; its age is
        // shown next to a Re-scan button.
        if (!_skipSaved && await Task.Run(IndexCache.Load, ct) is { } saved)
        {
            Cached = saved;
            return saved;
        }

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
        var unitPaths = ordered.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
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
            int unitNumber = i;
            await Task.Run(() => WalkUnit(unit.Path, unit, unitPaths, allFiles, owners, unitNumber, stopwatch, ct), ct);
            sampled |= unit.Sampled;
        }

        scanProgress.Report(new ScanProgress(0, 1, "Checking for duplicate files…"));
        var keepers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = await Task.Run(() => DuplicateFinder.Find(allFiles, MaxDuplicateBytes, DuplicateHashCap,
            DuplicateBudget, ct, text => scanProgress.Report(new ScanProgress(0, 1, text))), ct);
        foreach (var group in duplicates)
            foreach (var copy in group.Files.Skip(1))
                keepers[copy.Path] = group.Keeper.Path;

        var index = Assemble(units, allFiles, owners, keepers, sampled, DateTime.Now);
        Cached = index;
        _skipSaved = false;
        _ = IndexCache.Save(index);
        return index;
    }

    /// <summary>Adds a unit's files to the index, except those of units nested inside it.</summary>
    private static void WalkUnit(string root, IndexUnit unit, HashSet<string> unitPaths, List<IndexFile> allFiles,
        List<int> owners, int unitIndex, System.Diagnostics.Stopwatch stopwatch, CancellationToken ct)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((root, 0));
        // "Other files" of a whole drive are the loose ones in its root.
        int maxDepth = PathRules.Parent(root).Length == 0 ? 0 : WalkDepth;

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
                        if (depth < maxDepth && !unitPaths.Contains(entry)) stack.Push((entry, depth + 1));
                    }
                    else
                    {
                        var fi = new FileInfo(entry);
                        var file = new IndexFile(entry, fi.Length, fi.LastWriteTime);
                        allFiles.Add(file);
                        owners.Add(unitIndex);
                    }
                }
                catch { /* vanished or unreadable */ }
            }
        }
    }

    // ---------- Keeping the index current ----------

    /// <summary>
    /// Drops items that were just moved to the Recycle Bin, so views don't keep
    /// offering them until the next full scan.
    /// </summary>
    public static void Forget(IReadOnlyCollection<string> paths)
    {
        if (Cached is not { } index || paths.Count == 0) return;

        // Walk each path's ancestors instead of comparing every file with every
        // removed path — either list can be long.
        var removed = paths.Select(PathRules.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool isGone(string path)
        {
            for (var p = PathRules.Normalize(path); ;)
            {
                if (removed.Contains(p)) return true;
                int slash = p.LastIndexOf('\\');
                if (slash <= 0) return false;
                p = p[..slash];
            }
        }

        var freed = new long[index.Units.Count];
        var files = new List<IndexFile>(index.AllFiles.Count);
        var owners = new List<int>(index.AllFiles.Count);
        for (int i = 0; i < index.AllFiles.Count; i++)
        {
            int owner = index.FileOwnerUnits[i];
            if (isGone(index.AllFiles[i].Path))
            {
                freed[owner] += index.AllFiles[i].Bytes;
                continue;
            }
            files.Add(index.AllFiles[i]);
            owners.Add(owner);
        }

        // Units keep their positions (files refer to them by number); one that
        // is gone stays as an empty entry and is filtered out by the views.
        var units = index.Units.Select((u, i) => new IndexUnit
        {
            Folder = u.Folder with { Bytes = isGone(u.Path) ? 0 : Math.Max(0, u.Bytes - freed[i]) },
            Sampled = u.Sampled,
        }).ToList();

        Cached = Assemble(units, files, owners,
            index.DuplicateKeepers.Where(d => !isGone(d.Key) && !isGone(d.Value)).ToDictionary(StringComparer.OrdinalIgnoreCase),
            index.Sampled, index.BuiltAt);
        _ = IndexCache.Save(Cached);
    }

    internal static StorageIndex Assemble(List<IndexUnit> units, List<IndexFile> files, List<int> owners,
        Dictionary<string, string> keepers, bool sampled, DateTime builtAt) => new()
    {
        Units = units,
        AllFiles = files,
        FileOwnerUnits = owners,
        TypeStats = files
            .GroupBy(f => f.TypeLabel)
            .Select(g => new TypeStat(g.Key, g.Count(), g.Sum(f => f.Bytes)))
            .OrderByDescending(t => t.Bytes)
            .ToList(),
        DuplicateKeepers = keepers,
        DuplicatePaths = keepers.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
        Sampled = sampled,
        BuiltAt = builtAt,
    };
}
