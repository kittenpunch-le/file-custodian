using System.IO;

namespace FileCustodian;

/// <summary>
/// Finds the N largest files across every ready fixed/removable drive —
/// the "what is actually eating my disk" view, with no folder setup needed.
///
/// System and critical locations are never entered (Windows, Program Files,
/// ProgramData, Recycle Bin, …), hidden/system files and folders are skipped
/// as noise, junctions are not followed, and root-level system files
/// (pagefile, hiberfil) are never listed. Only the top N files are kept in
/// memory, so a multi-terabyte drive costs time, not RAM.
/// </summary>
public static class BigFileScanner
{
    private const double ProgressIntervalMs = 250;

    private static readonly HashSet<string> CriticalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "program files", "program files (x86)", "programdata",
        "$recycle.bin", "system volume information", "recovery", "boot",
        "perflogs", "documents and settings", "default", "default user",
        "defaultuser0", "$winreagent", "appdata",
    };

    public static Task<List<FileItem>> ScanAsync(int topN, IProgress<string> progress, CancellationToken ct) =>
        Task.Run(() => Scan(topN, progress, ct));

    private static List<FileItem> Scan(int topN, IProgress<string> progress, CancellationToken ct)
    {
        // Bounded list of the best files seen so far, with the current
        // minimum cached so replacements stay cheap.
        var top = new List<FileItem>(topN);
        long minSize = long.MinValue;
        long folders = 0;
        var lastReport = DateTime.MinValue;

        foreach (var drive in DriveInfo.GetDrives())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                progress.Report($"Scanning {drive.Name} {(string.IsNullOrEmpty(drive.VolumeLabel) ? "" : drive.VolumeLabel)}…");

                var stack = new Stack<DirectoryInfo>();
                try
                {
                    foreach (var dir in drive.RootDirectory.GetDirectories())
                        if (!ShouldSkipDir(dir, topLevel: true)) stack.Push(dir);
                }
                catch { /* drive unreadable */ }

                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var dir = stack.Pop();
                    folders++;

                    if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= ProgressIntervalMs)
                    {
                        lastReport = DateTime.UtcNow;
                        progress.Report($"{dir.FullName}   ({folders:N0} folders scanned)");
                    }

                    try
                    {
                        foreach (var file in dir.EnumerateFiles())
                        {
                            try
                            {
                                if ((file.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                                    continue;

                                var item = FileItem.FromFile(file.FullName, dir.FullName);
                                if (top.Count < topN)
                                {
                                    top.Add(item);
                                    if (top.Count == topN)
                                        minSize = top.Min(i => i.SizeBytes);
                                }
                                else if (item.SizeBytes > minSize)
                                {
                                    int weakest = 0;
                                    for (int i = 1; i < top.Count; i++)
                                        if (top[i].SizeBytes < top[weakest].SizeBytes) weakest = i;
                                    top[weakest] = item;
                                    minSize = item.SizeBytes;
                                }
                            }
                            catch { /* vanished or unreadable */ }
                        }
                    }
                    catch { /* access denied */ }

                    try
                    {
                        foreach (var sub in dir.EnumerateDirectories())
                            if (!ShouldSkipDir(sub, topLevel: false)) stack.Push(sub);
                    }
                    catch { /* access denied */ }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* drive not answerable */ }
        }

        return top.OrderByDescending(i => i.SizeBytes).ToList();
    }

    private static bool ShouldSkipDir(DirectoryInfo dir, bool topLevel)
    {
        try
        {
            var attrs = dir.Attributes;
            if ((attrs & FileAttributes.ReparsePoint) != 0) return true;          // junctions double-count
            if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0) return true; // noise for a "biggest files" view
            if (topLevel && CriticalNames.Contains(dir.Name)) return true;
            return false;
        }
        catch { return true; }
    }
}