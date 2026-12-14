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
        LoadCleanupActions();
    }

    /// <summary>Row shape for the cleanup-actions table.</summary>
    private sealed record CleanupActionView(
        string WhenText, string Source, int Items, string Files, string BytesText, string Detail);

    private void LoadCleanupActions()
    {
        var actions = HistoryStore.GetCleanupActions();
        CleanupActionsGrid.ItemsSource = actions.Select(a => new CleanupActionView(
            a.When.ToString("yyyy-MM-dd HH:mm"),
            a.Source,
            a.Items,
            a.Files.ToString("N0"),
            a.Bytes > 0 ? FileItem.FormatSize(a.Bytes) : "—",
            a.Detail)).ToList();

        CleanupActionsExpander.Header = actions.Count == 0
            ? "Cleanup actions — nothing moved through the app yet (moved items are restored from the Recycle Bin)"
            : $"Cleanup actions ({actions.Count}) — what File Custodian has moved (restore items from the Recycle Bin)";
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

        var (bytes, first) = HistoryStore.GetRecoveredTotal();
        RecoveredText.Text = bytes > 0
            ? $"Recovered with File Custodian: {FileItem.FormatSize(bytes)}" +
              (first.HasValue ? $" since {first:d MMM yyyy}" : "")
            : "Nothing recovered through the app yet";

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