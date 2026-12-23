using FileCustodian;
using Xunit;

public sealed class CleanupRulesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fc-tests-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private DirectoryInfo Dir(string relative) => Directory.CreateDirectory(Path.Combine(_root, relative));

    private void Touch(string relative)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    [Theory]
    [InlineData("App.csproj", "bin", true)]
    [InlineData("App.csproj", "obj", true)]
    [InlineData("Cargo.toml", "target", true)]
    [InlineData("pom.xml", "target", true)]
    [InlineData("my.ini", "bin", false)]        // C:\xampp\mysql\bin
    [InlineData("package.json", "bin", false)]  // a Node project's bin holds source
    [InlineData("App.csproj", "target", false)]
    public void BuildOutputNeedsItsProjectBesideIt(string sibling, string folder, bool expected)
    {
        Touch($"p/{sibling}");
        Assert.Equal(expected, CleanupRules.IsBuildArtifact(Dir($"p/{folder}")));
    }

    [Fact]
    public void NodeModulesNeedsPackageJson()
    {
        Assert.False(CleanupRules.IsDependencyFolder(Dir("a/node_modules")));
        Touch("a/package.json");
        Assert.True(CleanupRules.IsDependencyFolder(Dir("a/node_modules")));
    }

    [Fact]
    public void ElectronAppsKeepTheirNodeModules()
    {
        Touch("Tool/resources/app/package.json");
        Assert.False(CleanupRules.IsDependencyFolder(Dir("Tool/resources/app/node_modules")));
    }

    [Fact]
    public void VenvNeedsItsMarker()
    {
        Assert.False(CleanupRules.IsDependencyFolder(Dir("venv")));
        Touch("venv/pyvenv.cfg");
        Assert.True(CleanupRules.IsDependencyFolder(Dir("venv")));
    }

    [Fact]
    public void FolderWithOneFreshFileIsNotStale()
    {
        Touch("t/deep/file.tmp");
        var dir = Path.Combine(_root, "t");
        Assert.True(CleanupRules.IsStale(dir, DateTime.Now.AddMinutes(5)));

        // Everything is older than the cutoff except one nested file.
        File.SetLastWriteTime(Path.Combine(dir, "deep/file.tmp"), DateTime.Now.AddHours(1));
        Assert.False(CleanupRules.IsStale(dir, DateTime.Now.AddMinutes(5)));
    }

    [Fact]
    public void FreshlyExtractedFileWithOldDateIsNotStale()
    {
        Touch("setup.dll");
        var file = Path.Combine(_root, "setup.dll");
        // Created now but stamped 2020, as an unpacked archive would be.
        if (OperatingSystem.IsWindows()) File.SetLastWriteTime(file, new DateTime(2020, 1, 1));
        Assert.False(CleanupRules.IsStale(file, DateTime.Now.AddHours(-48)));
    }

    [Fact]
    public void MissingItemIsNotStale() =>
        Assert.False(CleanupRules.IsStale(Path.Combine(_root, "gone"), DateTime.Now));

    [Theory]
    [InlineData(0x00000020, false)] // archive
    [InlineData(0x00400020, true)]  // recall on data access (OneDrive online-only)
    [InlineData(0x00040000, true)]  // recall on open
    [InlineData(0x00001000, true)]  // offline
    public void OnlineOnlyAttributes(int attributes, bool expected) =>
        Assert.Equal(expected, CloudFiles.IsOnlineOnly((FileAttributes)attributes));

    [Theory]
    [InlineData(@"C:\Data\x", @"c:\data", true)]
    [InlineData(@"C:\Data", @"C:\Data\", true)]
    [InlineData(@"C:\Database", @"C:\Data", false)]
    [InlineData(@"C:\Data", @"C:\Data\x", false)]
    [InlineData(@"C:\Data", "", false)]
    public void SameOrInside(string path, string root, bool expected) =>
        Assert.Equal(expected, PathRules.IsSameOrInside(path, root));
}
