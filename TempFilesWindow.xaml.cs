using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualBasic.FileIO;

namespace FileCustodian;

/// <summary>
/// Lists files in the user's temp folder and C:\Windows\Temp so they can be
/// identified and (only with explicit confirmation) moved to the Recycle Bin.
/// </summary>
public partial class TempFilesWindow
{
    private readonly ObservableCollection<FileItem> _items = new();
    private List<FileItem>? _pendingDelete;

    public TempFilesWindow()
    {
        InitializeComponent();
        TempGrid.ItemsSource = _items;
        _items.CollectionChanged += (_, _) => UpdateStatus();
        GridTools.AttachDragSelect(TempGrid);
        GridTools.AttachClickSelection(TempGrid);
        _ = ScanAsync();
    }

    private static string UserTempPath()
    {
        var fromEnv = System.Environment.GetEnvironmentVariable("TEMP")
                      ?? System.Environment.GetEnvironmentVariable("TMP");
        if (!string.IsNullOrWhiteSpace(fromEnv) && Directory.Exists(fromEnv))
            return fromEnv;

        // Fall back to the conventional location. If it doesn't exist either,
        // return it anyway — the scan reports the error instead of silently
        // listing some unrelated folder.
        return Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile),
            "AppData", "Local", "Temp");
    }

    private static IEnumerable<string> Roots()
    {
        var userTemp = UserTempPath();
        yield return userTemp;

        var windowsTemp = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows), "Temp");
        if (Directory.Exists(windowsTemp) &&
            !string.Equals(Path.GetFullPath(windowsTemp), Path.GetFullPath(userTemp),
                StringComparison.OrdinalIgnoreCase))
        {
            yield return windowsTemp;
        }
    }

    // ---------- Scanning ----------

    private async Task ScanAsync()
    {
        RefreshButton.IsEnabled = false;
        TempGrid.IsEnabled = false;
        StatusText.Text = "Scanning…";

        var roots = Roots().ToList();
        var errors = new List<string>();

        var scanned = await Task.Run(() =>
        {
            var list = new List<FileItem>();
            foreach (var root in roots)
            {
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(root))
                    {
                        try { list.Add(FileItem.FromDirectory(dir, root)); }
                        catch { /* vanished mid-scan */ }
                    }
                    foreach (var file in Directory.EnumerateFiles(root))
                    {
                        try { list.Add(FileItem.FromFile(file, root)); }
                        catch { /* vanished mid-scan */ }
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{root}: {ex.Message}");
                }
            }
            return list;
        });

        _items.Clear();
        foreach (var item in scanned)
        {
            item.PropertyChanged += Item_PropertyChanged;
            _items.Add(item);
        }

        TempGrid.IsEnabled = true;
        RefreshButton.IsEnabled = true;

        if (errors.Count > 0)
            StatusText.Text = $"Some locations could not be read: {string.Join("  |  ", errors)}";
        else
            UpdateStatus();

        ComputeFolderSizes();
    }

    /// <summary>
    /// Fills in each folder's total size (including subfolders) in the background,
    /// the same way the main window does. Failures are silently skipped.
    /// </summary>
    private void ComputeFolderSizes()
    {
        var folders = _items.Where(i => i.IsDirectory).ToList();
        if (folders.Count == 0) return;

        _ = Task.Run(() =>
        {
            Parallel.ForEach(folders,
                new ParallelOptions { MaxDegreeOfParallelism = 4 },
                item =>
                {
                    try { item.SetFolderSize(FolderSizer.Collect(item.FullPath)); }
                    catch { /* vanished or inaccessible — leave size unknown */ }
                });
        });
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = ScanAsync();

    private void AutoSizeColumns_Click(object sender, RoutedEventArgs e)
        => GridTools.AutoFitColumns(TempGrid);

    // ---------- Status ----------

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileItem.IsSelected))
            UpdateStatus();
        else if (e.PropertyName == nameof(FileItem.FolderSizeBytes))
            Dispatcher.BeginInvoke(UpdateStatus); // fires on a background thread
    }

    private void UpdateStatus()
    {
        var selected = _items.Count(i => i.IsSelected);
        var totalBytes = _items.Sum(i => i.IsDirectory ? i.FolderSizeBytes ?? 0 : i.SizeBytes);

        StatusText.Text =
            $"{_items.Count} items • {FileItem.FormatSize(totalBytes)}" +
            (selected > 0 ? $" • {selected} selected" : "");

        DeleteSelectedButton.IsEnabled = selected > 0;
        DeleteButtonText.Text = selected > 0 ? $"Move {selected} selected" : "Move selected to Recycle Bin";
    }

    // ---------- Guarded deletion ----------

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;

        // Split off anything the Recycle Bin can't take (too big for the bin,
        // or the drive has no bin). Moving those would delete them permanently,
        // which File Custodian never does — so they are skipped, and the user is
        // warned about them here.
        var tooBig = selected.Where(i => !RecycleBin.CanSend(i)).ToList();
        _pendingDelete = selected.Except(tooBig).ToList();
        var movable = _pendingDelete;

        var totalBytes = movable.Where(i => !i.IsDirectory).Sum(i => i.SizeBytes)
                       + movable.Where(i => i.IsDirectory).Sum(i => i.FolderSizeBytes ?? 0);
        DeleteSummaryText.Text = movable.Count > 0
            ? $"You are about to move {movable.Count} temporary item(s) " +
              $"({FileItem.FormatSize(totalBytes)}) to the Recycle Bin.\n" +
              "Nothing is permanently deleted — you can always restore items " +
              "from the Recycle Bin. Please confirm below."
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
            .Select(i => $"{i.Emoji}  {i.Name}   ({i.SizeText})   —   {i.SourceFolder}")
            .ToList();

        ConfirmDeleteButton.IsEnabled = movable.Count > 0;
        DeleteProgressPanel.Visibility = Visibility.Collapsed;
        DeleteOverlay.Visibility = Visibility.Visible;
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

        // Show exactly what's happening, item by item.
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

        var (succeeded, failed, recovered) = await Task.Run(() =>
        {
            var ok = new List<FileItem>();
            var bad = 0;
            long recoveredBytes = 0;
            foreach (var item in targets)
            {
                progress.Report((ok.Count + bad, item.Name));

                // Measure before deleting: a folder whose size was still
                // unknown ("…" in the grid) would otherwise contribute zero
                // to the storage-history total.
                long size = item.SizeBytes;
                if (item.IsDirectory)
                {
                    size = item.FolderSizeBytes ?? 0;
                    if (item.FolderSizeBytes is null)
                    {
                        try { size = FolderSizer.Collect(item.FullPath); }
                        catch { size = 0; }
                    }
                }

                try
                {
                    if (item.IsDirectory)
                        FileSystem.DeleteDirectory(item.FullPath,
                            UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    else
                        FileSystem.DeleteFile(item.FullPath,
                            UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    ok.Add(item);
                    recoveredBytes += size;
                }
                catch
                {
                    // In use or inaccessible — counted as a failure.
                    bad++;
                }
            }
            return (ok, bad, recoveredBytes);
        });

        // Only remove items that were actually moved; failures stay visible.
        foreach (var item in succeeded)
        {
            item.PropertyChanged -= Item_PropertyChanged;
            _items.Remove(item);
        }

        var moved = succeeded.Count;

        // Feed the storage history: how much space came back through the app.
        if (recovered > 0)
            HistoryStore.LogRecovered(recovered, "Temporary files");

        // Record the operation for the cleanup history (Recycle Bin restore).
        if (moved > 0)
        {
            int folders = succeeded.Count(i => i.IsDirectory);
            int files = moved - folders;
            HistoryStore.LogCleanupAction("Temporary files", moved, files, recovered,
                $"{folders} folder(s), {files} file(s)");
        }

        _pendingDelete = null;
        DeleteProgressBar.Value = targets.Count;
        DeleteProgressPanel.Visibility = Visibility.Collapsed;
        DeleteWarningText.Visibility = Visibility.Collapsed;
        DeleteOverlay.Visibility = Visibility.Collapsed;
        ConfirmDeleteButton.IsEnabled = true;
        CancelDeleteButton.IsEnabled = true;

        UpdateStatus();
        StatusText.Text = failed == 0
            ? $"Moved {moved} item(s) to the Recycle Bin."
            : $"Moved {moved} item(s) to the Recycle Bin; {failed} could not be removed (in use?).";
    }

    // ---------- Item actions ----------

    private void TempGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TempGrid.SelectedItem is FileItem item)
            OpenInShell(item);
    }

    private void OpenItem_Click(object sender, RoutedEventArgs e)
    {
        if (TempGrid.SelectedItem is FileItem item)
            OpenInShell(item);
    }

    private void RevealItem_Click(object sender, RoutedEventArgs e)
    {
        if (TempGrid.SelectedItem is FileItem item)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    // Quote the path so folders (and files) with spaces work.
                    Arguments = item.IsDirectory ? $"\"{item.FullPath}\"" : $"/select,\"{item.FullPath}\"",
                    UseShellExecute = true,
                });
            }
            catch
            {
                // Ignore launch failures.
            }
        }
    }

    private static void OpenInShell(FileItem item)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = item.FullPath,
                UseShellExecute = true,
            });
        }
        catch
        {
            // Ignore launch failures.
        }
    }
}