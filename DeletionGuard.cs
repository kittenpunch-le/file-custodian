using System.IO;

namespace FileCustodian;

/// <summary>
/// The last word on what may go to the Recycle Bin. <see cref="CleanupService"/>
/// asks it for every item, so no window, recommendation or misjudged folder can
/// remove Windows, an installed program, another user's files or the user's keys.
/// </summary>
public static class DeletionGuard
{
    /// <summary>The places the rules need to know, separate so they can be tested.</summary>
    public sealed record Places(string Windows, string Profile, IReadOnlyList<string> Roots, InstallCatalog Programs);

    /// <summary>Junk the app does offer from inside the Windows folder.</summary>
    private static readonly string[] WindowsJunk = { @"\Temp\", @"\Minidump\", @"\MEMORY.DMP" };

    /// <summary>Credentials, keys and Windows' own per-user data, relative to the profile.</summary>
    private static readonly string[] ProfileSecrets =
    {
        ".ssh", ".gnupg", ".aws", ".azure", ".kube", @"AppData\Roaming\Microsoft", @"AppData\Roaming\gnupg",
        @"AppData\Local\Microsoft\Credentials", @"AppData\Local\Microsoft\Vault",
        @"AppData\Local\Microsoft\Windows", @"AppData\Local\Microsoft\WindowsApps",
    };

    /// <summary>Exceptions to <see cref="ProfileSecrets"/>: crash reports and web cache.</summary>
    private static readonly string[] ProfileJunk =
    {
        @"AppData\Local\Microsoft\Windows\WER\ReportQueue\", @"AppData\Local\Microsoft\Windows\WER\ReportArchive\",
        @"AppData\Local\Microsoft\Windows\INetCache\",
    };

    /// <summary>Shared parents inside the profile: fine to clean in, not to remove.</summary>
    private static readonly string[] ProfileParents =
    {
        "AppData", @"AppData\Local", @"AppData\LocalLow", @"AppData\Roaming", @"AppData\Local\Microsoft",
        @"AppData\Local\Packages", @"AppData\Local\Programs", @"AppData\Local\Temp",
    };

    private static readonly HashSet<string> BinaryExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".ocx", ".drv",
    };

    private static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);

    private static readonly string[] SpecialRoots = new[]
        {
            Folder(Environment.SpecialFolder.Windows), Folder(Environment.SpecialFolder.ProgramFiles),
            Folder(Environment.SpecialFolder.ProgramFilesX86), Folder(Environment.SpecialFolder.CommonApplicationData),
            Folder(Environment.SpecialFolder.UserProfile), Folder(Environment.SpecialFolder.ApplicationData),
            Folder(Environment.SpecialFolder.LocalApplicationData),
            KnownFolders.Downloads, KnownFolders.Desktop, KnownFolders.Documents,
            KnownFolders.Pictures, KnownFolders.Videos, KnownFolders.Music,
        }
        .Where(p => p.Length > 0).ToArray();

    /// <summary>Why this item must stay, or null when it may be moved to the Recycle Bin.</summary>
    public static string? WhyBlocked(string path)
    {
        // Short names and ".." must not slip past comparisons by text.
        try { path = Path.GetFullPath(path); }
        catch { return "the path can't be read"; }

        var places = new Places(Folder(Environment.SpecialFolder.Windows),
            Folder(Environment.SpecialFolder.UserProfile), SpecialRoots, InstallCatalog.Current);
        return ByLocation(path, places) ?? ByContents(path, places);
    }

    /// <summary>The rules that only need the path.</summary>
    public static string? ByLocation(string path, Places places)
    {
        path = PathRules.Normalize(path);
        var parts = path.Split('\\');
        if (parts.Length < 2) return "it is a whole drive";

        if (places.Windows.Length > 0 && PathRules.IsSameOrInside(path, places.Windows))
            return WindowsJunk.Any(junk => IsBelowOrFile(path, PathRules.Normalize(places.Windows) + junk))
                ? null : "it is part of Windows";
        if (FolderRoles.IsSystemTopLevel(parts[1])) return "it is part of Windows";
        if (parts.Length == 2 && IsBootFile(parts[1])) return "Windows needs it to start or run";
        if (FolderRoles.IsProgramFiles(parts[1]))
            return "it is an installed program — use Uninstall instead";
        if (parts.Any(p => p.StartsWith("NTUSER.DAT", StringComparison.OrdinalIgnoreCase) ||
                           p.StartsWith("UsrClass.dat", StringComparison.OrdinalIgnoreCase)))
            return "it holds a user's Windows settings";

        if (places.Roots.Any(root => PathRules.IsSameOrInside(root, path)))
            return "it holds your personal folders or everyone's programs";

        if (places.Profile.Length > 0)
        {
            var profile = PathRules.Normalize(places.Profile);
            if (PathRules.IsSameOrInside(path, profile))
            {
                if (ProfileParents.Any(p => path.Equals($@"{profile}\{p}", StringComparison.OrdinalIgnoreCase)))
                    return "many programs keep their data in it";
                if (ProfileSecrets.Any(s => PathRules.IsSameOrInside(path, $@"{profile}\{s}") ||
                                            PathRules.IsSameOrInside($@"{profile}\{s}", path)) &&
                    !ProfileJunk.Any(j => IsBelowOrFile(path, $@"{profile}\{j}")))
                    return "it holds keys, passwords or Windows settings";
            }
            else if (PathRules.IsSameOrInside(path, PathRules.Parent(profile)))
            {
                // C:\Users\{someone else}; what is inside Public is shared.
                var other = path[(PathRules.Parent(profile).Length + 1)..];
                if (!other.StartsWith(@"Public\", StringComparison.OrdinalIgnoreCase))
                    return "it belongs to another user of this computer";
            }
        }

        foreach (var program in places.Programs.Programs)
        {
            // With the uninstaller gone, the folder is a leftover and deleting is the only way.
            if (program.Uninstaller is null) continue;
            if (PathRules.IsSameOrInside(program.Folder, path))
                return PathRules.Normalize(program.Folder).Equals(path, StringComparison.OrdinalIgnoreCase)
                    ? $"{program.Name} is installed here — use Uninstall instead"
                    : $"an installed program is inside it ({program.Name})";
            if (PathRules.IsSameOrInside(path, program.Folder) && BinaryExts.Contains(Path.GetExtension(parts[^1])))
                return $"{program.Name} needs it to run";
        }
        return null;
    }

    /// <summary>The rules that have to look at the disk.</summary>
    private static string? ByContents(string path, Places places)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            // The pair Windows puts on the files it hides even from "show hidden files".
            const FileAttributes system = FileAttributes.Hidden | FileAttributes.System;
            if ((attributes & system) == system) return "Windows marks it as a protected system file";
            if ((attributes & FileAttributes.Directory) == 0) return null;

            if (InstalledApps.FindUninstaller(path) is { } app)
                return $"{app.AppName} is installed here — use Uninstall instead";
            if (HoldsSteamLibrary(path)) return "it holds installed Steam games — uninstall them in Steam";
            if (PathRules.Leaf(PathRules.Parent(path)).Equals("XboxGames", StringComparison.OrdinalIgnoreCase) ||
                Directory.Exists(Path.Combine(path, "XboxGames")))
                return "it is managed by the Xbox app — uninstall it there";
            if (File.Exists(Path.Combine(path, "System32", "ntoskrnl.exe")))
                return "it is a Windows installation";

            // The parts of an installed program that make it run.
            if (places.Programs.Programs.FirstOrDefault(p => p.Uninstaller is not null &&
                    PathRules.IsSameOrInside(path, p.Folder)) is { } host &&
                Directory.EnumerateFiles(path).Any(f => BinaryExts.Contains(Path.GetExtension(f))))
                return $"{host.Name} needs it to run";
            return null;
        }
        catch
        {
            return "it can't be checked (gone, or access denied)";
        }
    }

    private static bool HoldsSteamLibrary(string path)
    {
        string library = PathRules.Leaf(path).Equals("steamapps", StringComparison.OrdinalIgnoreCase) ? path
            : FolderRoles.IsSteamCommon(path) ? Path.GetDirectoryName(path)!
            : Path.Combine(path, "steamapps");
        return Directory.Exists(library) && Directory.EnumerateFiles(library, "appmanifest_*.acf").Any();
    }

    /// <summary>
    /// <paramref name="place"/> ending in "\" means what is inside it, but not
    /// the folder itself; otherwise the file with that path.
    /// </summary>
    private static bool IsBelowOrFile(string path, string place) =>
        place.EndsWith('\\')
            ? path.Length > place.Length && path.StartsWith(place, StringComparison.OrdinalIgnoreCase)
            : path.Equals(place, StringComparison.OrdinalIgnoreCase);

    private static bool IsBootFile(string name) =>
        name.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("bootmgr", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("DumpStack.log", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("BOOTNXT", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ntldr", StringComparison.OrdinalIgnoreCase);

    /// <summary>Something worth knowing before removing an item that may be removed.</summary>
    public static string? Caution(string path)
    {
        var parts = PathRules.Normalize(path).Split('\\');
        int appData = Array.FindIndex(parts, p => p.Equals("AppData", StringComparison.OrdinalIgnoreCase));
        if (appData < 0 || appData + 2 >= parts.Length) return null;
        bool isTemp = parts[appData + 2].Equals("Temp", StringComparison.OrdinalIgnoreCase);
        bool isCache = parts.Skip(appData + 2).Any(p => p.Contains("cache", StringComparison.OrdinalIgnoreCase));
        return isTemp || isCache ? null : "may hold a program's settings, sign-ins or saved games";
    }
}
