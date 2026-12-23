using System.Runtime.CompilerServices;

/// <summary>Points the app's data folders at a throwaway directory before anything reads them.</summary>
internal static class TestProfile
{
    public static readonly string Root = Directory.CreateTempSubdirectory("fc-profile-").FullName;

    [ModuleInitializer]
    internal static void Redirect()
    {
        // .NET ignores these on Windows, where the history tests skip themselves
        // rather than touch the real user's database.
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Root);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* still open */ }
        };
    }
}
