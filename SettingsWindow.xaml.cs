using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace FileCustodian;

/// <summary>Scheduled scans, low-space warnings and the "Always ignore" list.</summary>
public partial class SettingsWindow
{
    private static readonly int[] Thresholds = { 5, 10, 15, 20, 25 };

    private readonly AppSettings.Data _settings = AppSettings.Load();
    private readonly bool _ready;

    public SettingsWindow()
    {
        InitializeComponent();
        SelectSchedule();
        ThresholdBox.ItemsSource = Thresholds.Select(t => $"{t}% free").ToList();
        ThresholdBox.SelectedIndex = Math.Max(0, Array.IndexOf(Thresholds, _settings.LowSpacePercent));
        ShowIgnored();
        _ready = true;
    }

    private void SelectSchedule()
    {
        var choices = ScheduleBox.Items.Cast<ComboBoxItem>().ToList();
        ScheduleBox.SelectedItem = choices.Find(i => (string)i.Tag == _settings.ScheduledScan) ?? choices[0];
    }

    private async void ScheduleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || ScheduleBox.SelectedItem is not ComboBoxItem { Tag: string schedule } ||
            schedule == _settings.ScheduledScan) return;

        ScheduleBox.IsEnabled = false;
        bool ok = await Task.Run(() => Scheduler.Apply(schedule));
        ScheduleBox.IsEnabled = true;
        if (ok)
        {
            _settings.ScheduledScan = schedule;
            AppSettings.Save(_settings);
            ScheduleStatus.Text = schedule == "off"
                ? "Scheduled scans are off."
                : "Scheduled for 12:00. If you move the app to another folder, choose the schedule again.";
        }
        else
        {
            ScheduleStatus.Text = "Windows Task Scheduler refused the change — nothing was changed.";
            SelectSchedule();
        }
    }

    private void ThresholdBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || ThresholdBox.SelectedIndex < 0) return;
        _settings.LowSpacePercent = Thresholds[ThresholdBox.SelectedIndex];
        AppSettings.Save(_settings);
    }

    private void ShowIgnored() => IgnoredList.ItemsSource = Exclusions.Paths;

    private void IgnoredList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RemoveButton.IsEnabled = IgnoredList.SelectedItems.Count > 0;

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder to ignore" };
        if (dialog.ShowDialog(this) != true) return;
        Exclusions.Add(new[] { dialog.FolderName });
        ShowIgnored();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        Exclusions.Remove(IgnoredList.SelectedItems.Cast<string>().ToList());
        ShowIgnored();
    }
}
