using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace FileCustodian;

/// <summary>How to remove one program the way its vendor intended.</summary>
/// <param name="Command">Program or steam:// link to start.</param>
public sealed record Uninstaller(string AppName, string Command, string Arguments);

/// <summary>Finds the official uninstaller for a folder: Steam's for games, else the registered one.</summary>
public static partial class InstalledApps
{
    private static readonly string[] UninstallKeys =
    {
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
    };

    [GeneratedRegex(@"^msiexec(?:\.exe)?\s", RegexOptions.IgnoreCase)]
    private static partial Regex MsiExec();

    [GeneratedRegex(@"""(appid|name|installdir)""\s+""((?:[^""\\]|\\.)*)""", RegexOptions.IgnoreCase)]
    private static partial Regex ManifestField();

    [GeneratedRegex(@"^(?:[A-Za-z]:\\|\\\\)")]
    private static partial Regex Rooted();

    public static Uninstaller? FindUninstaller(string folder) =>
        FindSteamGame(folder) ?? FindRegistered(folder);

    private static Uninstaller? FindRegistered(string folder)
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var keyPath in UninstallKeys)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = root.OpenSubKey(keyPath);
                foreach (var name in key?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    using var sub = key!.OpenSubKey(name);
                    if (sub?.GetValue("InstallLocation") is not string location ||
                        !string.Equals(PathRules.Normalize(location.Trim('"')), PathRules.Normalize(folder),
                            StringComparison.OrdinalIgnoreCase)) continue;
                    if (sub.GetValue("UninstallString") is not string command) continue;
                    if (ParseCommand(command, File.Exists) is not var (program, arguments)) continue;
                    return new Uninstaller(sub.GetValue("DisplayName") as string ?? Path.GetFileName(folder),
                        program, arguments);
                }
            }
            catch { /* hive or entry unreadable */ }
        }
        return null;
    }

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
