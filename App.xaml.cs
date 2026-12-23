using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace FileCustodian;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ApplyThemePreference(AppSettings.Load().Theme);
        base.OnStartup(e);

        if (e.Args.Contains(Scheduler.BackgroundArgument))
            _ = RunBackgroundScanAsync();
        else
            new MainWindow().Show();
    }

    /// <summary>The scheduled run: no window unless a drive needs attention.</summary>
    private async Task RunBackgroundScanAsync()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            var warnings = await Scheduler.ScanAsync();
            if (warnings.Count > 0) new AlertWindow(warnings).ShowDialog();
        }
        catch { /* nobody is watching; the next run tries again */ }

        // "Open File Custodian" in the alert turns this into a normal run.
        if (Windows.Count == 0) Shutdown();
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
        Set("FtChartLine", dark ? "#4CA3E8" : "#0078D4");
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