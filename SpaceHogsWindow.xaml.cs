using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

namespace FileCustodian;

/// <summary>One row of the space-hogs result list.</summary>
public sealed class SpaceRow
{
    public required string FolderPath { get; init; }
    public required long Bytes { get; init; }
    public string SizeText => FileItem.FormatSize(Bytes);
}

public partial class SpaceHogsWindow
{
    private readonly ObservableCollection<SpaceRow> _rows = new();
    private CancellationTokenSource? _cts;
    private bool _scanning;

    public SpaceHogsWindow()
    {
        InitializeComponent();
        ResultsGrid.ItemsSource = _rows;
        // If the window is closed mid-scan, stop the scan — no point chewing
        // through drives for a window nobody is looking at.
        Closed += (s, _) => _cts?.Cancel();
        _ = StartScanAsync();
    }

    private async Task StartScanAsync()
    {
        if (_scanning) return;
        _scanning = true;
        _cts = new CancellationTokenSource();
        _rows.Clear();
        ScanButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        StatusText.Text = "Scanning…";

        // Progress<T> posts back on this window's UI thread automatically.
        var progress = new Progress<string>(msg => ProgressText.Text = msg);

        try
        {
            var result = await DiskScanner.ScanAsync(progress, _cts.Token);

            foreach (var candidate in result.Candidates
                         .OrderByDescending(c => c.Bytes)
                         .Take(200))
            {
                _rows.Add(new SpaceRow { FolderPath = candidate.Path, Bytes = candidate.Bytes });
            }

            StatusText.Text =
                $"Scanned {result.DirectoriesScanned:N0} folders — showing the " +
                $"{Math.Min(200, result.Candidates.Count)} largest" +
                (result.Errors.Count > 0
                    ? $". Some drives could not be read: {string.Join("  |  ", result.Errors)}"
                    : ".");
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

    private void Rescan_Click(object sender, RoutedEventArgs e) => _ = StartScanAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void ResultsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultsGrid.SelectedItem is SpaceRow row) Reveal(row.FolderPath);
    }

    private void RevealItem_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is SpaceRow row) Reveal(row.FolderPath);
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
}