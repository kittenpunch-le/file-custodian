using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FileCustodian;

/// <summary>One row of the query builder: field, operator, value.</summary>
public sealed class SearchCondition
{
    public static readonly string[] Fields =
    {
        "Size", "Age (days)", "Extension / type", "Location",
        "Classification", "Risk", "Duplicate", "Owner / unit",
    };
    public static readonly string[] Ops = { ">", "<", "=", "contains" };

    // Instance pass-throughs: XAML data binding cannot see static members.
    public IReadOnlyList<string> FieldOptions => Fields;
    public IReadOnlyList<string> OpOptions => Ops;

    public string Field { get; set; } = "Size";
    public string Op { get; set; } = ">";
    public string Value { get; set; } = "";
}

/// <summary>One searchable row: a logical unit or an indexed file.</summary>
public sealed class SearchRow
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required long Bytes { get; init; }
    public required DateTime Modified { get; init; }
    public required string TypeText { get; init; }
    public string Classification { get; set; } = "";
    public required string Owner { get; init; }
    public string Risk { get; set; } = "";
    public string Duplicate { get; set; } = "";
    public bool IsUnit { get; init; }

    public string SizeText => FileItem.FormatSize(Bytes);
    public string ModifiedText => Modified.Year < 2000 ? "—" : Modified.ToString("yyyy-MM-dd");
}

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
    private CancellationTokenSource? _cts;

    public SearchWindow()
    {
        InitializeComponent();
        ConditionList.ItemsSource = _conditions;
        _conditions.Add(new SearchCondition());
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
            StatusText.Text = _index.Sampled
                ? $"Index ready ({_index.Units.Count} units, {_index.AllFiles.Count:N0} files — sampled). Press Search to query it."
                : $"Index ready ({_index.Units.Count} units, {_index.AllFiles.Count:N0} files). Press Search to query it.";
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
                return built.Where(row => conditions.All(c => Match(row, c))).ToList();
            });

            long totalBytes = rows.Sum(r => r.Bytes);
            ResultsGrid.ItemsSource = rows.Take(DisplayCap).ToList();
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

    // ---------- Condition matching ----------

    private static bool Match(SearchRow row, SearchCondition c)
    {
        string value = c.Value.Trim();
        if (value.Length == 0) return true;

        switch (c.Field)
        {
            case "Size":
                if (!TryParseBytes(value, out long bytes)) return true;
                return Compare(row.Bytes, c.Op, bytes);

            case "Age (days)":
                if (!double.TryParse(value, out double days)) return true;
                // Units have no single modification date; only dated files answer age queries.
                if (row.IsUnit || row.Modified.Year < 2000) return false;
                double age = (DateTime.Now - row.Modified).TotalDays;
                return CompareDays(age, c.Op, days);

            case "Extension / type":
                string v = value.TrimStart('.').ToLowerInvariant();
                // "video" matches the type label; "mp4" matches the extension.
                if (row.TypeText.Contains(v, StringComparison.OrdinalIgnoreCase)) return true;
                return string.Equals(row.Path.Split('.').Last(), v, StringComparison.OrdinalIgnoreCase);

            case "Location":
                return c.Op == "="
                    ? row.Path.StartsWith(value, StringComparison.OrdinalIgnoreCase)
                    : row.Path.Contains(value, StringComparison.OrdinalIgnoreCase);

            case "Classification":
                return CompareText(row.Classification, c.Op, value);

            case "Risk":
                return CompareText(row.Risk, c.Op, value);

            case "Duplicate":
                return CompareText(row.Duplicate, c.Op, value);

            case "Owner / unit":
                return CompareText(row.Owner, c.Op, value);

            default:
                return true;
        }
    }

    private static bool Compare(long a, string op, long b) => op switch
    {
        ">" => a > b,
        "<" => a < b,
        "=" => a == b,
        _ => true,
    };

    private static bool CompareDays(double a, string op, double b) => op switch
    {
        ">" => a > b,
        "<" => a < b,
        "=" => Math.Abs(a - b) < 1,
        _ => true,
    };

    private static bool CompareText(string a, string op, string b) => op switch
    {
        "=" => string.Equals(a, b, StringComparison.OrdinalIgnoreCase),
        "contains" => a.Contains(b, StringComparison.OrdinalIgnoreCase),
        _ => a.Contains(b, StringComparison.OrdinalIgnoreCase), // >/< are meaningless on text
    };

    /// <summary>Parses "5GB", "500 MB", "1.5 TB" or a bare byte count.</summary>
    private static bool TryParseBytes(string text, out long bytes)
    {
        bytes = 0;
        text = text.Trim();
        if (text.Length == 0) return false;

        int i = 0;
        while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.' || text[i] == '-')) i++;
        if (i == 0) return false;
        if (!double.TryParse(text[..i], out double number)) return false;

        string suffix = text[i..].Trim().ToUpperInvariant();
        double multiplier = suffix switch
        {
            "" or "B" => 1,
            "K" or "KB" => 1024,
            "M" or "MB" => 1024.0 * 1024,
            "G" or "GB" => 1024.0 * 1024 * 1024,
            "T" or "TB" => 1024.0 * 1024 * 1024 * 1024,
            _ => double.NaN,
        };
        if (double.IsNaN(multiplier)) return false;

        bytes = (long)(number * multiplier);
        return bytes >= 0;
    }

    // ---------- Results ----------

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is SearchRow row)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = row.IsUnit ? $"\"{row.Path}\"" : $"/select,\"{row.Path}\"",
                    UseShellExecute = true,
                });
            }
            catch { /* ignore launch failures */ }
        }
    }
}