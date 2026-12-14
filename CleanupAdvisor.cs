using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;

namespace FileCustodian;

/// <summary>How safe a recommendation is to act on.</summary>
public enum CleanupRisk
{
    /// <summary>Regenerable or abandoned — safe to remove.</summary>
    Low,
    /// <summary>Usually safe, but may cost a rebuild or re-download.</summary>
    LowModerate,
    /// <summary>Potentially unnecessary — review before removing.</summary>
    Moderate,
    /// <summary>Never auto-selected — the user must compare and decide.</summary>
    Review,
}

/// <summary>The kind of junk a candidate belongs to.</summary>
public enum CleanupCategory
{
    TempFiles,
    AppCaches,
    CrashDumps,
    BuildArtifacts,
    Dependencies,
    OldInstallers,
    ObsoleteBackups,
    Duplicates,
}

/// <summary>
/// One cleanup recommendation: a specific file or folder that is likely
/// unnecessary, with why, what removing it would cost, and how safe that is.
/// Doubles as the recommendations-grid row model (IsSelected drives the
/// checkbox; low-risk items start selected).
/// </summary>
public sealed class CleanupCandidate : INotifyPropertyChanged
{
    public required string Path { get; init; }
    public required CleanupCategory Category { get; init; }
    public required CleanupRisk Risk { get; init; }
    public required long Bytes { get; init; }
    public required bool IsDirectory { get; init; }
    public DateTime Modified { get; init; }
    /// <summary>Why this is probably unnecessary.</summary>
    public required string Explanation { get; init; }
    /// <summary>What removing it would (or wouldn't) cost.</summary>
    public required string Consequence { get; init; }
    /// <summary>For duplicate groups: the copy suggested to keep.</summary>
    public string? KeepCopy { get; init; }

    public string Name => Path.TrimEnd('\\').Split('\\').Last();
    public string SizeText => FileItem.FormatSize(Bytes);
    public string ModifiedText => Modified.ToString("d MMM yyyy");
    public string CategoryLabel => CleanupAdvisor.GetLabel(Category);
    public string RiskLabel => CleanupAdvisor.GetRiskLabel(Risk);
    public string RiskBrushKey => Risk switch
    {
        CleanupRisk.Low => "FtRiskLow",
        CleanupRisk.LowModerate => "FtRiskLowModerate",
        CleanupRisk.Moderate => "FtRiskModerate",
        _ => "FtRiskReview",
    };

    /// <summary>Full "what if" text shown in the details pane and delete dialog.</summary>
    public string DetailText => $"{Explanation}\n\nIf removed: {Consequence}"
        + (KeepCopy is null ? "" : $"\n\nSuggested keep: {KeepCopy}");

    /// <summary>Low-risk items are pre-selected; everything else waits for review.</summary>
    public CleanupCandidate() { }
    private bool _isSelected = false;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Adapter for the shared recycle-bin checks and deletion helpers.</summary>
    public FileItem ToFileItem() => new()
    {
        FullPath = Path,
        SourceFolder = System.IO.Path.GetDirectoryName(Path) ?? "",
        IsDirectory = IsDirectory,
        SizeBytes = IsDirectory ? 0 : Bytes,
        Modified = Modified,
        Category = FileCategory.Folder,
    };

    public static CleanupCandidate Make(string path, CleanupCategory category, CleanupRisk risk,
                                        string explanation, string consequence, string? keepCopy = null)
    {
        bool isDir = Directory.Exists(path);
        long bytes = 0;
        DateTime modified = DateTime.MinValue;
        try
        {
            if (isDir)
            {
                bytes = FolderSizer.Collect(path);
                modified = Directory.GetLastWriteTime(path);
            }
            else
            {
                var fi = new FileInfo(path);
                bytes = fi.Length;
                modified = fi.LastWriteTime;
            }
        }
        catch { /* vanished or unreadable — size stays 0 */ }

        return new CleanupCandidate
        {
            Path = path,
            Category = category,
            Risk = risk,
            Bytes = bytes,
            IsDirectory = isDir,
            Modified = modified,
            Explanation = explanation,
            Consequence = consequence,
            KeepCopy = keepCopy,
            // Low-risk recommendations start ticked; anything riskier waits.
            IsSelected = risk == CleanupRisk.Low,
        };
    }
}

/// <summary>
/// Finds files and folders that are likely unnecessary — temp leftovers,
/// caches, crash dumps, build output, package dependencies, old installers,
/// superseded backups, duplicate media/documents — and estimates how much
/// storage each would free, without ever proposing to remove whole apps or
/// projects.
///
/// Every scan is defensive (access errors are skipped) and budgeted: the
/// dependency/artifact walk and the duplicate hash pass both run against a
/// time budget so the window stays responsive on large disks.
/// </summary>
public static class CleanupAdvisor
{
    private static readonly TimeSpan ProjectWalkBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DuplicateBudget = TimeSpan.FromSeconds(45);
    private const long DuplicateMaxFileBytes = 512L * 1024 * 1024;
    private const long DuplicateMaxFiles = 60_000;

    // Folders never entered when hunting build output / dependencies.
    private static readonly HashSet<string> WalkSkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "program files", "program files (x86)", "programdata",
        "$recycle.bin", "system volume information", "recovery", "boot",
        "appdata", "node_modules", ".git",
    };

    // Folder names that mean "build output" (regenerable by rebuilding).
    private static readonly HashSet<string> BuildArtifactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "target", "__pycache__", ".pytest_cache", ".mypy_cache",
    };

    // Folder names that mean "package dependencies" (regenerable by reinstalling).
    private static readonly HashSet<string> DependencyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".venv", "venv",
    };

    private static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".mp3", ".flac", ".wav", ".m4a",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md",
        ".zip", ".7z", ".rar",
    };

    // ---------- Public API ----------

    public static string GetLabel(CleanupCategory category) => category switch
    {
        CleanupCategory.TempFiles => "Temporary files",
        CleanupCategory.AppCaches => "Application caches",
        CleanupCategory.CrashDumps => "Crash dumps",
        CleanupCategory.BuildArtifacts => "Build artifacts",
        CleanupCategory.Dependencies => "Project dependencies",
        CleanupCategory.OldInstallers => "Old installers",
        CleanupCategory.ObsoleteBackups => "Obsolete backups",
        _ => "Duplicate files",
    };

    public static string GetRiskLabel(CleanupRisk risk) => risk switch
    {
        CleanupRisk.Low => "Low risk",
        CleanupRisk.LowModerate => "Low–moderate",
        CleanupRisk.Moderate => "Moderate",
        _ => "Requires review",
    };

    public static Task<List<CleanupCandidate>> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) =>
        Task.Run(() => Analyze(progress, ct));

    public static List<CleanupCandidate> Analyze(IProgress<string> progress, CancellationToken ct)
    {
        var results = new List<CleanupCandidate>();

        void Report(string text) { progress.Report(text); ct.ThrowIfCancellationRequested(); }

        Report("Checking temporary files…");
        results.AddRange(TempFiles());

        Report("Checking application and shader caches…");
        results.AddRange(AppCaches());

        Report("Checking crash dumps…");
        results.AddRange(CrashDumps());

        Report("Looking for build artifacts and dependencies…");
        results.AddRange(ProjectJunk(ct));

        Report("Looking for old installers…");
        results.AddRange(OldInstallers());

        Report("Looking for obsolete backups…");
        results.AddRange(ObsoleteBackups());

        Report("Hashing media and documents for duplicates…");
        results.AddRange(Duplicates(progress, ct));

        return results;
    }

    // ---------- Category: temporary files ----------

    private static IEnumerable<CleanupCandidate> TempFiles()
    {
        foreach (var root in TempRoots())
        foreach (var child in SafeChildren(root))
        {
            yield return CleanupCandidate.Make(child, CleanupCategory.TempFiles, CleanupRisk.Low,
                "Temporary file or folder — programs create these during installs and updates, and abandon most of them.",
                "Nothing known depends on it. Files currently in use will be skipped automatically.");
        }
    }

    private static IEnumerable<string> TempRoots()
    {
        var fromEnv = Environment.GetEnvironmentVariable("TEMP");
        if (!string.IsNullOrWhiteSpace(fromEnv) && Directory.Exists(fromEnv))
            yield return fromEnv;

        var windowsTemp = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        if (Directory.Exists(windowsTemp))
            yield return windowsTemp;
    }

    // ---------- Category: application caches ----------

    private static IEnumerable<CleanupCandidate> AppCaches()
    {
        const string explanation =
            "Browser or shader cache — apps rebuild it automatically as you use them.";
        const string consequence =
            "Pages, images and shaders reload from scratch the first time, so the first launch or page view is slightly slower. No accounts, settings or downloads are touched.";

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // Browser profile caches (Chrome, Edge, and anything else shaped like them).
        foreach (var browserRoot in new[]
        {
            Path.Combine(localAppData, @"Google\Chrome\User Data"),
            Path.Combine(localAppData, @"Microsoft\Edge\User Data"),
            Path.Combine(localAppData, @"BraveSoftware\Brave-Browser\User Data"),
        })
        {
            foreach (var profile in SafeDirectories(browserRoot))
            foreach (var cacheName in new[] { "Cache", "Code Cache", "GPUCache", "ShaderCache" })
            {
                var cache = Path.Combine(profile, cacheName);
                if (Directory.Exists(cache))
                    yield return CleanupCandidate.Make(cache, CleanupCategory.AppCaches, CleanupRisk.Low,
                        explanation, consequence);
            }
        }

        // Firefox keeps its cache in profile folders.
        var profilesRoot = Path.Combine(localAppData, @"Mozilla\Firefox\Profiles");
        foreach (var profile in SafeDirectories(profilesRoot))
        {
            var cache = Path.Combine(profile, "cache2");
            if (Directory.Exists(cache))
                yield return CleanupCandidate.Make(cache, CleanupCategory.AppCaches, CleanupRisk.Low,
                    explanation, consequence);
        }

        // GPU shader caches.
        foreach (var cache in new[]
        {
            Path.Combine(localAppData, @"NVIDIA\GLCache"),
            Path.Combine(localAppData, @"NVIDIA\DXCache"),
            Path.Combine(localAppData, @"NVIDIA Corporation\NV_Cache"),
            Path.Combine(localAppData, @"D3DSCache"),
            Path.Combine(localAppData, @"AMD\DxCache"),
        })
        {
            if (Directory.Exists(cache))
                yield return CleanupCandidate.Make(cache, CleanupCategory.AppCaches, CleanupRisk.Low,
                    "GPU shader cache — compiled shader programs games and apps reuse to start faster.",
                    consequence);
        }
    }

    // ---------- Category: crash dumps ----------

    private static IEnumerable<CleanupCandidate> CrashDumps()
    {
        const string explanation =
            "Memory dump or crash report — kept only to debug one specific past crash.";
        const string consequence =
            "You lose the ability to analyse that particular crash after the fact. Everyday use is unaffected.";

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        foreach (var dir in new[]
        {
            Path.Combine(localAppData, "CrashDumps"),
            Path.Combine(windows, "Minidump"),
            Path.Combine(localAppData, @"Microsoft\Windows\WER\ReportQueue"),
            Path.Combine(localAppData, @"Microsoft\Windows\WER\ReportArchive"),
        })
        {
            foreach (var child in SafeChildren(dir))
                yield return CleanupCandidate.Make(child, CleanupCategory.CrashDumps, CleanupRisk.Low,
                    explanation, consequence);
        }

        var memoryDump = Path.Combine(windows, "MEMORY.DMP");
        if (File.Exists(memoryDump))
            yield return CleanupCandidate.Make(memoryDump, CleanupCategory.CrashDumps, CleanupRisk.Low,
                explanation + " This is the full kernel memory dump from the last system crash.", consequence);
    }

    // ---------- Categories: build artifacts + dependencies (one walk) ----------

    private static IEnumerable<CleanupCandidate> ProjectJunk(CancellationToken ct)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var roots = new List<string>();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        roots.AddRange(SafeDirectories(profile).Where(d =>
            !string.Equals(Path.GetFileName(d), "AppData", StringComparison.OrdinalIgnoreCase)));
        foreach (var drive in DriveInfo.GetDrives()
                     .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable))
        {
            try
            {
                foreach (var dir in drive.RootDirectory.EnumerateDirectories())
                    roots.Add(dir.FullName);
            }
            catch { /* unreadable root */ }
        }

        foreach (var root in roots)
        {
            if (stopwatch.Elapsed > ProjectWalkBudget) break;
            ct.ThrowIfCancellationRequested();
            var found = new List<CleanupCandidate>();
            WalkForJunk(root, 0, stopwatch, ct, found);
            foreach (var item in found) yield return item;
        }

        // Accumulates instead of yielding: the per-subfolder try/catch can't
        // host a yield inside it.
        static void WalkForJunk(string dir, int depth,
            System.Diagnostics.Stopwatch stopwatch, CancellationToken ct, List<CleanupCandidate> output)
        {
            if (depth > 10) return;
            if (stopwatch.Elapsed > ProjectWalkBudget) return;

            DirectoryInfo[] subs;
            try { subs = new DirectoryInfo(dir).GetDirectories(); }
            catch { return; }

            foreach (var sub in subs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                    if (BuildArtifactNames.Contains(sub.Name))
                    {
                        output.Add(CleanupCandidate.Make(sub.FullName, CleanupCategory.BuildArtifacts,
                            CleanupRisk.LowModerate,
                            $"\"{sub.Name}\" folder — compiled build output, regenerated whenever the project is rebuilt.",
                            "The next build or run will be slower while it recompiles. Source code is untouched."));
                        continue; // never descend into build output
                    }

                    if (DependencyNames.Contains(sub.Name))
                    {
                        output.Add(CleanupCandidate.Make(sub.FullName, CleanupCategory.Dependencies,
                            CleanupRisk.Moderate,
                            $"\"{sub.Name}\" folder — installed package dependencies, regenerated by the project's package manager.",
                            "Reinstall with npm/pip/etc. when you need the project again — that costs internet bandwidth and time, but nothing is lost."));
                        continue; // never descend into dependencies
                    }

                    if (WalkSkipNames.Contains(sub.Name)) continue;
                }
                catch (OperationCanceledException) { throw; }
                catch { continue; }

                WalkForJunk(sub.FullName, depth + 1, stopwatch, ct, output);
            }
        }
    }

    // ---------- Category: old installers ----------

    private static IEnumerable<CleanupCandidate> OldInstallers()
    {
        foreach (var root in UserFolders())
        foreach (var file in SafeFiles(root))
        {
            // The per-file work lives in a plain method so the iterator's
            // yield never sits inside a try/catch.
            CleanupCandidate? candidate = OldInstallerCandidate(file);
            if (candidate is not null) yield return candidate;
        }
    }

    private static CleanupCandidate? OldInstallerCandidate(string file)
    {
        try
        {
            var fi = new FileInfo(file);
            if (fi.LastWriteTime > DateTime.Now.AddDays(-14)) return null; // recently downloaded — keep

            string ext = Path.GetExtension(file).ToLowerInvariant();
            string name = Path.GetFileName(file);
            bool looksLikeInstaller =
                ext is ".msi" or ".msu" ||
                name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("install", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("installer", StringComparison.OrdinalIgnoreCase) ||
                (ext == ".exe" && (name.Contains("web", StringComparison.OrdinalIgnoreCase)
                                   && name.Contains("setup", StringComparison.OrdinalIgnoreCase)));

            if (!looksLikeInstaller) return null;

            int days = (int)(DateTime.Now - fi.LastWriteTime).TotalDays;
            return CleanupCandidate.Make(file, CleanupCategory.OldInstallers, CleanupRisk.LowModerate,
                $"Installer downloaded {days} days ago — the program it installs is presumably already set up.",
                "If you ever need to reinstall that program, you'll download the installer again instead of running this copy.");
        }
        catch
        {
            return null; // vanished or unreadable
        }
    }

    // ---------- Category: obsolete backups ----------

    private static IEnumerable<CleanupCandidate> ObsoleteBackups()
    {
        foreach (var root in UserFolders())
        foreach (var file in SafeFiles(root))
        {
            CleanupCandidate? candidate = ObsoleteBackupCandidate(file);
            if (candidate is not null) yield return candidate;
        }
    }

    private static CleanupCandidate? ObsoleteBackupCandidate(string file)
    {
        try
        {
            var fi = new FileInfo(file);
            if (fi.LastWriteTime > DateTime.Now.AddDays(-7)) return null;

            string ext = Path.GetExtension(file).ToLowerInvariant();
            string name = Path.GetFileName(file);
            bool looksLikeBackup =
                ext is ".bak" or ".old" or ".bk2" ||
                name.EndsWith("~", StringComparison.Ordinal) ||
                name.Contains("backup", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(" (copy)", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(" - Copy", StringComparison.OrdinalIgnoreCase);

            if (!looksLikeBackup) return null;

            int days = (int)(DateTime.Now - fi.LastWriteTime).TotalDays;
            return CleanupCandidate.Make(file, CleanupCategory.ObsoleteBackups,
                CleanupRisk.Moderate,
                $"Looks like a backup or copied file from {days} days ago — usually superseded by the current version.",
                "You lose the older safety copy. Only remove this if you're sure the current version is the one you want.");
        }
        catch
        {
            return null; // vanished or unreadable
        }
    }

    // ---------- Category: duplicates ----------

    private static IEnumerable<CleanupCandidate> Duplicates(IProgress<string> progress, CancellationToken ct)
    {
        // Group candidate files by size first — different sizes can never match.
        var bySize = new Dictionary<long, List<string>>();
        long scanned = 0;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        foreach (var root in MediaFolders())
        {
            if (stopwatch.Elapsed > DuplicateBudget) break;
            foreach (var file in SafeFilesDeep(root))
            {
                ct.ThrowIfCancellationRequested();
                if (stopwatch.Elapsed > DuplicateBudget) break;
                if (++scanned > DuplicateMaxFiles) break;

                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length < 1024 || fi.Length > DuplicateMaxFileBytes) continue;
                    if (!MediaExts.Contains(Path.GetExtension(file))) continue;
                    if (!bySize.TryGetValue(fi.Length, out var list))
                        bySize[fi.Length] = list = new List<string>();
                    list.Add(file);
                }
                catch { /* vanished */ }
            }
        }

        // Within each same-size group, compare content hashes.
        using var sha = SHA256.Create();
        long hashed = 0;
        foreach (var group in bySize.Values)
        {
            if (group.Count < 2) continue;
            if (stopwatch.Elapsed > DuplicateBudget) break;

            var byHash = new Dictionary<string, List<string>>();
            foreach (var file in group)
            {
                ct.ThrowIfCancellationRequested();
                if (stopwatch.Elapsed > DuplicateBudget) break;
                if (++hashed > 4000) break;
                try
                {
                    using var stream = File.OpenRead(file);
                    var hash = Convert.ToBase64String(sha.ComputeHash(stream));
                    if (!byHash.TryGetValue(hash, out var list))
                        byHash[hash] = list = new List<string>();
                    list.Add(file);
                }
                catch { /* locked or vanished */ }
            }

            foreach (var copies in byHash.Values)
            {
                if (copies.Count < 2) continue;

                // Keep the oldest copy (shortest path breaks ties); the rest
                // are identical extras awaiting review.
                var keeper = copies
                    .OrderBy(f => { try { return File.GetLastWriteTime(f); } catch { return DateTime.MaxValue; } })
                    .ThenBy(f => f.Length)
                    .First();

                foreach (var copy in copies.Where(c => c != keeper))
                {
                    long copyBytes = 0;
                    try { copyBytes = new FileInfo(copy).Length; } catch { /* vanished */ }
                    progress.Report($"Duplicate found: {Path.GetFileName(copy)}");
                    yield return CleanupCandidate.Make(copy, CleanupCategory.Duplicates,
                        CleanupRisk.Review,
                        $"Byte-for-byte identical to another file ({FileItem.FormatSize(copyBytes)}).",
                        "Removing one copy frees space with no data loss as long as the kept copy stays. Review which one to keep first.",
                        keepCopy: keeper);
                }
            }
        }
    }

    // ---------- Shared helpers ----------

    private static IEnumerable<string> UserFolders()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var name in new[] { "Downloads", "Desktop", "Documents", "Public" })
        {
            var path = Path.Combine(profile, name);
            if (Directory.Exists(path)) yield return path;
        }
    }

    private static IEnumerable<string> MediaFolders()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var name in new[] { "Pictures", "Videos", "Documents", "Music" })
        {
            var path = Path.Combine(profile, name);
            if (Directory.Exists(path)) yield return path;
        }
    }

    private static IEnumerable<string> SafeChildren(string root)
    {
        List<string> children;
        try
        {
            children = Directory.EnumerateDirectories(root)
                .Concat(Directory.EnumerateFiles(root))
                .ToList();
        }
        catch
        {
            yield break; // access denied / vanished
        }
        foreach (var child in children) yield return child;
    }

    private static IEnumerable<string> SafeFiles(string root)
    {
        List<string> files;
        try { files = Directory.EnumerateFiles(root).ToList(); }
        catch { yield break; } // access denied / vanished
        foreach (var file in files) yield return file;
    }

    private static IEnumerable<string> SafeDirectories(string root)
    {
        List<string> dirs;
        try { dirs = Directory.EnumerateDirectories(root).ToList(); }
        catch { yield break; } // access denied / vanished
        foreach (var dir in dirs) yield return dir;
    }

    private static IEnumerable<string> SafeFilesDeep(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            List<string> files = new();
            List<string> subDirs = new();
            try
            {
                files.AddRange(Directory.EnumerateFiles(dir));
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var di = new DirectoryInfo(sub);
                    if ((di.Attributes & FileAttributes.ReparsePoint) == 0)
                        subDirs.Add(sub);
                }
            }
            catch
            {
                continue; // unreadable branch
            }

            // Yielded outside the try/catch — an iterator can't yield inside one.
            foreach (var file in files) yield return file;
            foreach (var sub in subDirs) stack.Push(sub);
        }
    }
}