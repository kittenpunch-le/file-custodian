using System.Text;
using FileCustodian;
using Xunit;

public sealed class FeatureTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fc-tests-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // ---------- Recycle Bin ----------

    private static byte[] Info(long version, string path, long bytes, DateTime deletedUtc)
    {
        var data = new MemoryStream();
        data.Write(BitConverter.GetBytes(version));
        data.Write(BitConverter.GetBytes(bytes));
        data.Write(BitConverter.GetBytes(deletedUtc.ToFileTimeUtc()));
        var name = Encoding.Unicode.GetBytes(path + "\0");
        if (version == 2) data.Write(BitConverter.GetBytes(path.Length + 1));
        data.Write(name);
        if (version == 1) data.Write(new byte[520 - name.Length]);
        return data.ToArray();
    }

    private static readonly DateTime Noon = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ParsesBothBinFormats(long version)
    {
        var parsed = RecycleBinStore.ParseInfo(Info(version, @"C:\Users\Zoë\a.txt", 42, Noon));
        Assert.Equal((@"C:\Users\Zoë\a.txt", 42L, Noon), parsed);
    }

    [Fact]
    public void RejectsDamagedBinInfo()
    {
        Assert.Null(RecycleBinStore.ParseInfo(new byte[10]));
        Assert.Null(RecycleBinStore.ParseInfo(Info(3, "x", 1, Noon)));
        var truncated = Info(2, @"C:\a\long\path.txt", 1, Noon)[..40];
        Assert.Null(RecycleBinStore.ParseInfo(truncated));
    }

    private BinEntry InBin(string id, string original, string content)
    {
        File.WriteAllBytes(Path.Combine(_root, "$I" + id), Info(2, original, content.Length, Noon));
        File.WriteAllText(Path.Combine(_root, "$R" + id), content);
        return RecycleBinStore.ReadFolder(_root).Single(e => e.OriginalPath == original);
    }

    [Fact]
    public void RestoresIntoARecreatedFolder()
    {
        var original = Path.Combine(_root, "was", "here.txt");
        var entry = InBin("ABC123.txt", original, "hello");
        Assert.Equal(RestoreResult.Restored, RecycleBinStore.Restore(entry));
        Assert.Equal("hello", File.ReadAllText(original));
        Assert.Empty(RecycleBinStore.ReadFolder(_root));
    }

    [Fact]
    public void RestoreNeverOverwrites()
    {
        var original = Write("taken.txt", "new");
        var entry = InBin("ABC123.txt", original, "old");
        Assert.Equal(RestoreResult.OriginalExists, RecycleBinStore.Restore(entry));
        Assert.Equal("new", File.ReadAllText(original));
        Assert.Single(RecycleBinStore.ReadFolder(_root));
    }

    [Fact]
    public void FindsTheDeletionNearestInTime()
    {
        BinEntry at(int minutes) => new(@"C:\a.txt", 1, Noon.AddMinutes(minutes), $"i{minutes}", $"r{minutes}");
        var entries = new[] { at(-8), at(1), at(60) };
        Assert.Equal("i1", RecycleBinStore.Find(entries, @"c:\A.TXT", Noon)!.InfoPath);
        Assert.Null(RecycleBinStore.Find(entries, @"C:\a.txt", Noon.AddHours(5)));
        Assert.Null(RecycleBinStore.Find(entries, @"C:\b.txt", Noon));
    }

    [Fact]
    public void OnlySpaceThatLeftTheBinCountsAsFreed()
    {
        HistoryStore.CleanupItemRow item(long id, string path, long bytes, bool restored = false) =>
            new(id, 1, path, bytes, Noon, restored);
        var items = new[]
        {
            item(1, @"C:\inbin", 10), item(2, @"C:\emptied", 100),
            item(3, @"C:\restored", 1000, restored: true), item(4, @"E:\unplugged", 10000),
        };
        var bins = new BinSnapshot(root => root == @"C:\"
            ? new List<BinEntry> { new(@"C:\inbin", 10, Noon, "i", "r") }
            : null);
        Assert.Equal(new SpaceAccount(Freed: 100, InBin: 10010, Restored: 1000, Untracked: 5),
            CleanupService.Account(items, 11115, bins));
    }

    // ---------- History ----------

    [Fact]
    public void CleanupItemsRoundTrip()
    {
        if (OperatingSystem.IsWindows()) return; // would write to the real database
        HistoryStore.LogCleanupAction("test", 3, "detail",
            new[] { (@"C:\one", 5L, Noon), (@"C:\two", 7L, Noon) });
        Assert.True(HistoryStore.Available);
        var action = HistoryStore.GetCleanupActions().Single(a => a.Source == "test");
        Assert.Equal((2, 3L, 12L), (action.Items, action.Files, action.Bytes));

        var items = HistoryStore.GetCleanupItems().Where(i => i.ActionId == action.Id).ToList();
        Assert.Equal(Noon, items[0].DeletedAt);
        Assert.Equal(DateTimeKind.Utc, items[0].DeletedAt.Kind);
        HistoryStore.MarkRestored(items[1].Id);
        Assert.Equal(new[] { false, true }, HistoryStore.GetCleanupItems()
            .Where(i => i.ActionId == action.Id).Select(i => i.Restored));
    }

    // ---------- Forecast ----------

    private const long GB = 1L << 30;

    private static List<DrivePoint> Usage(int days, double gbPerDay) => Enumerable.Range(0, days)
        .Select(d => new DrivePoint(Noon.AddDays(d), (long)((100 - d * gbPerDay) * GB), (long)((400 + d * gbPerDay) * GB)))
        .ToList();

    [Fact]
    public void ForecastsWhenADriveFills()
    {
        var trend = SpaceForecast.Compute(Usage(11, 2))!; // 80 GB left, 2 GB a day
        Assert.Equal(40, trend.DaysUntilFull!.Value, 3);
        Assert.Contains("full in about 6 weeks", SpaceForecast.Describe(trend));
    }

    [Fact]
    public void NoForecastWithoutEnoughHistory()
    {
        Assert.Null(SpaceForecast.Compute(new List<DrivePoint>()));
        Assert.Null(SpaceForecast.Compute(Usage(2, 1)));
        Assert.Null(SpaceForecast.Compute(Usage(3, 1))); // 3 scans, but only 2 days
    }

    [Fact]
    public void ShrinkingOrSteadyDrivesNeverFill()
    {
        Assert.Null(SpaceForecast.Compute(Usage(10, -1))!.DaysUntilFull);
        Assert.Contains("Gaining", SpaceForecast.Describe(SpaceForecast.Compute(Usage(10, -1))));
        Assert.Contains("Steady", SpaceForecast.Describe(SpaceForecast.Compute(Usage(10, 0))));
    }

    // ---------- Exclusions and protected paths ----------

    [Fact]
    public void IgnoredItemsProtectTheirParents()
    {
        var ignored = new[] { @"C:\Work\keep" };
        Assert.True(Exclusions.IsIgnored(@"c:\work\KEEP\a.txt", ignored));
        Assert.False(Exclusions.IsIgnored(@"C:\Work", ignored));
        Assert.True(Exclusions.Affects(@"C:\Work", ignored));
        Assert.False(Exclusions.Affects(@"C:\Work\keeper", ignored));
    }

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"C:\Windows\System32", true)]
    [InlineData(@"C:\Windows\Temp", true)]
    [InlineData(@"C:\Windows\Temp\x.tmp", false)]
    [InlineData(@"C:\Windows\MEMORY.DMP", false)]
    [InlineData(@"C:\Program Files", true)]
    [InlineData(@"C:\Program Files\Game", false)]
    [InlineData(@"C:\Users", true)]          // contains the profile
    [InlineData(@"C:\Users\me\old", false)]
    public void ProtectedLocations(string path, bool expected) =>
        Assert.Equal(expected, ProtectedPaths.IsProtected(path, @"C:\Windows",
            new[] { @"C:\Windows", @"C:\Program Files", @"C:\Users\me" }));

    // ---------- Duplicates and index ----------

    private static IndexFile Indexed(string path, DateTime modified) =>
        new(path, new FileInfo(path).Length, modified);

    [Fact]
    public void DuplicatesNeedIdenticalContent()
    {
        string content = new('a', 2000);
        var old = Indexed(Write("old", content), Noon);
        var copy = Indexed(Write("copy", content), Noon.AddDays(1));
        var other = Indexed(Write("other", new string('b', 2000)), Noon);
        var tiny = Indexed(Write("tiny", "x"), Noon);
        var tiny2 = Indexed(Write("tiny2", "x"), Noon);

        var group = Assert.Single(DuplicateFinder.Find(new[] { copy, other, old, tiny, tiny2 },
            long.MaxValue, 100, TimeSpan.FromMinutes(1), default));
        Assert.Equal(old, group.Keeper);
        Assert.Equal(new[] { old, copy }, group.Files);
        Assert.Equal(2000, group.WastedBytes);
    }

    [Fact]
    public void IndexSurvivesTheDisk()
    {
        var folder = new SmartFolder
        {
            Path = @"C:\Game", Bytes = 9, KindLabel = "Steam game", Children = new[] { new SmartChild("a", 1, "b", true) },
        };
        var built = new DateTime(2026, 12, 1, 9, 30, 0);
        var index = StorageIndex.Assemble(new() { new IndexUnit { Folder = folder } },
            new() { new IndexFile(@"C:\Game\x.mp4", 9, built) }, new() { 0 },
            new() { [@"C:\Game\x.mp4"] = @"C:\y.mp4" }, sampled: true, built);

        var path = Path.Combine(_root, "cache", "index.gz");
        IndexCache.Write(index, path);
        var loaded = IndexCache.Read(path)!;

        Assert.Equal(built, loaded.BuiltAt);
        Assert.True(loaded.Sampled);
        Assert.Equal(index.AllFiles, loaded.AllFiles);
        Assert.Equal("Steam game", loaded.Units[0].KindLabel);
        Assert.Equal(folder.Children, loaded.Units[0].Folder.Children);
        Assert.Contains(@"c:\game\X.MP4", loaded.DuplicatePaths);
        Assert.Equal(index.TypeStats, loaded.TypeStats);
    }

    // ---------- Export ----------

    [Fact]
    public void CsvIsQuotedAndCannotRunFormulas()
    {
        var csv = Exporter.ToCsv(new[] { "Name", "Bytes" },
            new[] { new object?[] { "a,\"b\"", 5L }, new object?[] { "=cmd()", null } });
        Assert.Equal("Name,Bytes\r\n\"a,\"\"b\"\"\",5\r\n'=cmd(),\r\n", csv);
    }

    // ---------- Uninstall commands ----------

    [Theory]
    [InlineData(@"""C:\Program Files\App\unins000.exe"" /SILENT", @"C:\Program Files\App\unins000.exe", "/SILENT")]
    [InlineData(@"C:\Program Files\App\unins000.exe /x", @"C:\Program Files\App\unins000.exe", "/x")]
    [InlineData("MsiExec.exe /I{ABC-1}", "msiexec.exe", "/X{ABC-1}")]
    [InlineData("MsiExec.exe /X{ABC-1}", "msiexec.exe", "/X{ABC-1}")]
    public void SplitsUninstallStrings(string command, string program, string arguments) =>
        Assert.Equal((program, arguments),
            InstalledApps.ParseCommand(command, p => p == @"C:\Program Files\App\unins000.exe"));

    [Theory]
    [InlineData("")]
    [InlineData("uninstall.exe /s")]          // relative: could be anything
    [InlineData(@"C:\Gone\unins.exe")]
    public void RefusesUnclearUninstallStrings(string command) =>
        Assert.Null(InstalledApps.ParseCommand(command, p => !p.Contains("Gone")));

    [Fact]
    public void ReadsSteamManifests()
    {
        var fields = InstalledApps.ParseManifest("\"AppState\"\n{\n\t\"appid\"\t\t\"620\"\n\t\"name\"\t\t\"Portal 2\"\n\t\"installdir\"\t\t\"Portal 2\"\n}");
        Assert.Equal(("620", "Portal 2"), (fields["appid"], fields["installdir"]));
    }

    // ---------- Search ----------

    [Theory]
    [InlineData("Size", ">", "5GB", true)]
    [InlineData("Size", "<", "5GB", false)]
    [InlineData("Extension / type", "=", "mp4", true)]
    [InlineData("Location", "contains", "videos", true)]
    [InlineData("Classification", "=", "Steam game", false)]
    public void MatchesConditions(string field, string op, string value, bool expected)
    {
        var row = new SearchRow
        {
            Name = "a.mp4", Path = @"D:\Videos\a.mp4", Bytes = 6 * GB, Modified = Noon,
            TypeText = "Video (.mp4)", Owner = "Videos", Classification = "Storage folder",
        };
        Assert.Equal(expected, SearchMatcher.Match(row, new SearchCondition { Field = field, Op = op, Value = value }));
    }

    [Fact]
    public void SavedSearchesStoreOnlyTheQuery()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new SearchCondition { Value = "5GB" });
        Assert.Equal("""{"Field":"Size","Op":"\u003E","Value":"5GB"}""", json);
    }
}
