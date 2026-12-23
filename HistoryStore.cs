using System.IO;
using Microsoft.Data.Sqlite;

namespace FileCustodian;

/// <summary>One measured area from a scan, ready to store as a snapshot.</summary>
/// <param name="Path">Absolute folder path (the snapshot key).</param>
/// <param name="Name">Folder name.</param>
/// <param name="KindLabel">Detected type, e.g. "Steam game".</param>
/// <param name="Bytes">Total size in bytes.</param>
public readonly record struct SnapshotEntry(string Path, string Name, string KindLabel, long Bytes)
{
    public static SnapshotEntry From(SmartFolder folder) => new(
        folder.Path, System.IO.Path.GetFileName(folder.Path.TrimEnd('\\', '/')), folder.KindLabel, folder.Bytes);
}

/// <summary>A folder/unit compared between two scans.</summary>
public sealed class HistoryRow
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public string KindLabel { get; init; } = "";
    public long PrevBytes { get; init; }
    public long CurrBytes { get; init; }
    public long Delta => CurrBytes - PrevBytes;
    public string PrevText => PrevBytes > 0 ? FileItem.FormatSize(PrevBytes) : "—";
    public string CurrText => CurrBytes > 0 ? FileItem.FormatSize(CurrBytes) : "—";
    public string ChangeText => Delta == 0 ? "0" : (Delta > 0 ? "+" : "−") + FileItem.FormatSize(Math.Abs(Delta));
    /// <summary>"Changed", "New" (didn't exist in the older scan) or "Gone".</summary>
    public required string Status { get; init; }
    /// <summary>Average daily growth between the two scans, when the gap is known.</summary>
    public string RateText { get; init; } = "";
    public string ChangeBrushKey =>
        Status == "Gone" ? "FtGrowDown" : Delta > 0 ? "FtGrowUp" : Delta < 0 ? "FtGrowDown" : "FtTextSecondary";
}

/// <summary>
/// Lightweight storage history in a local SQLite database
/// (%APPDATA%\FileCustodian\history.db): after every smart scan a snapshot of
/// each logical storage unit's size is stored, plus drive free space and a log
/// of bytes the user has recovered through the app. Comparing two snapshots
/// answers "what grew, what shrank, what's new" without keeping copies of the
/// filesystem.
///
/// Every method is defensive: a broken database never crashes the app — it
/// just disables history until it's repaired (the file is recreated).
/// </summary>
public static class HistoryStore
{
    public static readonly string DbPath = Path.Combine(
        Path.GetDirectoryName(AppSettings.FilePath)!, "history.db");

    private static readonly object Gate = new();
    private static bool _broken;

    private static SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Scans (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                StartedAt TEXT NOT NULL,
                Kind TEXT NOT NULL DEFAULT 'smart'
            );
            CREATE TABLE IF NOT EXISTS Snapshots (
                ScanId INTEGER NOT NULL,
                Path TEXT NOT NULL,
                Name TEXT NOT NULL,
                KindLabel TEXT NOT NULL DEFAULT '',
                Bytes INTEGER NOT NULL,
                PRIMARY KEY (ScanId, Path)
            );
            CREATE TABLE IF NOT EXISTS DriveStates (
                ScanId INTEGER NOT NULL,
                Drive TEXT NOT NULL,
                FreeBytes INTEGER NOT NULL,
                UsedBytes INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Recovered (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                At TEXT NOT NULL,
                Bytes INTEGER NOT NULL,
                Source TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS CleanupActions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                At TEXT NOT NULL,
                Source TEXT NOT NULL,
                Items INTEGER NOT NULL,
                Files INTEGER NOT NULL DEFAULT 0,
                Bytes INTEGER NOT NULL,
                Detail TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS CleanupItems (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ActionId INTEGER NOT NULL,
                Path TEXT NOT NULL,
                Bytes INTEGER NOT NULL,
                DeletedAt TEXT NOT NULL,
                RestoredAt TEXT
            );
            CREATE INDEX IF NOT EXISTS IX_CleanupItems_Action ON CleanupItems (ActionId);
            """;
        cmd.ExecuteNonQuery();
        return conn;
    }

    /// <summary>Stores one scan's snapshots. Returns the new scan id, or -1 on failure.</summary>
    public static long RecordScan(IEnumerable<SnapshotEntry> entries, string kind = "smart")
    {
        if (_broken) return -1;
        try
        {
            lock (Gate)
            using (var conn = Open())
            using (var tx = conn.BeginTransaction())
            {
                long scanId;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO Scans (StartedAt, Kind) VALUES (@t, @k); SELECT last_insert_rowid();";
                    cmd.Parameters.AddWithValue("@t", DateTime.Now.ToString("o"));
                    cmd.Parameters.AddWithValue("@k", kind);
                    scanId = (long)cmd.ExecuteScalar()!;
                }

                using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO Snapshots (ScanId, Path, Name, KindLabel, Bytes)
                    VALUES (@id, @p, @n, @k, @b)
                    """;
                var pId = insert.Parameters.Add("@id", SqliteType.Integer);
                var pPath = insert.Parameters.Add("@p", SqliteType.Text);
                var pName = insert.Parameters.Add("@n", SqliteType.Text);
                var pKind = insert.Parameters.Add("@k", SqliteType.Text);
                var pBytes = insert.Parameters.Add("@b", SqliteType.Integer);
                foreach (var e in entries)
                {
                    pId.Value = scanId;
                    pPath.Value = e.Path;
                    pName.Value = e.Name;
                    pKind.Value = e.KindLabel;
                    pBytes.Value = e.Bytes;
                    insert.ExecuteNonQuery();
                }

                // Drive free/used space at scan time — cheap, and it shows
                // overall growth even when individual folders move around.
                foreach (var drive in DriveInfo.GetDrives()
                             .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable))
                {
                    try
                    {
                        using var dcmd = conn.CreateCommand();
                        dcmd.Transaction = tx;
                        dcmd.CommandText = """
                            INSERT INTO DriveStates (ScanId, Drive, FreeBytes, UsedBytes)
                            VALUES (@id, @d, @f, @u)
                            """;
                        dcmd.Parameters.AddWithValue("@id", scanId);
                        dcmd.Parameters.AddWithValue("@d", drive.Name);
                        dcmd.Parameters.AddWithValue("@f", drive.TotalFreeSpace);
                        dcmd.Parameters.AddWithValue("@u", drive.TotalSize - drive.TotalFreeSpace);
                        dcmd.ExecuteNonQuery();
                    }
                    catch { /* drive vanished */ }
                }

                tx.Commit();
                return scanId;
            }
        }
        catch
        {
            _broken = true;
            return -1;
        }
    }

    /// <summary>Recent scans, newest first: (Id, StartedAt, unit count).</summary>
    public static List<(long Id, DateTime When, int Units)> GetScans(int limit = 30)
    {
        var list = new List<(long, DateTime, int)>();
        if (_broken) return list;
        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT s.Id, s.StartedAt, COUNT(x.Path)
                    FROM Scans s LEFT JOIN Snapshots x ON x.ScanId = s.Id
                    GROUP BY s.Id ORDER BY s.Id DESC LIMIT @lim
                    """;
                cmd.Parameters.AddWithValue("@lim", limit);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var when = DateTime.TryParse(reader.GetString(1), out var d) ? d : DateTime.MinValue;
                    list.Add((reader.GetInt64(0), when, reader.GetInt32(2)));
                }
            }
        }
        catch { _broken = true; }
        return list;
    }

    /// <summary>
    /// Compares two scans: every unit present in either one, with sizes,
    /// delta, and a status ("Changed", "New", "Gone"). Rows are sorted by
    /// absolute change so the movers rise to the top.
    /// </summary>
    public static List<HistoryRow> Compare(long currentScanId, long baseScanId)
    {
        var rows = new List<HistoryRow>();
        if (_broken || currentScanId == baseScanId) return rows;

        DateTime? currentWhen = ScanTime(currentScanId), baseWhen = ScanTime(baseScanId);
        // Only forward-in-time comparisons get a rate: picking an older scan
        // as "current" would otherwise divide by a clamped sliver of a day
        // and show a meaningless per-day figure.
        double days = currentWhen.HasValue && baseWhen.HasValue
            ? Math.Max((currentWhen.Value - baseWhen.Value).TotalDays, 0)
            : 0;

        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT COALESCE(c.Path, b.Path),
                           COALESCE(c.Name, b.Name),
                           COALESCE(c.KindLabel, b.KindLabel),
                           COALESCE(b.Bytes, 0),
                           COALESCE(c.Bytes, 0)
                    FROM Snapshots c
                    LEFT JOIN Snapshots b ON b.Path = c.Path AND b.ScanId = @base
                    WHERE c.ScanId = @cur
                      AND EXISTS (SELECT 1 FROM Snapshots x WHERE x.ScanId = @base)
                    UNION ALL
                    SELECT b.Path, b.Name, b.KindLabel, b.Bytes, 0
                    FROM Snapshots b
                    WHERE b.ScanId = @base
                      AND NOT EXISTS (SELECT 1 FROM Snapshots c WHERE c.ScanId = @cur AND c.Path = b.Path)
                    ORDER BY 1
                    """;
                cmd.Parameters.AddWithValue("@cur", currentScanId);
                cmd.Parameters.AddWithValue("@base", baseScanId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    long prev = reader.GetInt64(3), curr = reader.GetInt64(4);
                    double delta = curr - prev;
                    rows.Add(new HistoryRow
                    {
                        Name = reader.GetString(1),
                        Path = reader.GetString(0),
                        KindLabel = reader.GetString(2),
                        PrevBytes = prev,
                        CurrBytes = curr,
                        Status = prev == 0 ? "New" : curr == 0 ? "Gone" : "Changed",
                        RateText = days > 0 && delta != 0
                            ? $"{(delta > 0 ? "+" : "−")}{FileItem.FormatSize((long)Math.Abs(delta / days))}/day"
                            : "",
                    });
                }
            }
        }
        catch { _broken = true; }

        return rows
            .OrderByDescending(r => Math.Abs(r.Delta))
            .ToList();
    }

    private static DateTime? ScanTime(long scanId)
    {
        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT StartedAt FROM Scans WHERE Id = @id";
                cmd.Parameters.AddWithValue("@id", scanId);
                return DateTime.TryParse(cmd.ExecuteScalar()?.ToString(), out var d) ? d : null;
            }
        }
        catch { return null; }
    }

    /// <summary>Logs bytes moved to the Recycle Bin through the app.</summary>
    public static void LogRecovered(long bytes, string source)
    {
        if (bytes <= 0 || _broken) return;
        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO Recovered (At, Bytes, Source) VALUES (@t, @b, @s)";
                cmd.Parameters.AddWithValue("@t", DateTime.Now.ToString("o"));
                cmd.Parameters.AddWithValue("@b", bytes);
                cmd.Parameters.AddWithValue("@s", source);
                cmd.ExecuteNonQuery();
            }
        }
        catch { _broken = true; }
    }

    /// <summary>Total bytes moved to the Recycle Bin through the app, and since when.</summary>
    public static (long Bytes, DateTime? First) GetRecoveredTotal()
    {
        if (_broken) return (0, null);
        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COALESCE(SUM(Bytes), 0), MIN(At) FROM Recovered";
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    long bytes = reader.GetInt64(0);
                    DateTime? first = DateTime.TryParse(reader.IsDBNull(1) ? null : reader.GetString(1), out var d) ? d : null;
                    return (bytes, first);
                }
            }
        }
        catch { _broken = true; }
        return (0, null);
    }

    /// <summary>One past cleanup operation — what was moved to the Recycle Bin, and when.</summary>
    public sealed record CleanupActionRow(
        long Id, DateTime When, string Source, int Items, long Files, long Bytes, string Detail);

    /// <summary>One item of a cleanup operation, identifiable in the Recycle Bin.</summary>
    /// <param name="DeletedAt">When it was moved, in UTC.</param>
    public sealed record CleanupItemRow(
        long Id, long ActionId, string Path, long Bytes, DateTime DeletedAt, bool Restored);

    /// <summary>
    /// Records a cleanup operation with every item it moved, so it can be
    /// reviewed and undone later. <paramref name="detail"/> carries a short
    /// human summary (categories / owners involved).
    /// </summary>
    public static void LogCleanupAction(string source, long files, string detail,
        IReadOnlyList<(string Path, long Bytes, DateTime DeletedAt)> items)
    {
        if (_broken || items.Count == 0) return;
        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO CleanupActions (At, Source, Items, Files, Bytes, Detail)
                    VALUES (@t, @s, @i, @f, @b, @d);
                    SELECT last_insert_rowid();
                    """;
                cmd.Parameters.AddWithValue("@t", DateTime.Now.ToString("o"));
                cmd.Parameters.AddWithValue("@s", source);
                cmd.Parameters.AddWithValue("@i", items.Count);
                cmd.Parameters.AddWithValue("@f", files);
                cmd.Parameters.AddWithValue("@b", items.Sum(i => i.Bytes));
                cmd.Parameters.AddWithValue("@d", detail);
                long actionId = (long)cmd.ExecuteScalar()!;

                using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText =
                    "INSERT INTO CleanupItems (ActionId, Path, Bytes, DeletedAt) VALUES (@a, @p, @b, @t)";
                insert.Parameters.AddWithValue("@a", actionId);
                var pPath = insert.Parameters.Add("@p", SqliteType.Text);
                var pBytes = insert.Parameters.Add("@b", SqliteType.Integer);
                var pAt = insert.Parameters.Add("@t", SqliteType.Text);
                foreach (var (path, bytes, deletedAt) in items)
                {
                    pPath.Value = path;
                    pBytes.Value = bytes;
                    pAt.Value = deletedAt.ToString("o");
                    insert.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        catch { _broken = true; }
    }

    /// <summary>Every item moved since item-level logging began.</summary>
    public static List<CleanupItemRow> GetCleanupItems()
    {
        var list = new List<CleanupItemRow>();
        if (_broken) return list;
        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Id, ActionId, Path, Bytes, DeletedAt, RestoredAt FROM CleanupItems ORDER BY Id";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    list.Add(new CleanupItemRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                        reader.GetInt64(3),
                        DateTime.Parse(reader.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind),
                        !reader.IsDBNull(5)));
            }
        }
        catch { _broken = true; }
        return list;
    }

    public static void MarkRestored(long itemId)
    {
        if (_broken) return;
        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE CleanupItems SET RestoredAt = @t WHERE Id = @id";
                cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
                cmd.Parameters.AddWithValue("@id", itemId);
                cmd.ExecuteNonQuery();
            }
        }
        catch { _broken = true; }
    }

    /// <summary>Free/used space per drive at every scan, oldest first.</summary>
    public static Dictionary<string, List<DrivePoint>> GetDriveHistory()
    {
        var drives = new Dictionary<string, List<DrivePoint>>(StringComparer.OrdinalIgnoreCase);
        if (_broken) return drives;
        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT d.Drive, s.StartedAt, d.FreeBytes, d.UsedBytes
                    FROM DriveStates d JOIN Scans s ON s.Id = d.ScanId ORDER BY s.Id
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!DateTime.TryParse(reader.GetString(1), out var when)) continue;
                    var drive = reader.GetString(0);
                    if (!drives.TryGetValue(drive, out var points)) drives[drive] = points = new List<DrivePoint>();
                    points.Add(new DrivePoint(when, reader.GetInt64(2), reader.GetInt64(3)));
                }
            }
        }
        catch { _broken = true; }
        return drives;
    }

    /// <summary>Past cleanup operations, newest first.</summary>
    public static List<CleanupActionRow> GetCleanupActions(int limit = 50)
    {
        var list = new List<CleanupActionRow>();
        if (_broken) return list;
        try
        {
            lock (Gate)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT Id, At, Source, Items, Files, Bytes, Detail
                    FROM CleanupActions ORDER BY Id DESC LIMIT @lim
                    """;
                cmd.Parameters.AddWithValue("@lim", limit);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new CleanupActionRow(
                        reader.GetInt64(0),
                        DateTime.TryParse(reader.GetString(1), out var d) ? d : DateTime.MinValue,
                        reader.GetString(2),
                        reader.GetInt32(3),
                        reader.GetInt64(4),
                        reader.GetInt64(5),
                        reader.GetString(6)));
                }
            }
        }
        catch { _broken = true; }
        return list;
    }

    /// <summary>True when history is usable (database not corrupt).</summary>
    public static bool Available => !_broken;
}