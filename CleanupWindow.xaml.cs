using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualBasic.FileIO;

namespace FileCustodian;

/// <summary>
/// Intelligent cleanup recommendations: categories of files that are likely
/// unnecessary (temp leftovers, caches, crash dumps, build output, package
/// dependencies, old installers, superseded backups, duplicates), each with
/// an explanation, a size estimate, and the consequence of removing it.
///
/// Low-risk items are pre-selected; riskier ones wait for review. Deletion
/// uses the same guarded Recycle-Bin flow as the rest of the app, and what
/// gets recovered is logged into the storage history.
/// </summary>
public partial class CleanupWindow
{
    private readonly ObservableCollection<CleanupCandidate> _items = new();
    private List<CleanupCandidate>? _pendingDelete;
    /// <summary>File count from the last confirmation preview (for the action log).</summary>
    private long _lastPreviewFiles;
    /// <summary>The background preview computation, awaited at confirm time so
    /// the logged file count is ready even if the user confirms instantly.</summary>
    private Task? _previewTask;
    private CancellationTokenSource? _scanCts;

    public CleanupWindow()
    {
        InitializeComponent();
        CleanupGrid.ItemsSource = _items;
        _items.CollectionChanged += (_, _) => UpdateStatus();
        GridTools.AttachDragSelect(CleanupGrid);
        GridTools.AttachClickSelection(CleanupGrid);
        CleanupGrid.SelectionChanged += CleanupGrid_SelectionChanged;
        // Closing mid-analysis shouldn't leave the background walk chewing
        // through drives for a window nobody can see.
        Closing += (_, _) => _scanCts?.Cancel();
        _ = AnalyzeAsync();
    }

    // ---------- Analysis ----------

    private async Task AnalyzeAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var cts = _scanCts;
        var ct = cts.Token;

        RefreshButton.IsEnabled = false;
        CleanupGrid.IsEnabled = false;
        ScanBar.Visibility = Visibility.Visible;
        StatusText.Text = "Analysing…";
        TotalsText.Text = "Analysing…";

        IProgress<string> progress = new Progress<string>(text =>
        {
            // A superseded analysis must not write status over the new one.
            if (!ct.IsCancellationRequested && ReferenceEquals(_scanCts, cts))
                StatusText.Text = text;
        });

        try
        {
            var results = await CleanupAdvisor.AnalyzeAsync(progress, ct);
            if (ct.IsCancellationRequested) return;

            _items.Clear();
            // Categories in the order the user thinks about them, biggest first inside.
            foreach (var item in results
                         .OrderBy(c => (int)c.Category)
                         .ThenByDescending(c => c.Bytes))
            {
                item.PropertyChanged += Item_PropertyChanged;
                _items.Add(item);
            }

            StatusText.Text = _items.Count > 0
                ? $"{_items.Count} recommendation(s) — {_items.Count(c => c.Risk == CleanupRisk.Low)} low-risk"
                : "Nothing found that looks unnecessary — your drives are already tidy.";
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_scanCts, cts))
                StatusText.Text = "Analysis cancelled.";
        }
        finally
        {
            // Only the analysis that is still current restores the UI; a
            // superseded one finishing late must not re-enable controls or
            // hide the bar while the new scan runs.
            if (ReferenceEquals(_scanCts, cts))
            {
                ScanBar.Visibility = Visibility.Collapsed;
                CleanupGrid.IsEnabled = true;
                RefreshButton.IsEnabled = true;
                UpdateStatus();
            }
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = AnalyzeAsync();

    // ---------- Selection helpers ----------

    private void SelectLowRisk_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items)
            item.IsSelected = item.Risk == CleanupRisk.Low;
        UpdateStatus();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items)
            item.IsSelected = false;
        UpdateStatus();
    }

    private void CleanupGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CleanupGrid.SelectedItem is CleanupCandidate item)
        {
            DetailName.Text = item.Name;
            DetailName.ToolTip = item.Path;
            DetailRisk.Text = $"{item.CategoryLabel} — {item.RiskLabel} — {item.SizeText}";
            DetailRisk.Foreground = (System.Windows.Media.Brush)Application.Current.Resources[item.RiskBrushKey];
            DetailText.Text = item.DetailText;
        }
    }

    // ---------- Status ----------

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CleanupCandidate.IsSelected))
            Dispatcher.BeginInvoke(UpdateStatus);
    }

    private void UpdateStatus()
    {
        long totalBytes = _items.Sum(i => i.Bytes);
        var selected = _items.Where(i => i.IsSelected).ToList();
        long selectedBytes = selected.Sum(i => i.Bytes);
        long lowRiskBytes = _items.Where(i => i.Risk == CleanupRisk.Low).Sum(i => i.Bytes);

        TotalsText.Text = _items.Count == 0
            ? "No recommendations"
            : $"Recoverable: {FileItem.FormatSize(totalBytes)}  •  Low-risk: {FileItem.FormatSize(lowRiskBytes)}" +
              (selected.Count > 0 ? $"  •  Selected: {selected.Count} item(s), {FileItem.FormatSize(selectedBytes)}" : "");

        DeleteSelectedButton.IsEnabled = selected.Count > 0;
        DeleteButtonText.Text = selected.Count > 0
            ? $"Move {selected.Count} selected ({FileItem.FormatSize(selectedBytes)})"
            : "Move selected to Recycle Bin";
    }

    // ---------- Guarded deletion (same pattern as the other windows) ----------

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;

        // Anything the Recycle Bin can't take is skipped, not permanently
        // deleted — File Custodian never deletes permanently.
        var tooBig = selected.Where(i => !RecycleBin.CanSend(i.ToFileItem())).ToList();
        _pendingDelete = selected.Except(tooBig).ToList();
        var movable = _pendingDelete;

        long totalBytes = movable.Sum(i => i.Bytes);
        var riskMix = movable
            .GroupBy(i => i.RiskLabel)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Count():N0}× {g.Key}");
        DeleteSummaryText.Text = movable.Count > 0
            ? $"You are about to move {movable.Count} item(s) ({FileItem.FormatSize(totalBytes)}) to the Recycle Bin.\n" +
              $"Risk mix: {string.Join(", ", riskMix)}.\n" +
              "Everything movable goes to the Recycle Bin and can be restored from there — " +
              "File Custodian never deletes permanently. Please confirm below."
            : "None of the selected items can be moved to the Recycle Bin — " +
              "see the warning below. They have not been touched.";

        if (tooBig.Count > 0)
        {
            var names = string.Join(", ", tooBig.Take(5).Select(i => i.Name))
                        + (tooBig.Count > 5 ? $" and {tooBig.Count - 5} more" : "");
            DeleteWarningText.Text =
                $"⚠  {tooBig.Count} item(s) too large for the Recycle Bin (or on a drive " +
                $"without one) will be skipped — moving them would delete them permanently: {names}";
            DeleteWarningText.Visibility = Visibility.Visible;
        }
        else
        {
            DeleteWarningText.Visibility = Visibility.Collapsed;
        }

        DeletePreviewList.ItemsSource = movable
            .Select(i => $"{(i.IsDirectory ? "📁" : "📄")}  {i.Name}   ({i.SizeText})   —   {i.CategoryLabel}")
            .ToList();

        // Consequence preview: file count, owners and the protected/skipped
        // list. The count walks the trees, so it runs in the background.
        _lastPreviewFiles = 0;
        PreviewFilesText.Text = "Counting…";
        PreviewReclaimText.Text = FileItem.FormatSize(totalBytes);
        PreviewAppsText.Text = "…";
        PreviewProtectedText.Text = tooBig.Count == 0
            ? "None — every selected item can go to the Recycle Bin."
            : $"{tooBig.Count} item(s) will be skipped (too large for the Recycle Bin): {string.Join(", ", tooBig.Take(3).Select(i => i.Name))}{(tooBig.Count > 3 ? "…" : "")}";

        _previewTask = Task.Run(() =>
        {
            long files = 0;
            bool capped = false;
            var apps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in movable)
            {
                files += CountFiles(item.Path, item.IsDirectory, ref capped);
                var owner = AppOwnerFor(item.Path);
                if (owner.Length > 0) apps.Add(owner);
            }
            _lastPreviewFiles = files;
            string appsText = apps.Count == 0
                ? "No known applications identified from the paths."
                : string.Join(", ", apps.Take(6)) + (apps.Count > 6 ? $" and {apps.Count - 6} more" : "");
            Dispatcher.BeginInvoke(() =>
            {
                PreviewFilesText.Text = capped ? $"{files:N0}+ files" : $"{files:N0} file(s)";
                PreviewAppsText.Text = appsText;
            });
        });

        ConfirmDeleteButton.IsEnabled = movable.Count > 0;
        DeleteProgressPanel.Visibility = Visibility.Collapsed;
        DeleteOverlay.Visibility = Visibility.Visible;
    }

    private const int FileCountCap = 200_000;

    /// <summary>Counts the files under a path (directories recursively), capped.</summary>
    private static long CountFiles(string path, bool isDirectory, ref bool capped)
    {
        if (!isDirectory) return 1;
        long count = 0;
        var stack = new Stack<string>();
        stack.Push(path);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); }
            catch { continue; }
            foreach (var entry in entries)
            {
                if (count >= FileCountCap) { capped = true; return count; }
                try
                {
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attrs & FileAttributes.Directory) != 0) stack.Push(entry);
                    else count++;
                }
                catch { /* vanished */ }
            }
        }
        return count;
    }

    /// <summary>
    /// Best-effort "which application owns this path": Steam games and
    /// installed programs under Program Files are the two layouts we can name
    /// reliably; anything else reports no owner rather than a wrong guess.
    /// </summary>
    private static string AppOwnerFor(string path)
    {
        int idx = path.IndexOf("\\steamapps\\common\\", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            string name = path[(idx + "\\steamapps\\common\\".Length)..].Split('\\')[0];
            if (name.Length > 0) return name;
        }
        foreach (string root in new[] { "\\Program Files\\", "\\Program Files (x86)\\" })
        {
            idx = path.IndexOf(root, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string name = path[(idx + root.Length)..].Split('\\')[0];
                if (name.Length > 0) return name;
            }
        }
        return "";
    }

    private void CancelDelete_Click(object sender, RoutedEventArgs e)
    {
        DeleteOverlay.Visibility = Visibility.Collapsed;
        ConfirmDeleteButton.IsEnabled = true;
        DeleteWarningText.Visibility = Visibility.Collapsed;
        DeleteProgressPanel.Visibility = Visibility.Collapsed;
        _pendingDelete = null;
    }

    private async void ConfirmDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingDelete is null || _pendingDelete.Count == 0) return;

        ConfirmDeleteButton.IsEnabled = false;
        CancelDeleteButton.IsEnabled = false;
        StatusText.Text = "Moving items to the Recycle Bin…";

        var targets = _pendingDelete.ToList();

        DeleteProgressPanel.Visibility = Visibility.Visible;
        DeleteProgressBar.Maximum = targets.Count;
        DeleteProgressBar.Value = 0;
        DeleteProgressText.Text = $"Moving 1 of {targets.Count}: {targets[0].Name}";

        IProgress<(int Done, string Name)> progress = new Progress<(int Done, string Name)>(p =>
        {
            DeleteProgressBar.Value = p.Done;
            DeleteProgressText.Text = p.Done >= targets.Count
                ? "Finishing…"
                : $"Moving {p.Done + 1} of {targets.Count}: {p.Name}";
        });

        var (succeeded, failed) = await Task.Run(() =>
        {
            var ok = new List<CleanupCandidate>();
            var bad = 0;
            foreach (var item in targets)
            {
                progress.Report((ok.Count + bad, item.Name));
                try
                {
                    if (item.IsDirectory)
                        FileSystem.DeleteDirectory(item.Path,
                            UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    else
                        FileSystem.DeleteFile(item.Path,
                            UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    ok.Add(item);
                }
                catch
                {
                    bad++;
                }
            }
            return (ok, bad);
        });

        foreach (var item in succeeded)
        {
            item.PropertyChanged -= Item_PropertyChanged;
            _items.Remove(item);
        }

        // Count what came back and feed it to the storage history.
        long recovered = succeeded.Sum(i => i.Bytes);
        if (recovered > 0)
            HistoryStore.LogRecovered(recovered, "Cleanup recommendations");

        // Record the operation itself so it can be reviewed (and its items
        // restored from the Recycle Bin) later. Wait for the preview's file
        // count first — confirming instantly would otherwise log zero files.
        if (_previewTask is not null)
        {
            try { await _previewTask; }
            catch { /* a failed count must not block the log */ }
        }
        if (succeeded.Count > 0)
        {
            string detail = string.Join(", ", succeeded
                .GroupBy(i => i.CategoryLabel)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .Take(3));
            HistoryStore.LogCleanupAction("Cleanup recommendations", succeeded.Count,
                _lastPreviewFiles, recovered, detail);
        }

        var moved = succeeded.Count;
        _pendingDelete = null;
        DeleteProgressBar.Value = targets.Count;
        DeleteProgressPanel.Visibility = Visibility.Collapsed;
        DeleteWarningText.Visibility = Visibility.Collapsed;
        DeleteOverlay.Visibility = Visibility.Collapsed;
        ConfirmDeleteButton.IsEnabled = true;
        CancelDeleteButton.IsEnabled = true;

        UpdateStatus();
        StatusText.Text = failed == 0
            ? $"Moved {moved} item(s) to the Recycle Bin — {FileItem.FormatSize(recovered)} recovered."
            : $"Moved {moved} item(s); {failed} could not be removed (in use?).";
    }

    // ---------- Item actions ----------

    private void CleanupGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CleanupGrid.SelectedItem is CleanupCandidate item)
            OpenInShell(item.Path);
    }

    private void RevealItem_Click(object sender, RoutedEventArgs e)
    {
        if (CleanupGrid.SelectedItem is CleanupCandidate item)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = item.IsDirectory ? $"\"{item.Path}\"" : $"/select,\"{item.Path}\"",
                    UseShellExecute = true,
                });
            }
            catch
            {
                // Ignore launch failures.
            }
        }
    }

    private static void OpenInShell(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch
        {
            // Ignore launch failures.
        }
    }
}