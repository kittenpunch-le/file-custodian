using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace FileCustodian;

/// <summary>Row actions shared by the windows: reveal, open, ignore, uninstall, export.</summary>
public static class ShellActions
{
    public static bool Start(string program, string arguments = "")
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = program, Arguments = arguments, UseShellExecute = true });
            return true;
        }
        catch
        {
            return false; // missing, or the user declined the elevation prompt
        }
    }

    /// <summary>Opens a folder, or its parent with the file selected.</summary>
    public static void Reveal(string path) =>
        Start("explorer.exe", Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\"");

    /// <summary>Starts the program's own uninstaller, after asking.</summary>
    public static void Uninstall(Window owner, string folder)
    {
        if (InstalledApps.FindUninstaller(folder) is not { } app)
        {
            var open = MessageBox.Show(owner,
                $"No uninstaller is registered for this folder:\n{folder}\n\nOpen Windows' list of installed apps instead?",
                "Uninstall", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (open == MessageBoxResult.Yes) Start("ms-settings:appsfeatures");
            return;
        }

        var answer = MessageBox.Show(owner,
            app.ViaLauncher
                ? $"{app.AppName} is managed by its store app. Open that now to uninstall it from there?"
                : $"Start the uninstaller for {app.AppName}?\n\n{app.Command} {app.Arguments}\n\n" +
                  "Uninstalling is done by the program itself and can't be undone from File Custodian.",
            "Uninstall", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK && !Start(app.Command, app.Arguments))
            MessageBox.Show(owner, "The uninstaller could not be started.", "Uninstall",
                MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Asks where to save and writes the table. Returns a status line, or null if cancelled.</summary>
    public static string? Export(Window owner, string name, string[] columns, IReadOnlyCollection<object?[]> rows)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export",
            FileName = $"{name} {DateTime.Now:yyyy-MM-dd}",
            Filter = "CSV spreadsheet (*.csv)|*.csv|JSON (*.json)|*.json",
        };
        if (dialog.ShowDialog(owner) != true) return null;
        try
        {
            Exporter.Write(dialog.FileName, columns, rows);
            return $"Exported {rows.Count:N0} row(s) to {dialog.FileName}";
        }
        catch (Exception ex)
        {
            return $"Export failed: {ex.Message}";
        }
    }
}
