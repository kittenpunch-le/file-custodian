namespace FileCustodian;

/// <summary>
/// Turns judged folders into the list of units: decides which folders are one
/// thing, which merely hold several, and accounts for what is left. Every byte
/// ends up in at most one unit, and nothing big goes unmentioned.
/// </summary>
internal sealed class UnitPlanner
{
    /// <summary>Unrecognised or left-over content smaller than this isn't worth a line.</summary>
    public const long MinReportBytes = 200L * 1024 * 1024;
    /// <summary>Unrecognised folders above this are split up if they have big parts.</summary>
    private const long SplitBytes = 10L * 1024 * 1024 * 1024;
    private const long MinAppDataBytes = 100L * 1024 * 1024;
    private const long BigModelBytes = 1024L * 1024 * 1024;

    private readonly List<SmartFolder> _output;

    public UnitPlanner(List<SmartFolder> output) => _output = output;

    /// <summary>What a subtree's units add up to.</summary>
    private sealed class Covered
    {
        public long Bytes;
        public readonly ContentStats Stats = new();

        public void Add(Covered other)
        {
            Bytes += other.Bytes;
            Stats.Add(other.Stats);
        }

        public static Covered All(DirNode dir)
        {
            var covered = new Covered { Bytes = dir.TotalBytes };
            covered.Stats.Add(dir.Stats);
            return covered;
        }
    }

    public void Add(DirNode dir) => Collect(dir);

    /// <summary>Reports loose files lying directly in a drive's root.</summary>
    public void AddLooseFiles(string root, long bytes, ContentStats stats)
    {
        if (bytes >= MinReportBytes) _output.Add(Leftover(root, bytes, stats));
    }

    private Covered Collect(DirNode dir)
    {
        if (dir.Verdict is { } verdict)
        {
            var separate = new List<DirNode>();
            FindSeparate(dir, dir, separate);
            // Hundreds of programs keep a few settings; only the big ones are worth a line.
            if (separate.Count == 0 && verdict.Kind == FolderKind.AppData && dir.TotalBytes < MinAppDataBytes)
                return new Covered();
            if (separate.Count == 0 && !IsToolbox(dir))
            {
                _output.Add(MakeUnit(dir, verdict));
                return Covered.All(dir);
            }

            // A collection or toolbox holding other things is just their container.
            if (!FolderKinds.IsCollection(verdict.Kind) && !IsToolbox(dir))
            {
                var inner = new Covered();
                foreach (var child in separate) inner.Add(Collect(child));
                _output.Add(MakeUnit(dir, verdict) with
                {
                    Bytes = Math.Max(0, dir.TotalBytes - inner.Bytes),
                    DeleteBlock = "it also holds other items in this list",
                });
                return Covered.All(dir);
            }
        }
        else if (!dir.HasUnitsBelow && !FolderRoles.IsNeverUnit(dir.FullPath) && !HasSeparateParts(dir))
        {
            if (dir.TotalBytes < MinReportBytes) return new Covered();
            _output.Add(MakeUnit(dir, Unrecognised(dir)));
            return Covered.All(dir);
        }

        var covered = new Covered();
        foreach (var child in dir.Children) covered.Add(Collect(child));

        long rest = dir.TotalBytes - covered.Bytes;
        // Program Files' odds and ends belong to Windows; there is nothing to do about them.
        if (rest < MinReportBytes || dir.Managed) return covered;
        var stats = new ContentStats();
        stats.Add(dir.Stats);
        stats.Add(covered.Stats, -1);
        _output.Add(Leftover(dir.FullPath, rest, stats));
        return Covered.All(dir);
    }

    // ---------- Boundaries ----------

    /// <summary>The topmost units inside <paramref name="outer"/> that deserve their own line.</summary>
    private static void FindSeparate(DirNode outer, DirNode from, List<DirNode> found)
    {
        foreach (var child in from.Children)
        {
            if (child.IsUnit && StandsAlone(outer, child)) found.Add(child);
            else if (child.HasUnitsBelow) FindSeparate(outer, child, found);
        }
    }

    private static bool StandsAlone(DirNode outer, DirNode inner)
    {
        FolderKind outside = outer.Verdict!.Kind, inside = inner.Verdict!.Kind;
        bool isDisk = inside is FolderKind.ContainerDisk or FolderKind.VirtualMachine or FolderKind.PhoneBackup;
        bool isBigModel = inside == FolderKind.AiModels && inner.TotalBytes >= BigModelBytes;

        // Games bring redistributables and launchers along; those are parts.
        if (FolderKinds.IsGame(outside)) return inner.Verdict.Authoritative && FolderKinds.IsGame(inside);
        if (inner.Verdict.Authoritative) return true;
        if (FolderKinds.IsCollection(outside))
        {
            if (!FolderKinds.IsCollection(inside)) return true;
            // "2023\clips" is part of the photos; "Movies" beside them is not.
            return inside != outside && inner.TotalBytes >= Math.Max(MinReportBytes, outer.TotalBytes / 4);
        }
        // The user's own work or data, wherever it was put.
        if (inner.HasGit && (FolderKinds.IsProject(outside) || outside == FolderKind.Application)) return true;
        if (outside is FolderKind.Application or FolderKind.AppData || FolderKinds.IsProject(outside))
            return isDisk && inside != outside || isBigModel ||
                   outside == FolderKind.AppData && inside is FolderKind.PackageCache or FolderKind.DeveloperTools;
        return false;
    }

    /// <summary>A folder of portable tools with a few stray programs at the top.</summary>
    private static bool IsToolbox(DirNode dir)
    {
        if (dir.Verdict is not { Kind: FolderKind.Application, Authoritative: false }) return false;
        var programs = dir.Children.Where(c => c.Verdict?.Kind is FolderKind.Application or FolderKind.Game).ToList();
        return programs.Count >= 3 && programs.Sum(c => c.TotalBytes) >= dir.TotalBytes * 0.7;
    }

    /// <summary>Whether an unrecognised folder says more when its parts are listed instead.</summary>
    private static bool HasSeparateParts(DirNode dir)
    {
        if (FolderClassifier.IsDependencies(dir.Name)) return false;
        if (FolderRoles.IsNamedContainer(dir.Name)) return true;
        var big = dir.Children.Where(c => c.TotalBytes >= MinReportBytes).ToList();
        return big.Count == 1 && big[0].TotalBytes >= dir.TotalBytes * 0.95 ||
               big.Count >= 2 && dir.TotalBytes >= SplitBytes && big.Sum(c => c.TotalBytes) >= dir.TotalBytes * 0.8;
    }

    // ---------- Results ----------

    private static Verdict Unrecognised(DirNode dir) => FolderClassifier.IsDependencies(dir.Name)
        ? new Verdict(FolderKind.Dependencies, 60, new[] { $"a {dir.Name} folder without its project" })
        : new Verdict(FolderKind.StorageFolder, 0, Describe(dir.Stats, dir.TotalBytes));

    private static SmartFolder MakeUnit(DirNode dir, Verdict verdict)
    {
        string label = FolderKinds.Label(verdict.Kind);
        return new SmartFolder
        {
            Path = dir.FullPath,
            Bytes = dir.TotalBytes,
            KindLabel = verdict.ProductName is { } name ? $"{label} ({name})" : label,
            Confidence = verdict.Confidence,
            Reasons = verdict.Reasons,
            Recommendation = FolderKinds.Recommendation(verdict.Kind),
            Caution = FolderKinds.Caution(verdict.Kind) ?? (dir.HasGit ? FolderKinds.GitCaution : null),
            CleanupBytes = dir.CleanupBytes,
            Children = dir.Breakdown,
        };
    }

    private static SmartFolder Leftover(string path, long bytes, ContentStats stats) => new()
    {
        Path = path,
        Bytes = bytes,
        KindLabel = FolderKinds.Label(FolderKind.OtherFiles),
        IsRemainder = true,
        Reasons = Describe(stats, bytes),
        Recommendation = FolderKinds.Recommendation(FolderKind.OtherFiles),
        DeleteBlock = "it stands for everything in this folder that isn't listed separately — open the folder to choose",
    };

    private static IReadOnlyList<string> Describe(ContentStats stats, long bytes)
    {
        var top = Enum.GetValues<ContentClass>().Where(c => c != ContentClass.Other).MaxBy(c => stats[c]);
        double share = stats.Share(top, bytes);
        return share >= 0.4
            ? new[] { $"mostly {FolderKinds.Describe(top)} ({share * 100:0}%)" }
            : Array.Empty<string>();
    }
}
