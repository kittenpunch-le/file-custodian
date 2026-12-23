using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace FileCustodian;

/// <summary>One copy inside a group of identical files.</summary>
public sealed class DuplicateCopy : INotifyPropertyChanged
{
    private const int PreviewWidth = 330;
    private bool _remove;
    private ImageSource? _preview;

    public required IndexFile File { get; init; }
    public string Folder => System.IO.Path.GetDirectoryName(File.Path) ?? "";
    public string ModifiedText => $"Modified {File.Modified:d MMM yyyy HH:mm}";
    public string Emoji => Catalog.GetEmoji(File.Category);

    public bool Remove
    {
        get => _remove;
        set
        {
            if (_remove == value) return;
            _remove = value;
            Changed(nameof(Remove));
        }
    }

    /// <summary>Small picture for images; null leaves the type icon visible.</summary>
    public ImageSource? Preview
    {
        get => _preview;
        private set { _preview = value; Changed(nameof(Preview)); }
    }

    public async Task LoadPreviewAsync()
    {
        if (_preview is not null || File.Category != FileCategory.Image) return;
        Preview = await Task.Run<ImageSource?>(() =>
        {
            try
            {
                using var stream = System.IO.File.OpenRead(File.Path);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = PreviewWidth;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch { return null; } // not decodable here (e.g. HEIC without the codec)
        });
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Identical files, shown as one entry in the list.</summary>
public sealed class DuplicateSet : INotifyPropertyChanged
{
    public required string Hash { get; init; }
    public required List<DuplicateCopy> Copies { get; init; }

    public string Name => Copies[0].File.Name;
    public string Summary
    {
        get
        {
            int ticked = Copies.Count(c => c.Remove);
            return $"{Copies.Count} copies × {FileItem.FormatSize(Copies[0].File.Bytes)}" +
                   (ticked > 0 ? $"  •  removing {ticked}" : "");
        }
    }

    public void Keep(DuplicateCopy keeper)
    {
        foreach (var copy in Copies) copy.Remove = copy != keeper;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
}

/// <summary>
/// Side-by-side review of identical files, with rules for ticking many groups at
/// once. One copy of every file always stays, and is re-checked against the
/// ticked ones right before anything is moved.
/// </summary>
public partial class DuplicatesWindow
{
    private const int MaxFiles = 200_000;
    private const int MaxHashes = 20_000;
    private const long MaxBytes = 4L * 1024 * 1024 * 1024;
    private static readonly TimeSpan HashBudget = TimeSpan.FromMinutes(3);

    private readonly List<string> _folders;
    private List<DuplicateSet> _sets = new();
    private CancellationTokenSource? _cts;
    private bool _bulk;

    public DuplicatesWindow(IEnumerable<string> watchedFolders)
    {
        InitializeComponent();
        _folders = KnownFolders.Distinct(new[]
        {
            KnownFolders.Downloads, KnownFolders.Desktop, KnownFolders.Documents,
            KnownFolders.Pictures, KnownFolders.Videos, KnownFolders.Music,
        }.Concat(watchedFolders));
        Closing += (_, _) => _cts?.Cancel();
        _ = ScanAsync();
    }

    // ---------- Scan ----------

    private async Task ScanAsync()
    {
        var cts = _cts = new CancellationTokenSource();
        ScanButton.IsEnabled = false;
        ScanBar.Visibility = Visibility.Visible;
        IProgress<string> progress = new Progress<string>(t => { if (!cts.IsCancellationRequested) StatusText.Text = t; });
        try
        {
            progress.Report("Listing files…");
            var groups = await Task.Run(() => DuplicateFinder.Find(
                ListFiles(cts.Token), MaxBytes, MaxHashes, HashBudget, cts.Token, progress.Report));
            cts.Token.ThrowIfCancellationRequested();

            Show(groups
                .OrderByDescending(g => g.WastedBytes)
                .Select(g => new DuplicateSet
                {
                    Hash = g.Hash,
                    Copies = g.Files.Select(f => new DuplicateCopy { File = f }).ToList(),
                }).ToList());
        }
        catch (OperationCanceledException) { /* window closed */ }
        catch (Exception ex) { StatusText.Text = $"Scan failed: {ex.Message}"; }
        finally
        {
            ScanButton.IsEnabled = true;
            ScanBar.Visibility = Visibility.Collapsed;
        }
    }

    private List<IndexFile> ListFiles(CancellationToken ct)
    {
        var files = new List<IndexFile>();
        // Links and junctions would make a file look like its own duplicate.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        };
        foreach (var folder in _folders)
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (files.Count >= MaxFiles) return files;
            if (IsInsideTool(file.FullName) || Exclusions.IsIgnored(file.FullName)) continue;
            try { files.Add(new IndexFile(file.FullName, file.Length, file.LastWriteTime)); }
            catch { /* vanished */ }
        }
        return files;
    }

    /// <summary>Repositories and package folders repeat files on purpose.</summary>
    private static bool IsInsideTool(string path) =>
        path.Contains(@"\.git\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains(@"\node_modules\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains(@"\.venv\", StringComparison.OrdinalIgnoreCase);

    private void Show(List<DuplicateSet> sets)
    {
        _sets = sets;
        foreach (var set in sets)
            foreach (var copy in set.Copies)
                copy.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(DuplicateCopy.Remove)) OnTicked(set, copy);
                };
        GroupList.ItemsSource = sets;
        GroupList.SelectedIndex = sets.Count > 0 ? 0 : -1;
        UpdateStatus();
    }

    private void OnTicked(DuplicateSet set, DuplicateCopy copy)
    {
        // Ticking the last copy unticks another one, so something always stays.
        if (copy.Remove && set.Copies.All(c => c.Remove))
            set.Copies.First(c => c != copy).Remove = false;
        set.Refresh();
        if (!_bulk) UpdateStatus();
    }

    private void UpdateStatus()
    {
        var ticked = _sets.SelectMany(s => s.Copies).Where(c => c.Remove).ToList();
        long wasted = _sets.Sum(s => s.Copies[0].File.Bytes * (s.Copies.Count - 1));
        StatusText.Text = _sets.Count == 0
            ? "No duplicate files found in your personal and watched folders."
            : $"{_sets.Count:N0} group(s), {FileItem.FormatSize(wasted)} in extra copies" +
              (ticked.Count > 0 ? $"  •  {ticked.Count:N0} ticked ({FileItem.FormatSize(ticked.Sum(c => c.File.Bytes))})" : "");
        RemoveButton.IsEnabled = ticked.Count > 0;
    }

    private void GroupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var copies = (GroupList.SelectedItem as DuplicateSet)?.Copies;
        CopyList.ItemsSource = copies;
        foreach (var copy in copies ?? new()) _ = copy.LoadPreviewAsync();
    }

    // ---------- Rules ----------

    private void ApplyRule(Action<DuplicateSet> rule)
    {
        _bulk = true;
        foreach (var set in _sets) rule(set);
        _bulk = false;
        UpdateStatus();
    }

    private void KeepOldest_Click(object sender, RoutedEventArgs e) =>
        ApplyRule(s => s.Keep(s.Copies.MinBy(c => c.File.Modified)!));

    private void KeepNewest_Click(object sender, RoutedEventArgs e) =>
        ApplyRule(s => s.Keep(s.Copies.MaxBy(c => c.File.Modified)!));

    private void KeepFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Keep the copies in this folder" };
        if (dialog.ShowDialog(this) != true) return;
        ApplyRule(s =>
        {
            // Groups without a copy there are left as they are.
            if (s.Copies.Any(c => PathRules.IsSameOrInside(c.File.Path, dialog.FolderName)))
                foreach (var copy in s.Copies)
                    copy.Remove = !PathRules.IsSameOrInside(copy.File.Path, dialog.FolderName);
        });
    }

    private void Clear_Click(object sender, RoutedEventArgs e) =>
        ApplyRule(s => s.Copies.ForEach(c => c.Remove = false));

    // ---------- Actions ----------

    private void Scan_Click(object sender, RoutedEventArgs e) => _ = ScanAsync();

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DuplicateCopy copy }) ShellActions.Reveal(copy.File.Path);
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        RemoveButton.IsEnabled = false;
        ScanBar.Visibility = Visibility.Visible;
        StatusText.Text = "Checking that the copies are still identical…";
        var affected = _sets.Where(s => s.Copies.Any(c => c.Remove)).ToList();

        // The files may have changed since the scan. A copy is only removed when
        // both it and a copy that stays still have the content that was compared.
        var (safe, changed) = await Task.Run(() =>
        {
            var ok = new List<string>();
            int stale = 0;
            foreach (var set in affected)
            {
                bool kept = set.Copies.Any(c => !c.Remove && DuplicateFinder.TryHash(c.File.Path) == set.Hash);
                foreach (var copy in set.Copies.Where(c => c.Remove))
                {
                    if (kept && DuplicateFinder.TryHash(copy.File.Path) == set.Hash) ok.Add(copy.File.Path);
                    else stale++;
                }
            }
            return (ok, stale);
        });
        ScanBar.Visibility = Visibility.Collapsed;

        var moved = ConfirmDeleteWindow.Ask(this, safe, "Duplicate files").ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var set in _sets) set.Copies.RemoveAll(c => moved.Contains(c.File.Path));
        Show(_sets.Where(s => s.Copies.Count > 1).ToList());
        if (moved.Count > 0)
            StatusText.Text = $"Moved {moved.Count} copy(ies) to the Recycle Bin — undo this in History.";
        if (changed > 0)
            StatusText.Text = $"{changed} file(s) changed since the scan and were left alone — re-scan to compare them again.";
    }
}
