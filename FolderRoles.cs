using System.IO;

namespace FileCustodian;

/// <summary>
/// Folders whose purpose is known from where they are: Windows' own, the ones
/// that merely hold other things, and the user's personal folders.
/// </summary>
public static class FolderRoles
{
    /// <summary>Top-level folders of any drive that belong to Windows. Never entered.</summary>
    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "windows.old", "programdata", "$recycle.bin", "system volume information",
        "recovery", "boot", "efi", "perflogs", "documents and settings", "msocache", "config.msi",
        "$winreagent", "$windows.~bt", "$windows.~ws", "$sysreset", "esd",
    };

    /// <summary>Parts of Program Files that belong to Windows or are shared by many programs.</summary>
    private static readonly HashSet<string> SharedProgramNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "common files", "windowsapps", "modifiablewindowsapps", "internet explorer", "windowspowershell",
        "microsoft.net", "reference assemblies", "installshield installation information",
        "uninstall information", "msbuild", "package cache",
    };

    /// <summary>Hold the user's own things; never one unit, whatever is lying in them.</summary>
    private static readonly HashSet<string> PersonalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "documents", "downloads", "desktop", "music", "pictures", "videos", "my documents",
    };

    /// <summary>Usually just hold other things, unless their contents clearly say otherwise.</summary>
    private static readonly HashSet<string> ContainerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "projects", "source", "sources", "src", "software", "apps", "programs", "games", "tools", "repos",
        "repositories", "code", "dev", "development", "workspace", "workspaces", "github", "gitlab",
        "portable", "portableapps", "steamlibrary", "epic games", "gog games", "xboxgames",
    };

    private static readonly HashSet<string> PersonalPaths = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            KnownFolders.Downloads, KnownFolders.Desktop, KnownFolders.Documents,
            KnownFolders.Pictures, KnownFolders.Videos, KnownFolders.Music,
        }
        .Where(p => p.Length > 0).Select(PathRules.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsNamedContainer(string name) => ContainerNames.Contains(name);

    public static bool IsProgramFiles(string name) =>
        name.Equals("Program Files", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase);

    public static bool IsSystemTopLevel(string name) => SystemNames.Contains(name);

    public static bool IsSharedProgramFolder(string name) =>
        SharedProgramNames.Contains(name) || name.StartsWith("Windows ", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for "…\AppData\Local" and its two siblings.</summary>
    public static bool IsAppDataRoot(string path) =>
        PathRules.Leaf(PathRules.Parent(path)).Equals("AppData", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for folders that can never be one app, project or collection:
    /// drives, profiles, personal folders and the roots of program folders.
    /// </summary>
    public static bool IsNeverUnit(string path)
    {
        path = PathRules.Normalize(path);
        string name = PathRules.Leaf(path);
        int depth = path.Count(c => c == '\\');
        if (depth == 0 || PersonalNames.Contains(name) || PersonalPaths.Contains(path)) return true;
        if (depth == 1 && (IsProgramFiles(name) || IsSystemTopLevel(name) ||
                           name.Equals("Users", StringComparison.OrdinalIgnoreCase))) return true;
        if (depth == 2 && PathRules.Leaf(PathRules.Parent(path)).Equals("Users", StringComparison.OrdinalIgnoreCase))
            return true; // somebody's profile
        if (name.Equals("AppData", StringComparison.OrdinalIgnoreCase) || IsAppDataRoot(path)) return true;
        if (IsAppDataRoot(PathRules.Parent(path)) &&
            (name.Equals("Programs", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("Packages", StringComparison.OrdinalIgnoreCase))) return true;
        return name.Equals("steamapps", StringComparison.OrdinalIgnoreCase) || IsSteamCommon(path);
    }

    public static bool IsSteamCommon(string path) =>
        PathRules.Leaf(path).Equals("common", StringComparison.OrdinalIgnoreCase) &&
        PathRules.Leaf(PathRules.Parent(path)).Equals("steamapps", StringComparison.OrdinalIgnoreCase);
}
