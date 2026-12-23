using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;

namespace FileCustodian;

public sealed record DetailRow(string Key, string Value);

public sealed class FileSummary
{
    public required string Headline { get; init; }
    public IReadOnlyList<DetailRow> Details { get; init; } = Array.Empty<DetailRow>();

    public string ToPlainText(FileItem item)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"File Custodian summary — {item.Name}");
        sb.AppendLine(Headline);
        foreach (var row in Details)
            sb.AppendLine($"{row.Key}: {row.Value}");
        return sb.ToString();
    }
}

/// <summary>
/// Builds a plain-English description of a file from local metadata only.
/// No network access, no file modification.
/// </summary>
public static class FileSummarizer
{
    private static readonly HashSet<string> TextLikeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".csv", ".log", ".xml", ".html", ".htm", ".css",
        ".js", ".ts", ".jsx", ".tsx", ".py", ".cs", ".cpp", ".c", ".h", ".java",
        ".rb", ".go", ".rs", ".php", ".sh", ".sql", ".yml", ".yaml", ".ini", ".cfg",
    };

    public static Task<FileSummary> SummarizeAsync(FileItem item) =>
        Task.Run(() => Summarize(item));

    public static FileSummary Summarize(FileItem item)
    {
        var details = new List<DetailRow>();
        var ext = Path.GetExtension(item.FullPath);
        var sizeText = item.IsDirectory ? "—" : FileItem.FormatSize(item.SizeBytes);

        // ---- Common facts ----
        details.Add(new DetailRow("Type", item.IsDirectory ? "Folder" : $"{item.TypeLabel} ({(string.IsNullOrEmpty(ext) ? "no extension" : ext)})"));
        if (!item.IsDirectory)
            details.Add(new DetailRow("Size", $"{sizeText} ({item.SizeBytes:N0} bytes)"));
        details.Add(new DetailRow("Modified", item.Modified.ToString("dddd, d MMMM yyyy HH:mm")));
        try
        {
            FileSystemInfo info = item.IsDirectory
                ? new DirectoryInfo(item.FullPath)
                : new FileInfo(item.FullPath);
            details.Add(new DetailRow("Created", info.CreationTime.ToString("d MMM yyyy HH:mm")));
        }
        catch { /* metadata unavailable */ }
        details.Add(new DetailRow("Location", item.SourceFolder));

        string headline;

        if (item.IsDirectory)
        {
            int files = 0, dirs = 0;
            try
            {
                foreach (var _ in Directory.EnumerateFiles(item.FullPath)) { files++; if (files > 5000) break; }
                foreach (var _ in Directory.EnumerateDirectories(item.FullPath)) { dirs++; if (dirs > 5000) break; }
            }
            catch { /* access denied */ }
            if (item.FolderSizeBytes is long total)
            {
                details.Add(new DetailRow("Total size", $"{FileItem.FormatSize(total)} including subfolders"));
                headline = $"A folder holding {files:N0} file(s) and {dirs:N0} subfolder(s), {FileItem.FormatSize(total)} in total.";
            }
            else
            {
                headline = $"A folder holding {files:N0} file(s) and {dirs:N0} subfolder(s) at the top level.";
            }
        }
        else
        {
            headline = BuildHeadline(item, ext, sizeText, details);
        }

        if (item.Reasons.Count > 0)
            details.Add(new DetailRow("Detected from", $"{item.KindLabel}: {string.Join(", ", item.Reasons)}"));
        if (item.DeleteBlock is not null) details.Add(new DetailRow("Protected", $"Can't be deleted here: {item.DeleteBlock}."));
        else if (item.Caution is not null) details.Add(new DetailRow("Before deleting", item.Caution));

        return new FileSummary { Headline = headline, Details = details };
    }

    private static string BuildHeadline(FileItem item, string ext, string sizeText, List<DetailRow> details)
    {
        switch (item.Category)
        {
            case FileCategory.Image:
            {
                var dims = GetImageDimensions(item.FullPath);
                if (dims != null)
                    details.Add(new DetailRow("Dimensions", $"{dims.Value.Width} × {dims.Value.Height} pixels"));
                var kind = ext.TrimStart('.').ToUpperInvariant();
                var dimsText = dims != null ? $", {dims.Value.Width}×{dims.Value.Height} pixels" : "";
                return $"A {kind} image{dimsText}, {sizeText}. This looks like a downloaded picture or graphic.";
            }
            case FileCategory.Video:
                return $"A {ext.TrimStart('.').ToUpperInvariant()} video, {sizeText}. " +
                       "Duration and resolution aren't read by FileCustodian, but you can open it to check.";
            case FileCategory.Audio:
                return $"An audio file ({ext.TrimStart('.').ToUpperInvariant()}, {sizeText}) — music, a recording, or a sound effect.";
            case FileCategory.Document:
            {
                var preview = TryReadTextPreview(item.FullPath, out var lines, out var firstLine);
                if (preview)
                {
                    details.Add(new DetailRow("Lines", $"{lines:N0}"));
                    if (!string.IsNullOrWhiteSpace(firstLine))
                        details.Add(new DetailRow("Starts with", Truncate(firstLine.Trim(), 120)));
                }
                return $"A {ext.TrimStart('.').ToUpperInvariant()} document of {sizeText}." +
                       (preview ? $" It is plain text with {lines:N0} line(s)." : " Open it to see its contents.");
            }
            case FileCategory.Spreadsheet:
                return $"A spreadsheet ({ext.TrimStart('.').ToUpperInvariant()}, {sizeText}) — tabs of rows and columns, e.g. exported data or a budget.";
            case FileCategory.Presentation:
                return $"A presentation file ({ext.TrimStart('.').ToUpperInvariant()}, {sizeText}) — slides for a deck.";
            case FileCategory.Archive:
            {
                if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var zip = ZipFile.OpenRead(item.FullPath);
                        var count = zip.Entries.Count;
                        details.Add(new DetailRow("Contents", $"{count:N0} item(s) inside"));
                        return $"A ZIP archive of {sizeText} containing {count:N0} item(s). It's a compressed bundle — extract it to see what's inside.";
                    }
                    catch
                    {
                        return $"A ZIP archive of {sizeText}, but File Custodian couldn't read its contents (it may be corrupt or password-protected).";
                    }
                }
                return $"A {ext.TrimStart('.').ToUpperInvariant()} archive of {sizeText}. File Custodian can't look inside this archive format.";
            }
            case FileCategory.Application:
            {
                try
                {
                    var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(item.FullPath);
                    var product = string.IsNullOrWhiteSpace(vi.ProductName) ? null : vi.ProductName;
                    var description = string.IsNullOrWhiteSpace(vi.FileDescription) ? null : vi.FileDescription;
                    if (product != null) details.Add(new DetailRow("Product", product));
                    if (description != null) details.Add(new DetailRow("Description", description));
                    if (!string.IsNullOrWhiteSpace(vi.CompanyName)) details.Add(new DetailRow("Publisher", vi.CompanyName));
                    if (!string.IsNullOrWhiteSpace(vi.FileVersion)) details.Add(new DetailRow("Version", vi.FileVersion));
                    var named = description ?? product;
                    return named != null
                        ? $"A program or installer: “{named}” ({sizeText}). Running it would install or launch software."
                        : $"An executable program or installer ({sizeText}). No product information is embedded in it.";
                }
                catch
                {
                    return $"An executable program or installer ({sizeText}).";
                }
            }
            case FileCategory.Code:
            {
                var preview = TryReadTextPreview(item.FullPath, out var lines, out _);
                if (preview)
                    details.Add(new DetailRow("Lines", $"{lines:N0}"));
                return $"A source-code / config file ({ext.TrimStart('.').ToUpperInvariant()}, {sizeText})" +
                       (preview ? $" with {lines:N0} line(s)." : ".");
            }
            case FileCategory.Font:
                return $"A font file ({ext.TrimStart('.').ToUpperInvariant()}, {sizeText}) — typeface characters for apps or the system.";
            default:
                return $"A file of type “{item.TypeLabel}” ({(string.IsNullOrEmpty(ext) ? "no extension" : ext)}, {sizeText}). " +
                       "File Custodian doesn't have a specific category for this kind of file.";
        }
    }

    // ---- Helpers ----

    private static (int Width, int Height)? GetImageDimensions(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch
        {
            return null; // unsupported or corrupt image format
        }
    }

    private static bool TryReadTextPreview(string path, out int lines, out string firstLine)
    {
        lines = 0;
        firstLine = "";
        try
        {
            var info = new FileInfo(path);
            if (info.Length > 5 * 1024 * 1024) return false; // too big to bother

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8, true, 4096, leaveOpen: true);
            var sample = new char[512];
            int read = reader.Read(sample, 0, 512);
            if (read > 0 && new string(sample, 0, read).Contains('\0'))
                return false; // binary content

            reader.BaseStream.Seek(0, SeekOrigin.Begin);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                lines++;
                if (string.IsNullOrWhiteSpace(firstLine) && !string.IsNullOrWhiteSpace(line))
                    firstLine = line;
                if (lines >= 200_000) break;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}