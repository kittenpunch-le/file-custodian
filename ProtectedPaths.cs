using System.IO;

namespace FileCustodian;

/// <summary>
/// Locations no window may move to the Recycle Bin, whatever was selected:
/// drives, Windows itself, and the folders that hold everyone's programs and
/// personal files. What is inside those (except Windows) is still fair game.
/// </summary>
public static class ProtectedPaths
{
    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    /// <summary>Junk the app does offer from inside the Windows folder.</summary>
    private static readonly string[] WindowsJunk = { "Temp", "Minidump", "MEMORY.DMP" };

    private static readonly string[] Roots = new[]
        {
            Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData,
        }
        .Select(Environment.GetFolderPath)
        .Concat(new[]
        {
            KnownFolders.Downloads, KnownFolders.Desktop, KnownFolders.Documents,
            KnownFolders.Pictures, KnownFolders.Videos, KnownFolders.Music,
        })
        .Where(p => p.Length > 0)
        .ToArray();

    public static bool IsProtected(string path) => IsProtected(path, Windows, Roots);

    public static bool IsProtected(string path, string windows, IReadOnlyList<string> roots)
    {
        if (PathRules.Normalize(path).Length <= 2) return true; // "C:"
        if (windows.Length > 0 && PathRules.IsSameOrInside(path, windows))
            return !WindowsJunk.Any(j => PathRules.IsSameOrInside(path, $@"{windows}\{j}")) ||
                   PathRules.Normalize(path).Equals($@"{windows}\Temp", StringComparison.OrdinalIgnoreCase);
        return roots.Any(root => PathRules.IsSameOrInside(root, path));
    }
}
