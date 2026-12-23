using FileCustodian;
using Xunit;

/// <summary>What the smart scan makes of made-up folders (files are sparse, so sizes cost nothing).</summary>
public sealed class DetectionTests : IDisposable
{
    private const int MB = 1024 * 1024;
    private readonly string _root = Directory.CreateTempSubdirectory("fc-detect-").FullName;
    private List<InstalledProgram> _installed = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Add(string path, long mb = 0, string? text = null)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using var file = File.Create(full);
        if (text is not null) file.Write(System.Text.Encoding.UTF8.GetBytes(text));
        else file.SetLength(mb * MB);
    }

    private void Program(string folder, long mb)
    {
        Add($"{folder}/{Path.GetFileName(folder)}.exe", mb);
        for (int i = 0; i < 3; i++) Add($"{folder}/lib{i}.dll");
    }

    /// <summary>"path | type | MB" for everything found, sorted by path.</summary>
    private string[] Scan() => Find()
        .Select(f => $"{Relative(f)} | {f.KindLabel} | {f.Bytes / MB}")
        .Order(StringComparer.Ordinal).ToArray();

    private List<SmartFolder> Find() => SmartScanner.ScanFolder(new DirectoryInfo(_root),
        new Progress<ScanProgress>(), default, new InstallCatalog(_installed)).Folders;

    private string Relative(SmartFolder f) => Path.GetRelativePath(_root, f.Path);

    // ---------- Nothing big goes missing ----------

    [Fact]
    public void VideosBesideAProjectAreListedToo()
    {
        Add("Stuff/Proj/package.json");
        Add("Stuff/Proj/data.bin", 300);
        Add("Stuff/clips/a.mp4", 9000);
        Assert.Equal(new[] { "Stuff/Proj | JavaScript project | 300", "Stuff/clips | Video library | 9000" }, Scan());
    }

    [Fact]
    public void NestedProgramBesideAnotherIsFound()
    {
        Program("Stuff/Tool", 300);
        Program("Stuff/More/Emulator", 4000);
        Assert.Equal(new[] { "Stuff/More/Emulator | Application | 4000", "Stuff/Tool | Application | 300" }, Scan());
    }

    [Fact]
    public void LooseLeftoversAreAccountedForButNotDeletable()
    {
        Add("Stuff/Proj/package.json");
        Add("Stuff/Proj/data.bin", 300);
        Add("Stuff/movie.mkv", 700);
        var rest = Assert.Single(Find(), f => f.IsRemainder);
        Assert.Equal("Stuff", Relative(rest));
        Assert.Equal(700, rest.Bytes / MB);
        Assert.Equal(new[] { "mostly video (100%)" }, rest.Reasons);
        Assert.NotNull(rest.DeleteBlock); // "Stuff" would take the project with it
    }

    [Fact]
    public void EveryByteIsCountedOnce()
    {
        Program("D/App", 300);
        Add("D/App/work/.git/x", 5);
        Add("D/App/work/main.py", 400);
        Add("D/Photos/ext4.vhdx", 900);
        Add("D/x/y/z.dat", 800);
        Add("D/loose.dat", 250);
        Add("root.zip", 500);
        Assert.Equal(300 + 405 + 900 + 800 + 250 + 500, Find().Sum(f => f.Bytes) / MB);
    }

    // ---------- Where one thing ends ----------

    [Fact]
    public void MonorepoIsOneProject()
    {
        Add("Mono/package.json");
        Add("Mono/.git/pack", 500);
        Add("Mono/web/package.json", 1);
        Add("Mono/api/package.json", 1);
        Assert.Equal(new[] { "Mono | JavaScript project | 502" }, Scan());
    }

    [Fact]
    public void StrayManifestDoesNotSwallowOtherRepositories()
    {
        Add("work/package.json");
        Add("work/one/.git/x", 10);
        Add("work/one/go.mod");
        Add("work/two/.git/x", 10);
        Add("work/two/Cargo.toml");
        var found = Scan();
        Assert.Contains("work/one | Go project | 10", found);
        Assert.Contains("work/two | Rust project | 10", found);
        Assert.NotNull(Find().Single(f => Relative(f) == "work").DeleteBlock);
    }

    [Theory]
    [InlineData("Downloads")]
    [InlineData("Documents")]
    [InlineData("Projects")]
    public void ContainersAreNeverOneProject(string name)
    {
        Add($"home/{name}/package.json");
        Add($"home/{name}/tool/Cargo.toml", 1);
        Assert.Equal(new[] { $"home/{name}/tool | Rust project | 1" }, Scan());
    }

    [Fact]
    public void PhotosByYearAreOneCollection()
    {
        for (int year = 2020; year < 2023; year++)
            for (int i = 0; i < 40; i++) Add($"Photos/{year}/{i}.jpg", 5);
        Assert.Equal(new[] { "Photos | Photo collection | 600" }, Scan());
    }

    [Fact]
    public void MixedMediaFolderIsSplitByKind()
    {
        Add("Media/Movies/a.mkv", 7000);
        for (int i = 0; i < 10; i++) Add($"Media/Songs/{i}.flac", 300);
        Assert.Equal(new[] { "Media/Movies | Video library | 7000", "Media/Songs | Music library | 3000" }, Scan());
    }

    [Fact]
    public void PortableToolsAreListedSeparately()
    {
        Program("Utils", 1);
        foreach (var tool in new[] { "A", "B", "C" }) Program($"Utils/{tool}", 100);
        Assert.Equal(new[] { "Utils/A | Application | 100", "Utils/B | Application | 100", "Utils/C | Application | 100" }, Scan());
    }

    [Fact]
    public void ProgramKeepsItsParts()
    {
        Program("Big", 500);
        Program("Big/helper", 50);
        Program("Big/_CommonRedist", 20);
        Add("Big/resources/app/package.json", 5);
        Assert.Equal(new[] { "Big | Application | 575" }, Scan());
    }

    // ---------- Telling lookalikes apart ----------

    public static TheoryData<string, string[]> Kinds => new()
    {
        { "Unity project", new[] { "Assets/a.fbx", "ProjectSettings/ProjectVersion.txt", "Packages/manifest.json", "X.sln" } },
        { "Unreal project", new[] { "X.uproject", "Content/a.uasset", "X.sln" } },
        { "Godot project", new[] { "project.godot", ".git/x" } },
        { "Visual Studio project", new[] { "Web.csproj", "package.json", "package-lock.json", "node_modules/a/package.json" } },
        { "JavaScript project", new[] { "package.json" } },
        { "Python project", new[] { "requirements.txt", "main.py" } },
        { "Go project", new[] { "go.mod" } },
        { "Java/Android project", new[] { "build.gradle.kts", "app/x.kt" } },
        { "PHP project", new[] { "composer.json", "package.json" } },
        { "Ruby project", new[] { "Gemfile" } },
        { "C/C++ project", new[] { "CMakeLists.txt", "src/a.cpp" } },
        { "Flutter/Dart project", new[] { "pubspec.yaml", "android/build.gradle" } },
        { "Git repository", new[] { ".git/HEAD", "notes.txt" } },
        { "Application", new[] { "a.exe", "1.dll", "2.dll", "3.dll", "requirements.txt" } },
        { "Application", new[] { "a.exe", "1.dll", "2.dll", "3.dll", "package.json" } },
        { "Application", new[] { "a.exe", "ffmpeg.dll", "resources/app.asar" } },
        { "Application", new[] { "tool.exe", "unins000.exe" } },
        { "Application", new[] { "bin/a.exe", "bin/1.dll", "bin/2.dll", "bin/3.dll", "readme.txt" } },
        { "Game", new[] { "Foo.exe", "UnityPlayer.dll", "Foo_Data/level0" } },
        { "Game", new[] { "Foo.exe", "Engine/x", "Foo/Content/Paks/a.pak" } },
        { "Epic game", new[] { "Foo.exe", ".egstore/x.manifest" } },
        { "GOG game", new[] { "Foo.exe", "goggame-123.info" } },
        { "Xbox game", new[] { "Content/MicrosoftGame.config", "Content/a.exe" } },
        { "WSL/Docker disk", new[] { "ext4.vhdx" } },
        { "Virtual machine", new[] { "a.vmx", "a.vmdk" } },
        { "Phone backup", new[] { "Manifest.db", "Info.plist", "00/x" } },
        { "AI model collection", new[] { "models--org--name/x" } },
        { "Python environment", new[] { "conda-meta/history", "python.exe" } },
        { "Developer tools", new[] { "platform-tools/adb.exe", "platforms/x" } },
        { "Media project", new[] { "a.prproj", "clip.mp4" } },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void RecognisesStructure(string expected, string[] files)
    {
        foreach (var file in files) Add($"Thing/{file}", 1);
        var found = Assert.Single(Find());
        Assert.Equal(("Thing", expected), (Relative(found), found.KindLabel));
        Assert.NotEmpty(found.Reasons);
        Assert.InRange(found.Confidence, 40, 100);
    }

    [Theory]
    [InlineData("Video library", "mp4", 1)]
    [InlineData("Music library", "flac", 6)]
    [InlineData("AI model collection", "gguf", 1)]
    [InlineData("Disk images", "iso", 1)]
    [InlineData("Emulator games", "nsp", 1)]
    [InlineData("Installers", "msi", 3)]
    [InlineData("Archives", "zip", 3)]
    [InlineData("Document collection", "pdf", 12)]
    [InlineData("Photo collection", "jpg", 25)]
    [InlineData("Storage folder", "xyz", 5)]
    public void RecognisesContents(string expected, string extension, int count)
    {
        for (int i = 0; i < count; i++) Add($"Thing/{i}.{extension}", 300);
        Add("Thing/tiny.ckpt", 1); // one stray file doesn't decide
        Assert.Equal(new[] { $"Thing | {expected} | {count * 300 + 1}" }, Scan());
    }

    [Fact]
    public void ProgramFullOfVideoIsStillAProgram()
    {
        Program("Player", 10);
        Add("Player/samples/a.mp4", 5000);
        Assert.Equal(new[] { "Player | Application | 5010" }, Scan());
    }

    // ---------- Install records ----------

    [Fact]
    public void SteamGamesUseTheirRealNames()
    {
        Add("Lib/SteamApps/appmanifest_1.acf", text: "\"AppState\" { \"appid\" \"1\" \"name\" \"Big Game\" \"installdir\" \"bg\" }");
        Program("Lib/SteamApps/common/bg", 5000);
        Program("Lib/SteamApps/common/bg/_CommonRedist", 20);
        Add("Lib/SteamApps/common/gone/save.dat", 1);
        var found = Find();
        var game = found.Single(f => f.KindLabel == "Steam game (Big Game)");
        Assert.Equal(5020, game.Bytes / MB);
        Assert.Contains("Uninstall", game.DeleteBlock);
        var leftover = found.Single(f => f.KindLabel == "Steam game");
        Assert.Null(leftover.DeleteBlock); // nothing in Steam would remove it
    }

    [Fact]
    public void RegisteredProgramBeatsGuessingAndSplitsOut()
    {
        var uninstaller = new Uninstaller("x", "x.exe", "");
        _installed = new()
        {
            new(Path.Combine(_root, "Suite"), "Suite", FolderKind.Application, uninstaller),
            new(Path.Combine(_root, "Suite/Editor"), "Editor", FolderKind.Application, uninstaller),
        };
        Program("Suite", 100);
        Add("Suite/Editor/package.json", 50);
        Assert.Equal(new[] { "Suite | Application (Suite) | 100", "Suite/Editor | Application (Editor) | 50" }, Scan());
    }

    [Fact]
    public void ProgramFilesAreListedWithoutLoosePieces()
    {
        Program("Program Files/Vendor/Paint", 300);
        Add("Program Files/Odd/tool.exe", 250);
        Add("Program Files/Common Files/shared.dll", 900);
        Add("Program Files/Windows Defender/x.exe", 900);
        Add("Windows/System32/a.dll", 900);
        Assert.Equal(new[]
        {
            "Program Files/Odd | Application | 250", "Program Files/Vendor/Paint | Application | 300",
        }, Scan());
    }

    [Fact]
    public void AppDataIsListedPerProgram()
    {
        Add("u/AppData/Local/Foo/data.bin", 300);
        Add("u/AppData/Local/Packages/Ubuntu_1/LocalState/ext4.vhdx", 4000);
        var found = Find();
        Assert.Equal("Program data", found.Single(f => Relative(f) == "u/AppData/Local/Foo").KindLabel);
        Assert.Equal("WSL/Docker disk", found.Single(f => f.Bytes / MB == 4000).KindLabel);
        Assert.All(found.Where(f => f.Bytes > 0), f => Assert.NotNull(f.Caution));
    }

    [Fact]
    public void ReadsEpicManifests()
    {
        Add("m/dlc.item", text: """{"DisplayName":"Add-on","InstallLocation":"D:\\Epic\\Game","AppName":"b","MainGameAppName":"a"}""");
        Add("m/game.item", text: """{"DisplayName":"Game","InstallLocation":"D:\\Epic\\Game","AppName":"a","MainGameAppName":"a"}""");
        Add("m/bad.item", text: "{");
        var catalog = new InstallCatalog(InstallCatalog.EpicGames(Path.Combine(_root, "m")));
        Assert.Equal("Game", catalog.Find(@"d:\epic\game\")!.Name);
    }

    [Theory]
    [InlineData(@"C:\Tools\Foo\bin\foo.exe,0", @"C:\Tools\Foo")]
    [InlineData(@"""C:\Users\me\AppData\Local\Chat\app-1.2.3\chat.exe""", @"C:\Users\me\AppData\Local\Chat")]
    [InlineData(@"C:\Windows\Installer\{1}\icon.ico", null)]
    [InlineData(@"C:\ProgramData\Package Cache\{1}\setup.exe", null)]
    [InlineData(@"C:\Users\me\Downloads\setup.exe", null)]
    [InlineData(@"C:\foo.exe", null)]
    [InlineData("foo.exe", null)]
    public void InfersTheProgramFolder(string file, string? expected) =>
        Assert.Equal(expected, InstallCatalog.InferFolder(file));

    // ---------- What may be deleted ----------

    private static readonly DeletionGuard.Places Places = new(@"C:\Windows", @"C:\Users\me",
        new[] { @"C:\Windows", @"C:\Program Files", @"C:\Users\me", @"E:\Docs" },
        new InstallCatalog(new[]
        {
            new InstalledProgram(@"D:\Apps1\Paint", "Paint", FolderKind.Application, new Uninstaller("Paint", "u.exe", "")),
            new InstalledProgram(@"D:\Apps1\Broken", "Broken", FolderKind.Application, null),
        }));

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\a.dll")]
    [InlineData(@"C:\Windows\Temp")]
    [InlineData(@"C:\Windows\Temperature")]
    [InlineData(@"C:\ProgramData\Foo")]
    [InlineData(@"D:\System Volume Information\x")]
    [InlineData(@"C:\pagefile.sys")]
    [InlineData(@"C:\bootmgr")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"c:/program files (x86)/Foo/readme.txt")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\me")]
    [InlineData(@"C:\Users\me\NTUSER.DAT")]
    [InlineData(@"C:\Users\me\.ssh\id_rsa")]
    [InlineData(@"C:\Users\me\AppData")]
    [InlineData(@"C:\Users\me\AppData\Local")]
    [InlineData(@"C:\Users\me\AppData\Local\Temp")]
    [InlineData(@"C:\Users\me\AppData\Roaming\Microsoft\Protect")]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\Windows\WER")]
    [InlineData(@"C:\Users\someone\Pictures\a.jpg")]
    [InlineData(@"C:\Users\Public")]
    [InlineData(@"E:\Docs")]
    [InlineData(@"D:\Apps1\Paint")]
    [InlineData(@"D:\Apps1")]
    [InlineData(@"D:\Apps1\Paint\plugins\x.dll")]
    public void Protects(string path) => Assert.NotNull(DeletionGuard.ByLocation(path, Places));

    [Theory]
    [InlineData(@"C:\Windows\Temp\x.tmp")]
    [InlineData(@"C:\Windows\Minidump\1.dmp")]
    [InlineData(@"C:\Windows\MEMORY.DMP")]
    [InlineData(@"C:\Users\me\Downloads\setup.exe")]
    [InlineData(@"C:\Users\me\AppData\Local\Temp\x")]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\Edge\User Data\Default\Cache")]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\Windows\WER\ReportQueue\a")]
    [InlineData(@"C:\Users\Public\Videos\a.mp4")]
    [InlineData(@"D:\Apps1\Paint\pictures")]
    [InlineData(@"D:\Apps1\Broken")]
    [InlineData(@"E:\Docs\old.pdf")]
    public void Allows(string path) => Assert.Null(DeletionGuard.ByLocation(path, Places));
}
