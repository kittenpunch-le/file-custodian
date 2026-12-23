using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FileCustodian;

/// <summary>
/// Free space on one drive over time: a single line from zero, the forecast in
/// words above it, and a read-out of the scan nearest the pointer.
/// </summary>
public sealed class FreeSpaceChart : StackPanel
{
    private const double PlotHeight = 130, AxisWidth = 64, AxisHeight = 20, RightPad = 12;

    private readonly List<DrivePoint> _points;
    private readonly Canvas _canvas = new() { Height = PlotHeight + AxisHeight, Background = Brushes.Transparent };
    private readonly Line _crosshair = new() { StrokeThickness = 1, Visibility = Visibility.Collapsed };
    private readonly Ellipse _marker = new() { Width = 9, Height = 9, Visibility = Visibility.Collapsed };
    private readonly TextBlock _readout = Text("", "FtTextSecondary", 12);

    public FreeSpaceChart(string drive, List<DrivePoint> points)
    {
        _points = points.OrderBy(p => p.When).ToList();
        Margin = new Thickness(0, 0, 0, 24);

        var latest = _points[^1];
        var title = Text($"{drive}  {FileItem.FormatSize(latest.FreeBytes)} free", "FtTextPrimary", 15);
        title.FontWeight = FontWeights.SemiBold;
        Children.Add(title);
        var forecast = Text(SpaceForecast.Describe(SpaceForecast.Compute(_points)), "FtTextPrimary", 13);
        forecast.Margin = new Thickness(0, 3, 0, 3);
        Children.Add(forecast);
        _readout.Margin = new Thickness(0, 0, 0, 8);
        Children.Add(_readout);
        Children.Add(_canvas);
        ShowReadout(null);

        _crosshair.SetResourceReference(Shape.StrokeProperty, "FtTextSecondary");
        _marker.SetResourceReference(Shape.FillProperty, "FtChartLine");
        _canvas.SizeChanged += (_, _) => Draw();
        _canvas.MouseMove += OnMouseMove;
        _canvas.MouseLeave += (_, _) => ShowReadout(null);
    }

    private static TextBlock Text(string text, string brushKey, double size)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return block;
    }

    private double PlotWidth => Math.Max(1, _canvas.ActualWidth - AxisWidth - RightPad);
    private long TopBytes => Math.Max(1, _points.Max(p => p.FreeBytes));

    private double X(DrivePoint p)
    {
        double span = (_points[^1].When - _points[0].When).TotalSeconds;
        return AxisWidth + (span <= 0 ? PlotWidth : (p.When - _points[0].When).TotalSeconds / span * PlotWidth);
    }

    // 8% headroom keeps the line's peak off the top edge.
    private double Y(long bytes) => PlotHeight - bytes / (TopBytes * 1.08) * PlotHeight;

    private void Draw()
    {
        _canvas.Children.Clear();
        foreach (long value in new[] { 0, TopBytes / 2, TopBytes })
        {
            var grid = new Line { X1 = AxisWidth, X2 = AxisWidth + PlotWidth, Y1 = Y(value), Y2 = Y(value), StrokeThickness = 1 };
            grid.SetResourceReference(Shape.StrokeProperty, "FtOverlayBorder");
            _canvas.Children.Add(grid);
            var label = Text(FileItem.FormatSize(value), "FtTextSecondary", 11);
            label.Width = AxisWidth - 8;
            label.TextAlignment = TextAlignment.Right;
            Place(label, 0, Y(value) - 8);
        }

        Place(Text(_points[0].When.ToString("d MMM yyyy"), "FtTextSecondary", 11), AxisWidth, PlotHeight + 3);
        if (_points.Count > 1)
        {
            var end = Text(_points[^1].When.ToString("d MMM yyyy"), "FtTextSecondary", 11);
            end.Width = 100;
            end.TextAlignment = TextAlignment.Right;
            Place(end, AxisWidth + PlotWidth - 100, PlotHeight + 3);
        }

        var line = new Polyline
        {
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round,
            Points = new PointCollection(_points.Select(p => new Point(X(p), Y(p.FreeBytes)))),
        };
        line.SetResourceReference(Shape.StrokeProperty, "FtChartLine");
        _canvas.Children.Add(line);
        _canvas.Children.Add(_crosshair);
        _canvas.Children.Add(_marker);
        ShowReadout(null);
    }

    private void Place(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        _canvas.Children.Add(element);
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        double x = e.GetPosition(_canvas).X;
        ShowReadout(_points.MinBy(p => Math.Abs(X(p) - x)));
    }

    /// <summary>Marks a scan, or the latest one when nothing is hovered.</summary>
    private void ShowReadout(DrivePoint? hovered)
    {
        var point = hovered ?? _points[^1];
        _readout.Text = $"{(hovered is null ? "Latest scan" : "Scan")} {point.When:d MMM yyyy HH:mm}: " +
                        $"{FileItem.FormatSize(point.FreeBytes)} free, {FileItem.FormatSize(point.UsedBytes)} used";
        if (_canvas.ActualWidth <= 0) return;

        _marker.Visibility = Visibility.Visible;
        Canvas.SetLeft(_marker, X(point) - _marker.Width / 2);
        Canvas.SetTop(_marker, Y(point.FreeBytes) - _marker.Height / 2);
        _crosshair.Visibility = hovered is null ? Visibility.Collapsed : Visibility.Visible;
        _crosshair.X1 = _crosshair.X2 = X(point);
        _crosshair.Y1 = 0;
        _crosshair.Y2 = PlotHeight;
    }
}
