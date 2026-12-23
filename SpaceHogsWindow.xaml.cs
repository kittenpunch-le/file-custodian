using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FileCustodian;

/// <summary>One row of the results grid (smart or traditional mode).</summary>
public sealed class ScanRow
{
    public required string FolderPath { get; init; }
    public required long Bytes { get; init; }
    public string SizeText => FileItem.FormatSize(Bytes);
    public string KindLabel { get; init; } = "";
    public int Confidence { get; init; }
    public string ConfidenceText => Confidence > 0 ? $"{Confidence}/100" : "—";
    /// <summary>The detected logical unit, in smart mode; null in All-folders mode.</summary>
    public SmartFolder? Detail { get; init; }
}

/// <summary>One component row in the selected folder's breakdown.</summary>
public sealed class ChildRow
{
    public required string Name { get; init; }
    public required string SizeText { get; init; }
    public required double BarWidth { get; init; }
    public required Brush BarBrush { get; init; }
    public required string PercentText { get; init; }
}

public partial class SpaceHogsWindow
{
    private readonly ObservableCollection<ScanRow> _rows = new();
    private CancellationTokenSource? _cts;
    private bool _scanning;
    private bool _initialized;

    private static readonly Brush CleanupBrush = Frozen("#E8A33D");
    private static readonly Brush NormalBrush = Frozen("#3B82C4");

    public SpaceHogsWindow()
    {
        InitializeComponent();
        ResultsGrid.ItemsSource = _rows;
        // If the window is closed mid-scan, stop the scan — no point chewing
        // through drives for a window nobody is looking at.
        Closed += (s, _) => _cts?.Cancel();
        _initialized = true;
        _ = StartScanAsync();
    }

    private bool SmartMode => ModeBox.SelectedIndex == 0;

    private async Task StartScanAsync()
    {
        if (_scanning || !_initialized) return;
        _scanning = true;
        _cts = new CancellationTokenSource();
        _rows.Clear();
        HideBreakdown();
        ScanButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        StatusText.Text = "Scanning…";

        // Progress<T> posts back on this window's UI thread automatically.
        IProgress<ScanProgress> smartProgress = new Progress<ScanProgress>(p => ProgressText.Text = p.Text);
        IProgress<string> progress = new Progress<string>(msg => ProgressText.Text = msg);

        try
        {
            if (SmartMode)
            {
                var result = await SmartScanner.ScanAsync(smartProgress, _cts.Token);
                foreach (var folder in result.Folders.Where(f => !Exclusions.IsIgnored(f.Path)).Take(200))
                {
                    _rows.Add(new ScanRow
                    {
                        FolderPath = folder.Path,
                        Bytes = folder.Bytes,
                        KindLabel = folder.KindLabel,
                        Confidence = folder.Confidence,
                        Detail = folder,
                    });
                }
                StatusText.Text =
                    $"Smart scan: {result.DirectoriesScanned:N0} folders analysed — " +
                    $"{_rows.Count} logical unit(s) found" +
                    (result.Errors.Count > 0
                        ? $". Some drives could not be read: {string.Join("  |  ", result.Errors)}"
                        : ".");
            }
            else
            {
                var result = await DiskScanner.ScanAsync(progress, _cts.Token);
                foreach (var candidate in result.Candidates
                             .Where(c => !Exclusions.IsIgnored(c.Path))
                             .OrderByDescending(c => c.Bytes)
                             .Take(200))
                {
                    _rows.Add(new ScanRow { FolderPath = candidate.Path, Bytes = candidate.Bytes });
                }
                StatusText.Text =
                    $"Scanned {result.DirectoriesScanned:N0} folders — showing the " +
                    $"{_rows.Count} largest" +
                    (result.Errors.Count > 0
                        ? $". Some drives could not be read: {string.Join("  |  ", result.Errors)}"
                        : ".");
            }
            ProgressText.Text = "Done.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Scan cancelled.";
            ProgressText.Text = "";
        }
        finally
        {
            _scanning = false;
            ScanButton.IsEnabled = true;
            CancelButton.IsEnabled = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void ModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Re-scan when the user switches mode (not during InitializeComponent).
        if (_initialized && !_scanning) _ = StartScanAsync();
    }

    private void Rescan_Click(object sender, RoutedEventArgs e) => _ = StartScanAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    // ---------- Breakdown panel ----------

    private void ResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is ScanRow { Detail: not null } row)
            ShowBreakdown(row.Detail);
        else
            HideBreakdown();
    }

    private void ShowBreakdown(SmartFolder folder)
    {
        var name = System.IO.Path.GetFileName(folder.Path.TrimEnd('\\'));
        BreakdownHeading.Text =
            $"{name}  —  {folder.KindLabel} · {FileItem.FormatSize(folder.Bytes)} · confidence {folder.Confidence}/100";

        var advice = folder.Recommendation;
        if (folder.Reasons.Count > 0) advice = $"Detected from: {string.Join(", ", folder.Reasons)}.  {advice}";
        if (folder.Caution is not null) advice += $"  Note: {folder.Caution}.";
        if (folder.CleanupBytes > 0)
            advice += $"  Potential cleanup: {FileItem.FormatSize(folder.CleanupBytes)} of regenerable components (shown in amber).";
        BreakdownAdvice.Text = advice;

        var childRows = new List<ChildRow>();
        foreach (var child in folder.Children)
        {
            double pctOfFolder = folder.Bytes > 0 ? child.Bytes * 100.0 / folder.Bytes : 0;
            childRows.Add(new ChildRow
            {
                Name = child.Label == child.Name ? child.Name : $"{child.Name} · {child.Label}",
                SizeText = FileItem.FormatSize(child.Bytes),
                BarWidth = Math.Max(2, pctOfFolder / 100.0 * 160),
                BarBrush = child.Cleanup ? CleanupBrush : NormalBrush,
                PercentText = $"{pctOfFolder:0.#}% of folder",
            });
        }
        BreakdownList.ItemsSource = childRows;
        BreakdownPanel.Visibility = Visibility.Visible;
    }

    private void HideBreakdown()
    {
        BreakdownList.ItemsSource = null;
        BreakdownPanel.Visibility = Visibility.Collapsed;
    }

    // ---------- Explorer ----------

    private void ResultsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultsGrid.SelectedItem is ScanRow row) Reveal(row.FolderPath);
    }

    private void RevealItem_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is ScanRow row) Reveal(row.FolderPath);
    }

    private void UninstallItem_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is ScanRow row) ShellActions.Uninstall(this, row.FolderPath);
    }

    private static void Reveal(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                // Quoted so paths with spaces work.
                Arguments = $"\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // Ignore launch failures.
        }
    }

    private static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}