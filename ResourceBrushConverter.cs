using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace FileCustodian;

/// <summary>
/// Looks up a brush by resource key (e.g. "FtRiskLow") so grid cells can pick
/// theme-aware colours straight from a string property. Falls back to the
/// default text colour when the key is missing.
/// </summary>
public sealed class ResourceBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string key &&
            Application.Current?.Resources[key] is Brush brush)
        {
            return brush;
        }
        return Application.Current?.Resources["FtTextSecondary"] as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}