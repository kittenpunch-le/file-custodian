namespace FileCustodian;

/// <summary>String-only comparisons of Windows paths (case-insensitive, whole segments).</summary>
public static class PathRules
{
    public static string Normalize(string path) => path.Replace('/', '\\').TrimEnd('\\');

    /// <summary>The last segment: "C:\Games\Big" → "Big".</summary>
    public static string Leaf(string path)
    {
        path = Normalize(path);
        return path[(path.LastIndexOf('\\') + 1)..];
    }

    /// <summary>Everything before the last segment, or "" for a drive.</summary>
    public static string Parent(string path)
    {
        path = Normalize(path);
        return path[..Math.Max(path.LastIndexOf('\\'), 0)];
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or lies below it.</summary>
    public static bool IsSameOrInside(string path, string root)
    {
        path = Normalize(path);
        root = Normalize(root);
        return root.Length > 0 &&
               path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
               (path.Length == root.Length || path[root.Length] == '\\');
    }
}
