using System.IO;
using System.Text.Json;

namespace FileCustodian;

/// <summary>Persisted app settings (%APPDATA%\FileCustodian\settings.json).</summary>
public static class AppSettings
{
    public sealed class Data
    {
        public List<string> Folders { get; set; } = new();
        /// <summary>"system", "light", or "dark".</summary>
        public string Theme { get; set; } = "system";
        /// <summary>"smart" (largest files anywhere, no setup) or "advanced" (watched folders).
        /// Older settings files simply default to "smart".</summary>
        public string Mode { get; set; } = "smart";
        /// <summary>Saved file-grid column widths in pixels, keyed by column name.
        /// Only columns the user actually resized are stored.</summary>
        public Dictionary<string, double> ColumnWidths { get; set; } = new();
        /// <summary>Saved file-grid column order, keyed by column name.</summary>
        public List<string> ColumnOrder { get; set; } = new();
        /// <summary>Paths the user chose to always ignore (see <see cref="Exclusions"/>).</summary>
        public List<string> ExcludedPaths { get; set; } = new();
        /// <summary>Named queries from the advanced search.</summary>
        public List<SavedSearch> SavedSearches { get; set; } = new();
        /// <summary>"off", "daily" or "weekly" — mirrors the Windows scheduled task.</summary>
        public string ScheduledScan { get; set; } = "off";
        /// <summary>Scheduled scans warn when a drive has less than this percentage free.</summary>
        public int LowSpacePercent { get; set; } = 10;
    }

    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FileCustodian", "settings.json");

    private static Data? _current;

    /// <summary>
    /// The settings, shared by every window: each one saves the whole file, so
    /// separate copies would overwrite each other's changes.
    /// </summary>
    public static Data Load() => _current ??= Read();

    private static Data Read()
    {
        try
        {
            MigrateFromLegacyFolder();

            if (File.Exists(FilePath))
            {
                var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath));
                if (data != null) return data;
            }
        }
        catch
        {
            // Corrupt settings — fall back to defaults.
        }
        return new Data();
    }

    /// <summary>Carries over settings saved by the app under its old name.</summary>
    private static void MigrateFromLegacyFolder()
    {
        if (File.Exists(FilePath)) return;
        var legacy = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FolderTidy", "settings.json");
        if (!File.Exists(legacy)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.Copy(legacy, FilePath);
    }

    public static void Save(Data data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data));
        }
        catch
        {
            // Non-fatal: settings just won't persist.
        }
    }
}
