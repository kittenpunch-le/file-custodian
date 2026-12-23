using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace FileCustodian;

/// <summary>One program or game that Windows or a store app has a record of.</summary>
/// <param name="Uninstaller">Null when the record points at an uninstaller that is gone.</param>
public sealed record InstalledProgram(string Folder, string Name, FolderKind Kind, Uninstaller? Uninstaller);

/// <summary>
/// What is installed on this computer, from the records installers leave behind:
/// Windows' uninstall list, Epic's manifests and GOG's registry keys. These
/// beat anything that can be guessed from a folder's contents.
/// (Steam keeps its records inside each library; see <see cref="InstalledApps"/>.)
/// </summary>
public sealed class InstallCatalog
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string GogKey = @"SOFTWARE\GOG.com\Games";
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);
    private static readonly object Gate = new();
    private static InstallCatalog? _current;
    private static DateTime _loadedAt;

    /// <summary>Folders inside a program that its icon or uninstaller often sits in.</summary>
    private static readonly HashSet<string> InnerFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "x64", "x86", "win64", "win32", "app", "current", "uninstall", "uninst", "resources", "icons",
    };

    private readonly Dictionary<string, InstalledProgram> _byFolder = new(StringComparer.OrdinalIgnoreCase);

    public InstallCatalog(IEnumerable<InstalledProgram> programs)
    {
        foreach (var program in programs)
            if (IsPlausibleFolder(program.Folder))
                _byFolder.TryAdd(PathRules.Normalize(program.Folder), program);
    }

    /// <summary>The records as they are now (re-read at most once a minute).</summary>
    public static InstallCatalog Current
    {
        get
        {
            lock (Gate)
            {
                if (_current is null || DateTime.UtcNow - _loadedAt > MaxAge)
                {
                    _current = new InstallCatalog(Load());
                    _loadedAt = DateTime.UtcNow;
                }
                return _current;
            }
        }
    }

    public IEnumerable<InstalledProgram> Programs => _byFolder.Values;

    public InstalledProgram? Find(string folder) => _byFolder.GetValueOrDefault(PathRules.Normalize(folder));

    /// <summary>
    /// Installers sometimes register a drive, "Program Files" or the user's
    /// profile as their folder. Believing that would turn everything in it into
    /// one program.
    /// </summary>
    public static bool IsPlausibleFolder(string folder)
    {
        var path = PathRules.Normalize(folder);
        return path.Length > 3 && !FolderRoles.IsNeverUnit(path) && !FolderRoles.IsNamedContainer(PathRules.Leaf(path));
    }

    // ---------- Reading the records ----------

    private static List<InstalledProgram> Load()
    {
        var exact = new List<InstalledProgram>();
        var inferred = new List<InstalledProgram>();

        exact.AddRange(EpicGames(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests")));

        ForEachKey(GogKey, key =>
        {
            if (key.GetValue("path") is not string folder) return;
            exact.Add(new InstalledProgram(folder.Trim('"'), key.GetValue("gameName") as string ?? PathRules.Leaf(folder),
                FolderKind.GogGame, ToUninstaller(key.GetValue("gameName") as string, key.GetValue("uninstallCommand") as string)));
        });

        ForEachKey(UninstallKey, key =>
        {
            if (key.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            var uninstaller = ToUninstaller(name, key.GetValue("UninstallString") as string);

            if (key.GetValue("InstallLocation") is string location && location.Trim(' ', '"').Length > 0)
                exact.Add(new InstalledProgram(Environment.ExpandEnvironmentVariables(location.Trim(' ', '"')),
                    name, FolderKind.Application, uninstaller));
            // Many installers leave the location out; their icon or uninstaller gives it away.
            else if (InferFolder(key.GetValue("DisplayIcon") as string) is { } iconFolder)
                inferred.Add(new InstalledProgram(iconFolder, name, FolderKind.Application, uninstaller));
            else if (InferFolder(uninstaller?.Command) is { } uninstallFolder)
                inferred.Add(new InstalledProgram(uninstallFolder, name, FolderKind.Application, uninstaller));
        });

        exact.AddRange(inferred); // the first record for a folder wins
        return exact;
    }

    private static Uninstaller? ToUninstaller(string? name, string? command) =>
        command is not null && InstalledApps.ParseCommand(command, File.Exists) is var (program, arguments)
            ? new Uninstaller(name ?? "this program", program, arguments)
            : null;

    /// <summary>The program folder behind "C:\Tools\Foo\bin\foo.exe,0".</summary>
    public static string? InferFolder(string? file)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;
        file = Environment.ExpandEnvironmentVariables(file).Trim(' ', '"');
        int comma = file.LastIndexOf(',');
        if (comma > 0 && int.TryParse(file[(comma + 1)..], out _)) file = file[..comma].Trim(' ', '"');

        var path = PathRules.Normalize(file);
        if (path.Length < 4 || path[1] != ':' || path.Split('\\').Length < 3) return null;
        // Copies kept by installers, not the program itself.
        if (path.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains(@"\InstallShield Installation Information\", StringComparison.OrdinalIgnoreCase)) return null;

        var folder = PathRules.Parent(path);
        while (InnerFolders.Contains(PathRules.Leaf(folder)) ||
               PathRules.Leaf(folder).StartsWith("app-", StringComparison.OrdinalIgnoreCase))
            folder = PathRules.Parent(folder);
        return IsPlausibleFolder(folder) ? folder : null;
    }

    public static List<InstalledProgram> EpicGames(string manifestFolder)
    {
        var games = new List<(bool IsMain, InstalledProgram Game)>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(manifestFolder, "*.item"))
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(file));
                    string? text(string name) =>
                        json.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
                    if (text("InstallLocation") is not { Length: > 0 } folder) continue;
                    var name = text("DisplayName") ?? PathRules.Leaf(folder);
                    // Add-ons have manifests too, pointing at the game's folder.
                    bool isMain = text("MainGameAppName") is not { Length: > 0 } main || main == text("AppName");
                    games.Add((isMain, new InstalledProgram(folder, name, FolderKind.EpicGame,
                        new Uninstaller(name, "com.epicgames.launcher://", "", ViaLauncher: true))));
                }
                catch { /* damaged manifest */ }
            }
        }
        catch { /* Epic isn't installed */ }
        return games.OrderByDescending(g => g.IsMain).Select(g => g.Game).ToList();
    }

    private static void ForEachKey(string path, Action<RegistryKey> read)
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(path);
                foreach (var name in key?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    try
                    {
                        using var sub = key!.OpenSubKey(name);
                        if (sub is not null) read(sub);
                    }
                    catch { /* unreadable entry */ }
                }
            }
            catch { /* hive unreadable */ }
        }
    }
}
