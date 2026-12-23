using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace FileCustodian;

/// <summary>
/// Keeps the last storage index on disk (%LOCALAPPDATA%\FileCustodian\index.json.gz)
/// so search and the visualizations open without a full scan.
/// </summary>
public static class IndexCache
{
    private const int FormatVersion = 2;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly object Gate = new();

    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FileCustodian", "index.json.gz");

    private sealed record Snapshot(int Version, DateTime BuiltAt, bool Sampled, List<SavedUnit> Units,
        List<IndexFileRow> Files, Dictionary<string, string> Keepers);
    private sealed record SavedUnit(SmartFolder Folder, bool Sampled);
    /// <summary>Path, bytes, modified ticks, owning unit — short names, there are many.</summary>
    private sealed record IndexFileRow(string P, long B, long M, int U);

    /// <summary>Saves in the background; the cache is a convenience, so failures are ignored.</summary>
    public static Task Save(StorageIndex index) => Task.Run(() =>
    {
        try
        {
            lock (Gate)
            {
                // A newer index may have replaced this one while it waited.
                if (!ReferenceEquals(StorageIndex.Cached, index)) return;
                Write(index, FilePath);
            }
        }
        catch { /* no cache next time */ }
    });

    public static StorageIndex? Load()
    {
        try
        {
            lock (Gate)
                return Read(FilePath) is { } index && DateTime.Now - index.BuiltAt < MaxAge ? index : null;
        }
        catch
        {
            return null; // missing or damaged — scan instead
        }
    }

    public static void Write(StorageIndex index, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var snapshot = new Snapshot(FormatVersion, index.BuiltAt, index.Sampled,
            index.Units.Select(u => new SavedUnit(u.Folder, u.Sampled)).ToList(),
            index.AllFiles.Select((f, i) =>
                new IndexFileRow(f.Path, f.Bytes, f.Modified.Ticks, index.FileOwnerUnits[i])).ToList(),
            new Dictionary<string, string>(index.DuplicateKeepers));

        // Written beside the target and swapped in, so a crash can't leave half a file.
        var temp = path + ".tmp";
        using (var gzip = new GZipStream(File.Create(temp), CompressionLevel.Fastest))
            JsonSerializer.Serialize(gzip, snapshot);
        File.Move(temp, path, overwrite: true);
    }

    public static StorageIndex? Read(string path)
    {
        if (!File.Exists(path)) return null;
        using var gzip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        if (JsonSerializer.Deserialize<Snapshot>(gzip) is not { Version: FormatVersion } s) return null;
        if (s.Files.Any(f => f.U < 0 || f.U >= s.Units.Count)) return null;
        return StorageIndex.Assemble(
            s.Units.Select(u => new IndexUnit { Folder = u.Folder, Sampled = u.Sampled }).ToList(),
            s.Files.Select(f => new IndexFile(f.P, f.B, new DateTime(f.M, DateTimeKind.Local))).ToList(),
            s.Files.Select(f => f.U).ToList(),
            new Dictionary<string, string>(s.Keepers, StringComparer.OrdinalIgnoreCase),
            s.Sampled, s.BuiltAt);
    }
}
