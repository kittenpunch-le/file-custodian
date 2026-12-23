using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FileCustodian;

/// <summary>
/// Query-builder search over the shared storage index: conditions on size,
/// age, extension/type, location, detected classification, cleanup risk,
/// duplicate status and owning application/unit. Rows are logical units plus
/// the indexed files inside them, so "category = cache, risk = low" and
/// "size &gt; 5GB, modified &lt; 180 days" answer from the same scan data.
/// </summary>
public partial class SearchWindow
{
    private const int DisplayCap = 5000;

    private readonly ObservableCollection<SearchCondition> _conditions = new();
    private StorageIndex? _index;
    private List<SearchRow> _matches = new();
    private CancellationTokenSource? _cts;

    public SearchWindow()
    {
        InitializeComponent();
        ConditionList.ItemsSource = _conditions;
        _conditions.Add(new SearchCondition());
        SavedBox.ItemsSource = AppSettings.Load().SavedSearches.ToList();
        Closing += (_, _) => _cts?.Cancel();
        _ = BuildIndexAsync();
    }

    // ---------- Index ----------

    private async Task BuildIndexAsync()
    {
        _cts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<string>(text => BuildText.Text = text);
            _index = await StorageIndex.BuildAsync(progress, _cts.Token);
            BuildOverlay.Visibility = Visibility.Collapsed;
            SearchButton.IsEnabled = true;
            RescanButton.IsEnabled = true;
            StatusText.Text = _index.Sampled
                ? $"Index ready ({_index.Units.Count} units, {_index.AllFiles.Count:N0} files — sampled, {_index.AgeText}). Press Search to query it."
                : $"Index ready ({_index.Units.Count} units, {_index.AllFiles.Count:N0} files, {_index.AgeText}). Press Search to query it.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Index build cancelled — close the window or reopen it to retry.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Index build failed: {ex.Message}";
        }
    }

    private void CancelBuild_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    // ---------- Query builder ----------

    private void AddCondition_Click(object sender, RoutedEventArgs e)
        => _conditions.Add(new SearchCondition());

    private void RemoveCondition_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SearchCondition condition })
            _conditions.Remove(condition);
    }

    private void ClearConditions_Click(object sender, RoutedEventArgs e)
    {
        _conditions.Clear();
        _conditions.Add(new SearchCondition());
    }

    // ---------- Search ----------

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        if (_index is null) return;
        _index = StorageIndex.Cached ?? _index; // items may have been removed since
        SearchButton.IsEnabled = false;
        SearchBar.Visibility = Visibility.Visible;
        StatusText.Text = "Searching…";

        bool includeCleanup = IncludeCleanupCheck.IsChecked == true;
        var conditions = _conditions.Where(c => c.Value.Trim().Length > 0).ToList();

        try
        {
            var rows = await Task.Run(() =>
            {
                var built = BuildRows(includeCleanup);
                if (conditions.Count == 0) return built;
                return built.Where(row => conditions.All(c => SearchMatcher.Match(row, c))).ToList();
            });

            long totalBytes = rows.Sum(r => r.Bytes);
            _matches = rows;
            ShowMatches();
            StatusText.Text = rows.Count == 0
                ? "No matches — loosen a condition or check the index is current."
                : $"{rows.Count:N0} match(es), {FileItem.FormatSize(totalBytes)} total" +
                  (rows.Count > DisplayCap ? $" — showing the first {DisplayCap:N0}" : "");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Search failed: {ex.Message}";
        }
        finally
        {
            SearchButton.IsEnabled = true;
            SearchBar.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Flattens the index into searchable rows: one row per logical unit plus
    /// one per indexed file. When asked, joins cleanup candidates by walking
    /// each file's ancestors, so category/risk filters work.
    /// </summary>
    private List<SearchRow> BuildRows(bool includeCleanup)
    {
        var index = _index!;
        var rows = new List<SearchRow>(index.Units.Count + index.AllFiles.Count);

        foreach (var unit in index.Units)
        {
            if (unit.Bytes == 0 || Exclusions.IsIgnored(unit.Path)) continue;
            rows.Add(new SearchRow
            {
                Name = unit.Name,
                Path = unit.Path,
                Bytes = unit.Bytes,
                Modified = DateTime.MinValue,
                TypeText = "Unit",
                Classification = unit.KindLabel,
                Owner = unit.KindLabel,
                IsUnit = true,
            });
        }

        // Cleanup join: path → (category label, risk label), resolved by
        // walking a file's ancestor folders (candidates can be files or dirs).
        Dictionary<string, CleanupCandidate>? cleanupByPath = null;
        if (includeCleanup)
        {
            var candidates = CleanupAdvisor.Analyze(new Progress<string>(t => Dispatcher.BeginInvoke(() => StatusText.Text = t)), _cts?.Token ?? CancellationToken.None);
            cleanupByPath = new Dictionary<string, CleanupCandidate>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates) cleanupByPath[c.Path] = c;
        }

        for (int i = 0; i < index.AllFiles.Count; i++)
        {
            var file = index.AllFiles[i];
            if (Exclusions.IsIgnored(file.Path)) continue;
            var unit = index.FileOwnerUnits[i] < index.Units.Count
                ? index.Units[index.FileOwnerUnits[i]]
                : null;

            var row = new SearchRow
            {
                Name = file.Name,
                Path = file.Path,
                Bytes = file.Bytes,
                Modified = file.Modified,
                TypeText = $"{file.TypeLabel} ({file.Extension})",
                Classification = unit?.KindLabel ?? "",
                Owner = unit?.Name ?? "",
                Duplicate = index.DuplicatePaths.Contains(file.Path) ? "yes" : "no",
            };

            if (cleanupByPath is not null)
            {
                var candidate = FindCovering(cleanupByPath, file.Path);
                if (candidate is not null)
                {
                    row.Risk = candidate.RiskLabel;
                    if (row.Classification.Length == 0) row.Classification = candidate.CategoryLabel;
                }
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>Finds the cleanup candidate covering a path (exact match or nearest ancestor).</summary>
    private static CleanupCandidate? FindCovering(Dictionary<string, CleanupCandidate> byPath, string path)
    {
        if (byPath.TryGetValue(path, out var exact)) return exact;
        try
        {
            var parent = Directory.GetParent(path)?.FullName;
            while (!string.IsNullOrEmpty(parent))
            {
                if (byPath.TryGetValue(parent, out var cover)) return cover;
                parent = Directory.GetParent(parent)?.FullName;
            }
        }
        catch { /* bad path */ }
        return null;
    }

    // ---------- Results ----------

    private void ShowMatches() => ResultsGrid.ItemsSource = _matches.Take(DisplayCap).ToList();

    private List<SearchRow> SelectedRows() => ResultsGrid.SelectedItems.Cast<SearchRow>().ToList();

    private void ResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int count = ResultsGrid.SelectedItems.Count;
        DeleteButton.IsEnabled = count > 0;
        DeleteButton.Content = count > 0 ? $"Move {count} selected to Recycle Bin" : "Move selected to Recycle Bin";
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is SearchRow row) ShellActions.Reveal(row.Path);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var moved = ConfirmDeleteWindow.Ask(this, SelectedRows().Select(r => r.Path), "Advanced search");
        if (moved.Count == 0) return;
        _matches.RemoveAll(row => moved.Any(path => PathRules.IsSameOrInside(row.Path, path)));
        ShowMatches();
        StatusText.Text = $"Moved {moved.Count} item(s) to the Recycle Bin — undo this in History.";
    }

    private void Ignore_Click(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows();
        if (rows.Count == 0) return;
        Exclusions.Add(rows.Select(r => r.Path));
        _matches.RemoveAll(r => Exclusions.IsIgnored(r.Path));
        ShowMatches();
        StatusText.Text = $"Ignoring {rows.Count} item(s) from now on — undo this in Settings.";
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var status = ShellActions.Export(this, "File Custodian search",
            new[] { "Name", "Bytes", "Modified", "Type", "Classification", "Owner", "Risk", "Duplicate", "Path" },
            _matches.Select(r => new object?[]
            {
                r.Name, r.Bytes, r.Modified.Year < 2000 ? null : r.Modified, r.TypeText, r.Classification,
                r.Owner, r.Risk, r.Duplicate, r.Path,
            }).ToList());
        if (status is not null) StatusText.Text = status;
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        StorageIndex.Invalidate();
        SearchButton.IsEnabled = RescanButton.IsEnabled = false;
        BuildOverlay.Visibility = Visibility.Visible;
        await BuildIndexAsync();
        // Cancelled or failed: the index we already had is still usable.
        BuildOverlay.Visibility = Visibility.Collapsed;
        SearchButton.IsEnabled = RescanButton.IsEnabled = _index is not null;
    }

    // ---------- Saved searches ----------

    private void SavedBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SavedBox.SelectedItem is not SavedSearch saved) return;
        _conditions.Clear();
        foreach (var c in saved.Conditions)
            _conditions.Add(new SearchCondition { Field = c.Field, Op = c.Op, Value = c.Value });
        IncludeCleanupCheck.IsChecked = saved.IncludeCleanup;
    }

    private void SaveSearch_Click(object sender, RoutedEventArgs e)
    {
        var name = SavedBox.Text.Trim();
        if (name.Length == 0)
        {
            StatusText.Text = "Type a name for this search in the box first.";
            return;
        }
        UpdateSaved(name, new SavedSearch
        {
            Name = name,
            IncludeCleanup = IncludeCleanupCheck.IsChecked == true,
            Conditions = _conditions
                .Select(c => new SearchCondition { Field = c.Field, Op = c.Op, Value = c.Value }).ToList(),
        });
        StatusText.Text = $"Saved search “{name}”.";
    }

    private void DeleteSearch_Click(object sender, RoutedEventArgs e)
    {
        var name = SavedBox.Text.Trim();
        if (name.Length == 0) return;
        UpdateSaved(name, null);
        StatusText.Text = $"Deleted saved search “{name}”.";
    }

    /// <summary>Replaces the search with this name, or removes it when <paramref name="search"/> is null.</summary>
    private void UpdateSaved(string name, SavedSearch? search)
    {
        var settings = AppSettings.Load();
        settings.SavedSearches.RemoveAll(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (search is not null) settings.SavedSearches.Add(search);
        settings.SavedSearches.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        AppSettings.Save(settings);
        SavedBox.ItemsSource = settings.SavedSearches.ToList();
        SavedBox.SelectedItem = search;
        SavedBox.Text = search?.Name ?? "";
    }
}
