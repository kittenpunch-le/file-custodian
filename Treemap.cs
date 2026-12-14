namespace FileCustodian;

/// <summary>One laid-out tile: pixel rect plus the item it represents.</summary>
public sealed record TreemapTile(double X, double Y, double W, double H, object Item);

/// <summary>
/// Squarified treemap layout (Bruls, Hu &amp; van Wijk). Lays items out as
/// nested rectangles, preferring square-ish tiles so labels stay readable.
/// Pure geometry — no WPF — so it's trivial to unit-test.
/// </summary>
public static class TreemapLayout
{
    /// <summary>
    /// Lays <paramref name="items"/> (weight = Value) into the w×h rect.
    /// Items with non-positive values are skipped.
    /// </summary>
    public static List<TreemapTile> Layout(
        IReadOnlyList<(double Value, object Item)> items, double w, double h)
    {
        var tiles = new List<TreemapTile>(items.Count);
        var weighted = items
            .Where(i => i.Value > 0 && double.IsFinite(i.Value))
            .OrderByDescending(i => i.Value)
            .ToList();
        if (weighted.Count == 0 || w <= 0 || h <= 0) return tiles;

        // Convert values to areas, then squarify recursively.
        double total = weighted.Sum(i => i.Value);
        var areas = weighted.Select(i => i.Value / total * (w * h)).ToList();
        Squarify(weighted.Select(i => i.Item).ToList(), areas, 0, 0, w, h, tiles);
        return tiles;
    }

    private static void Squarify(IReadOnlyList<object> items, IReadOnlyList<double> areas,
        double x, double y, double w, double h, List<TreemapTile> tiles)
    {
        if (items.Count == 0) return;
        if (items.Count == 1)
        {
            tiles.Add(new TreemapTile(x, y, w, h, items[0]));
            return;
        }

        // Lay a strip along the shorter side; keep adding while the aspect
        // ratio of the strip improves.
        bool horizontal = w >= h;           // strip stacked along x (columns)
        double side = horizontal ? h : w;   // length the strip spans

        int count = 1;
        double worst = WorstRatio(areas, 0, count, side);
        while (count < items.Count)
        {
            double candidate = WorstRatio(areas, 0, count + 1, side);
            if (candidate > worst) break;
            worst = candidate;
            count++;
        }

        // Place the strip.
        double stripArea = 0;
        for (int i = 0; i < count; i++) stripArea += areas[i];
        double stripThickness = stripArea / side;

        double offset = 0;
        for (int i = 0; i < count; i++)
        {
            double len = areas[i] / stripThickness;
            if (horizontal)
                tiles.Add(new TreemapTile(x, y + offset, stripThickness, len, items[i]));
            else
                tiles.Add(new TreemapTile(x + offset, y, len, stripThickness, items[i]));
            offset += len;
        }

        // Recurse on the remainder.
        var restItems = items.Skip(count).ToList();
        var restAreas = areas.Skip(count).ToList();
        if (horizontal)
            Squarify(restItems, restAreas, x + stripThickness, y, w - stripThickness, h, tiles);
        else
            Squarify(restItems, restAreas, x, y + stripThickness, w, h - stripThickness, tiles);
    }

    /// <summary>Worst aspect ratio among the first <paramref name="count"/> areas laid along <paramref name="side"/>.</summary>
    private static double WorstRatio(IReadOnlyList<double> areas, int start, int count, double side)
    {
        double sum = 0, max = 0, min = double.MaxValue;
        for (int i = start; i < start + count; i++)
        {
            sum += areas[i];
            if (areas[i] > max) max = areas[i];
            if (areas[i] < min) min = areas[i];
        }
        if (sum <= 0 || min <= 0) return double.MaxValue;
        // Each tile gets length area/thickness; thickness = sum/side.
        double thickness = sum / side;
        double worstLength = max / thickness;
        double bestLength = min / thickness;
        return Math.Max(worstLength / thickness, thickness / bestLength);
    }
}