namespace FileCustodian;

/// <summary>
/// Paths the user marked "Always ignore". Lists hide them, and the cleanup
/// advisor never suggests them or a folder that contains them.
/// </summary>
public static class Exclusions
{
    // Replaced, never mutated: background scans read it while the UI edits it.
    private static volatile string[]? _paths;

    public static IReadOnlyList<string> Paths => _paths ??= AppSettings.Load().ExcludedPaths.ToArray();

    public static bool IsIgnored(string path) => IsIgnored(path, Paths);

    /// <summary>True when removing <paramref name="path"/> would remove something ignored.</summary>
    public static bool Affects(string path) => Affects(path, Paths);

    public static bool IsIgnored(string path, IReadOnlyList<string> ignored)
    {
        foreach (var root in ignored)
            if (PathRules.IsSameOrInside(path, root)) return true;
        return false;
    }

    public static bool Affects(string path, IReadOnlyList<string> ignored)
    {
        foreach (var root in ignored)
            if (PathRules.IsSameOrInside(path, root) || PathRules.IsSameOrInside(root, path)) return true;
        return false;
    }

    public static void Add(IEnumerable<string> paths) =>
        Replace(Paths.Concat(paths.Select(PathRules.Normalize)));

    public static void Remove(IEnumerable<string> paths)
    {
        var gone = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Replace(Paths.Where(p => !gone.Contains(p)));
    }

    private static void Replace(IEnumerable<string> paths)
    {
        var settings = AppSettings.Load();
        settings.ExcludedPaths = paths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _paths = settings.ExcludedPaths.ToArray();
        AppSettings.Save(settings);
    }
}
