using System.IO;
using System.Runtime.InteropServices;

namespace FileCustodian;

/// <summary>
/// The user's personal folders where they really are. OneDrive backup and the
/// folder "Location" tab both move them, so building "profile\Documents" by hand
/// misses them.
/// </summary>
public static class KnownFolders
{
    private static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    public static string Downloads
    {
        get
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (SHGetKnownFolderPath(DownloadsId, 0, IntPtr.Zero, out buffer) == 0 &&
                    Marshal.PtrToStringUni(buffer) is { Length: > 0 } path)
                    return path;
            }
            catch { /* fall back to the conventional place */ }
            finally { Marshal.FreeCoTaskMem(buffer); }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    public static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public static string Documents => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    public static string Pictures => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
    public static string Videos => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
    public static string Music => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);

    /// <summary>The folders that exist, without repeats or folders nested in another one.</summary>
    public static List<string> Distinct(IEnumerable<string> folders)
    {
        var result = new List<string>();
        foreach (var folder in folders
                     .Where(f => !string.IsNullOrEmpty(f) && Directory.Exists(f))
                     .OrderBy(f => f.Length))
        {
            if (!result.Any(kept => PathRules.IsSameOrInside(folder, kept)))
                result.Add(folder);
        }
        return result;
    }
}
