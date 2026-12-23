using System.IO;

namespace FileCustodian;

/// <summary>
/// Decides what one folder is. Install records and store markers settle it at
/// once; otherwise every clue adds to (or takes from) the kinds it speaks for,
/// and the confidence shows how clearly the best kind beat the next one.
/// Only when a folder's structure says nothing is it judged by what fills it.
/// </summary>
internal static class FolderClassifier
{
    /// <summary>Points a kind needs before a folder counts as one unit.</summary>
    public const int UnitThreshold = 50;
    /// <summary>What it takes for a folder called "Projects" or "Games" to be a unit itself.</summary>
    private const int NamedContainerThreshold = 75;
    private const long CollectionFloor = 100L * 1024 * 1024;

    /// <summary>Package and environment folders: always a part of something, never judged by contents.</summary>
    public static bool IsDependencies(string name) => name.ToLowerInvariant() is
        "node_modules" or ".venv" or "venv" or "__pycache__" or ".git";

    private sealed class Evidence
    {
        private readonly Dictionary<FolderKind, (int Points, List<string> Reasons)> _byKind = new();

        public void Add(FolderKind kind, int points, string reason)
        {
            var (sum, reasons) = _byKind.GetValueOrDefault(kind, (0, new List<string>()));
            if (points > 0 && !reasons.Contains(reason)) reasons.Add(reason);
            _byKind[kind] = (sum + points, reasons);
        }

        public void AddIf(bool condition, FolderKind kind, int points, string reason)
        {
            if (condition) Add(kind, points, reason);
        }

        public bool Has(FolderKind kind) => _byKind.ContainsKey(kind);

        public Verdict? Best()
        {
            if (_byKind.Count == 0) return null;
            var ranked = _byKind.OrderByDescending(e => e.Value.Points).ToList();
            var (kind, (points, reasons)) = (ranked[0].Key, ranked[0].Value);
            if (points < UnitThreshold) return null;
            int runnerUp = ranked.Count > 1 ? Math.Clamp(ranked[1].Value.Points, 0, 100) : 0;
            return new Verdict(kind, Math.Clamp(Math.Min(points, 95) - runnerUp / 4, 30, 95), reasons.Take(4).ToList());
        }

        public int Points(FolderKind kind) => _byKind.TryGetValue(kind, out var e) ? e.Points : 0;
    }

    /// <param name="steamGames">Folder → game name, from the Steam libraries met so far.</param>
    public static Verdict? Classify(DirNode dir, InstallCatalog catalog, IReadOnlyDictionary<string, string> steamGames)
    {
        if (dir is { Managed: true, Parent: null }) return null; // Program Files itself
        if (FolderRoles.IsNeverUnit(dir.FullPath) || IsDependencies(dir.Name)) return null;
        if (FromRecords(dir, catalog, steamGames) is { } known) return known;

        var evidence = new Evidence();
        Projects(dir, evidence);
        Programs(dir, evidence);
        SpecialStores(dir, evidence);
        var verdict = evidence.Best();

        // A project full of footage is still a project: contents only decide
        // when nothing inside or at the top has a structure of its own.
        if (verdict is null)
        {
            var contents = new Evidence();
            Collections(dir, contents);
            verdict = contents.Best();
            if (verdict is not null && FolderRoles.IsNamedContainer(dir.Name)) return null;
        }
        else if (FolderRoles.IsNamedContainer(dir.Name) && !dir.Managed &&
                 !dir.HasGit && evidence.Points(verdict.Kind) < NamedContainerThreshold)
            return null;

        return verdict ?? AppDataFallback(dir) ?? ManagedFallback(dir);
    }

    // ---------- Certain: records and store markers ----------

    private static Verdict? FromRecords(DirNode dir, InstallCatalog catalog, IReadOnlyDictionary<string, string> steamGames)
    {
        static Verdict certain(FolderKind kind, string reason, string? name = null) =>
            new(kind, 100, new[] { reason }, name, Authoritative: true);

        if (FolderRoles.IsSteamCommon(PathRules.Parent(dir.FullPath)))
            return steamGames.TryGetValue(PathRules.Normalize(dir.FullPath), out var title)
                ? certain(FolderKind.SteamGame, "listed in this Steam library", title)
                : new Verdict(FolderKind.SteamGame, 80,
                    new[] { "in a Steam library, but Steam has no record of it — possibly left over" }, null, true);

        var record = catalog.Find(dir.FullPath);
        if (record is { Kind: not FolderKind.Application })
            return certain(record.Kind, "in the store's install records", record.Name);

        // Store markers survive a Windows reinstall that loses the records.
        if (dir.HasChild(".egstore")) return certain(FolderKind.EpicGame, "Epic Games marker (.egstore)", record?.Name);
        if (dir.Files.Any(f => f.StartsWith("goggame-", StringComparison.OrdinalIgnoreCase)))
            return certain(FolderKind.GogGame, "GOG marker (goggame-*)", record?.Name);
        if (dir.HasFile("MicrosoftGame.config") || dir.Child("Content")?.HasFile("MicrosoftGame.config") == true ||
            PathRules.Leaf(PathRules.Parent(dir.FullPath)).Equals("XboxGames", StringComparison.OrdinalIgnoreCase))
            return dir.Name.Equals("Content", StringComparison.OrdinalIgnoreCase)
                ? null // its parent carries the game's name
                : certain(FolderKind.XboxGame, "Xbox game files (MicrosoftGame.config)", record?.Name);
        if (dir.HasFile(".build.info") && dir.Exes > 0)
            return certain(FolderKind.Game, "Battle.net marker (.build.info)", record?.Name);
        if (dir.HasChild("__Installer") && dir.Exes > 0)
            return certain(FolderKind.Game, "EA marker (__Installer)", record?.Name);
        if (dir.HasFile("uplay_install.state"))
            return certain(FolderKind.Game, "Ubisoft marker (uplay_install.state)", record?.Name);

        if (record is null) return null;
        return GameEngine(dir) is { } engine
            ? certain(FolderKind.Game, $"installed program with {engine}", record.Name)
            : certain(FolderKind.Application, "in Windows' list of installed apps", record.Name);
    }

    // ---------- Projects ----------

    private static void Projects(DirNode dir, Evidence e)
    {
        // Programs ship manifests too (an Electron app has a package.json, many
        // tools a requirements.txt); next to binaries they mean much less.
        int shipped = dir.HoldsProgram ? -40 : 0;
        bool dotnet = dir.HasExtension(".sln", ".slnx", ".csproj", ".vbproj", ".fsproj", ".vcxproj");
        bool unity = dir.HasChild("Assets") && dir.HasChild("ProjectSettings");
        bool unreal = dir.HasExtension(".uproject");
        bool otherWebHost = dotnet || dir.HasFile("composer.json") || dir.HasFile("Gemfile") ||
                            dir.HasFile("pom.xml") || dir.HasFile("build.gradle") || dir.HasFile("build.gradle.kts");

        if (unity)
        {
            e.Add(FolderKind.UnityProject, 85, "Assets and ProjectSettings folders");
            e.AddIf(dir.HasChild("Packages"), FolderKind.UnityProject, 5, "Packages folder");
        }
        e.AddIf(unreal, FolderKind.UnrealProject, 85, ".uproject file");
        e.AddIf(dir.HasFile("project.godot"), FolderKind.GodotProject, 85, "project.godot");
        e.AddIf(dir.HasFile("pubspec.yaml"), FolderKind.FlutterProject, 65, "pubspec.yaml");

        // Engines generate solutions; those don't make it a .NET project.
        e.AddIf(dotnet, FolderKind.VsProject, unity || unreal ? 30 : 60 + shipped / 2, "Visual Studio project files");
        e.AddIf(dotnet && (dir.HasChild("bin") || dir.HasChild("obj")), FolderKind.VsProject, 10, "build output beside them");

        if (dir.HasFile("package.json"))
        {
            // A front end inside a server project, or the insides of an Electron app.
            bool isAppInsides = dir.Name.Equals("app", StringComparison.OrdinalIgnoreCase) &&
                                PathRules.Leaf(PathRules.Parent(dir.FullPath)).Equals("resources", StringComparison.OrdinalIgnoreCase);
            e.Add(FolderKind.JsProject, 50 + shipped - (otherWebHost ? 40 : 0) - (isAppInsides ? 60 : 0), "package.json");
            e.AddIf(dir.HasChild("node_modules"), FolderKind.JsProject, 15, "node_modules folder");
            e.AddIf(dir.HasFile("package-lock.json") || dir.HasFile("yarn.lock") || dir.HasFile("pnpm-lock.yaml"),
                FolderKind.JsProject, 10, "lock file");
        }

        bool pyFiles = dir.HasExtension(".py", ".ipynb");
        bool pyManifest = dir.HasFile("pyproject.toml") || dir.HasFile("setup.py") || dir.HasFile("Pipfile");
        e.AddIf(pyManifest, FolderKind.PythonProject, 55 + shipped, "Python project file");
        e.AddIf(dir.HasFile("requirements.txt"), FolderKind.PythonProject, 40 + shipped, "requirements.txt");
        e.AddIf(pyFiles, FolderKind.PythonProject, 15, "Python source files");
        e.AddIf(dir.HasChild(".venv") || dir.HasChild("venv"), FolderKind.PythonProject, 40, "virtual environment");

        e.AddIf(dir.HasFile("Cargo.toml"), FolderKind.RustProject, 65, "Cargo.toml");
        e.AddIf(dir.HasFile("go.mod"), FolderKind.GoProject, 65, "go.mod");
        e.AddIf(dir.HasFile("pom.xml") || dir.HasFile("build.gradle") || dir.HasFile("build.gradle.kts") ||
                dir.HasFile("settings.gradle") || dir.HasFile("settings.gradle.kts"),
            FolderKind.JavaProject, 65, "Maven or Gradle build file");
        e.AddIf(dir.HasFile("composer.json"), FolderKind.PhpProject, 60 + shipped, "composer.json");
        e.AddIf(dir.HasFile("Gemfile"), FolderKind.RubyProject, 60 + shipped, "Gemfile");
        e.AddIf(dir.HasFile("CMakeLists.txt") || dir.HasFile("meson.build"),
            FolderKind.CppProject, 55 + shipped, "CMake or Meson build file");

        if (dir.HasGit)
        {
            // Says it is a project; the language is the better name if known.
            if (!unity && !unreal && !dir.HasFile("project.godot") &&
                FolderKinds.LanguageProjects.All(k => e.Points(k) < UnitThreshold - 15))
                e.Add(FolderKind.GitRepo, 60, "Git repository");
            foreach (var kind in FolderKinds.LanguageProjects)
                if (e.Has(kind)) e.Add(kind, 15, "Git repository");
        }
        if (dir.HasChild("src"))
            foreach (var kind in FolderKinds.LanguageProjects)
                if (e.Has(kind)) e.Add(kind, 5, "src folder");

        e.AddIf(dir.HasExtension(".prproj", ".drp", ".aep", ".fcpxml", ".veg", ".kdenlive"),
            FolderKind.MediaProject, 65, "video editing project");
        e.AddIf(dir.HasExtension(".als", ".flp", ".cpr", ".ptx", ".rpp"),
            FolderKind.MediaProject, 60, "music production project");
        e.AddIf(dir.HasExtension(".lrcat"), FolderKind.PhotoCollection, 70, "Lightroom catalog");
    }

    // ---------- Programs and games ----------

    private static void Programs(DirNode dir, Evidence e)
    {
        bool uninstaller = dir.Files.Any(f => f.StartsWith("unins", StringComparison.OrdinalIgnoreCase) &&
                                              f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (dir.HoldsProgram) e.Add(FolderKind.Application, 50, "program with its libraries");
        else if (dir.Exes >= 1 && dir.Dlls >= 1) e.Add(FolderKind.Application, 35, "program with a library");
        else if (dir.Exes >= 1 && uninstaller) e.Add(FolderKind.Application, 20, "program");
        e.AddIf(uninstaller, FolderKind.Application, 35, "its own uninstaller");
        e.AddIf(dir.Child("resources")?.HasFile("app.asar") == true, FolderKind.Application, 45, "Electron app files");
        e.AddIf(new[] { "bin", "Binaries", "App" }.Any(b => dir.Child(b)?.HoldsProgram == true),
            FolderKind.Application, 50, "programs in its bin folder");

        if (GameEngine(dir) is { } engine) e.Add(FolderKind.Game, 75, engine);
        e.AddIf(dir.Exes > 0 && (dir.HasFile("steam_api64.dll") || dir.HasFile("steam_api.dll")),
            FolderKind.Game, 65, "Steam game library file");
    }

    /// <summary>Names the engine whose built games look like this folder.</summary>
    private static string? GameEngine(DirNode dir)
    {
        if (dir.Exes == 0) return null;
        if (dir.HasFile("UnityPlayer.dll") ||
            dir.Files.Any(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                               dir.HasChild(Path.GetFileNameWithoutExtension(f) + "_Data")))
            return "Unity game files";
        // …\Engine beside …\{Game}\Content\Paks
        if (dir.HasChild("Engine") && dir.Children.Any(c => c.Child("Content")?.HasChild("Paks") == true))
            return "Unreal game files";
        if (dir.HasChild("renpy")) return "Ren'Py game files";
        if (dir.HasExtension(".pck")) return "Godot game files";
        if (dir.HasExtension(".rgss3a", ".rgss2a", ".rgssad")) return "RPG Maker game files";
        return null;
    }

    // ---------- Stores with a layout of their own ----------

    private static void SpecialStores(DirNode dir, Evidence e)
    {
        e.AddIf(dir.HasFile("ext4.vhdx") || dir.HasFile("docker_data.vhdx"),
            FolderKind.ContainerDisk, 90, "Linux disk used by WSL or Docker");
        e.AddIf(dir.HasExtension(".vmx", ".vbox", ".vmcx"), FolderKind.VirtualMachine, 80, "virtual machine settings");
        e.AddIf(dir.HasFile("Manifest.db") && dir.HasFile("Info.plist") ||
                dir.HasFile("Manifest.mbdb"), FolderKind.PhoneBackup, 90, "iPhone or iPad backup");
        e.AddIf(dir.HasChild("blobs") && dir.HasChild("manifests") &&
                (dir.Name.Equals("models", StringComparison.OrdinalIgnoreCase) ||
                 PathRules.Leaf(PathRules.Parent(dir.FullPath)).Equals(".ollama", StringComparison.OrdinalIgnoreCase)),
            FolderKind.AiModels, 90, "Ollama model store");
        e.AddIf(dir.ChildNames.Any(c => c.StartsWith("models--", StringComparison.OrdinalIgnoreCase)),
            FolderKind.AiModels, 90, "Hugging Face model cache");
        e.AddIf(dir.HasChild("conda-meta"), FolderKind.PythonEnvironment, 85, "Conda environment");
        e.AddIf(dir.HasFile("pyvenv.cfg"), FolderKind.PythonEnvironment, 80, "Python virtual environment");
        e.AddIf(dir.HasChild("platform-tools") && (dir.HasChild("platforms") || dir.HasChild("build-tools")),
            FolderKind.DeveloperTools, 85, "Android SDK");

        bool packageCache = dir.Name.ToLowerInvariant() switch
        {
            ".nuget" => dir.HasChild("packages"),
            ".m2" => dir.HasChild("repository"),
            ".gradle" => dir.HasChild("caches"),
            ".cargo" => dir.HasChild("registry"),
            "npm-cache" => dir.HasChild("_cacache"),
            "pip" => dir.HasChild("cache"),
            _ => dir.HasChild("_cacache"),
        };
        e.AddIf(packageCache, FolderKind.PackageCache, 85, "package manager's download cache");
        e.AddIf(dir.Name.Equals(".rustup", StringComparison.OrdinalIgnoreCase) && dir.HasChild("toolchains"),
            FolderKind.DeveloperTools, 85, "Rust toolchains");
    }

    // ---------- Collections: what fills the folder ----------

    private static void Collections(DirNode dir, Evidence e)
    {
        if (dir.TotalBytes < CollectionFloor) return;
        var stats = dir.Stats;
        // Programs and games carry plenty of pictures, sounds and archives.
        if (stats.Share(ContentClass.Program, dir.TotalBytes) > 0.05 ||
            dir.HoldsProgram || dir.Children.Any(c => c.HoldsProgram)) return;

        void mostly(ContentClass type, FolderKind kind, double minShare, int minCount, string what)
        {
            double share = stats.Share(type, dir.TotalBytes);
            if (share < minShare || stats.Count(type) < minCount) return;
            e.Add(kind, (int)(20 + 70 * share), $"{share * 100:0}% of it is {what}");
        }

        mostly(ContentClass.Video, FolderKind.VideoLibrary, 0.7, 1, "video");
        mostly(ContentClass.Audio, FolderKind.MusicLibrary, 0.7, 5, "audio");
        mostly(ContentClass.Model, FolderKind.AiModels, 0.6, 1, "AI model files");
        // The disk's own folder, not every folder above it.
        if (!dir.HasUnitsBelow)
            mostly(ContentClass.VmDisk, FolderKind.VirtualMachine, 0.6, 1, "virtual disks");
        mostly(ContentClass.DiskImage, FolderKind.DiskImages, 0.7, 1, "disk images");
        mostly(ContentClass.Rom, FolderKind.EmulatorGames, 0.6, 1, "console game images");
        mostly(ContentClass.Installer, FolderKind.InstallerCollection, 0.6, 2, "installers");
        mostly(ContentClass.Archive, FolderKind.ArchiveCollection, 0.7, 2, "archives");
        mostly(ContentClass.Document, FolderKind.DocumentCollection, 0.6, 10, "documents");

        // Phone and camera folders mix many pictures with a few big clips.
        int images = stats.Count(ContentClass.Image);
        double camera = stats.Share(ContentClass.Image, dir.TotalBytes) + stats.Share(ContentClass.Video, dir.TotalBytes);
        if (images >= 20 && camera >= 0.7 && images >= stats.TotalCount * 0.5)
            e.Add(FolderKind.PhotoCollection, 55 + (int)(40 * stats.Share(ContentClass.Image, dir.TotalBytes)),
                $"{images:N0} pictures");
    }

    // ---------- Last resorts, from the location ----------

    private static Verdict? AppDataFallback(DirNode dir)
    {
        var parent = PathRules.Parent(dir.FullPath);
        bool direct = FolderRoles.IsAppDataRoot(parent);
        bool store = PathRules.Leaf(parent).Equals("Packages", StringComparison.OrdinalIgnoreCase) &&
                     FolderRoles.IsAppDataRoot(PathRules.Parent(parent));
        if (!direct && !store) return null;
        if (dir.Name.Equals("Temp", StringComparison.OrdinalIgnoreCase))
            return new Verdict(FolderKind.Cache, 90, new[] { "Windows' folder for temporary files" });
        return new Verdict(FolderKind.AppData, 60, new[] { "a program's own folder in AppData" });
    }

    private static Verdict? ManagedFallback(DirNode dir) =>
        dir is { Managed: true, HasUnitsBelow: false, Parent.Parent: null } && dir.Stats.Count(ContentClass.Program) > 0
            ? new Verdict(FolderKind.Application, 55, new[] { "programs inside Program Files" })
            : null;
}
