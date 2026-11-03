using System.IO;

namespace UsagePill.Settings;

/// <summary>
/// The folder every Usage Pill file lives in: %APPDATA%\usage-pill, unless USAGE_PILL_DATA_DIR
/// points somewhere else (for a side-by-side test instance or a dummy config).
/// </summary>
public static class DataDir
{
    public const string OverrideVar = "USAGE_PILL_DATA_DIR";

    public static string Resolve(Func<string, string?> env)
    {
        var overridden = env(OverrideVar);
        return !string.IsNullOrWhiteSpace(overridden)
            ? overridden.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "usage-pill");
    }

    public static string FilePath(string name) => Path.Combine(Resolve(Environment.GetEnvironmentVariable), name);
}
