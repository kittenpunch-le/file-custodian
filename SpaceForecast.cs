namespace FileCustodian;

/// <summary>A drive's free space at one scan.</summary>
public sealed record DrivePoint(DateTime When, long FreeBytes, long UsedBytes);

/// <summary>Where a drive's free space is heading.</summary>
/// <param name="BytesPerDay">Average change in used space; negative when space is being freed.</param>
/// <param name="DaysUntilFull">Null when the drive isn't filling up, or not within two years.</param>
public sealed record SpaceTrend(double BytesPerDay, double? DaysUntilFull);

/// <summary>Straight-line forecast over a drive's recorded free space.</summary>
public static class SpaceForecast
{
    private const int MinPoints = 3;
    private const double MinSpanDays = 3;
    private const double WindowDays = 90;
    private const double HorizonDays = 730;

    /// <summary>
    /// Least-squares fit over the last 90 days, or null when there is too little
    /// history to say anything honest (under 3 scans or 3 days).
    /// </summary>
    public static SpaceTrend? Compute(IReadOnlyList<DrivePoint> points)
    {
        if (points.Count == 0) return null;
        var latest = points.MaxBy(p => p.When)!;
        var recent = points.Where(p => (latest.When - p.When).TotalDays <= WindowDays).ToList();
        if (recent.Count < MinPoints) return null;

        var origin = recent.Min(p => p.When);
        if ((latest.When - origin).TotalDays < MinSpanDays) return null;

        double meanX = recent.Average(p => (p.When - origin).TotalDays);
        double meanY = recent.Average(p => (double)p.UsedBytes);
        double covariance = recent.Sum(p => ((p.When - origin).TotalDays - meanX) * (p.UsedBytes - meanY));
        double variance = recent.Sum(p => Math.Pow((p.When - origin).TotalDays - meanX, 2));
        double slope = covariance / variance;

        double? days = slope > 0 && latest.FreeBytes / slope is var d && d <= HorizonDays ? d : null;
        return new SpaceTrend(slope, days);
    }

    /// <summary>One plain-English line for the forecast.</summary>
    public static string Describe(SpaceTrend? trend)
    {
        if (trend is null) return "Not enough history for a forecast yet — it needs 3 scans over at least 3 days.";
        const double negligible = 10 * 1024 * 1024;
        if (Math.Abs(trend.BytesPerDay) < negligible) return "Steady — free space is barely changing.";
        string rate = FileItem.FormatSize((long)Math.Abs(trend.BytesPerDay)) + " a day";
        if (trend.BytesPerDay < 0) return $"Gaining space — about {rate} on average.";
        return trend.DaysUntilFull is { } days
            ? $"Filling by about {rate} — full in about {FormatDays(days)} at this rate."
            : $"Filling by about {rate} — more than two years until full at this rate.";
    }

    private static string FormatDays(double days) => days switch
    {
        < 1.5 => "a day",
        < 14 => $"{days:0} days",
        < 60 => $"{days / 7:0} weeks",
        _ => $"{days / 30.4:0} months",
    };
}
