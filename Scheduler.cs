using System.Diagnostics;
using System.IO;

namespace FileCustodian;

/// <summary>
/// The optional recurring scan. Windows Task Scheduler starts the app with
/// <see cref="BackgroundArgument"/>; that run saves a history snapshot, warns
/// when a drive is running out of space, and never deletes anything.
/// </summary>
public static class Scheduler
{
    public const string BackgroundArgument = "--background-scan";
    private const string TaskName = "File Custodian scan";
    private const double WarnDays = 14;

    /// <summary>Creates, replaces or removes the scheduled task ("daily", "weekly" or "off").</summary>
    public static bool Apply(string schedule) => schedule == "off"
        ? RunSchtasks("/Delete", "/F", "/TN", TaskName)
        : Environment.ProcessPath is { } exe &&
          RunSchtasks("/Create", "/F", "/TN", TaskName, "/SC", schedule.ToUpperInvariant(),
              "/ST", "12:00", "/TR", $"\"{exe}\" {BackgroundArgument}");

    private static bool RunSchtasks(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            return process is not null && process.WaitForExit(15_000) && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Scans, records the snapshot, and returns the warnings to show.</summary>
    public static async Task<List<string>> ScanAsync()
    {
        var result = await SmartScanner.ScanAsync(new Progress<ScanProgress>(), CancellationToken.None);
        return await Task.Run(() =>
        {
            HistoryStore.RecordScan(result.Folders.Select(SnapshotEntry.From), "scheduled");
            var history = HistoryStore.GetDriveHistory();
            var warnings = new List<string>();
            foreach (var meter in DriveMeterItem.Collect())
            {
                var trend = history.TryGetValue(meter.Letter, out var points) ? SpaceForecast.Compute(points) : null;
                if (Warning(meter.Letter, meter.FreeBytes, meter.TotalBytes, trend,
                        AppSettings.Load().LowSpacePercent) is { } warning)
                    warnings.Add(warning);
            }
            return warnings;
        });
    }

    public static string? Warning(string drive, long free, long total, SpaceTrend? trend, int lowPercent)
    {
        if (total <= 0) return null;
        bool low = free * 100.0 / total < lowPercent;
        bool soon = trend?.DaysUntilFull < WarnDays;
        if (!low && !soon) return null;
        return $"{drive} has {FileItem.FormatSize(free)} free of {FileItem.FormatSize(total)}." +
               (soon ? $" {SpaceForecast.Describe(trend)}" : "");
    }
}
