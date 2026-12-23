using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace FileCustodian;

/// <summary>Byte-identical files; the first one is the suggested copy to keep.</summary>
public sealed record DuplicateGroup(string Hash, IReadOnlyList<IndexFile> Files)
{
    public IndexFile Keeper => Files[0];
    public long WastedBytes => Files[0].Bytes * (Files.Count - 1);
}

/// <summary>Finds byte-identical files: same size first, then same SHA-256.</summary>
public static class DuplicateFinder
{
    private const long MinBytes = 1024;

    /// <param name="maxHashes">Stop after hashing this many files.</param>
    /// <param name="deadline">Stop once this much time has passed.</param>
    public static List<DuplicateGroup> Find(IEnumerable<IndexFile> files, long maxBytes, int maxHashes,
        TimeSpan deadline, CancellationToken ct, Action<string>? report = null)
    {
        var clock = Stopwatch.StartNew();
        var groups = new List<DuplicateGroup>();
        int hashed = 0;

        // Biggest first: when a budget cuts this short, the space is what counts.
        var bySize = files
            .Where(f => f.Bytes >= MinBytes && f.Bytes <= maxBytes)
            .DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .GroupBy(f => f.Bytes)
            .Where(g => g.Count() > 1)
            .OrderByDescending(g => g.Key);

        foreach (var sameSize in bySize)
        {
            var byHash = new Dictionary<string, List<IndexFile>>();
            foreach (var file in sameSize)
            {
                ct.ThrowIfCancellationRequested();
                if (clock.Elapsed > deadline || hashed >= maxHashes) break;
                if (TryHash(file.Path, ct) is not { } hash) continue;
                hashed++;
                report?.Invoke($"Comparing {file.Name}…");
                if (!byHash.TryGetValue(hash, out var same)) byHash[hash] = same = new List<IndexFile>();
                same.Add(file);
            }

            // Keep the oldest copy; the shortest path breaks ties.
            groups.AddRange(byHash
                .Where(h => h.Value.Count > 1)
                .Select(h => new DuplicateGroup(h.Key,
                    h.Value.OrderBy(f => f.Modified).ThenBy(f => f.Path.Length).ToList())));

            if (clock.Elapsed > deadline || hashed >= maxHashes) break;
        }
        return groups;
    }

    /// <summary>Content hash, or null when the file is unreadable or only in the cloud.</summary>
    public static string? TryHash(string path, CancellationToken ct = default)
    {
        try
        {
            if (CloudFiles.IsOnlineOnly(File.GetAttributes(path))) return null; // reading would download it
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(sha.GetHashAndReset());
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; } // locked or vanished
    }
}
