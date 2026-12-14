using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Documents;

namespace FileCustodian;

/// <summary>
/// Adds Explorer-style click-and-drag ("rubber band") multi-selection and
/// content-based column auto-sizing to a DataGrid.
/// </summary>
public static class GridTools
{
    // ---------- Drag selection ----------

    private sealed class DragState
    {
        public required DataGrid Grid { get; init; }
        public bool Pressed;
        public bool Dragging;
        public Point Start;                            // in grid coordinates
        public BandAdorner? Band;                     // the drawn rubber band
        public HashSet<FileItem> Baseline = new();   // selection when the drag began (for Ctrl+drag)
    }

    /// <summary>
    /// Makes dragging across rows select them (FileItem.IsSelected), the same
    /// way Explorer's rubber band works. Hold Ctrl while dragging to add to
    /// the selection instead of replacing it.
    /// </summary>
    public static void AttachDragSelect(DataGrid grid)
    {
        var state = new DragState { Grid = grid };
        grid.PreviewMouseLeftButtonDown += (s, e) => OnDown(state, e);
        grid.PreviewMouseMove += (s, e) => OnMove(state, e);
        grid.PreviewMouseLeftButtonUp += (s, e) => OnUp(state, e);
        grid.LostMouseCapture += (s, _) => Reset(state);
    }

    /// <summary>
    /// The realized (visible) row containers, in view order. DataGrid.Items
    /// holds the data items, not the rows, so rows come from the container
    /// generator; virtualized rows outside the viewport are simply absent.
    /// </summary>
    private static List<DataGridRow> RealizedRows(DataGrid grid)
    {
        var rows = new List<DataGridRow>();
        for (int i = 0; i < grid.Items.Count; i++)
            if (grid.ItemContainerGenerator.ContainerFromIndex(i) is DataGridRow row)
                rows.Add(row);
        return rows;
    }

    private static bool OnInteractiveControl(DependencyObject? source)
        // Never interfere with checkboxes, buttons, or scrollbar drags.
        => FindAncestor<CheckBox>(source) != null
           || FindAncestor<ButtonBase>(source) != null
           || FindAncestor<ScrollBar>(source) != null;

    private static void OnDown(DragState s, MouseButtonEventArgs e)
    {
        if (OnInteractiveControl(e.OriginalSource as DependencyObject))
            return;

        s.Pressed = true;
        s.Start = e.GetPosition(s.Grid);
        // Note: no mouse capture here — a plain click must stay a native
        // DataGrid click (row selection + summary). Capture happens only if
        // the press turns into an actual drag.
    }

    // ---------- Ctrl+click / Shift+click selection ----------

    /// <summary>
    /// Adds Explorer-style quick multi-selection on top of the grid:
    /// Ctrl+click toggles a single item, Shift+click selects the whole range
    /// from the last clicked item to the clicked one. Works with the active
    /// search/category filter (ranges follow the visible order).
    /// </summary>
    public static void AttachClickSelection(DataGrid grid)
    {
        FileItem? anchor = null;

        grid.PreviewMouseLeftButtonDown += (s, e) =>
        {
            if (OnInteractiveControl(e.OriginalSource as DependencyObject))
                return;
            if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject) is not DataGridRow row
                || row.Item is not FileItem item)
                return;

            bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

            if (ctrl)
            {
                item.IsSelected = !item.IsSelected;
                anchor = item;
            }
            else if (shift)
            {
                var view = grid.Items.OfType<FileItem>().ToList();
                int a = view.IndexOf(anchor ?? grid.SelectedItem as FileItem ?? item);
                int b = view.IndexOf(item);
                if (a < 0 || b < 0) return; // item not in the current view — nothing to select

                // Range replaces the selection, like Explorer.
                foreach (var visible in view)
                    visible.IsSelected = false;
                for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++)
                    view[i].IsSelected = true;
            }
            else
            {
                anchor = item;
            }
        };
    }

    private static void OnMove(DragState s, MouseEventArgs e)
    {
        if (!s.Pressed) return;

        var now = e.GetPosition(s.Grid);
        if (!s.Dragging)
        {
            // Wait for a real drag, not a jittery click.
            if (Math.Abs(now.X - s.Start.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(now.Y - s.Start.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            s.Dragging = true;
            if (!s.Grid.IsMouseCaptured) s.Grid.CaptureMouse();
            s.Baseline = RealizedRows(s.Grid)
                .Where(r => r.Item is FileItem fi && fi.IsSelected)
                .Select(r => (FileItem)r.Item)
                .ToHashSet();

            s.Band = new BandAdorner(s.Grid);
            AdornerLayer.GetAdornerLayer(s.Grid)?.Add(s.Band);
        }

        var band = new Rect(
            Math.Min(s.Start.X, now.X), Math.Min(s.Start.Y, now.Y),
            Math.Abs(now.X - s.Start.X), Math.Abs(now.Y - s.Start.Y));

        s.Band!.SetBand(band);

        UpdateSelection(s, band, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
        e.Handled = true; // keep the grid from treating this as hover/click churn
    }

    private static void UpdateSelection(DragState s, Rect band, bool additive)
    {
        foreach (var row in RealizedRows(s.Grid))
        {
            if (row.Item is not FileItem item) continue;

            var rowRect = row.TransformToVisual(s.Grid)
                .TransformBounds(new Rect(0, 0, row.ActualWidth, row.ActualHeight));
            bool hit = rowRect.IntersectsWith(band);
            item.IsSelected = additive ? hit || s.Baseline.Contains(item) : hit;
        }
    }

    private static void OnUp(DragState s, MouseButtonEventArgs e)
    {
        if (s.Dragging) e.Handled = true; // don't let the grid see this as a click
        Reset(s);
    }

    private static void Reset(DragState s)
    {
        s.Pressed = false;
        if (s.Dragging)
        {
            s.Dragging = false;
            if (s.Band != null)
            {
                AdornerLayer.GetAdornerLayer(s.Grid)?.Remove(s.Band);
                s.Band = null;
            }
        }
        if (s.Grid.IsMouseCaptured) s.Grid.ReleaseMouseCapture();
    }

    // ---------- Column auto-sizing ----------

    /// <summary>
    /// Sizes every fixed-width text column so its header and visible cells
    /// fit without clipping. Checkbox/emoji columns keep their fixed widths
    /// and the star-sized (stretchy) column keeps absorbing the slack.
    /// </summary>
    public static void AutoFitColumns(DataGrid grid)
    {
        grid.UpdateLayout();

        foreach (var col in grid.Columns)
        {
            if (col is DataGridTemplateColumn) continue;                  // checkbox / emoji: keep fixed
            if (col.Width.IsStar) continue; // stretch column: keep flexible

            double width = 0;
            if (col.Header is string headerText)
                width = Math.Max(width, MeasureText(headerText, grid.FontSize, FontWeights.SemiBold));

            foreach (var row in RealizedRows(grid))
            {
                foreach (var cell in DescendantCells(row))
                {
                    if (!ReferenceEquals(cell.Column, col) || cell.Content is not DependencyObject content)
                        continue;

                    foreach (var tb in DescendantTextBlocks(content))
                        width = Math.Max(width,
                            MeasureText(tb.Text, tb.FontSize, tb.FontWeight)
                            + cell.Padding.Left + cell.Padding.Right);
                }
            }

            width += (col.CanUserSort ? 18 : 0) + 16; // sort glyph + cell padding
            col.Width = Math.Clamp(width, 50, 500);
        }
    }

    private static double MeasureText(string text, double fontSize, FontWeight weight)
    {
        var tb = new TextBlock { Text = text, FontSize = fontSize, FontWeight = weight };
        tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return tb.DesiredSize.Width;
    }

    private static T? FindAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        while (start != null)
        {
            if (start is T match) return match;
            start = VisualTreeHelper.GetParent(start);
        }
        return null;
    }

    private static IEnumerable<DataGridCell> DescendantCells(DependencyObject root)
    {
        foreach (var child in Children(root))
        {
            if (child is DataGridCell cell) yield return cell;
            else foreach (var nested in DescendantCells(child)) yield return nested;
        }
    }

    private static IEnumerable<TextBlock> DescendantTextBlocks(DependencyObject root)
    {
        if (root is TextBlock self) yield return self;
        foreach (var child in Children(root))
            foreach (var nested in DescendantTextBlocks(child))
                yield return nested;
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
            yield return VisualTreeHelper.GetChild(parent, i);
    }

    /// <summary>Semi-transparent overlay rectangle that follows the mouse during a drag.</summary>
    private sealed class BandAdorner : Adorner
    {
        private static readonly Pen Pen = new(new SolidColorBrush(Color.FromArgb(180, 51, 153, 238)), 1);
        private static readonly SolidColorBrush Fill = new(Color.FromArgb(60, 51, 153, 238));
        private Rect _band;

        public BandAdorner(UIElement adornedElement) : base(adornedElement)
        {
            IsHitTestVisible = false;
        }

        public void SetBand(Rect band)
        {
            _band = band;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
            => drawingContext.DrawRectangle(Fill, Pen, _band);
    }
}