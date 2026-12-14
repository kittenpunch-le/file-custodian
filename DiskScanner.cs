using System.IO;

namespace FileCustodian;

/// <summary>A folder and the total number of bytes it holds (including subfolders).</summary>
public sealed record SpaceCandidate(string Path, long Bytes);

public sealed class DiskScanResult
{
    public List<SpaceCandidate> Candidates { get; } = new();
    public long DirectoriesScanned { get; set; }
    public List<string> Errors { get; } = new();
}

/// <summary>
/// Finds the folders using up the most space on the computer. System and
/// critical locations are never entered or counted: Windows, Program Files,
/// ProgramData, the Recycle Bin, System Volume Information, Recovery, Boot,
/// plus anything hidden or system-attributed and any junction/reparse point
/// (which would otherwise double-count). Root-level files (pagefile etc.)
/// are not counted either — only folders.
/// </summary>
public static class DiskScanner
{
    private const int MaxCandidateDepth = 2;      // report drive\Dir and drive\Dir\Sub
    private const double ProgressIntervalMs = 200;

    private static readonly HashSet<string> CriticalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "program files", "program files (x86)", "programdata",
        "$recycle.bin", "system volume information", "recovery", "boot",
        "perflogs", "documents and settings", "default", "default user",
        "defaultuser0", "$winreagent", "appdata",
    };

    public static Task<DiskScanResult> ScanAsync(IProgress<string> progress, CancellationToken ct) =>
        Task.Run(() => ScanDrives(progress, ct));

    private static DiskScanResult ScanDrives(IProgress<string> progress, CancellationToken ct)
    {
        var result = new DiskScanResult();
        foreach (var drive in DriveInfo.GetDrives())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                progress.Report($"Scanning {drive.Name} {(string.IsNullOrEmpty(drive.VolumeLabel) ? "" : drive.VolumeLabel)}…");
                ScanDirectory(drive.RootDirectory, progress, ct, result);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{drive.Name}: {ex.Message}");
            }
        }
        return result;
    }

    /// <summary>
    /// Scans one root folder (a drive root, or any folder for testing) and
    /// records its subfolders — up to two levels deep — as candidates.
    /// </summary>
    public static DiskScanResult ScanDirectory(
        DirectoryInfo root, IProgress<string> progress, CancellationToken ct, DiskScanResult? into = null)
    {
        var result = into ?? new DiskScanResult();
        var state = new ScanState(progress);

        DirectoryInfo[] tops;
        try { tops = root.GetDirectories(); }
        catch { tops = Array.Empty<DirectoryInfo>(); }

        foreach (var top in tops)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (ShouldSkip(top, topLevel: true)) continue;
                Walk(top, 1, state, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch { /* unreadable top-level folder */ }
        }

        result.Candidates.AddRange(state.Candidates);
        result.DirectoriesScanned += state.Dirs;
        return result;
    }

    /// <summary>Walks one folder and returns its total size including all subfolders.</summary>
    private static long Walk(DirectoryInfo dir, int depth, ScanState state, CancellationToken ct)
    {
        state.Dirs++;
        ct.ThrowIfCancellationRequested();
        state.ReportIfDue(dir.FullName);

        long total = 0;
        try
        {
            foreach (var file in dir.EnumerateFiles())
                try { total += file.Length; } catch { /* vanished */ }
        }
        catch { /* access denied */ }

        try
        {
            foreach (var sub in dir.EnumerateDirectories())
            {
                try
                {
                    if (ShouldSkip(sub, topLevel: false)) continue;
                    total += Walk(sub, depth + 1, state, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* unreadable subfolder */ }
            }
        }
        catch { /* access denied */ }

        if (depth <= MaxCandidateDepth)
            state.Candidates.Add(new SpaceCandidate(dir.FullName, total));
        return total;
    }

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
        catch
        {
            return true; // can't inspect it — play safe
        }
    }

    private sealed class ScanState
    {
        private readonly IProgress<string> _progress;
        private DateTime _lastReport = DateTime.MinValue;

        public List<SpaceCandidate> Candidates { get; } = new();
        public long Dirs;

        public ScanState(IProgress<string> progress) => _progress = progress;

        public void ReportIfDue(string path)
        {
            if ((DateTime.UtcNow - _lastReport).TotalMilliseconds < ProgressIntervalMs) return;
            _lastReport = DateTime.UtcNow;
            _progress.Report($"{path}   ({Dirs:N0} folders scanned)");
        }
    }
}