using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FileCustodian;

/// <summary>One node of the expandable usage tree. Children load lazily on expand.</summary>
public sealed class TreeNode : INotifyPropertyChanged
{
    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set { _isExpanded = value; OnPropertyChanged(); }
    }

    public string Name { get; }
    public string Path { get; }
    public string Icon { get; }
    public string Detail { get; }
    public long Bytes { get; set; } = -1;
    public bool IsUnit { get; }
    public bool IsFile { get; }
    public bool IsPlaceholder { get; }
    public bool IsDrive { get; }
    public string SizeText => IsPlaceholder ? "" : Bytes < 0 ? "…" : FileItem.FormatSize(Bytes);

    public ObservableCollection<TreeNode> Children { get; } = new();
    public bool Loaded { get; set; }
    public bool Loading { get; set; }

    public TreeNode(string name, string path, string icon, long bytes = -1,
        string detail = "", bool isUnit = false, bool isFile = false,
        bool isPlaceholder = false, bool isDrive = false)
    {
        Name = name; Path = path; Icon = icon; Detail = detail; Bytes = bytes;
        IsUnit = isUnit; IsFile = isFile; IsPlaceholder = isPlaceholder; IsDrive = isDrive;
        // Without a child the tree shows no expander, so nothing could load it.
        if (!isFile && !isPlaceholder && path.Length > 0)
            Children.Add(new TreeNode("Measuring…", "", "⏳", isPlaceholder: true));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Row of the file-type breakdown view.</summary>
public sealed class TypeRowItem
{
    public required string Label { get; init; }
    public required string CountText { get; init; }
    public required string SizeText { get; init; }
    public required double BarWidth { get; init; }
    public required Brush Brush { get; init; }
}

/// <summary>Row of the ranked-units table.</summary>
public sealed record RankedRow(string Name, string KindLabel, string Drive, string SizeText, long Bytes, string Path);

/// <summary>
/// Four views over one shared scan index: an expandable directory tree that
/// leads with smart-detected logical units, a squarified treemap you can drill
/// into (also unit-first, so intermediate directories don't fragment the
/// picture), a file-type breakdown, and a ranked table of units.
/// </summary>
public partial class VisualizationWindow
{
    private const int MeasureBudgetSeconds = 10;
    private const int MaxChildrenPerNode = 500;

    private static readonly Brush[] Palette =
    {
        new SolidColorBrush(Color.FromRgb(0x4C, 0x78, 0xA8)),
        new SolidColorBrush(Color.FromRgb(0xF5, 0x85, 0x18)),
        new SolidColorBrush(Color.FromRgb(0x54, 0xA2, 0x4B)),
        new SolidColorBrush(Color.FromRgb(0xE4, 0x57, 0x56)),
        new SolidColorBrush(Color.FromRgb(0x72, 0xB7, 0xB2)),
        new SolidColorBrush(Color.FromRgb(0xB2, 0x79, 0xA2)),
        new SolidColorBrush(Color.FromRgb(0xEE, 0xCA, 0x3B)),
        new SolidColorBrush(Color.FromRgb(0x9D, 0x7A, 0x66)),
    };

    private readonly Dictionary<string, TreeNode> _nodeCache = new(StringComparer.OrdinalIgnoreCase);
    private StorageIndex? _index;
    private CancellationTokenSource? _cts;
    private List<TreeNode> _treemapNodes = new();
    private readonly Stack<TreeNode> _drill = new();

    public VisualizationWindow()
    {
        InitializeComponent();
        foreach (var brush in Palette) brush.Freeze();
        Closing += (_, _) => _cts?.Cancel();
        _ = BuildAsync();
    }

    // ---------- Index build ----------

    private async Task BuildAsync()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        BuildOverlay.Visibility = Visibility.Visible;
        BuildProgressBar.IsIndeterminate = true;
        BuildText.Text = "Scanning drives for logical storage units…";
        StatusText.Text = "Preparing…";
        RebuildButton.IsEnabled = false;

        try
        {
            var progress = new Progress<string>(text => BuildText.Text = text);
            var index = await StorageIndex.BuildAsync(progress, ct);
            if (ct.IsCancellationRequested) return;
            _index = index;

            BuildTree();
            BuildTreemapRoot();
            BuildTypeList();
            BuildRanked();

            StatusText.Text =
                $"{index.Units.Count(IsShown)} logical unit(s), {index.AllFiles.Count:N0} file(s) indexed" +
                (index.Sampled ? " (sampled)" : "") +
                $"  •  {index.DuplicatePaths.Count} duplicate file(s)  •  {index.AgeText}";
            BuildOverlay.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            BuildOverlay.Visibility = Visibility.Collapsed;
            StatusText.Text = "Build cancelled.";
        }
        catch (Exception ex)
        {
            BuildOverlay.Visibility = Visibility.Collapsed;
            StatusText.Text = $"Build failed: {ex.Message}";
        }
        finally
        {
            RebuildButton.IsEnabled = true;
        }
    }

    private async void Rebuild_Click(object sender, RoutedEventArgs e)
    {
        StorageIndex.Invalidate();
        _nodeCache.Clear();
        _drill.Clear();
        await BuildAsync();
    }

    private void CancelBuild_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    // ---------- Tree ----------

    private void BuildTree()
    {
        var root = new TreeNode("This PC", "", "💻") { IsExpanded = true };
        foreach (var drive in DriveInfo.GetDrives()
                     .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable))
        {
            var node = new TreeNode(drive.Name.TrimEnd('\\'), drive.Name, "💽",
                drive.TotalSize - drive.TotalFreeSpace, isDrive: true);
            root.Children.Add(node);
        }
        UsageTree.ItemsSource = new[] { root };
    }

    private void UsageTree_Expanded(object sender, RoutedEventArgs e)
    {
        // The handler sits on the tree, so the expanded item is the event's source.
        if (e.OriginalSource is TreeViewItem { DataContext: TreeNode node })
            _ = EnsureLoadedAsync(node);
    }

    private async Task EnsureLoadedAsync(TreeNode node)
    {
        if (node.Loaded || node.Loading || node.IsPlaceholder || node.Path.Length == 0) return;

        // Drives expand instantly from the index (their "children" are units).
        if (node.IsDrive && _index is not null)
        {
            node.Children.Clear();
            foreach (var unit in _index.Units
                         .Where(u => IsShown(u) && u.Path.StartsWith(node.Path, StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(u => u.Bytes))
            {
                node.Children.Add(GetUnitNode(unit));
            }
            node.Loaded = true;
            return;
        }

        node.Loading = true;
        var children = await Task.Run(() => LoadChildren(node.Path));
        node.Children.Clear();
        foreach (var child in children) node.Children.Add(child);
        node.Loaded = true;
        node.Loading = false;
    }

    private TreeNode GetUnitNode(IndexUnit unit)
    {
        if (_nodeCache.TryGetValue(unit.Path, out var cached)) return cached;
        var node = new TreeNode(unit.Name, unit.Path, "📦", unit.Bytes,
            detail: unit.KindLabel, isUnit: true);
        _nodeCache[unit.Path] = node;
        return node;
    }

    /// <summary>
    /// Lists a folder's immediate children. Directories are measured with a
    /// time budget (a huge game folder can take minutes otherwise); files get
    /// their length from metadata only.
    /// </summary>
    private static List<TreeNode> LoadChildren(string path)
    {
        var result = new List<TreeNode>();
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(path); }
        catch { return result; }

        var stopwatch = Stopwatch.StartNew();
        var budget = TimeSpan.FromSeconds(MeasureBudgetSeconds);
        var dirs = new List<string>();
        var files = new List<string>();
        foreach (var entry in entries)
        {
            try
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                if ((attrs & FileAttributes.Directory) != 0) dirs.Add(entry);
                else files.Add(entry);
            }
            catch { /* vanished */ }
        }

        dirs.Sort(StringComparer.OrdinalIgnoreCase);
        files.Sort(StringComparer.OrdinalIgnoreCase);

        var nodes = new List<TreeNode>();
        foreach (var dir in dirs.Take(MaxChildrenPerNode))
        {
            long bytes = -1;
            if (stopwatch.Elapsed < budget)
            {
                try { bytes = FolderSizer.Collect(dir); }
                catch { /* inaccessible */ }
            }
            nodes.Add(new TreeNode(NameOf(dir), dir, "📁", bytes));
        }
        foreach (var file in files.Take(MaxChildrenPerNode))
        {
            try
            {
                var info = new FileInfo(file);
                var category = Catalog.GetCategory(file);
                nodes.Add(new TreeNode(info.Name, file, Catalog.GetEmoji(category), info.Length, isFile: true));
            }
            catch { /* vanished */ }
        }

        // Folders first (biggest known size first), then files by size.
        result.AddRange(nodes
            .Where(n => !n.IsFile)
            .OrderByDescending(n => n.Bytes < 0 ? long.MinValue : n.Bytes));
        result.AddRange(nodes
            .Where(n => n.IsFile)
            .OrderByDescending(n => n.Bytes));

        int hidden = (dirs.Count - Math.Min(dirs.Count, MaxChildrenPerNode))
                   + (files.Count - Math.Min(files.Count, MaxChildrenPerNode));
        if (hidden > 0)
            result.Add(new TreeNode($"…and {hidden} more", "", "⋯", isPlaceholder: true));

        return result;
    }

    private static string NameOf(string path)
    {
        try { return new DirectoryInfo(path).Name; }
        catch { return path; }
    }

    // ---------- Treemap ----------

    private void BuildTreemapRoot()
    {
        _drill.Clear();
        _treemapNodes = _index!.Units
            .Where(IsShown)
            .OrderByDescending(u => u.Bytes)
            .Select(GetUnitNode)
            .ToList();
        UpdateTreemapChrome();
        RenderTreemap();
    }

    private void UpdateTreemapChrome()
    {
        _selectedTiles.Clear(); // a different level is on screen
        UpdateSelectionButton();
        TreemapBackButton.IsEnabled = _drill.Count > 0;
        TreemapPathText.Text = _drill.Count == 0
            ? "All logical units — double-click a tile to look inside it, Ctrl+click to select"
            : string.Join("  ›  ", _drill.Reverse().Select(n => n.Name));
    }

    private async void OpenTile(TreeNode node)
    {
        if (node.IsFile) return;
        await EnsureLoadedAsync(node);
        _drill.Push(node);
        _treemapNodes = node.Children.Where(c => !c.IsPlaceholder).ToList();
        UpdateTreemapChrome();
        RenderTreemap();
    }

    private void TreemapBack_Click(object sender, RoutedEventArgs e)
    {
        if (_drill.Count == 0) return;
        var popped = _drill.Pop();
        if (_drill.Count == 0)
        {
            BuildTreemapRoot();
            return;
        }
        _treemapNodes = _drill.Peek().Children.Where(c => !c.IsPlaceholder).ToList();
        UpdateTreemapChrome();
        RenderTreemap();
    }

    private void TreemapCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderTreemap();

    private readonly HashSet<TreeNode> _selectedTiles = new();

    private void MarkSelected(Border tile, TreeNode node)
    {
        bool selected = _selectedTiles.Contains(node);
        tile.BorderThickness = new Thickness(selected ? 3 : 0);
        tile.SetResourceReference(Border.BorderBrushProperty, "FtTextPrimary");
    }

    private void UpdateSelectionButton()
    {
        DeleteTilesButton.IsEnabled = _selectedTiles.Count > 0;
        DeleteTilesButton.Content = _selectedTiles.Count > 0
            ? $"Move {_selectedTiles.Count} selected ({FileItem.FormatSize(_selectedTiles.Sum(n => Math.Max(n.Bytes, 0)))})"
            : "Move selected to Recycle Bin";
    }

    private void RenderTreemap()
    {
        TreemapCanvas.Children.Clear();
        if (_treemapNodes.Count == 0) return;

        double w = TreemapCanvas.ActualWidth, h = TreemapCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return; // laid out again when the tab gets a size

        var layout = TreemapLayout.Layout(
            _treemapNodes.Select(n => ((double)Math.Max(n.Bytes, 0), (object)n)).ToList(), w, h);

        foreach (var tile in layout)
        {
            var node = (TreeNode)tile.Item;
            var brush = Palette[StableIndex(node.KindOrCategory(), Palette.Length)];
            var border = new Border
            {
                Width = Math.Max(tile.W - 2, 1),
                Height = Math.Max(tile.H - 2, 1),
                Background = brush,
                CornerRadius = new CornerRadius(3),
                ToolTip = $"{node.Name} — {node.SizeText}{(node.Detail.Length > 0 ? $" ({node.Detail})" : "")}",
                Cursor = node.IsFile ? Cursors.Arrow : Cursors.Hand,
            };
            Canvas.SetLeft(border, tile.X + 1);
            Canvas.SetTop(border, tile.Y + 1);

            if (tile.W >= 70 && tile.H >= 26)
            {
                border.Child = new TextBlock
                {
                    Text = tile.H >= 44
                        ? $"{node.Name}\n{node.SizeText}"
                        : node.Name,
                    FontSize = 11,
                    Foreground = Brushes.White,
                    Margin = new Thickness(4, 2, 4, 2),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
            }

            border.DataContext = node;
            border.ContextMenu = (ContextMenu)Resources["NodeMenu"];
            MarkSelected(border, node);
            // Only button-down reports a double-click.
            border.MouseLeftButtonDown += (_, args) =>
            {
                if (Keyboard.Modifiers == ModifierKeys.Control)
                {
                    if (!_selectedTiles.Remove(node)) _selectedTiles.Add(node);
                    MarkSelected(border, node);
                    UpdateSelectionButton();
                }
                else if (args.ClickCount == 2) OpenTile(node);
            };

            TreemapCanvas.Children.Add(border);
        }
    }

    // ---------- File-type breakdown ----------

    private void BuildTypeList()
    {
        var stats = _index!.TypeStats;
        long max = stats.Count == 0 ? 1 : stats.Max(s => s.Bytes);
        var rows = stats.Select((s, i) => new TypeRowItem
        {
            Label = s.Label,
            CountText = $"{s.Count:N0} file(s)",
            SizeText = FileItem.FormatSize(s.Bytes),
            BarWidth = Math.Max(2, s.Bytes / (double)max * 320),
            Brush = Palette[i % Palette.Length],
        }).ToList();
        TypeList.ItemsSource = rows;
    }

    // ---------- Ranked table ----------

    private void BuildRanked()
    {
        var rows = _index!.Units
            .Where(IsShown)
            .OrderByDescending(u => u.Bytes)
            .Select(u => new RankedRow(
                u.Name,
                u.KindLabel,
                System.IO.Path.GetPathRoot(u.Path) ?? "",
                FileItem.FormatSize(u.Bytes),
                u.Bytes,
                u.Path))
            .ToList();
        RankedGrid.ItemsSource = rows;
    }

    // ---------- Item actions ----------

    /// <summary>Hides ignored units and ones that were moved to the bin.</summary>
    private static bool IsShown(IndexUnit unit) => unit.Bytes > 0 && !Exclusions.IsIgnored(unit.Path);

    /// <summary>The path of the row, tile or tree node whose menu was used.</summary>
    private string? MenuPath(object sender)
    {
        var target = (sender as FrameworkElement)?.Parent is ContextMenu { PlacementTarget: FrameworkElement element }
            ? element
            : null;
        string? path = ReferenceEquals(target, RankedGrid)
            ? (RankedGrid.SelectedItem as RankedRow)?.Path
            : (target?.DataContext as TreeNode)?.Path;
        return string.IsNullOrEmpty(path) ? null : path;
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (MenuPath(sender) is { } path) ShellActions.Reveal(path);
    }

    private void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (MenuPath(sender) is { } path) ShellActions.Uninstall(this, path);
    }

    private void Ignore_Click(object sender, RoutedEventArgs e)
    {
        if (MenuPath(sender) is not { } path) return;
        Exclusions.Add(new[] { path });
        ShowAfterChange();
        StatusText.Text = $"Ignoring {path} from now on — undo this in Settings.";
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (MenuPath(sender) is { } path) Delete(new[] { path });
    }

    private void DeleteTiles_Click(object sender, RoutedEventArgs e) =>
        Delete(_selectedTiles.Select(n => n.Path).ToList());

    private void Delete(IReadOnlyList<string> paths)
    {
        var moved = ConfirmDeleteWindow.Ask(this, paths, "Visualization");
        if (moved.Count == 0) return;
        ShowAfterChange();
        StatusText.Text = $"Moved {moved.Count} item(s) to the Recycle Bin — undo this in History.";
    }

    /// <summary>Redraws every view from the updated index, starting at the top level.</summary>
    private void ShowAfterChange()
    {
        _index = StorageIndex.Cached ?? _index;
        _nodeCache.Clear();
        BuildTree();
        BuildTreemapRoot();
        BuildTypeList();
        BuildRanked();
    }

    // ---------- Helpers ----------

    /// <summary>Stable palette slot for a node (by kind/type, not allocation order).</summary>
    private static int StableIndex(string key, int modulo)
    {
        uint hash = 2166136261;
        foreach (char c in key)
        {
            hash = (hash ^ c) * 16777619;
        }
        return (int)(hash % (uint)modulo);
    }
}

/// <summary>Extra helpers for tree nodes used by the treemap.</summary>
public static class TreeNodeExtensions
{
    /// <summary>Kind label for units, file category for files — the treemap's colour key.</summary>
    public static string KindOrCategory(this TreeNode node)
    {
        if (node.Detail.Length > 0) return node.Detail;
        if (node.IsFile)
        {
            try { return Catalog.GetLabel(Catalog.GetCategory(node.Path)); }
            catch { return "File"; }
        }
        return "Folder";
    }
}