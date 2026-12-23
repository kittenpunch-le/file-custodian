using System.ComponentModel;
using System.IO;

namespace FileCustodian;

/// <summary>One row in the file list.</summary>
public sealed partial class FileItem : INotifyPropertyChanged
{
    public required string FullPath { get; init; }
    public required string SourceFolder { get; init; }
    public bool IsDirectory { get; init; }
    public long SizeBytes { get; init; }
    public DateTime Modified { get; init; }
    public FileCategory Category { get; init; }

    public string Name => Path.GetFileName(FullPath);

    /// <summary>
    /// Optional friendly type override — smart scans label detected folders
    /// ("Steam game", "JavaScript project", …) instead of the generic "Folder".
    /// </summary>
    public string? KindLabel { get; init; }

    /// <summary>Why this may not be deleted, when a scan already found out; null otherwise.</summary>
    public string? DeleteBlock { get; init; }
    /// <summary>What to consider before deleting this, or null.</summary>
    public string? Caution { get; init; }
    /// <summary>Why the smart scan gave this its type.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();

    public string TypeLabel => KindLabel ?? (IsDirectory ? "Folder" : Catalog.GetLabel(Category));
    public string Emoji => IsDirectory ? "📁" : Catalog.GetEmoji(Category);

    /// <summary>Total size of a folder's contents, computed in the background. Null until known.</summary>
    public long? FolderSizeBytes { get; private set; }

    public string SizeText => IsDirectory
        ? (FolderSizeBytes.HasValue ? FormatSize(FolderSizeBytes.Value) : "…")
        : FormatSize(SizeBytes);

    public string ModifiedText => Modified.ToString("d MMM yyyy  HH:mm");

    /// <summary>Sort helper: files use their own size; folders use the computed total (0 while unknown).</summary>
    public long SortSizeBytes => IsDirectory ? FolderSizeBytes ?? 0 : SizeBytes;

    public void SetFolderSize(long bytes)
    {
        FolderSizeBytes = bytes;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FolderSizeBytes)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeText)));
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static FileItem FromFile(string path, string folder)
    {
        var info = new FileInfo(path);
        return new FileItem
        {
            FullPath = path,
            SourceFolder = folder,
            IsDirectory = false,
            SizeBytes = info.Length,
            Modified = info.LastWriteTime,
            Category = Catalog.GetCategory(path),
        };
    }

    public static FileItem FromDirectory(string path, string folder)
    {
        return new FileItem
        {
            FullPath = path,
            SourceFolder = folder,
            IsDirectory = true,
            Modified = Directory.GetLastWriteTime(path),
            Category = FileCategory.Folder,
        };
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        string[] units = { "KB", "MB", "GB", "TB", "PB" };
        // Pre-divide once so unit 0 ("KB") matches one division of the byte count.
        double size = bytes / 1024.0;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.#} {units[unit]}";
    }
}