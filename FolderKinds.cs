namespace FileCustodian;

/// <summary>What a detected folder appears to be, from its contents.</summary>
public enum FolderKind
{
    Application,
    SteamGame, EpicGame, GogGame, XboxGame, Game,
    GitRepo, JsProject, PythonProject, VsProject, RustProject, GoProject, JavaProject, PhpProject,
    RubyProject, CppProject, FlutterProject, GodotProject, UnrealProject, UnityProject,
    MediaProject,
    PhotoCollection, VideoLibrary, MusicLibrary, DocumentCollection, EmulatorGames,
    AiModels, DiskImages, InstallerCollection, ArchiveCollection,
    VirtualMachine, ContainerDisk, PhoneBackup,
    PythonEnvironment, DeveloperTools, PackageCache, AppData,
    Cache, Dependencies, BuildOutput,
    StorageFolder, OtherFiles,
}

/// <summary>Names, groups and advice for each <see cref="FolderKind"/>.</summary>
public static class FolderKinds
{
    public const string GitCaution = "contains a Git repository — commits that were never pushed exist only here";

    /// <summary>Projects told apart by language, which a Git repository supports but doesn't identify.</summary>
    public static readonly FolderKind[] LanguageProjects =
    {
        FolderKind.JsProject, FolderKind.PythonProject, FolderKind.VsProject, FolderKind.RustProject,
        FolderKind.GoProject, FolderKind.JavaProject, FolderKind.PhpProject, FolderKind.RubyProject,
        FolderKind.CppProject, FolderKind.FlutterProject,
    };

    public static bool IsProject(FolderKind kind) =>
        kind is >= FolderKind.GitRepo and <= FolderKind.MediaProject;

    /// <summary>Projects whose build output and packages a tool can recreate.</summary>
    public static bool IsCodeProject(FolderKind kind) => IsProject(kind) && kind != FolderKind.MediaProject;

    public static bool IsGame(FolderKind kind) => kind is >= FolderKind.SteamGame and <= FolderKind.Game;

    /// <summary>Kinds judged by what fills the folder rather than how it is laid out.</summary>
    public static bool IsCollection(FolderKind kind) =>
        kind is >= FolderKind.PhotoCollection and <= FolderKind.ArchiveCollection;

    public static string Label(FolderKind kind) => kind switch
    {
        FolderKind.Application => "Application",
        FolderKind.SteamGame => "Steam game",
        FolderKind.EpicGame => "Epic game",
        FolderKind.GogGame => "GOG game",
        FolderKind.XboxGame => "Xbox game",
        FolderKind.Game => "Game",
        FolderKind.GitRepo => "Git repository",
        FolderKind.JsProject => "JavaScript project",
        FolderKind.PythonProject => "Python project",
        FolderKind.VsProject => "Visual Studio project",
        FolderKind.RustProject => "Rust project",
        FolderKind.GoProject => "Go project",
        FolderKind.JavaProject => "Java/Android project",
        FolderKind.PhpProject => "PHP project",
        FolderKind.RubyProject => "Ruby project",
        FolderKind.CppProject => "C/C++ project",
        FolderKind.FlutterProject => "Flutter/Dart project",
        FolderKind.GodotProject => "Godot project",
        FolderKind.UnrealProject => "Unreal project",
        FolderKind.UnityProject => "Unity project",
        FolderKind.MediaProject => "Media project",
        FolderKind.PhotoCollection => "Photo collection",
        FolderKind.VideoLibrary => "Video library",
        FolderKind.MusicLibrary => "Music library",
        FolderKind.DocumentCollection => "Document collection",
        FolderKind.EmulatorGames => "Emulator games",
        FolderKind.AiModels => "AI model collection",
        FolderKind.DiskImages => "Disk images",
        FolderKind.InstallerCollection => "Installers",
        FolderKind.ArchiveCollection => "Archives",
        FolderKind.VirtualMachine => "Virtual machine",
        FolderKind.ContainerDisk => "WSL/Docker disk",
        FolderKind.PhoneBackup => "Phone backup",
        FolderKind.PythonEnvironment => "Python environment",
        FolderKind.DeveloperTools => "Developer tools",
        FolderKind.PackageCache => "Package cache",
        FolderKind.AppData => "Program data",
        FolderKind.Cache => "Cache",
        FolderKind.Dependencies => "Dependencies",
        FolderKind.BuildOutput => "Build output",
        FolderKind.OtherFiles => "Other files in this folder",
        _ => "Storage folder",
    };

    public static string Recommendation(FolderKind kind) => kind switch
    {
        FolderKind.Application => "Remove with its official uninstaller rather than deleting files.",
        FolderKind.SteamGame => "Uninstall through Steam so the library stays consistent.",
        FolderKind.EpicGame or FolderKind.GogGame or FolderKind.XboxGame or FolderKind.Game =>
            "Uninstall through the store or launcher it came from.",
        FolderKind.Cache or FolderKind.Dependencies or FolderKind.BuildOutput or FolderKind.PackageCache =>
            "Usually regenerable — a cleanup candidate once you confirm the app can rebuild it.",
        FolderKind.PhotoCollection or FolderKind.VideoLibrary or FolderKind.MusicLibrary
            or FolderKind.DocumentCollection => "Personal files — review manually before removing anything.",
        FolderKind.EmulatorGames or FolderKind.AiModels or FolderKind.DiskImages or FolderKind.InstallerCollection
            or FolderKind.ArchiveCollection => "Often downloadable again — check that before removing any.",
        FolderKind.VirtualMachine => "Remove it in the virtual machine program, which also cleans up its settings.",
        FolderKind.ContainerDisk => "Clean it up from inside Docker or WSL; deleting the disk loses everything in it.",
        FolderKind.PhoneBackup => "Remove old backups in iTunes or the Apple Devices app.",
        FolderKind.PythonEnvironment or FolderKind.DeveloperTools => "Can be installed again, but projects may rely on it.",
        FolderKind.AppData => "Belongs to a program — uninstall that first if you no longer use it.",
        FolderKind.StorageFolder => "No recognizable signature — manual review recommended.",
        FolderKind.OtherFiles => "Everything here that isn't listed on its own — open the folder to review it.",
        _ => "User project — review before removing; Recycle Bin applies where supported.",
    };

    /// <summary>What would be lost for good if this were removed and the bin emptied.</summary>
    public static string? Caution(FolderKind kind) => kind switch
    {
        FolderKind.PhoneBackup => "may be the only copy of a phone's contents",
        FolderKind.VirtualMachine or FolderKind.ContainerDisk => "everything stored inside the virtual disk goes with it",
        FolderKind.AppData => "may hold a program's settings, sign-ins or saved games",
        FolderKind.PhotoCollection or FolderKind.VideoLibrary or FolderKind.DocumentCollection =>
            "personal files — make sure another copy exists",
        FolderKind.GitRepo => GitCaution,
        _ => null,
    };

    public static string Describe(ContentClass type) => type switch
    {
        ContentClass.Image => "pictures",
        ContentClass.Video => "video",
        ContentClass.Audio => "audio",
        ContentClass.Document => "documents",
        ContentClass.Archive => "archives",
        ContentClass.Installer => "installers",
        ContentClass.Program => "programs",
        ContentClass.Code => "source code",
        ContentClass.Model => "AI models",
        ContentClass.VmDisk => "virtual disks",
        ContentClass.DiskImage => "disk images",
        ContentClass.Rom => "console games",
        _ => "other files",
    };
}
