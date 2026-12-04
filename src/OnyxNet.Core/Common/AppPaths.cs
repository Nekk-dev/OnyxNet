namespace OnyxNet.Core.Common;

/// <summary>Locations of local ONYXNET data. Everything stays on this computer.</summary>
public static class AppPaths
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ONYX", "OnyxNet");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    public static string DatabasePath => Path.Combine(DataDirectory, "onyxnet.db");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogDirectory);
    }
}
