using System.IO;

namespace FileCustodian;

/// <summary>Broad kinds of file, for judging what a folder mostly holds.</summary>
public enum ContentClass
{
    Other, Image, Video, Audio, Document, Archive, Installer, Program, Code, Model, VmDisk, DiskImage, Rom,
}

/// <summary>Count and size per <see cref="ContentClass"/> for a folder and everything below it.</summary>
public sealed class ContentStats
{
    private static readonly int Size = Enum.GetValues<ContentClass>().Length;

    private static readonly Dictionary<string, ContentClass> ByExtension = Map(
        (ContentClass.Image, ".jpg .jpeg .png .gif .bmp .webp .heic .heif .avif .tif .tiff .raw .dng .cr2 .cr3 .nef .arw .orf .rw2 .raf .psd"),
        (ContentClass.Video, ".mp4 .mkv .avi .mov .wmv .webm .m4v .mpg .mpeg .m2ts .vob .flv .3gp .mxf .insv"),
        (ContentClass.Audio, ".mp3 .flac .wav .m4a .aac .ogg .opus .wma .aif .aiff .ape .m4b"),
        (ContentClass.Document, ".pdf .doc .docx .xls .xlsx .ppt .pptx .odt .ods .odp .rtf .epub .mobi .azw3 .cbz .cbr .djvu"),
        (ContentClass.Archive, ".zip .7z .rar .tar .gz .tgz .xz .bz2 .zst"),
        (ContentClass.Installer, ".msi .msix .msixbundle .appx .appxbundle .msu"),
        (ContentClass.Program, ".exe .dll .sys .ocx .pyd .node"),
        (ContentClass.Code, ".cs .c .cpp .cc .h .hpp .py .js .jsx .tsx .java .kt .go .rs .rb .php .swift .dart .lua .html .css .scss .sql .ipynb"),
        (ContentClass.Model, ".safetensors .gguf .ggml .ckpt .pt .pth .onnx"),
        (ContentClass.VmDisk, ".vmdk .vhd .vhdx .avhdx .vdi .qcow2"),
        (ContentClass.DiskImage, ".iso .img .wim .esd"),
        (ContentClass.Rom, ".nes .sfc .smc .gb .gbc .gba .nds .3ds .cia .n64 .z64 .v64 .nsp .xci .wbfs .rvz .gcm .cso .chd .pbp .gdi .wux .wua"));

    public readonly long[] Bytes = new long[Size];
    public readonly int[] Counts = new int[Size];

    private static Dictionary<string, ContentClass> Map(params (ContentClass Class, string Extensions)[] groups) =>
        groups.SelectMany(g => g.Extensions.Split(' ').Select(e => (e, g.Class)))
            .ToDictionary(p => p.e, p => p.Class, StringComparer.OrdinalIgnoreCase);

    public static ContentClass Classify(string fileName, string extension)
    {
        if (!ByExtension.TryGetValue(extension, out var found)) return ContentClass.Other;
        // A downloaded setup.exe is something to install, not a program in use.
        return found == ContentClass.Program && extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
               (fileName.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                fileName.Contains("install", StringComparison.OrdinalIgnoreCase)) &&
               !fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
            ? ContentClass.Installer
            : found;
    }

    public void Add(ContentClass type, long bytes)
    {
        Bytes[(int)type] += bytes;
        Counts[(int)type]++;
    }

    public void Add(ContentStats other, int sign = 1)
    {
        for (int i = 0; i < Size; i++)
        {
            Bytes[i] += sign * other.Bytes[i];
            Counts[i] += sign * other.Counts[i];
        }
    }

    public long this[ContentClass type] => Bytes[(int)type];
    public int Count(ContentClass type) => Counts[(int)type];
    public int TotalCount => Counts.Sum();

    public double Share(ContentClass type, long totalBytes) =>
        totalBytes > 0 ? (double)Bytes[(int)type] / totalBytes : 0;
}

/// <summary>One folder as the scan sees it.</summary>
internal sealed class DirNode
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required DirNode? Parent { get; init; }
    /// <summary>Inside Program Files: listed for its size, removed only by uninstalling.</summary>
    public bool Managed { get; init; }

    public long DirectBytes;
    public long TotalBytes;
    public readonly ContentStats Stats = new();
    public List<DirNode> Children = new();

    // Only needed until the folder and its parent are classified; then dropped.
    public HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ChildNames = new(StringComparer.OrdinalIgnoreCase);

    public int Exes, Dlls;
    public bool HasGit;
    public bool HasUnitsBelow;
    public Verdict? Verdict;
    public IReadOnlyList<SmartChild> Breakdown = Array.Empty<SmartChild>();
    public long CleanupBytes;

    public bool IsUnit => Verdict is not null;
    public bool HoldsProgram => Exes >= 1 && Dlls >= 3;

    public bool HasFile(string name) => Files.Contains(name);
    public bool HasChild(string name) => ChildNames.Contains(name);
    public bool HasExtension(params string[] extensions) =>
        Files.Any(f => extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
    public DirNode? Child(string name) =>
        Children.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>What a folder was judged to be, and why.</summary>
/// <param name="ProductName">The name on record, for installed programs and games.</param>
/// <param name="Authoritative">From an install record or a store's own marker, not from guessing.</param>
internal sealed record Verdict(FolderKind Kind, int Confidence, IReadOnlyList<string> Reasons,
    string? ProductName = null, bool Authoritative = false);
