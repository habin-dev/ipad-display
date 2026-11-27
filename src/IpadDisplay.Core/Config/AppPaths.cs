namespace IpadDisplay.Core.Config;

/// <summary>Locations of everything the host writes. Default: %LOCALAPPDATA%\IpadDisplay.</summary>
public sealed class AppPaths
{
    public string DataDir { get; }
    public string LogDir => Path.Combine(DataDir, "logs");
    public string CertDir => Path.Combine(DataDir, "certs");
    public string ConfigFile => Path.Combine(DataDir, "config.json");

    public AppPaths(string? dataDir = null)
    {
        DataDir = Path.GetFullPath(string.IsNullOrWhiteSpace(dataDir) ? DefaultDataDir() : dataDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogDir);
        Directory.CreateDirectory(CertDir);
    }

    public static string DefaultDataDir()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = Path.Combine(AppContext.BaseDirectory, "data");
        return Path.Combine(root, "IpadDisplay");
    }
}
