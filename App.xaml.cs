using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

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
    }

    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FileCustodian", "settings.json");

    public static Data Load()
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

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ApplyThemePreference(AppSettings.Load().Theme);
        base.OnStartup(e);
    }

    /// <summary>Applies a "system" / "light" / "dark" theme preference.</summary>
    public static void ApplyThemePreference(string preference)
    {
        var theme = preference switch
        {
            "light" => ApplicationTheme.Light,
            "dark" => ApplicationTheme.Dark,
            _ => ApplicationThemeManager.GetSystemTheme() == SystemTheme.Dark
                ? ApplicationTheme.Dark
                : ApplicationTheme.Light,
        };

        ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, true);
        ApplyCustomBrushes(theme == ApplicationTheme.Dark);
    }

    /// <summary>Keeps app-owned brushes in sync with light/dark so plain
    /// TextBlocks, chips and dialogs stay readable in both themes.</summary>
    private static void ApplyCustomBrushes(bool dark)
    {
        static void Set(string key, string color)
        {
            // XAML-declared brushes are frozen, so replace the resource
            // entry instead of mutating it; DynamicResource bindings pick
            // up the change automatically.
            Application.Current.Resources[key] = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString(color));
        }

        Set("FtTextPrimary", dark ? "#F3F3F3" : "#1B1B1B");
        Set("FtTextSecondary", dark ? "#A6F3F3F3" : "#9E000000");
        Set("FtChipBackground", dark ? "#1FF3F3F3" : "#14000000");
        Set("FtOverlayCard", dark ? "#2B2B2B" : "#FFFFFF");
        Set("FtOverlayBorder", dark ? "#33F3F3F3" : "#2E000000");

        // Cleanup risk tiers and storage-history change colours.
        Set("FtRiskLow", dark ? "#5BBF6A" : "#1A7F37");
        Set("FtRiskLowModerate", dark ? "#C9B44A" : "#9A6700");
        Set("FtRiskModerate", dark ? "#E8A33D" : "#BC4C00");
        Set("FtRiskReview", dark ? "#E5534B" : "#C42B1C");
        // Growth reads red (storage consumed), shrinkage green (space freed).
        Set("FtGrowUp", dark ? "#E5534B" : "#C42B1C");
        Set("FtGrowDown", dark ? "#5BBF6A" : "#1A7F37");
    }
}