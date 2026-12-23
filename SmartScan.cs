using System.IO;

namespace FileCustodian;

/// <summary>One child row in a smart folder's breakdown.</summary>
public sealed record SmartChild(string Name, long Bytes, string Label, bool Cleanup);

/// <summary>A detected logical storage unit: an app, project, or collection.</summary>
public sealed record SmartFolder
{
    public required string Path { get; init; }
    public required long Bytes { get; init; }
    public required string KindLabel { get; init; }
    public int Confidence { get; init; }
    /// <summary>The clues that led to <see cref="KindLabel"/>.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();
    public string Recommendation { get; init; } = "";
    /// <summary>Why the app won't move this to the Recycle Bin, or null when it may.</summary>
    public string? DeleteBlock { get; init; }
    /// <summary>What to consider before removing it, or null.</summary>
    public string? Caution { get; init; }
    /// <summary>The unlisted rest of a folder whose other contents are units of their own.</summary>
    public bool IsRemainder { get; init; }
    public long CleanupBytes { get; init; }
    public IReadOnlyList<SmartChild> Children { get; init; } = Array.Empty<SmartChild>();
}

public sealed class SmartScanResult
{
    public List<SmartFolder> Folders { get; } = new();
    public long DirectoriesScanned { get; set; }
    public List<string> Errors { get; } = new();
}

/// <summary>
/// One progress update for a scan: overall completion plus a status line.
/// The scan counts top-level folders ("areas") as its units, so the bar can
/// show a real percentage even though the total file count is unknown up front.
/// </summary>
public sealed record ScanProgress(int Done, int Total, string Text);

/// <summary>
/// Detects logical storage units — installed applications, games, projects,
/// collections — instead of just ranking raw directories by size.
///
/// This class walks the disk once and measures it. On the way back up,
/// <see cref="FolderClassifier"/> judges every folder, and at the end
/// <see cref="UnitPlanner"/> picks which of them to report.
/// </summary>
public static class SmartScanner
{
    private const long RetainBytes = 50L * 1024 * 1024; // smaller folders matter only if recognised
    private const int MaxBreakdownChildren = 8;
    private const double ProgressIntervalMs = 200;

    private static readonly EnumerationOptions Listing = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
    };

    // ---------- Public API ----------

    public static Task<SmartScanResult> ScanAsync(IProgress<ScanProgress> progress, CancellationToken ct) =>
        Task.Run(() => ScanDrives(progress, ct));

    /// <summary>Scans a single root folder as if it were a drive (for testing).</summary>
    public static SmartScanResult ScanFolder(DirectoryInfo root, IProgress<ScanProgress> progress,
        CancellationToken ct, InstallCatalog? catalog = null)
    {
        var result = new SmartScanResult();
        var ctx = new ScanContext(progress, ct, catalog ?? InstallCatalog.Current, result);
        var tops = TopFolders(root);
        ctx.Total = Math.Max(tops.Count, 1);
        ScanRoot(root, tops, ctx);
        return Finish(ctx);
    }

    private static SmartScanResult ScanDrives(IProgress<ScanProgress> progress, CancellationToken ct)
    {
        var result = new SmartScanResult();
        var ctx = new ScanContext(progress, ct, InstallCatalog.Current, result);

        // Pre-count the work so the UI can show honest overall progress: one
        // unit = one top-level folder, and every drive's top level is known
        // after a single (cheap) directory listing.
        var drives = DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable)
            .Select(d => (Drive: d, Tops: TopFolders(d.RootDirectory)))
            .ToList();
        ctx.Total = Math.Max(drives.Sum(d => d.Tops.Count), 1);

        foreach (var (drive, tops) in drives)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                progress.Report(new ScanProgress(Math.Min(ctx.Done, ctx.Total), ctx.Total,
                    $"Scanning {drive.Name} {drive.VolumeLabel}…"));
                ScanRoot(drive.RootDirectory, tops, ctx);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { result.Errors.Add($"{drive.Name}: {ex.Message}"); }
        }
        return Finish(ctx);
    }

    private static SmartScanResult Finish(ScanContext ctx)
    {
        var folders = ctx.Result.Folders;
        for (int i = 0; i < folders.Count; i++)
            folders[i] = folders[i] with
            {
                DeleteBlock = folders[i].DeleteBlock ?? DeletionGuard.WhyBlocked(folders[i].Path),
                Caution = folders[i].Caution ?? DeletionGuard.Caution(folders[i].Path),
            };
        folders.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        ctx.Result.DirectoriesScanned = ctx.Dirs;
        return ctx.Result;
    }

    // ---------- Walking ----------

    private static List<DirectoryInfo> TopFolders(DirectoryInfo root)
    {
        try { return root.EnumerateDirectories("*", Listing).ToList(); }
        catch { return new List<DirectoryInfo>(); }
    }

    private static void ScanRoot(DirectoryInfo root, List<DirectoryInfo> tops, ScanContext ctx)
    {
        var planner = new UnitPlanner(ctx.Result.Folders);
        foreach (var top in tops)
        {
            ctx.Ct.ThrowIfCancellationRequested();
            try
            {
                // At the top level, hidden/system means operating-system territory;
                // deeper down, hidden folders (like .git) are real user data.
                if (IsLink(top) || FolderRoles.IsSystemTopLevel(top.Name) ||
                    (top.Attributes & FileAttributes.System) != 0 ||
                    OperatingSystem.IsWindows() && (top.Attributes & FileAttributes.Hidden) != 0) continue;
                planner.Add(Walk(top, null, FolderRoles.IsProgramFiles(top.Name), ctx));
            }
            catch (OperationCanceledException) { throw; }
            catch { /* unreadable */ }
            finally { ctx.UnitDone(); }
        }

        long bytes = 0;
        var stats = new ContentStats();
        try
        {
            foreach (var file in root.EnumerateFiles("*", Listing))
            {
                if ((file.Attributes & FileAttributes.System) != 0) continue; // pagefile and friends
                long size = SizeOnDisk(file);
                bytes += size;
                stats.Add(ContentStats.Classify(file.Name, file.Extension), size);
            }
        }
        catch { /* unreadable root */ }
        planner.AddLooseFiles(root.FullName, bytes, stats);
    }

    private static DirNode Walk(DirectoryInfo dir, DirNode? parent, bool managed, ScanContext ctx, bool insideSealed = false)
    {
        ctx.Dirs++;
        ctx.ReportIfDue(dir.FullName);
        ctx.Ct.ThrowIfCancellationRequested();

        var node = new DirNode { Name = dir.Name, FullPath = dir.FullName, Parent = parent, Managed = managed };
        var subfolders = new List<DirectoryInfo>();
        try
        {
            foreach (var entry in dir.EnumerateFileSystemInfos("*", Listing))
            {
                if (entry is DirectoryInfo sub)
                {
                    if (!IsLink(sub)) subfolders.Add(sub); // following links would count twice
                }
                else if (entry is FileInfo file) Measure(file, node);
            }
        }
        catch { /* access denied */ }

        node.HasGit = subfolders.Any(s => s.Name == ".git");
        foreach (var sub in subfolders) node.ChildNames.Add(sub.Name);
        if (dir.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) ReadSteamLibrary(node, ctx);

        // Whatever is inside packages and repository data belongs to them.
        bool sealedOff = insideSealed || FolderClassifier.IsDependencies(dir.Name);
        foreach (var sub in subfolders)
        {
            if (managed && parent is null && FolderRoles.IsSharedProgramFolder(sub.Name)) continue;
            try
            {
                var child = Walk(sub, node, managed, ctx, sealedOff);
                node.TotalBytes += child.TotalBytes;
                node.Stats.Add(child.Stats);
                node.Children.Add(child);
            }
            catch (OperationCanceledException) { throw; }
            catch { /* unreadable */ }
        }
        node.TotalBytes += node.DirectBytes;

        node.HasUnitsBelow = !sealedOff && node.Children.Any(c => c.IsUnit || c.HasUnitsBelow);
        if (!sealedOff) node.Verdict = FolderClassifier.Classify(node, ctx.Catalog, ctx.SteamGames);
        if (node.IsUnit || node.TotalBytes >= UnitPlanner.MinReportBytes) Summarize(node);

        // Judged: now only big or recognised children still matter, and their
        // file lists don't once the rules, which look two levels down, are past them.
        foreach (var grandchild in node.Children.SelectMany(c => c.Children))
            grandchild.Files = grandchild.ChildNames = EmptyNames;
        node.Children.RemoveAll(c => sealedOff || !(c.IsUnit || c.HasUnitsBelow || c.TotalBytes >= RetainBytes ||
                                                    c.HoldsProgram || c.Name is "Content" or "resources"));
        return node;
    }

    private static readonly HashSet<string> EmptyNames = new();

    private static void Measure(FileInfo file, DirNode node)
    {
        try
        {
            long size = SizeOnDisk(file);
            var type = ContentStats.Classify(file.Name, file.Extension);
            node.DirectBytes += size;
            node.Stats.Add(type, size);
            node.Files.Add(file.Name);
            if (type == ContentClass.Program)
            {
                if (file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)) node.Exes++;
                else if (file.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)) node.Dlls++;
            }
        }
        catch { /* vanished */ }
    }

    /// <summary>Online-only OneDrive files show a size but take no space here.</summary>
    private static long SizeOnDisk(FileInfo file) => CloudFiles.IsOnlineOnly(file.Attributes) ? 0 : file.Length;

    private static bool IsLink(DirectoryInfo dir) => (dir.Attributes & FileAttributes.ReparsePoint) != 0;

    private static void ReadSteamLibrary(DirNode library, ScanContext ctx)
    {
        foreach (var file in library.Files.Where(f =>
                     f.StartsWith("appmanifest_", StringComparison.OrdinalIgnoreCase) &&
                     f.EndsWith(".acf", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var fields = InstalledApps.ParseManifest(File.ReadAllText(Path.Combine(library.FullPath, file)));
                if (fields.TryGetValue("installdir", out var folder))
                    ctx.SteamGames[PathRules.Normalize($@"{library.FullPath}\common\{folder}")] =
                        fields.GetValueOrDefault("name", folder);
            }
            catch { /* being rewritten by Steam */ }
        }
    }

    // ---------- Breakdown ----------

    /// <summary>Records what the folder consists of, before small children are dropped.</summary>
    private static void Summarize(DirNode node)
    {
        // Inside an application "bin" is the program itself; only a project can
        // rebuild its output or reinstall its packages.
        bool isProject = node.Verdict is { } verdict && FolderKinds.IsCodeProject(verdict.Kind);

        var parts = node.Children
            .Select(c => (Node: c, Kind: ComponentKind(c, isProject)))
            .ToList();
        node.CleanupBytes = parts.Where(p => p.Kind is not null).Sum(p => p.Node.TotalBytes);

        var rows = parts
            .OrderByDescending(p => p.Node.TotalBytes)
            .Take(MaxBreakdownChildren)
            .Select(p => new SmartChild(p.Node.Name, p.Node.TotalBytes,
                p.Kind is { } kind ? FolderKinds.Label(kind)
                : p.Node.Verdict is { } inner ? FolderKinds.Label(inner.Kind)
                : p.Node.Name, p.Kind is not null))
            .ToList();
        if (node.DirectBytes > 0) rows.Add(new SmartChild("(files)", node.DirectBytes, "Direct files", false));
        node.Breakdown = rows;
    }

    /// <summary>The regenerable part of a unit this child is, or null.</summary>
    private static FolderKind? ComponentKind(DirNode child, bool inProject) => child.Name.ToLowerInvariant() switch
    {
        "node_modules" or ".venv" or "venv" or "__pycache__" when inProject => FolderKind.Dependencies,
        "bin" or "obj" or "dist" or "build" or "target" when inProject => FolderKind.BuildOutput,
        "cache" or "caches" or ".cache" => FolderKind.Cache,
        _ => null,
    };

    // ---------- Scan context ----------

    private sealed class ScanContext
    {
        private readonly IProgress<ScanProgress> _progress;
        private DateTime _lastReport = DateTime.MinValue;

        public CancellationToken Ct { get; }
        public InstallCatalog Catalog { get; }
        public Dictionary<string, string> SteamGames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SmartScanResult Result { get; }
        public long Dirs;

        /// <summary>Overall progress: areas finished out of areas in the whole scan.</summary>
        public int Total { get; set; } = 1;
        public int Done;

        public ScanContext(IProgress<ScanProgress> progress, CancellationToken ct, InstallCatalog catalog,
            SmartScanResult result)
        {
            _progress = progress;
            Ct = ct;
            Catalog = catalog;
            Result = result;
        }

        /// <summary>Counts one finished top-level area and reports progress.</summary>
        public void UnitDone()
        {
            Done++;
            _lastReport = DateTime.MinValue; // a finished area shows up right away
            ReportIfDue(null);
        }

        public void ReportIfDue(string? path)
        {
            if (path != null && (DateTime.UtcNow - _lastReport).TotalMilliseconds < ProgressIntervalMs) return;
            _lastReport = DateTime.UtcNow;
            string text = path is null
                ? $"{Math.Min(Done, Total):N0} of {Total:N0} areas scanned ({Dirs:N0} folders)"
                : $"{path}   ({Dirs:N0} folders scanned)";
            _progress.Report(new ScanProgress(Math.Min(Done, Total), Total, text));
        }
    }
}
