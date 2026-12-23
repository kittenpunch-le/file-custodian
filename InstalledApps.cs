using System.IO;
using System.Text.RegularExpressions;

namespace FileCustodian;

/// <summary>How to remove one program the way its vendor intended.</summary>
/// <param name="Command">Program or link to start.</param>
/// <param name="ViaLauncher">True when the command only opens the store app that manages the program.</param>
public sealed record Uninstaller(string AppName, string Command, string Arguments, bool ViaLauncher = false);

/// <summary>Finds the official uninstaller for a folder: Steam's for games, else the one in the <see cref="InstallCatalog"/>.</summary>
public static partial class InstalledApps
{
    [GeneratedRegex(@"^msiexec(?:\.exe)?\s", RegexOptions.IgnoreCase)]
    private static partial Regex MsiExec();

    [GeneratedRegex(@"""(appid|name|installdir)""\s+""((?:[^""\\]|\\.)*)""", RegexOptions.IgnoreCase)]
    private static partial Regex ManifestField();

    [GeneratedRegex(@"^(?:[A-Za-z]:\\|\\\\)")]
    private static partial Regex Rooted();

    public static Uninstaller? FindUninstaller(string folder) =>
        FindSteamGame(folder) ?? InstallCatalog.Current.Find(folder)?.Uninstaller;

    /// <summary>Matches …\steamapps\common\{game} to its appmanifest_*.acf.</summary>
    private static Uninstaller? FindSteamGame(string folder)
    {
        try
        {
            var game = new DirectoryInfo(folder);
            if (game.Parent is not { } common || !common.Name.Equals("common", StringComparison.OrdinalIgnoreCase) ||
                common.Parent is not { } library || !library.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase))
                return null;
            foreach (var manifest in library.EnumerateFiles("appmanifest_*.acf"))
            {
                var fields = ParseManifest(File.ReadAllText(manifest.FullName));
                if (fields.TryGetValue("installdir", out var dir) &&
                    dir.Equals(game.Name, StringComparison.OrdinalIgnoreCase) &&
                    fields.TryGetValue("appid", out var id) && id.All(char.IsAsciiDigit))
                    return new Uninstaller(fields.GetValueOrDefault("name", game.Name), $"steam://uninstall/{id}", "");
            }
        }
        catch { /* library unreadable */ }
        return null;
    }

    public static Dictionary<string, string> ParseManifest(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ManifestField().Matches(text))
            fields.TryAdd(m.Groups[1].Value, m.Groups[2].Value.Replace(@"\\", @"\"));
        return fields;
    }

    /// <summary>
    /// Splits a registry UninstallString into program and arguments. Paths with
    /// spaces are often left unquoted, so those are extended to the first ".exe"
    /// that exists.
    /// </summary>
    public static (string Program, string Arguments)? ParseCommand(string command, Func<string, bool> exists)
    {
        command = Environment.ExpandEnvironmentVariables(command).Trim();
        if (command.Length == 0) return null;

        if (MsiExec().Match(command) is { Success: true } msi)
        {
            // Products commonly register /I (repair/change) — /X is the uninstall.
            string arguments = Regex.Replace(command[msi.Length..].Trim(), @"^/I\s*(?=\{)", "/X", RegexOptions.IgnoreCase);
            return ("msiexec.exe", arguments);
        }

        if (command[0] == '"')
        {
            int close = command.IndexOf('"', 1);
            return close > 1 && Rooted().IsMatch(command[1..close]) && exists(command[1..close])
                ? (command[1..close], command[(close + 1)..].Trim())
                : null;
        }

        // Never resolve a bare name against the current folder.
        if (!Rooted().IsMatch(command)) return null;
        for (int i = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); i >= 0;
             i = command.IndexOf(".exe", i + 4, StringComparison.OrdinalIgnoreCase))
        {
            int end = i + 4;
            if (end < command.Length && command[end] != ' ') continue;
            if (exists(command[..end])) return (command[..end], command[end..].Trim());
        }
        return null;
    }
}
