using System.IO;
using System.Windows.Media;

namespace FileCustodian;

/// <summary>
/// One drive's usage for the meter strip: capacity, used/free in GB, and a
/// colour-coded fill bar.
/// </summary>
public sealed class DriveMeterItem
{
    private const double BarMaxWidth = 110;

    private static readonly Brush GreenBrush = Freeze(Color.FromRgb(46, 158, 91));   // < 75% full
    private static readonly Brush AmberBrush = Freeze(Color.FromRgb(222, 160, 46));  // 75–90%
    private static readonly Brush RedBrush = Freeze(Color.FromRgb(204, 68, 68));     // > 90%

    public required string Letter { get; init; }          // "C:"
    public string Label { get; init; } = "";
    public required long TotalBytes { get; init; }
    public required long UsedBytes { get; init; }

    public long FreeBytes => TotalBytes - UsedBytes;
    public double Percent => TotalBytes > 0 ? UsedBytes * 100.0 / TotalBytes : 0;

    public string Text =>
        $"{FileItem.FormatSize(UsedBytes)} / {FileItem.FormatSize(TotalBytes)} ({Percent:0}%)";

    public double BarWidth => Math.Max(3, Percent / 100.0 * BarMaxWidth);

    public Brush BarBrush => Percent < 75 ? GreenBrush : Percent < 90 ? AmberBrush : RedBrush;

    public string Tooltip =>
        $"{(string.IsNullOrEmpty(Label) ? "Drive" : Label)} ({Letter})\n" +
        $"{Percent:0.#}% full — {FileItem.FormatSize(UsedBytes)} used, " +
        $"{FileItem.FormatSize(FreeBytes)} free of {FileItem.FormatSize(TotalBytes)}";

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Every ready fixed/removable drive. Unreadable drives are skipped silently.</summary>
    public static List<DriveMeterItem> Collect()
    {
        var list = new List<DriveMeterItem>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;

                long total = drive.TotalSize;
                long used = total - drive.TotalFreeSpace;
                list.Add(new DriveMeterItem
                {
                    Letter = drive.Name,
                    Label = drive.VolumeLabel,
                    TotalBytes = total,
                    UsedBytes = used,
                });
            }
            catch
            {
                // Drive not answerable (sleeping/network-ish) — skip it.
            }
        }
        return list;
    }
}