using System.IO;

namespace FileCustodian;

/// <summary>
/// The evidence rules behind the cleanup recommendations. A folder's name alone
/// never proves it is disposable — "bin" is build output next to a .csproj but
/// the program itself inside C:\xampp\mysql — so each rule also looks for the
/// thing that would regenerate the folder.
/// </summary>
public static class CleanupRules
{
    /// <summary>Temp items touched more recently than this may belong to a running installer.</summary>
    public static readonly TimeSpan TempMinAge = TimeSpan.FromHours(48);

    /// <summary>How many entries <see cref="IsStale"/> looks at before giving up.</summary>
    private const int StaleCheckCap = 20_000;

    private static readonly string[] DotNetProjects =
        { "*.csproj", "*.vbproj", "*.fsproj", "*.vcxproj", "*.sqlproj" };

    /// <summary>
    /// True when <paramref name="dir"/> is build output with the project that
    /// produces it right beside it.
    /// </summary>
    public static bool IsBuildArtifact(DirectoryInfo dir)
    {
        switch (dir.Name.ToLowerInvariant())
        {
            case "bin":
            case "obj":
                return dir.Parent is { } project && HasAny(project, DotNetProjects);
            case "target":
                return dir.Parent is { } cargo && HasAny(cargo, "Cargo.toml", "pom.xml", "build.sbt");
            // Only Python tooling ever creates these.
            case "__pycache__":
            case ".pytest_cache":
            case ".mypy_cache":
                return true;
            default:
                return false;
        }
    }

    /// <summary>True when <paramref name="dir"/> is a package folder a package manager can recreate.</summary>
    public static bool IsDependencyFolder(DirectoryInfo dir)
    {
        switch (dir.Name.ToLowerInvariant())
        {
            case "node_modules":
                if (dir.Parent is not { } project || !HasAny(project, "package.json")) return false;
                // Installed Electron apps ship resources\app\{package.json,node_modules};
                // there it is part of the program, not something npm can restore.
                return !(NameIs(project, "app") && project.Parent is { } parent && NameIs(parent, "resources"));
            case "venv":
            case ".venv":
                return File.Exists(Path.Combine(dir.FullName, "pyvenv.cfg"));
            default:
                return false;
        }
    }

    /// <summary>
    /// True when nothing in the item was created or written since
    /// <paramref name="cutoff"/>. Creation time counts too: extracted files keep
    /// their old modified date. Anything unreadable or too big to check fully
    /// counts as in use.
    /// </summary>
    public static bool IsStale(string path, DateTime cutoff)
    {
        try
        {
            if (File.Exists(path)) return !IsRecent(new FileInfo(path), cutoff);

            var root = new DirectoryInfo(path);
            if (!root.Exists || IsRecent(root, cutoff)) return false;

            int seen = 0;
            var stack = new Stack<DirectoryInfo>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                foreach (var entry in stack.Pop().EnumerateFileSystemInfos())
                {
                    if (++seen > StaleCheckCap || IsRecent(entry, cutoff)) return false;
                    if (entry is DirectoryInfo sub && (sub.Attributes & FileAttributes.ReparsePoint) == 0)
                        stack.Push(sub);
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRecent(FileSystemInfo item, DateTime cutoff) =>
        item.LastWriteTime > cutoff || item.CreationTime > cutoff;

    private static bool NameIs(DirectoryInfo dir, string name) =>
        string.Equals(dir.Name, name, StringComparison.OrdinalIgnoreCase);

    private static bool HasAny(DirectoryInfo dir, params string[] patterns)
    {
        try { return patterns.Any(p => dir.EnumerateFiles(p).Any()); }
        catch { return false; }
    }
}

/// <summary>
/// Detects files whose content lives only in the cloud (OneDrive "online-only"
/// and similar). Opening one downloads it, and deleting one frees no disk space
/// while removing it from the cloud — so scans leave them alone.
/// </summary>
public static class CloudFiles
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x0004_0000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x0040_0000;

    public static bool IsOnlineOnly(FileAttributes attributes) =>
        (attributes & (FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) != 0;
}
