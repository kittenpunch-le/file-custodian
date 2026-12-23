using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace FileCustodian;

/// <summary>Writes a table as CSV or JSON, depending on the file extension.</summary>
public static class Exporter
{
    public static void Write(string path, IReadOnlyList<string> columns, IEnumerable<object?[]> rows)
    {
        bool json = Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);
        // The BOM makes Excel read the CSV as UTF-8.
        File.WriteAllText(path, json ? ToJson(columns, rows) : ToCsv(columns, rows),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: !json));
    }

    public static string ToCsv(IReadOnlyList<string> columns, IEnumerable<object?[]> rows)
    {
        var text = new StringBuilder();
        text.AppendJoin(',', columns.Select(c => Field(c))).Append("\r\n");
        foreach (var row in rows)
            text.AppendJoin(',', row.Select(Field)).Append("\r\n");
        return text.ToString();
    }

    public static string ToJson(IReadOnlyList<string> columns, IEnumerable<object?[]> rows) =>
        JsonSerializer.Serialize(
            rows.Select(row => columns.Zip(row).ToDictionary(p => p.First, p => p.Second)),
            new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static string Field(object? value)
    {
        string text = value switch
        {
            null => "",
            DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
        // A file can be named "=cmd(…)": the quote stops spreadsheets from
        // running text as a formula.
        if (value is string && text.Length > 0 && "=+-@\t\r".Contains(text[0])) text = "'" + text;
        return text.AsSpan().ContainsAny(",\"\r\n") ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }
}
