using System.IO;

namespace FileCustodian;

public enum FileCategory
{
    Folder,
    Image,
    Video,
    Audio,
    Document,
    eBook,
    Spreadsheet,
    Presentation,
    Archive,
    DiskImage,
    Application,
    Code,
    Font,
    Other
}

/// <summary>
/// Identifies files by extension and maps categories to friendly labels / icons.
/// </summary>
public static class Catalog
{
    private static readonly Dictionary<string, FileCategory> ExtensionMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Images
            [".jpg"] = FileCategory.Image, [".jpeg"] = FileCategory.Image, [".png"] = FileCategory.Image,
            [".gif"] = FileCategory.Image, [".bmp"] = FileCategory.Image, [".webp"] = FileCategory.Image,
            [".heic"] = FileCategory.Image, [".heif"] = FileCategory.Image, [".tif"] = FileCategory.Image,
            [".tiff"] = FileCategory.Image, [".svg"] = FileCategory.Image, [".ico"] = FileCategory.Image,
            [".avif"] = FileCategory.Image, [".raw"] = FileCategory.Image, [".cr2"] = FileCategory.Image,
            [".nef"] = FileCategory.Image, [".arw"] = FileCategory.Image, [".psd"] = FileCategory.Image,
            [".psb"] = FileCategory.Image, [".tga"] = FileCategory.Image, [".dds"] = FileCategory.Image,
            [".xcf"] = FileCategory.Image, [".exr"] = FileCategory.Image, [".hdr"] = FileCategory.Image,
            [".jxl"] = FileCategory.Image, [".avifs"] = FileCategory.Image, [".pcx"] = FileCategory.Image,
            [".jxr"] = FileCategory.Image, [".wdp"] = FileCategory.Image, [".cr3"] = FileCategory.Image,
            // Vector artwork (shown as images)
            [".ai"] = FileCategory.Image, [".eps"] = FileCategory.Image, [".cdr"] = FileCategory.Image,
            [".wmf"] = FileCategory.Image, [".emf"] = FileCategory.Image, [".svgz"] = FileCategory.Image,

            // Video
            [".mp4"] = FileCategory.Video, [".mkv"] = FileCategory.Video, [".avi"] = FileCategory.Video,
            [".mov"] = FileCategory.Video, [".wmv"] = FileCategory.Video, [".webm"] = FileCategory.Video,
            [".m4v"] = FileCategory.Video, [".mpg"] = FileCategory.Video, [".mpeg"] = FileCategory.Video,
            [".ts"] = FileCategory.Video, [".flv"] = FileCategory.Video, [".3gp"] = FileCategory.Video,
            [".3g2"] = FileCategory.Video, [".m2ts"] = FileCategory.Video, [".mts"] = FileCategory.Video,
            [".ogv"] = FileCategory.Video, [".rm"] = FileCategory.Video, [".rmvb"] = FileCategory.Video,
            [".asf"] = FileCategory.Video, [".vob"] = FileCategory.Video, [".dv"] = FileCategory.Video,
            [".f4v"] = FileCategory.Video, [".swf"] = FileCategory.Video, [".hevc"] = FileCategory.Video,
            [".av1"] = FileCategory.Video, [".divx"] = FileCategory.Video, [".mpe"] = FileCategory.Video,
            [".m1v"] = FileCategory.Video, [".m2v"] = FileCategory.Video, [".qt"] = FileCategory.Video,

            // Audio
            [".mp3"] = FileCategory.Audio, [".wav"] = FileCategory.Audio, [".flac"] = FileCategory.Audio,
            [".aac"] = FileCategory.Audio, [".ogg"] = FileCategory.Audio, [".m4a"] = FileCategory.Audio,
            [".wma"] = FileCategory.Audio, [".opus"] = FileCategory.Audio, [".mid"] = FileCategory.Audio,
            [".aif"] = FileCategory.Audio, [".aiff"] = FileCategory.Audio, [".au"] = FileCategory.Audio,
            [".midi"] = FileCategory.Audio, [".m4b"] = FileCategory.Audio, [".mka"] = FileCategory.Audio,
            [".oga"] = FileCategory.Audio, [".m4r"] = FileCategory.Audio, [".amr"] = FileCategory.Audio,
            [".ac3"] = FileCategory.Audio, [".ape"] = FileCategory.Audio, [".wv"] = FileCategory.Audio,
            [".caf"] = FileCategory.Audio, [".weba"] = FileCategory.Audio, [".3ga"] = FileCategory.Audio,

            // Documents
            [".pdf"] = FileCategory.Document, [".doc"] = FileCategory.Document, [".docx"] = FileCategory.Document,
            [".txt"] = FileCategory.Document, [".rtf"] = FileCategory.Document, [".odt"] = FileCategory.Document,
            [".md"] = FileCategory.Document, [".pages"] = FileCategory.Document, [".wps"] = FileCategory.Document,
            [".wpd"] = FileCategory.Document, [".tex"] = FileCategory.Document, [".log"] = FileCategory.Document,
            [".org"] = FileCategory.Document, [".rst"] = FileCategory.Document, [".eml"] = FileCategory.Document,
            [".msg"] = FileCategory.Document, [".ics"] = FileCategory.Document, [".vcf"] = FileCategory.Document,
            [".djvu"] = FileCategory.Document,

            // eBooks
            [".epub"] = FileCategory.eBook, [".mobi"] = FileCategory.eBook, [".azw"] = FileCategory.eBook,
            [".azw3"] = FileCategory.eBook, [".fb2"] = FileCategory.eBook, [".lit"] = FileCategory.eBook,

            // Spreadsheets
            [".xls"] = FileCategory.Spreadsheet, [".xlsx"] = FileCategory.Spreadsheet,
            [".csv"] = FileCategory.Spreadsheet, [".ods"] = FileCategory.Spreadsheet,
            [".xlsm"] = FileCategory.Spreadsheet, [".xlsb"] = FileCategory.Spreadsheet,
            [".numbers"] = FileCategory.Spreadsheet, [".tsv"] = FileCategory.Spreadsheet,
            [".123"] = FileCategory.Spreadsheet,

            // Presentations
            [".ppt"] = FileCategory.Presentation, [".pptx"] = FileCategory.Presentation,
            [".odp"] = FileCategory.Presentation, [".key"] = FileCategory.Presentation,
            [".pps"] = FileCategory.Presentation, [".ppsx"] = FileCategory.Presentation,

            // Archives
            [".zip"] = FileCategory.Archive, [".rar"] = FileCategory.Archive, [".7z"] = FileCategory.Archive,
            [".tar"] = FileCategory.Archive, [".gz"] = FileCategory.Archive, [".bz2"] = FileCategory.Archive,
            [".xz"] = FileCategory.Archive, [".cab"] = FileCategory.Archive, [".tgz"] = FileCategory.Archive,
            [".tbz2"] = FileCategory.Archive, [".lz"] = FileCategory.Archive, [".lzma"] = FileCategory.Archive,
            [".zst"] = FileCategory.Archive, [".zstd"] = FileCategory.Archive, [".br"] = FileCategory.Archive,
            [".sit"] = FileCategory.Archive, [".sitx"] = FileCategory.Archive, [".arj"] = FileCategory.Archive,
            [".lzh"] = FileCategory.Archive, [".deb"] = FileCategory.Archive, [".rpm"] = FileCategory.Archive,

            // Disk images
            [".iso"] = FileCategory.DiskImage, [".dmg"] = FileCategory.DiskImage, [".vhd"] = FileCategory.DiskImage,
            [".vhdx"] = FileCategory.DiskImage, [".vmdk"] = FileCategory.DiskImage, [".vdi"] = FileCategory.DiskImage,
            [".img"] = FileCategory.DiskImage, [".nrg"] = FileCategory.DiskImage, [".wim"] = FileCategory.DiskImage,

            // Applications / installers
            [".exe"] = FileCategory.Application, [".msi"] = FileCategory.Application,
            [".msu"] = FileCategory.Application, [".apk"] = FileCategory.Application,
            [".appx"] = FileCategory.Application, [".msix"] = FileCategory.Application,
            [".appimage"] = FileCategory.Application, [".jar"] = FileCategory.Application,
            [".bat"] = FileCategory.Application, [".cmd"] = FileCategory.Application, [".ps1"] = FileCategory.Application,
            [".scr"] = FileCategory.Application, [".ipa"] = FileCategory.Application,

            // Code
            [".cs"] = FileCategory.Code, [".py"] = FileCategory.Code, [".js"] = FileCategory.Code,
            [".ts"] = FileCategory.Code, [".jsx"] = FileCategory.Code, [".tsx"] = FileCategory.Code,
            [".json"] = FileCategory.Code, [".xml"] = FileCategory.Code, [".html"] = FileCategory.Code,
            [".htm"] = FileCategory.Code, [".css"] = FileCategory.Code, [".cpp"] = FileCategory.Code,
            [".c"] = FileCategory.Code, [".h"] = FileCategory.Code, [".java"] = FileCategory.Code,
            [".rb"] = FileCategory.Code, [".go"] = FileCategory.Code, [".rs"] = FileCategory.Code,
            [".php"] = FileCategory.Code, [".sh"] = FileCategory.Code, [".sql"] = FileCategory.Code,
            [".ipynb"] = FileCategory.Code, [".yml"] = FileCategory.Code, [".yaml"] = FileCategory.Code,
            [".kt"] = FileCategory.Code, [".swift"] = FileCategory.Code, [".lua"] = FileCategory.Code,
            [".dart"] = FileCategory.Code, [".scala"] = FileCategory.Code, [".vb"] = FileCategory.Code,
            [".fs"] = FileCategory.Code, [".m"] = FileCategory.Code, [".r"] = FileCategory.Code,
            [".scss"] = FileCategory.Code, [".vue"] = FileCategory.Code, [".toml"] = FileCategory.Code,
            [".ini"] = FileCategory.Code, [".pas"] = FileCategory.Code, [".pl"] = FileCategory.Code,
            [".hpp"] = FileCategory.Code,

            // Fonts
            [".ttf"] = FileCategory.Font, [".otf"] = FileCategory.Font,
            [".woff"] = FileCategory.Font, [".woff2"] = FileCategory.Font,
            [".eot"] = FileCategory.Font, [".ttc"] = FileCategory.Font, [".fon"] = FileCategory.Font,
        };

    public static FileCategory GetCategory(string path)
    {
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && ExtensionMap.TryGetValue(ext, out var category)
            ? category
            : FileCategory.Other;
    }

    public static string GetLabel(FileCategory category) => category switch
    {
        FileCategory.Folder => "Folder",
        FileCategory.Image => "Image",
        FileCategory.Video => "Video",
        FileCategory.Audio => "Audio",
        FileCategory.Document => "Document",
        FileCategory.eBook => "eBook",
        FileCategory.Spreadsheet => "Spreadsheet",
        FileCategory.Presentation => "Presentation",
        FileCategory.Archive => "Archive",
        FileCategory.DiskImage => "Disk image",
        FileCategory.Application => "App / Installer",
        FileCategory.Code => "Code",
        FileCategory.Font => "Font",
        _ => "File",
    };

    public static string GetEmoji(FileCategory category) => category switch
    {
        FileCategory.Folder => "📁",
        FileCategory.Image => "🖼️",
        FileCategory.Video => "🎬",
        FileCategory.Audio => "🎵",
        FileCategory.Document => "📄",
        FileCategory.eBook => "📚",
        FileCategory.Spreadsheet => "📊",
        FileCategory.Presentation => "📽️",
        FileCategory.Archive => "🗜️",
        FileCategory.DiskImage => "💿",
        FileCategory.Application => "⚙️",
        FileCategory.Code => "💻",
        FileCategory.Font => "🔤",
        _ => "📦",
    };
}