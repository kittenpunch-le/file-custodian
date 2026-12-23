using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using System.Windows.Data;
using Wpf.Ui.Appearance;

namespace FileCustodian;

public partial class MainWindow
{
    private readonly ObservableCollection<string> _watchFolders = new();
    private readonly ObservableCollection<FileItem> _items = new();
    private readonly AppSettings.Data _settings;
    private ICollectionView? _view;
    private string _filter = "";
    private FileCategory? _categoryFilter;
    private List<FileItem>? _pendingDelete;
    private FileItem? _summarizingItem;
    private CancellationTokenSource? _scanCts;
    private bool _uiReady;

    public MainWindow()
    {
        _settings = AppSettings.Load();

        InitializeComponent();
        FolderChips.ItemsSource = _watchFolders;
        FileGrid.ItemsSource = _items;
        _watchFolders.CollectionChanged += (_, _) => UpdateStatus();

        SetupCategoryFilter();
        LoadWatchFolders();
        UpdateThemeButton();
        ApplyModeUi();
        RestoreColumnState();
        Closing += MainWindow_Closing;
        _uiReady = true;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        GridTools.AttachDragSelect(FileGrid);
        GridTools.AttachClickSelection(FileGrid);
        _ = LoadDriveMetersAsync();
        _ = ScanAsync();
    }

    // ---------- Column layout persistence ----------

    /// <summary>
    /// The file grid's columns with stable persistence keys — keyed through
    /// the named XAML fields so it never depends on column auto-naming.
    /// </summary>
    private List<(string Key, DataGridColumn Column)> ColumnList() => new()
    {
        ("checkbox", CheckboxColumn),
        ("emoji", EmojiColumn),
        ("name", NameColumn),
        ("type", TypeColumn),
        ("size", SizeColumn),
        ("modified", ModifiedColumn),
        ("folder", FolderColumn),
    };

    /// <summary>
    /// Puts the file grid back the way the user left it: saved column order
    /// and saved widths. A drag-reorder in WPF changes a column's DisplayIndex
    /// (not the collection order), so the order is applied through that too.
    /// Columns added in a future version (not yet in the saved order) keep
    /// their XAML position at the end.
    /// </summary>
    private void RestoreColumnState()
    {
        var all = ColumnList();

        foreach (var (key, col) in all)
            if (_settings.ColumnWidths.TryGetValue(key, out var width) && width > 0)
                col.Width = new DataGridLength(width);

        if (_settings.ColumnOrder.Count > 0)
        {
            var ordered = all
                .OrderBy(entry =>
                {
                    int idx = _settings.ColumnOrder.IndexOf(entry.Key);
                    return idx < 0 ? int.MaxValue : idx;
                })
                .ToList();
            for (int i = 0; i < ordered.Count; i++)
                ordered[i].Column.DisplayIndex = i;
        }
    }

    /// <summary>Remembers column order and resized widths for the next run.</summary>
    private void SaveColumnState()
    {
        foreach (var (key, col) in ColumnList())
        {
            double width = col.Width.IsAbsolute ? col.Width.Value : 0;
            if (width > 0)
                _settings.ColumnWidths[key] = width;
            else
                _settings.ColumnWidths.Remove(key); // star-sized: window decides
        }
        _settings.ColumnOrder = ColumnList()
            .OrderBy(entry => entry.Column.DisplayIndex)
            .Select(entry => entry.Key)
            .ToList();
        AppSettings.Save(_settings);
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e) => SaveColumnState();

    // ---------- Smart / Advanced mode ----------

    private bool SmartMode => _settings.Mode == "smart";

    private void ModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Ignore the selection made while the XAML was loading.
        if (!_uiReady) return;

        string mode = ModeBox.SelectedIndex == 1 ? "advanced" : "smart";
        if (mode == _settings.Mode) return;

        _settings.Mode = mode;
        AppSettings.Save(_settings);
        ApplyModeUi();
        _ = ScanAsync();
    }

    /// <summary>Smart mode needs no folders, so the folder UI steps aside.</summary>
    private void ApplyModeUi()
    {
        bool smart = SmartMode;
        ModeBox.SelectedIndex = smart ? 0 : 1;
        AddFolderButton.Visibility = smart ? Visibility.Collapsed : Visibility.Visible;
        FolderChipsPanel.Visibility = smart ? Visibility.Collapsed : Visibility.Visible;
        SmartHint.Visibility = smart ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelScan_Click(object sender, RoutedEventArgs e) => _scanCts?.Cancel();

    // ---------- Drive meters ----------

    private async Task LoadDriveMetersAsync()
    {
        var meters = await Task.Run(DriveMeterItem.Collect);
        DriveMeters.ItemsSource = meters;
    }

    private void SpaceHogs_Click(object sender, RoutedEventArgs e)
    {
        var window = new SpaceHogsWindow { Owner = this };
        window.Show();
    }

    // ---------- Filters ----------

    private void SetupCategoryFilter()
    {
        CategoryFilter.Items.Add(new ComboBoxItem { Content = "All types", Tag = null });
        foreach (var category in Enum.GetValues<FileCategory>())
            CategoryFilter.Items.Add(new ComboBoxItem { Content = Catalog.GetLabel(category), Tag = category });
        CategoryFilter.SelectedIndex = 0;
    }

    private void CategoryFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _categoryFilter = (CategoryFilter.SelectedItem as ComboBoxItem)?.Tag as FileCategory?;
        _view?.Refresh();
        UpdateStatus();
    }

    // ---------- Folder watching ----------

    private void LoadWatchFolders()
    {
        foreach (var folder in _settings.Folders)
            if (Directory.Exists(folder))
                _watchFolders.Add(folder);

        if (_watchFolders.Count == 0)
        {
            var downloads = KnownFolders.Downloads;
            if (Directory.Exists(downloads))
                _watchFolders.Add(downloads);
        }
    }

    private void SaveSettings()
    {
        _settings.Folders = _watchFolders.ToList();
        AppSettings.Save(_settings);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder to watch" };
        if (dialog.ShowDialog(this) == true)
        {
            var path = dialog.FolderName.TrimEnd('\\', '/');
            bool alreadyWatched = _watchFolders.Any(
                f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));
            if (!alreadyWatched)
            {
                _watchFolders.Add(path);
                SaveSettings();
                _ = ScanAsync();
            }
        }
    }

    private void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            _watchFolders.Remove(path);
            SaveSettings();
            _ = ScanAsync();
        }
    }

    // ---------- Theme / Recycle Bin / Temp files ----------

    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        bool isDark = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;
        _settings.Theme = isDark ? "light" : "dark";
        AppSettings.Save(_settings);
        App.ApplyThemePreference(_settings.Theme);
        UpdateThemeButton();
    }

    private void UpdateThemeButton()
    {
        bool isDark = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;
        ThemeToggleButton.Content = isDark ? "☀️" : "🌙";
        ThemeToggleButton.ToolTip = isDark
            ? "Switch to light mode"
            : "Switch to dark mode";
    }

    private void RecycleBin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "shell:RecycleBinFolder",
                UseShellExecute = true,
            });
        }
        catch
        {
            // Ignore launch failures.
        }
    }

    private void TempFiles_Click(object sender, RoutedEventArgs e)
    {
        var window = new TempFilesWindow { Owner = this };
        window.Show();
    }

    /// <summary>
    /// The cleanup recommendations are a beta feature: the window only opens
    /// after the user has acknowledged that recommendations may be inaccurate
    /// and that removing files carries risk.
    /// </summary>
    private void Cleanup_Click(object sender, RoutedEventArgs e)
    {
        BetaAckCheck.IsChecked = false;
        BetaAckContinueButton.IsEnabled = false;
        BetaAckOverlay.Visibility = Visibility.Visible;
    }

    private void BetaAckCheck_Changed(object sender, RoutedEventArgs e)
        => BetaAckContinueButton.IsEnabled = BetaAckCheck.IsChecked == true;

    private void CancelBetaAck_Click(object sender, RoutedEventArgs e)
        => BetaAckOverlay.Visibility = Visibility.Collapsed;

    private void BetaAckContinue_Click(object sender, RoutedEventArgs e)
    {
        BetaAckOverlay.Visibility = Visibility.Collapsed;
        var window = new CleanupWindow { Owner = this };
        window.Show();
    }

    private void History_Click(object sender, RoutedEventArgs e)
    {
        var window = new HistoryWindow { Owner = this };
        window.Show();
    }

    private void Visualize_Click(object sender, RoutedEventArgs e)
    {
        var window = new VisualizationWindow { Owner = this };
        window.Show();
    }

    private void Search_Click(object sender, RoutedEventArgs e)
    {
        var window = new SearchWindow { Owner = this };
        window.Show();
    }

    // ---------- Scanning ----------

    private int _scanGeneration;

    private async Task ScanAsync()
    {
        int generation = ++_scanGeneration;

        // A new scan replaces any running one: stop the old scan (otherwise
        // it keeps chewing through drives for results nobody will show) and
        // reset its UI. The new scan re-shows what it needs.
        _scanCts?.Cancel();
        CancelScanButton.Visibility = Visibility.Collapsed;

        RefreshButton.IsEnabled = false;
        StatusText.Text = "Scanning…";
        ScanProgressBar.Visibility = Visibility.Visible;
        // Smart scans report real overall progress (bar + percentage); the
        // watched-folder scan has nothing to count, so it keeps the flowing
        // bar with no percentage.
        ScanProgressBar.IsIndeterminate = !SmartMode;
        ScanPercentText.Visibility = SmartMode ? Visibility.Visible : Visibility.Collapsed;
        FileGrid.IsEnabled = false;

        if (SmartMode)
        {
            await ScanSmartUnitsAsync(generation);
            return;
        }

        var folders = _watchFolders.ToList();
        var errors = new List<string>();

        var scanned = await Task.Run(() =>
        {
            var list = new List<FileItem>();
            foreach (var folder in folders)
            {
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(folder))
                    {
                        try { list.Add(FileItem.FromDirectory(dir, folder)); }
                        catch { /* vanished mid-scan */ }
                    }
                    foreach (var file in Directory.EnumerateFiles(folder))
                    {
                        try { list.Add(FileItem.FromFile(file, folder)); }
                        catch { /* vanished mid-scan */ }
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{folder}: {ex.Message}");
                }
            }
            return list;
        });

        // A newer scan started while this one was running; the newer
        // scan owns the UI, so drop this (possibly stale) result.
        if (generation != _scanGeneration) return;

        _items.Clear();
        ResetSummary();
        foreach (var item in scanned)
        {
            item.PropertyChanged += Item_PropertyChanged;
            _items.Add(item);
        }

        _view = CollectionViewSource.GetDefaultView(_items);
        _view.Filter = FilterItems;
        _view.SortDescriptions.Clear();
        _view.SortDescriptions.Add(new SortDescription(nameof(FileItem.IsDirectory), ListSortDirection.Ascending));
        _view.SortDescriptions.Add(new SortDescription(nameof(FileItem.Name), ListSortDirection.Ascending));
        _view.Refresh();

        FileGrid.IsEnabled = true;
        RefreshButton.IsEnabled = true;
        ScanProgressBar.Visibility = Visibility.Collapsed;

        if (errors.Count > 0)
            StatusText.Text = $"Some folders could not be read: {string.Join("  |  ", errors)}";
        else
            UpdateStatus();

        // Totals for folders are computed in the background so big trees
        // don't block the list from appearing.
        _ = ComputeFolderSizesAsync();

        // Drive capacities change as things are deleted — refresh the meters.
        _ = LoadDriveMetersAsync();
    }

    /// <summary>
    /// Smart mode: detects the logical storage units across every drive —
    /// installed apps, games, projects, collections — using the same engine
    /// as the Space Hogs window. No folder setup needed.
    /// </summary>
    private async Task ScanSmartUnitsAsync(int generation)
    {
        CancelScanButton.Visibility = Visibility.Visible;
        CancelScanButton.IsEnabled = true;
        StatusText.Text = "Scanning for the biggest apps, games and projects…";
        _scanCts = new CancellationTokenSource();

        // Smart scans know how many top-level areas there are in total, so the
        // bar and the percentage show real progress of the whole sweep.
        ScanProgressBar.IsIndeterminate = false;
        ScanProgressBar.Maximum = 1;
        ScanProgressBar.Value = 0;
        ScanPercentText.Text = "0%";

        IProgress<ScanProgress> progress = new Progress<ScanProgress>(p =>
        {
            if (generation != _scanGeneration) return;
            StatusText.Text = p.Text;
            ScanProgressBar.Maximum = p.Total;
            ScanProgressBar.Value = p.Done;
            int percent = p.Total > 0 ? (int)Math.Round(p.Done * 100.0 / p.Total) : 0;
            ScanPercentText.Text = $"{Math.Clamp(percent, 0, 100)}%";
        });

        try
        {
            var result = await SmartScanner.ScanAsync(progress, _scanCts.Token);
            if (generation != _scanGeneration) return;

            _items.Clear();
            ResetSummary();

            int added = 0;
            foreach (var folder in result.Folders.Where(f => !Exclusions.IsIgnored(f.Path)).Take(500))
            {
                try
                {
                    var item = new FileItem
                    {
                        FullPath = folder.Path,
                        SourceFolder = Path.GetDirectoryName(folder.Path) ?? "",
                        IsDirectory = true,
                        Modified = Directory.GetLastWriteTime(folder.Path),
                        Category = FileCategory.Folder,
                        KindLabel = folder.KindLabel,
                        DeleteBlock = folder.DeleteBlock,
                        Caution = folder.Caution,
                        Reasons = folder.Reasons,
                    };
                    item.SetFolderSize(folder.Bytes); // the scan already measured it
                    item.PropertyChanged += Item_PropertyChanged;
                    _items.Add(item);
                    added++;
                }
                catch { /* folder vanished mid-scan */ }
            }

            _view = CollectionViewSource.GetDefaultView(_items);
            _view.Filter = FilterItems;
            _view.SortDescriptions.Clear();
            _view.SortDescriptions.Add(new SortDescription(nameof(FileItem.SortSizeBytes), ListSortDirection.Descending));
            _view.Refresh();

            FileGrid.IsEnabled = true;
            StatusText.Text = added > 0
                ? $"Found {added} logical storage unit(s) across your drives ({result.DirectoriesScanned:N0} folders analysed) — the same guarded tools work here."
                : "No logical units found outside system areas.";
            ScanProgressBar.Value = ScanProgressBar.Maximum; // finish at 100% before hiding
            ScanPercentText.Text = "100%";
            _ = LoadDriveMetersAsync();

            // Save this scan as a storage-history snapshot (lightweight: one
            // row per logical unit, plus drive free space). Runs in the
            // background so the results appear immediately.
            var snapshot = result.Folders.Select(SnapshotEntry.From).ToList();
            _ = Task.Run(() => HistoryStore.RecordScan(snapshot));
        }
        catch (OperationCanceledException)
        {
            if (generation == _scanGeneration)
            {
                FileGrid.IsEnabled = true;
                StatusText.Text = "Scan cancelled.";
            }
        }
        finally
        {
            if (generation == _scanGeneration)
            {
                RefreshButton.IsEnabled = true;
                CancelScanButton.Visibility = Visibility.Collapsed;
                ScanProgressBar.Visibility = Visibility.Collapsed;
                ScanPercentText.Visibility = Visibility.Collapsed;
                _scanCts = null;
            }
        }
    }

    private int _folderSizeGeneration;

    private async Task ComputeFolderSizesAsync()
    {
        int generation = ++_folderSizeGeneration;
        var dirs = _items.Where(i => i.IsDirectory).ToList();
        if (dirs.Count == 0) return;

        await Task.Run(() =>
        {
            Parallel.ForEach(dirs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, dir =>
            {
                try
                {
                    dir.SetFolderSize(FolderSizer.Collect(dir.FullPath));
                }
                catch
                {
                    // Leave the size unknown for this folder.
                }
            });
        });

        // A newer scan may have replaced these items in the meantime.
        if (generation == _folderSizeGeneration)
            UpdateStatus();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = ScanAsync();

    private bool FilterItems(object obj)
    {
        if (obj is not FileItem item) return false;
        if (Exclusions.IsIgnored(item.FullPath)) return false;
        if (_categoryFilter is FileCategory category && item.Category != category) return false;
        if (string.IsNullOrWhiteSpace(_filter)) return true;
        return item.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _filter = SearchBox.Text.Trim();
        _view?.Refresh();
        UpdateStatus();
    }

    // ---------- Status ----------

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileItem.IsSelected))
        {
            UpdateStatus();
        }
        else if (e.PropertyName == nameof(FileItem.FolderSizeBytes)
                 && sender is FileItem { IsDirectory: true } item
                 && item == _summarizingItem)
        {
            // Folder size arrived while its summary was open; refresh so
            // the summary includes the total size. (This event fires on a
            // background thread.)
            Dispatcher.BeginInvoke(() =>
            {
                if (_summarizingItem == item)
                    _ = ShowSummaryAsync(item);
            });
        }
    }

    private void UpdateStatus()
    {
        var selected = _items.Count(i => i.IsSelected);
        var totalBytes = _items.Where(i => !i.IsDirectory).Sum(i => i.SizeBytes);
        var folderCount = _items.Count(i => i.IsDirectory);
        var folderBytes = _items.Where(i => i.IsDirectory).Sum(i => i.FolderSizeBytes ?? 0);

        StatusText.Text =
            $"{_items.Count} items ({folderCount} folders) • {FileItem.FormatSize(totalBytes)}" +
            (folderBytes > 0 ? $" + {FileItem.FormatSize(folderBytes)} inside folders" : "") +
            (selected > 0 ? $" • {selected} selected" : "");

        DeleteSelectedButton.IsEnabled = selected > 0;
        ClearSelectionButton.IsEnabled = selected > 0;
        DeleteButtonText.Text = selected > 0 ? $"Delete {selected} selected" : "Delete selected";
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items)
            item.IsSelected = false;
        UpdateStatus();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        var visible = VisibleItems().ToList();
        if (visible.Count == 0) return;

        // Installed programs and the like can't be deleted here anyway.
        visible.RemoveAll(i => i.DeleteBlock is not null && !i.IsSelected);
        if (visible.Count == 0) return;

        // Toggle: if everything visible is already selected, clear instead.
        bool allSelected = visible.All(i => i.IsSelected);
        foreach (var item in visible)
            item.IsSelected = !allSelected;
        UpdateStatus();
    }

    private IEnumerable<FileItem> VisibleItems()
        // Enumerate the view itself: it yields exactly the items that pass
        // the current filter/sort, so Select all never touches hidden rows.
        => _view is null ? _items : _view.Cast<FileItem>();

    private void AutoSizeColumns_Click(object sender, RoutedEventArgs e)
        => GridTools.AutoFitColumns(FileGrid);

    // ---------- Keyboard shortcuts ----------

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // While the delete confirmation is open its own buttons handle keys.
        if (DeleteOverlay.Visibility != Visibility.Visible)
        {
            bool typingInBox = Keyboard.FocusedElement is System.Windows.Controls.TextBox;

            if (e.Key == Key.Delete && !typingInBox)
            {
                if (DeleteSelectedButton.IsEnabled)
                {
                    DeleteSelected_Click(sender, new RoutedEventArgs());
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && !typingInBox)
            {
                // In a TextBox, Ctrl+A selects the text (default behaviour).
                SelectAll_Click(sender, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && !typingInBox
                     && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.ButtonBase
                     && FileGrid.SelectedItem is FileItem item)
            {
                OpenInShell(item);
                e.Handled = true;
            }

            // F5 also lives inside the guard: no rescans while the delete
            // confirmation is open, or the list would shift underneath it.
            if (e.Key == Key.F5)
            {
                _ = ScanAsync();
                e.Handled = true;
            }
        }
    }

    // ---------- Guarded deletion ----------

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;

        // System files, installed programs and the like stay, whatever was ticked.
        DeleteSelectedButton.IsEnabled = false;
        var blocked = await Task.Run(() => selected
            .Select(i => (Item: i, Reason: i.DeleteBlock ?? DeletionGuard.WhyBlocked(i.FullPath)))
            .Where(b => b.Reason is not null).ToList());
        UpdateStatus();
        selected = selected.Except(blocked.Select(b => b.Item)).ToList();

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
            ? $"You are about to move {movable.Count} item(s) " +
              $"({FileItem.FormatSize(totalBytes)}) to the Recycle Bin.\n" +
              "Nothing is permanently deleted from here — you can always restore items " +
              "from the Recycle Bin. Please confirm below."
            : "None of the selected items can be moved to the Recycle Bin — " +
              "see the warning below. They have not been touched.";

        var warnings = new List<string>();
        void warn(string heading, IReadOnlyCollection<string> lines)
        {
            if (lines.Count > 0)
                warnings.Add($"{heading}\n" + string.Join("\n", lines.Take(5)) +
                             (lines.Count > 5 ? $"\n…and {lines.Count - 5} more" : ""));
        }
        warn($"{blocked.Count} protected item(s) will be skipped:",
            blocked.Select(b => $"{b.Item.Name} — {b.Reason}").ToList());
        warn("Check before you continue:", movable
            .Select(i => (i.Name, Caution: i.Caution ?? DeletionGuard.Caution(i.FullPath)))
            .Where(c => c.Caution is not null).Select(c => $"{c.Name} — {c.Caution}").ToList());
        if (tooBig.Count > 0)
        {
            var names = string.Join(", ", tooBig.Take(5).Select(i => i.Name))
                        + (tooBig.Count > 5 ? $" and {tooBig.Count - 5} more" : "");
            warnings.Add(
                $"{tooBig.Count} item(s) too large for the Recycle Bin (or on a drive " +
                $"without one) will be skipped — moving them would delete them permanently: {names}");
        }
        DeleteWarningText.Text = "⚠  " + string.Join("\n\n", warnings);
        DeleteWarningText.Visibility = warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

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

        var (succeeded, failed, _) = await Task.Run(() =>
            CleanupService.Move(targets, "Main window", CleanupService.DescribeCounts, progress));

        // Only remove items that were actually moved; failures stay visible.
        foreach (var item in succeeded)
        {
            item.PropertyChanged -= Item_PropertyChanged;
            _items.Remove(item);
        }

        var moved = succeeded.Count;

        // If the summary panel was showing a deleted item, clear it.
        if (_summarizingItem != null && succeeded.Contains(_summarizingItem))
            ResetSummary();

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
            : $"Moved {moved} item(s) to the Recycle Bin; {failed} could not be removed.";
    }

    // ---------- File summary ----------

    private int _summaryGeneration;
    private string _lastSummaryText = "";

    private void FileGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FileGrid.SelectedItem is FileItem item)
            _ = ShowSummaryAsync(item);
    }

    private async Task ShowSummaryAsync(FileItem item)
    {
        int generation = ++_summaryGeneration;
        _summarizingItem = item;

        // The selected item's name heads the summary panel.
        SummaryTitle.Text = item.Name;
        SummaryTitle.ToolTip = item.FullPath;
        SummaryHeadline.Text = "Analysing…";
        SummaryDetails.ItemsSource = null;
        CopySummaryButton.IsEnabled = false;

        var summary = await FileSummarizer.SummarizeAsync(item);
        if (generation != _summaryGeneration) return; // user picked something else meanwhile

        SummaryHeadline.Text = summary.Headline;
        SummaryDetails.ItemsSource = summary.Details;
        _lastSummaryText = summary.ToPlainText(item);
        CopySummaryButton.IsEnabled = true;
    }

    private void ResetSummary()
    {
        _summaryGeneration++;
        _lastSummaryText = "";
        _summarizingItem = null;
        SummaryTitle.Text = "File summary";
        SummaryTitle.ToolTip = null;
        SummaryHeadline.Text = "Select a file in the list to see what it is.";
        SummaryDetails.ItemsSource = null;
        CopySummaryButton.IsEnabled = false;
    }

    private void CopySummary_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_lastSummaryText)) return;
        try
        {
            Clipboard.SetText(_lastSummaryText);
            StatusText.Text = "Summary copied to clipboard.";
        }
        catch
        {
            StatusText.Text = "Could not copy to clipboard.";
        }
    }

    // ---------- Item actions ----------

    private void FileGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FileGrid.SelectedItem is FileItem item)
            OpenInShell(item);
    }

    private void OpenItem_Click(object sender, RoutedEventArgs e)
    {
        if (FileGrid.SelectedItem is FileItem item)
            OpenInShell(item);
    }

    private void RevealItem_Click(object sender, RoutedEventArgs e)
    {
        if (FileGrid.SelectedItem is FileItem item)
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

    private void IgnoreItem_Click(object sender, RoutedEventArgs e)
    {
        var items = FileGrid.SelectedItems.Cast<FileItem>().ToList();
        if (items.Count == 0) return;
        Exclusions.Add(items.Select(i => i.FullPath));
        foreach (var item in items)
        {
            item.PropertyChanged -= Item_PropertyChanged;
            _items.Remove(item);
        }
        UpdateStatus();
        StatusText.Text = $"Ignoring {items.Count} item(s) from now on — undo this in Settings.";
    }

    private void UninstallItem_Click(object sender, RoutedEventArgs e)
    {
        if (FileGrid.SelectedItem is FileItem { IsDirectory: true } item)
            ShellActions.Uninstall(this, item.FullPath);
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var status = ShellActions.Export(this, "File Custodian items",
            new[] { "Name", "Type", "Bytes", "Modified", "Path" },
            VisibleItems().Select(i => new object?[]
                { i.Name, i.TypeLabel, i.IsDirectory ? i.FolderSizeBytes : i.SizeBytes, i.Modified, i.FullPath }).ToList());
        if (status is not null) StatusText.Text = status;
    }

    private void Duplicates_Click(object sender, RoutedEventArgs e) =>
        new DuplicatesWindow(_watchFolders) { Owner = this }.Show();

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        int ignored = Exclusions.Paths.Count;
        new SettingsWindow { Owner = this }.ShowDialog();
        // Items that are no longer ignored need a scan to come back.
        if (Exclusions.Paths.Count < ignored) _ = ScanAsync();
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