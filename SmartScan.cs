using System.IO;
using Microsoft.Win32;

namespace FileCustodian;

/// <summary>What a detected folder appears to be, from its contents.</summary>
public enum FolderKind
{
    Application,
    SteamGame,
    GitRepo,
    JsProject,
    PythonProject,
    VsProject,
    RustProject,
    UnrealProject,
    UnityProject,
    MediaProject,
    AiModels,
    VirtualMachine,
    Cache,
    Dependencies,
    BuildOutput,
    PhotoCollection,
    StorageFolder,
}

/// <summary>One child row in a smart folder's breakdown.</summary>
public sealed record SmartChild(string Name, long Bytes, string Label, bool Cleanup);

/// <summary>A detected logical storage unit: an app, project, or collection.</summary>
public sealed record SmartFolder
{
    public required string Path { get; init; }
    public required long Bytes { get; init; }
    public required string KindLabel { get; init; }
    public int Confidence { get; init; }
    public string Recommendation { get; init; } = "";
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
/// model collections — instead of just ranking raw directories by size.
///
/// Pass 1 walks the tree, measuring sizes and looking for folder signatures
/// (manifests, .git, engine project files, model files, VM disks, caches...).
/// Pass 2 scores each folder and picks logical roots, collapsing component
/// folders (node_modules, bin/obj, caches) into their parent and descending
/// through containers that hold several independent projects.
///
/// Registry install locations and Steam layout take priority over heuristics.
/// </summary>
public static class SmartScanner
{
    private const int RootThreshold = 50;          // 50+ = probable logical folder
    private const long RetainBytes = 100L * 1024 * 1024;   // keep small dirs worth reporting
    private const long MinReportBytes = 200L * 1024 * 1024; // generic-storage floor
    private const int MaxBreakdownChildren = 8;
    private const double ProgressIntervalMs = 200;

    // Locations that are containers or system territory: never roots, and
    // (at top level) never entered — mirrors DiskScanner.
    private static readonly HashSet<string> CriticalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "program files", "program files (x86)", "programdata",
        "$recycle.bin", "system volume information", "recovery", "boot",
        "perflogs", "documents and settings", "default", "default user",
        "defaultuser0", "$winreagent", "appdata",
    };

    // Known general-purpose containers: descend through them, never report them.
    private static readonly HashSet<string> ContainerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "documents", "downloads", "desktop", "music", "pictures", "videos",
        "projects", "source", "sources", "software", "apps", "games",
        "steam", // the Steam client folder is a container of games, not an app
    };

    // Component folders: folded into their parent, flagged as cleanup candidates.
    private static readonly Dictionary<string, FolderKind> ComponentKinds =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["node_modules"] = FolderKind.Dependencies,
            [".venv"] = FolderKind.Dependencies,
            ["venv"] = FolderKind.Dependencies,
            ["__pycache__"] = FolderKind.Dependencies,
            [".git"] = FolderKind.Dependencies, // repo data; part of the project, not cleanup
            ["bin"] = FolderKind.BuildOutput,
            ["obj"] = FolderKind.BuildOutput,
            ["dist"] = FolderKind.BuildOutput,
            ["build"] = FolderKind.BuildOutput,
            ["cache"] = FolderKind.Cache,
            ["caches"] = FolderKind.Cache,
            [".cache"] = FolderKind.Cache,
            ["temp"] = FolderKind.Cache,
            ["tmp"] = FolderKind.Cache,
        };

    // File names/signatures that identify a project or asset type.
    private static readonly HashSet<string> InterestingFileNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "package.json", "pyproject.toml", "requirements.txt", "setup.py",
            "cargo.toml", "gemfile", "composer.json", "go.mod",
        };

    private static readonly HashSet<string> InterestingFileExts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".sln", ".csproj", ".vcxproj", ".uproject",
            ".prproj", ".drp", ".aep", ".fcpxml",
            ".safetensors", ".gguf", ".ckpt",
            ".vmdk", ".vhdx", ".vdi", ".vmx", ".ovf",
            ".acf",
        };

    private static readonly HashSet<string> ImageExts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".raw",
        };

    // ---------- Public API ----------

    public static Task<SmartScanResult> ScanAsync(IProgress<ScanProgress> progress, CancellationToken ct) =>
        Task.Run(() => ScanDrives(progress, ct));

    /// <summary>Scans a single root folder (drive root, or any folder for testing).</summary>
    public static SmartScanResult ScanFolder(DirectoryInfo root, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        var result = new SmartScanResult();
        var apps = LoadInstalledApps();

        DirectoryInfo[] tops;
        try { tops = root.GetDirectories(); }
        catch { tops = Array.Empty<DirectoryInfo>(); }

        var ctx = new ScanContext(progress, ct, apps, result) { Total = Math.Max(tops.Length, 1) };
        ScanTops(tops, ctx);

        result.DirectoriesScanned = ctx.Dirs;
        result.Folders.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        return result;
    }

    /// <summary>
    /// Processes one level of top-level folders. Each folder counts as one unit
    /// of overall progress — scanned or skipped — so the bar always reaches 100%.
    /// </summary>
    private static void ScanTops(DirectoryInfo[] tops, ScanContext ctx)
    {
        var roots = new List<DirInfo>();
        foreach (var top in tops)
        {
            ctx.Ct.ThrowIfCancellationRequested();
            try
            {
                if (ShouldSkip(top, topLevel: true))
                {
                    // Exception: Steam keeps a whole game library inside
                    // Program Files — descend into just that folder so the
                    // games there are still detected.
                    if (CriticalNames.Contains(top.Name))
                    {
                        var steam = Path.Combine(top.FullName, "Steam");
                        if (Directory.Exists(steam))
                        {
                            var steamInfo = Process(new DirectoryInfo(steam),
                                parentName: null, grandParentName: null, ctx);
                            roots.Add(steamInfo);
                        }
                    }
                    continue;
                }
                var info = Process(top, parentName: null, grandParentName: null, ctx);
                roots.Add(info);
            }
            catch (OperationCanceledException) { throw; }
            catch { /* unreadable */ }
            finally { ctx.UnitDone(); }
        }

        foreach (var root2 in roots)
            Collect(root2, ctx.Result.Folders);
    }

    private static SmartScanResult ScanDrives(IProgress<ScanProgress> progress, CancellationToken ct)
    {
        var combined = new SmartScanResult();
        var apps = LoadInstalledApps();

        var drives = DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable)
            .ToList();

        // Pre-count the work so the UI can show honest overall progress: one
        // unit = one top-level folder, and every drive's top level is known
        // after a single (cheap) directory listing.
        int total = 0;
        foreach (var drive in drives)
        {
            try { total += drive.RootDirectory.GetDirectories().Length; }
            catch { /* unreadable root */ }
        }
        if (total == 0) total = 1;

        var ctx = new ScanContext(progress, ct, apps, combined) { Total = total };

        foreach (var drive in drives)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                progress.Report(new ScanProgress(Math.Min(ctx.Done, total), total,
                    $"Scanning {drive.Name} {(string.IsNullOrEmpty(drive.VolumeLabel) ? "" : drive.VolumeLabel)}…"));

                DirectoryInfo[] tops;
                try { tops = drive.RootDirectory.GetDirectories(); }
                catch { tops = Array.Empty<DirectoryInfo>(); }
                ScanTops(tops, ctx);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { combined.Errors.Add($"{drive.Name}: {ex.Message}"); }
        }

        combined.DirectoriesScanned = ctx.Dirs;
        combined.Folders.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        return combined;
    }

    // ---------- Pass 1: measure + signature ----------

    private sealed class DirInfo
    {
        public required string Name { get; init; }
        public required string FullPath { get; init; }
        public long TotalBytes;
        public long DirectBytes;
        public List<DirInfo> Children { get; set; } = new();
        public Dictionary<string, int> ExtCounts = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> InterestingFiles = new(StringComparer.OrdinalIgnoreCase);
        public int Score;
        public FolderKind Kind;
        public bool IsComponent;
        public bool IsCleanup;
        public bool IsRoot => !IsComponent && Score >= RootThreshold;
    }

    private static DirInfo Process(DirectoryInfo dir, string? parentName, string? grandParentName, ScanContext ctx)
    {
        ctx.Dirs++;
        ctx.ReportIfDue(dir.FullName);
        ctx.Ct.ThrowIfCancellationRequested();

        var info = new DirInfo { Name = dir.Name, FullPath = dir.FullName };

        try
        {
            foreach (var file in dir.EnumerateFiles())
            {
                try
                {
                    info.DirectBytes += file.Length;
                    var ext = Path.GetExtension(file.Name);
                    if (ext.Length > 0)
                        info.ExtCounts[ext] = info.ExtCounts.TryGetValue(ext, out var n) ? n + 1 : 1;

                    if (InterestingFileNames.Contains(file.Name) ||
                        (ext.Length > 0 && InterestingFileExts.Contains(ext)))
                    {
                        if (info.InterestingFiles.Count < 64)
                            info.InterestingFiles.Add(file.Name);
                    }
                }
                catch { /* vanished */ }
            }
        }
        catch { /* access denied */ }

        bool steamChild = parentName == "common" && grandParentName == "steamapps";

        try
        {
            foreach (var sub in dir.EnumerateDirectories())
            {
                try
                {
                    if (ShouldSkip(sub, topLevel: false)) continue;
                    var child = Process(sub, dir.Name, parentName, ctx);
                    info.TotalBytes += child.TotalBytes;
                    if (ShouldRetain(child)) info.Children.Add(child);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* unreadable */ }
            }
        }
        catch { /* access denied */ }

        // Total = this folder's own files + everything below.
        info.TotalBytes += info.DirectBytes;

        // Keep only the largest children when a folder has hundreds.
        if (info.Children.Count > 400)
            info.Children = info.Children.OrderByDescending(c => c.TotalBytes).Take(400).ToList();

        EvaluateSignature(info, parentName, steamChild, ctx);
        return info;
    }

    private static bool ShouldRetain(DirInfo child) =>
        child.Children.Count > 0 || child.Score > 0 || child.TotalBytes >= RetainBytes || child.IsComponent;

    private static void EvaluateSignature(DirInfo info, string? parentName, bool steamChild, ScanContext ctx)
    {
        // Component folders are never roots; they fold into the parent.
        if (ComponentKinds.TryGetValue(info.Name, out var componentKind))
        {
            info.IsComponent = true;
            info.Kind = componentKind;
            info.IsCleanup = componentKind is FolderKind.Dependencies or FolderKind.BuildOutput or FolderKind.Cache;
            if (componentKind == FolderKind.Dependencies && info.Name == ".git")
                info.IsCleanup = false; // repo history is not regenerable
            return;
        }

        // Known containers are never logical roots — descend through them,
        // even when a registry entry points at them (e.g. the Steam client
        // folder itself, which holds games rather than being one app).
        if (ContainerNames.Contains(info.Name))
        {
            info.Score = 0;
            return;
        }

        // Steam library layout beats the registry: Steam registers its games
        // as ordinary applications, and a folder inside steamapps\common is
        // a game first and foremost.
        if (steamChild)
        {
            info.Score = 100;
            info.Kind = FolderKind.SteamGame;
            if (ctx.Apps.TryGetValue(Normalize(info.FullPath), out var steamAppName))
                info.InterestingFiles.Add($"__registered__:{steamAppName}");
            return;
        }

        // Registered installations beat heuristics.
        if (ctx.Apps.TryGetValue(Normalize(info.FullPath), out var appName))
        {
            info.Score = 100;
            info.Kind = FolderKind.Application;
            info.InterestingFiles.Add($"__registered__:{appName}");
            return;
        }

        int score = 0;
        FolderKind kind = FolderKind.StorageFolder;

        void Bump(int points, FolderKind k)
        {
            if (points > score) { score = points; kind = k; }
        }

        bool has(string name) => info.InterestingFiles.Contains(name);
        bool hasChild(string name) => info.Children.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        int extCount(string ext) => info.ExtCounts.TryGetValue(ext, out var n) ? n : 0;

        // Project manifests are the strongest self-signature a folder can have,
        // so they sit right at the root threshold; supporting structure (+10)
        // then lifts confident projects above it. A lone .git (40) stays
        // "possible" but not a confident root, per the confidence bands.
        if (hasChild(".git")) Bump(40, FolderKind.GitRepo);
        if (has("package.json")) Bump(50, FolderKind.JsProject);
        if (has("pyproject.toml") || has("requirements.txt") || has("setup.py") || hasChild(".venv"))
            Bump(50, FolderKind.PythonProject);
        if (info.InterestingFiles.Any(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase)))
            Bump(50, FolderKind.VsProject);
        if (has("cargo.toml")) Bump(50, FolderKind.RustProject);
        if (info.InterestingFiles.Any(f => f.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase)))
            Bump(55, FolderKind.UnrealProject);
        if (hasChild("Assets") && (hasChild("ProjectSettings") || hasChild("Packages")))
            Bump(55, FolderKind.UnityProject);
        if (info.InterestingFiles.Any(f => f.EndsWith(".prproj", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".drp", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".aep", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".fcpxml", StringComparison.OrdinalIgnoreCase)))
            Bump(50, FolderKind.MediaProject);
        if (info.InterestingFiles.Any(f => f.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase)))
            Bump(50, FolderKind.AiModels);
        if (info.InterestingFiles.Any(f => f.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".vdi", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase)
                                        || f.EndsWith(".ovf", StringComparison.OrdinalIgnoreCase)))
            Bump(50, FolderKind.VirtualMachine);

        // Installed applications: executables with supporting DLLs. A single
        // stray exe is not enough (spec: one exe does not make an app).
        int exes = extCount(".exe"), dlls = extCount(".dll");
        if (exes >= 1 && dlls >= 3) Bump(50, FolderKind.Application);
        else if (exes >= 1 && dlls >= 1) Bump(35, FolderKind.Application);
        if (info.InterestingFiles.Any(f => f.Contains("unins", StringComparison.OrdinalIgnoreCase)))
            score += 15;

        // Supporting structure nudges confidence.
        if (hasChild("src") || hasChild("Content") || hasChild("Config") || hasChild("Resources") || hasChild("Plugins"))
            score += 10;

        // Photo collections: mostly images, plenty of them.
        int images = ImageExts.Sum(extCount);
        int totalFiles = info.ExtCounts.Values.Sum();
        if (images >= 20 && totalFiles > 0 && images * 10 >= totalFiles * 7)
            Bump(20, FolderKind.PhotoCollection);

        info.Score = Math.Max(score, 0);
        info.Kind = kind;
    }

    // ---------- Pass 2: select logical roots, collapse overlaps ----------

    private static void Collect(DirInfo dir, List<SmartFolder> output)
    {
        var rootChildren = dir.Children.Where(c => c.IsRoot).ToList();

        // A logical folder with no logical children inside: report it.
        if (dir.IsRoot && rootChildren.Count == 0)
        {
            output.Add(MakeFolder(dir));
            return;
        }

        // A container of several independent projects: report the projects,
        // skip the container itself.
        if (rootChildren.Count > 0)
        {
            foreach (var child in rootChildren)
                output.Add(MakeFolder(child));
            return;
        }

        // Otherwise descend; if nothing inside qualifies, the folder itself is
        // the biggest thing we can say about it.
        int before = output.Count;
        foreach (var child in dir.Children)
            Collect(child, output);

        if (output.Count == before && dir.TotalBytes >= MinReportBytes)
            output.Add(MakeFolder(dir));
    }

    private static SmartFolder MakeFolder(DirInfo dir)
    {
        // Inside an application "bin" is the program itself; only a project can
        // rebuild its output or reinstall its packages.
        bool isProject = dir.Kind is FolderKind.GitRepo or FolderKind.JsProject or FolderKind.PythonProject
            or FolderKind.VsProject or FolderKind.RustProject or FolderKind.UnrealProject or FolderKind.UnityProject;
        bool isCleanup(DirInfo c) => c.IsCleanup && (isProject || c.Kind == FolderKind.Cache);

        var children = dir.Children
            .OrderByDescending(c => c.TotalBytes)
            .Take(MaxBreakdownChildren)
            .Select(c => new SmartChild(
                c.Name,
                c.TotalBytes,
                c.IsComponent ? GetLabel(c.Kind) : c.Name,
                isCleanup(c)))
            .ToList();

        if (dir.DirectBytes > 0)
            children.Add(new SmartChild("(files)", dir.DirectBytes, "Direct files", false));

        long cleanup = dir.Children.Where(isCleanup).Sum(c => c.TotalBytes);

        string? registered = dir.InterestingFiles
            .FirstOrDefault(f => f.StartsWith("__registered__:", StringComparison.Ordinal))
            ?.Substring("__registered__:".Length);

        // A Steam game stays "Steam game" even when Steam's registry entry
        // names it as an application.
        string kindLabel = dir.Kind == FolderKind.SteamGame
            ? GetLabel(dir.Kind)
            : registered is null ? GetLabel(dir.Kind) : $"Application ({registered})";

        return new SmartFolder
        {
            Path = dir.FullPath,
            Bytes = dir.TotalBytes,
            KindLabel = kindLabel,
            Confidence = dir.Score,
            Recommendation = GetRecommendation(dir.Kind),
            CleanupBytes = cleanup,
            Children = children,
        };
    }

    // ---------- Labels & recommendations ----------

    public static string GetLabel(FolderKind kind) => kind switch
    {
        FolderKind.Application => "Application",
        FolderKind.SteamGame => "Steam game",
        FolderKind.GitRepo => "Git repository",
        FolderKind.JsProject => "JavaScript project",
        FolderKind.PythonProject => "Python project",
        FolderKind.VsProject => "Visual Studio project",
        FolderKind.RustProject => "Rust project",
        FolderKind.UnrealProject => "Unreal project",
        FolderKind.UnityProject => "Unity project",
        FolderKind.MediaProject => "Media project",
        FolderKind.AiModels => "AI model collection",
        FolderKind.VirtualMachine => "Virtual machine",
        FolderKind.Cache => "Cache",
        FolderKind.Dependencies => "Dependencies",
        FolderKind.BuildOutput => "Build output",
        FolderKind.PhotoCollection => "Photo collection",
        _ => "Storage folder",
    };

    private static string GetRecommendation(FolderKind kind) => kind switch
    {
        FolderKind.Application =>
            "Remove with its official uninstaller rather than deleting files.",
        FolderKind.SteamGame =>
            "Uninstall through Steam so the library stays consistent.",
        FolderKind.Cache or FolderKind.Dependencies or FolderKind.BuildOutput =>
            "Usually regenerable — a cleanup candidate once you confirm the app can rebuild it.",
        FolderKind.PhotoCollection =>
            "Personal files — review manually before removing anything.",
        FolderKind.StorageFolder =>
            "No recognizable signature — manual review recommended.",
        _ =>
            "User project — review before removing; Recycle Bin applies where supported.",
    };

    // ---------- Skip rules & registry ----------

    private static bool ShouldSkip(DirectoryInfo dir, bool topLevel)
    {
        try
        {
            var attrs = dir.Attributes;
            if ((attrs & FileAttributes.ReparsePoint) != 0) return true;   // junctions double-count
            if (topLevel)
            {
                // At the top level, hidden/system means operating-system
                // territory; deeper down, hidden folders (like .git) are real
                // user data and must be measured.
                if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0) return true;
                if (CriticalNames.Contains(dir.Name)) return true;
            }
            return false;
        }
        catch { return true; }
    }

    private static string Normalize(string path) => path.TrimEnd('\\', '/').ToLowerInvariant();

    /// <summary>Install locations of registered apps, for +100 matches.</summary>
    private static Dictionary<string, string> LoadInstalledApps()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] paths =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        };

        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var path in paths)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                    using var key = baseKey.OpenSubKey(path);
                    if (key is null) continue;

                    foreach (var subName in key.GetSubKeyNames())
                    {
                        try
                        {
                            using var sub = key.OpenSubKey(subName);
                            if (sub?.GetValue("InstallLocation") is not string loc) continue;
                            if (sub?.GetValue("DisplayName") is not string name) continue;
                            if (string.IsNullOrWhiteSpace(loc) || string.IsNullOrWhiteSpace(name)) continue;
                            map[Normalize(loc)] = name.Trim();
                        }
                        catch { /* skip entry */ }
                    }
                }
                catch { /* hive unreadable */ }
            }
        }
        return map;
    }

    // ---------- Scan context ----------

    private sealed class ScanContext
    {
        private readonly IProgress<ScanProgress> _progress;
        private readonly DateTime _start = DateTime.UtcNow;
        private DateTime _lastReport = DateTime.MinValue;

        public CancellationToken Ct { get; }
        public Dictionary<string, string> Apps { get; }
        public SmartScanResult Result { get; }
        public long Dirs;

        /// <summary>Overall progress: areas finished out of areas in the whole scan.</summary>
        public int Total { get; set; } = 1;
        public int Done;

        public ScanContext(IProgress<ScanProgress> progress, CancellationToken ct,
                           Dictionary<string, string> apps, SmartScanResult result)
        {
            _progress = progress;
            Ct = ct;
            Apps = apps;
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