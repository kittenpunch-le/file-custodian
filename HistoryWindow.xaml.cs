using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FileCustodian;

/// <summary>
/// Storage history and growth tracking: compares two saved snapshots (taken
/// automatically after every smart scan) and shows what grew, shrank, appeared
/// or disappeared — plus how much space File Custodian has helped recover.
/// </summary>
public partial class HistoryWindow
{
    private readonly ObservableCollection<HistoryRow> _rows = new();
    private List<(long Id, DateTime When, int Units)> _scans = new();

    public HistoryWindow()
    {
        InitializeComponent();
        HistoryGrid.ItemsSource = _rows;
        LoadScans();
        LoadDriveTrends();
        _ = LoadCleanupActionsAsync();
    }

    // ---------- Free space ----------

    private void LoadDriveTrends()
    {
        var drives = HistoryStore.GetDriveHistory();
        foreach (var (drive, points) in drives.OrderBy(d => d.Key))
            DriveTrends.Children.Add(new FreeSpaceChart(drive, points));
        if (drives.Count == 0)
            DriveTrends.Children.Add(new TextBlock { Text = "No scans recorded yet — run a smart scan to start tracking free space." });
    }

    // ---------- Cleanups and undo ----------

    /// <summary>Row shape for the cleanups table.</summary>
    private sealed record CleanupActionView(
        long Id, string WhenText, string Source, int Items, string Files, string BytesText, string Detail, string InBin,
        IReadOnlyList<HistoryStore.CleanupItemRow> Moved, IReadOnlySet<long> Restorable);

    private async Task LoadCleanupActionsAsync()
    {
        // Reading the Recycle Bin can take a moment when it holds a lot.
        var (rows, account, binBytes, since) = await Task.Run(() =>
        {
            var actions = HistoryStore.GetCleanupActions();
            var items = HistoryStore.GetCleanupItems();
            var bins = new BinSnapshot();
            var byAction = items.ToLookup(i => i.ActionId);
            var views = actions.Select(a =>
            {
                var moved = byAction[a.Id].ToList();
                var restorable = moved.Where(m => !m.Restored && bins.Find(m) is not null).Select(m => m.Id).ToHashSet();
                return new CleanupActionView(a.Id, a.When.ToString("yyyy-MM-dd HH:mm"), a.Source, a.Items,
                    a.Files.ToString("N0"), a.Bytes > 0 ? FileItem.FormatSize(a.Bytes) : "—", a.Detail,
                    moved.Count == 0 ? "not recorded" : $"{restorable.Count} of {moved.Count}", moved, restorable);
            }).ToList();
            var (total, first) = HistoryStore.GetRecoveredTotal();
            return (views, CleanupService.Account(items, total, bins), RecycleBin.CurrentBytes(), first);
        });

        var selected = (CleanupActionsGrid.SelectedItem as CleanupActionView)?.Id;
        CleanupActionsGrid.ItemsSource = rows;
        CleanupActionsGrid.SelectedItem = rows.FirstOrDefault(r => r.Id == selected);

        RecoveredText.Text = rows.Count == 0
            ? $"Nothing moved through the app yet.   •   Recycle Bin now: {FileItem.FormatSize(binBytes)}"
            : $"Actually freed: {FileItem.FormatSize(account.Freed)}   •   " +
              $"Still in the bin: {FileItem.FormatSize(account.InBin)} (uses space until you empty it)   •   " +
              $"Recycle Bin now: {FileItem.FormatSize(binBytes)}" +
              (account.Restored > 0 ? $"   •   Restored: {FileItem.FormatSize(account.Restored)}" : "") +
              (account.Untracked > 0
                  ? $"\nPlus {FileItem.FormatSize(account.Untracked)} moved before individual items were recorded" +
                    (since.HasValue ? $" (since {since:d MMM yyyy})." : ".")
                  : "");
    }

    private void CleanupActionsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var action = CleanupActionsGrid.SelectedItem as CleanupActionView;
        RestoreButton.IsEnabled = action?.Restorable.Count > 0;
        CleanupItemList.ItemsSource = action?.Moved
            .Select(m => $"{(m.Restored ? "↩ restored" : action.Restorable.Contains(m.Id) ? "🗑 in the bin" : "✕ no longer in the bin")}   " +
                         $"{m.Path}   ({FileItem.FormatSize(m.Bytes)})")
            .ToList();
        RestoreText.Text = action switch
        {
            null => "Select a cleanup to see what it moved.",
            { Moved.Count: 0 } => "This cleanup is from an older version that didn't record its items — look for them in the Recycle Bin.",
            { Restorable.Count: 0 } => "Nothing from this cleanup is left in the Recycle Bin.",
            _ => $"{action.Restorable.Count} item(s) can be put back.",
        };
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (CleanupActionsGrid.SelectedItem is not CleanupActionView action) return;
        RestoreButton.IsEnabled = false;
        RestoreText.Text = "Restoring…";
        var result = await Task.Run(() => CleanupService.Restore(action.Moved));
        await LoadCleanupActionsAsync();
        RestoreText.Text = $"Restored {result.Restored} item(s)." +
            (result.OriginalExists > 0 ? $" {result.OriginalExists} skipped — something else is at the original location now." : "") +
            (result.Failed > 0 ? $" {result.Failed} could not be moved back." : "") +
            (result.NotInBin > 0 ? $" {result.NotInBin} no longer in the bin." : "");
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var status = ShellActions.Export(this, "Storage changes",
            new[] { "Name", "Type", "PreviousBytes", "CurrentBytes", "ChangeBytes", "Status", "Path" },
            _rows.Select(r => new object?[]
                { r.Name, r.KindLabel, r.PrevBytes, r.CurrBytes, r.Delta, r.Status, r.Path }).ToList());
        if (status is not null) StatusText.Text = status;
    }

    // ---------- Scan pickers ----------

    private void LoadScans()
    {
        _scans = HistoryStore.GetScans();

        if (!HistoryStore.Available)
        {
            SummaryText.Text = "The history database could not be opened — history is unavailable for this run.";
            StatusText.Text = "";
            return;
        }

        if (_scans.Count < 2)
        {
            SummaryText.Text = _scans.Count == 0
                ? "No snapshots yet — run a smart scan and one is saved automatically. Two scans are needed before changes can be compared."
                : "Only one snapshot so far — run another smart scan to be able to compare changes.";
            StatusText.Text = _scans.Count == 0
                ? ""
                : $"1 snapshot saved ({_scans[0].When:d MMM yyyy HH:mm}, {_scans[0].Units} unit(s))";
            return;
        }

        var picks = _scans.Select(s => new ScanPick(s.Id, s.When, s.Units)).ToList();
        CurrentScanBox.ItemsSource = picks;
        BaseScanBox.ItemsSource = picks;
        CurrentScanBox.SelectedIndex = 0;                       // newest
        BaseScanBox.SelectedIndex = Math.Min(1, _scans.Count - 1); // the one before it

        // The selections above happen before the window is loaded (the
        // SelectionChanged guard ignores them), so kick off the first
        // comparison once the dispatcher is idle.
        Dispatcher.BeginInvoke(CompareSelected);
    }

    private void CompareBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Ignore the selections made while the combos were being filled.
        if (!IsLoaded) return;
        CompareSelected();
    }

    private void CompareSelected()
    {
        if (CurrentScanBox.SelectedItem is not ScanPick current ||
            BaseScanBox.SelectedItem is not ScanPick basePick) return;

        if (current.Id == basePick.Id)
        {
            _rows.Clear();
            SummaryText.Text = "Pick two different scans to compare.";
            StatusText.Text = "";
            return;
        }

        var rows = HistoryStore.Compare(current.Id, basePick.Id);
        _rows.Clear();
        foreach (var row in rows) _rows.Add(row);

        long grew = rows.Where(r => r.Delta > 0).Sum(r => r.Delta);
        long shrank = rows.Where(r => r.Delta < 0).Sum(r => -r.Delta);
        int newCount = rows.Count(r => r.Status == "New");
        int goneCount = rows.Count(r => r.Status == "Gone");
        long net = grew - shrank;

        SummaryText.Text =
            $"Net change: {(net >= 0 ? "+" : "−")}{FileItem.FormatSize(Math.Abs(net))}   •   " +
            $"Grew: +{FileItem.FormatSize(grew)} in {rows.Count(r => r.Delta > 0)} folder(s)   •   " +
            $"Shrank: −{FileItem.FormatSize(shrank)} in {rows.Count(r => r.Delta < 0)} folder(s)   •   " +
            $"{newCount} new, {goneCount} gone";

        var topGrower = rows.FirstOrDefault(r => r.Delta > 0);
        StatusText.Text = topGrower is null
            ? $"{rows.Count} row(s) — nothing grew between these two scans"
            : $"Fastest grower: {topGrower.Name} (+{FileItem.FormatSize(topGrower.Delta)}) — {topGrower.Path}";
    }

    /// <summary>Wrapper so the combo boxes can carry the scan id.</summary>
    private sealed record ScanPick(long Id, DateTime When, int Units)
    {
        public override string ToString() => $"{When:ddd d MMM  HH:mm}  ({Units} unit(s))";
    }

    // ---------- Item actions ----------

    private void HistoryGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (HistoryGrid.SelectedItem is HistoryRow row) Reveal(row.Path);
    }

    private void RevealItem_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is HistoryRow row) Reveal(row.Path);
    }

    private static void Reveal(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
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