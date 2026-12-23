using System.Text.Json.Serialization;

namespace FileCustodian;

/// <summary>One row of the query builder: field, operator, value.</summary>
public sealed class SearchCondition
{
    public static readonly string[] Fields =
    {
        "Size", "Age (days)", "Extension / type", "Location",
        "Classification", "Risk", "Duplicate", "Owner / unit",
    };
    public static readonly string[] Ops = { ">", "<", "=", "contains" };

    // Instance pass-throughs: XAML data binding cannot see static members.
    [JsonIgnore] public IReadOnlyList<string> FieldOptions => Fields;
    [JsonIgnore] public IReadOnlyList<string> OpOptions => Ops;

    public string Field { get; set; } = "Size";
    public string Op { get; set; } = ">";
    public string Value { get; set; } = "";
}

/// <summary>One searchable row: a logical unit or an indexed file.</summary>
public sealed class SearchRow
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required long Bytes { get; init; }
    public required DateTime Modified { get; init; }
    public required string TypeText { get; init; }
    public string Classification { get; set; } = "";
    public required string Owner { get; init; }
    public string Risk { get; set; } = "";
    public string Duplicate { get; set; } = "";
    public bool IsUnit { get; init; }

    public string SizeText => FileItem.FormatSize(Bytes);
    public string ModifiedText => Modified.Year < 2000 ? "—" : Modified.ToString("yyyy-MM-dd");
}

/// <summary>A named query the user can run again.</summary>
public sealed class SavedSearch
{
    public string Name { get; set; } = "";
    public bool IncludeCleanup { get; set; }
    public List<SearchCondition> Conditions { get; set; } = new();

    public override string ToString() => Name;
}

/// <summary>Evaluates query-builder conditions against a row.</summary>
public static class SearchMatcher
{
    public static bool Match(SearchRow row, SearchCondition c)
    {
        string value = c.Value.Trim();
        if (value.Length == 0) return true;

        switch (c.Field)
        {
            case "Size":
                if (!TryParseBytes(value, out long bytes)) return true;
                return Compare(row.Bytes, c.Op, bytes);

            case "Age (days)":
                if (!double.TryParse(value, out double days)) return true;
                // Units have no single modification date; only dated files answer age queries.
                if (row.IsUnit || row.Modified.Year < 2000) return false;
                double age = (DateTime.Now - row.Modified).TotalDays;
                return CompareDays(age, c.Op, days);

            case "Extension / type":
                string v = value.TrimStart('.').ToLowerInvariant();
                // "video" matches the type label; "mp4" matches the extension.
                if (row.TypeText.Contains(v, StringComparison.OrdinalIgnoreCase)) return true;
                return string.Equals(row.Path.Split('.').Last(), v, StringComparison.OrdinalIgnoreCase);

            case "Location":
                return c.Op == "="
                    ? row.Path.StartsWith(value, StringComparison.OrdinalIgnoreCase)
                    : row.Path.Contains(value, StringComparison.OrdinalIgnoreCase);

            case "Classification":
                return CompareText(row.Classification, c.Op, value);

            case "Risk":
                return CompareText(row.Risk, c.Op, value);

            case "Duplicate":
                return CompareText(row.Duplicate, c.Op, value);

            case "Owner / unit":
                return CompareText(row.Owner, c.Op, value);

            default:
                return true;
        }
    }

    private static bool Compare(long a, string op, long b) => op switch
    {
        ">" => a > b,
        "<" => a < b,
        "=" => a == b,
        _ => true,
    };

    private static bool CompareDays(double a, string op, double b) => op switch
    {
        ">" => a > b,
        "<" => a < b,
        "=" => Math.Abs(a - b) < 1,
        _ => true,
    };

    private static bool CompareText(string a, string op, string b) => op switch
    {
        "=" => string.Equals(a, b, StringComparison.OrdinalIgnoreCase),
        "contains" => a.Contains(b, StringComparison.OrdinalIgnoreCase),
        _ => a.Contains(b, StringComparison.OrdinalIgnoreCase), // >/< are meaningless on text
    };

    /// <summary>Parses "5GB", "500 MB", "1.5 TB" or a bare byte count.</summary>
    public static bool TryParseBytes(string text, out long bytes)
    {
        bytes = 0;
        text = text.Trim();
        if (text.Length == 0) return false;

        int i = 0;
        while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.' || text[i] == '-')) i++;
        if (i == 0) return false;
        if (!double.TryParse(text[..i], out double number)) return false;

        string suffix = text[i..].Trim().ToUpperInvariant();
        double multiplier = suffix switch
        {
            "" or "B" => 1,
            "K" or "KB" => 1024,
            "M" or "MB" => 1024.0 * 1024,
            "G" or "GB" => 1024.0 * 1024 * 1024,
            "T" or "TB" => 1024.0 * 1024 * 1024 * 1024,
            _ => double.NaN,
        };
        if (double.IsNaN(multiplier)) return false;

        bytes = (long)(number * multiplier);
        return bytes >= 0;
    }
}
