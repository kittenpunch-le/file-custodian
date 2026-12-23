using System.IO;
using System.Windows;

namespace FileCustodian;

/// <summary>
/// The guarded move to the Recycle Bin as a dialog, for windows that have no
/// built-in confirmation: measures the items, lists exactly what will move,
/// explains what is skipped, and only then acts.
/// </summary>
public partial class ConfirmDeleteWindow
{
    private readonly string _source;
    private List<FileItem> _movable = new();
    private bool _moving;
    private List<string> _moved = new();

    private ConfirmDeleteWindow(Window owner, IReadOnlyList<string> paths, string source)
    {
        InitializeComponent();
        Owner = owner;
        _source = source;
        // Closing half-way would hide what is still being moved.
        Closing += (_, e) => e.Cancel = _moving;
        _ = PrepareAsync(paths);
    }

    /// <summary>Asks, moves, and returns the paths that went to the Recycle Bin.</summary>
    public static IReadOnlyList<string> Ask(Window owner, IEnumerable<string> paths, string source)
    {
        // Something inside another selected folder goes with that folder.
        var kept = new List<string>();
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.OrderBy(p => p.Length))
        {
            bool covered = false;
            for (var p = PathRules.Normalize(path); p.Length > 2 && !covered; p = p[..Math.Max(p.LastIndexOf('\\'), 0)])
                covered = roots.Contains(p);
            if (!covered && roots.Add(PathRules.Normalize(path))) kept.Add(path);
        }
        if (kept.Count == 0) return Array.Empty<string>();

        var dialog = new ConfirmDeleteWindow(owner, kept, source);
        dialog.ShowDialog();
        return dialog._moved;
    }

    private async Task PrepareAsync(IReadOnlyList<string> paths)
    {
        var (movable, skipped, cautions) = await Task.Run(() =>
        {
            var ok = new List<FileItem>();
            var no = new List<string>();
            var careful = new List<string>();
            var units = StorageIndex.Cached?.Units.ToLookup(u => u.Path, u => u.Folder, StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                try
                {
                    string folder = Path.GetDirectoryName(path) ?? "";
                    var item = Directory.Exists(path)
                        ? FileItem.FromDirectory(path, folder)
                        : FileItem.FromFile(path, folder);
                    if (item.IsDirectory) item.SetFolderSize(FolderSizer.Collect(path));

                    var unit = units?[path].FirstOrDefault();
                    if ((unit?.DeleteBlock ?? DeletionGuard.WhyBlocked(path)) is { } reason) no.Add($"{path} — {reason}");
                    else if (!RecycleBin.CanSend(item)) no.Add($"{path} — too large for the Recycle Bin");
                    else
                    {
                        ok.Add(item);
                        if ((unit?.Caution ?? DeletionGuard.Caution(path)) is { } caution) careful.Add($"{item.Name} — {caution}");
                    }
                }
                catch { no.Add($"{path} — no longer there, or access denied"); }
            }
            return (ok, no, careful);
        });

        _movable = movable;
        long bytes = movable.Sum(i => i.IsDirectory ? i.FolderSizeBytes ?? 0 : i.SizeBytes);
        SummaryText.Text = movable.Count > 0
            ? $"You are about to move {movable.Count} item(s) ({FileItem.FormatSize(bytes)}) to the Recycle Bin. " +
              "Nothing is permanently deleted: History can put them back until you empty the bin."
            : "None of the selected items can be moved to the Recycle Bin. They have not been touched.";

        var warnings = new List<string>();
        if (skipped.Count > 0)
            warnings.Add($"{skipped.Count} item(s) will be skipped:\n" + Summarize(skipped, "\n"));
        if (cautions.Count > 0)
            warnings.Add("Check before you continue:\n" + Summarize(cautions, "\n"));
        WarningText.Text = "⚠  " + string.Join("\n", warnings);
        WarningText.Visibility = warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        ItemList.ItemsSource = movable.Select(i => $"{i.Emoji}  {i.FullPath}   ({i.SizeText})").ToList();
        ProgressPanel.Visibility = Visibility.Collapsed;
        ConfirmButton.IsEnabled = movable.Count > 0;
    }

    private static string Summarize(List<string> lines, string separator) =>
        string.Join(separator, lines.Take(4)) + (lines.Count > 4 ? $"{separator}…and {lines.Count - 4} more" : "");

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        _moving = true;
        ConfirmButton.IsEnabled = CancelButton.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        MoveBar.IsIndeterminate = false;
        MoveBar.Maximum = _movable.Count;

        IProgress<(int Done, string Name)> progress = new Progress<(int Done, string Name)>(p =>
        {
            MoveBar.Value = p.Done;
            ProgressText.Text = $"Moving {p.Done + 1} of {_movable.Count}: {p.Name}";
        });
        var result = await Task.Run(() =>
            CleanupService.Move(_movable, _source, CleanupService.DescribeCounts, progress));

        _moving = false;
        _moved = result.Moved.Select(i => i.FullPath).ToList();
        if (result.Failed > 0)
            MessageBox.Show(this, $"{result.Failed} item(s) could not be moved (in use, or access denied).",
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        Close();
    }
}
