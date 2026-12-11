namespace DualPad.Core.Config;

/// <summary>Locations of everything the host writes. Default: %LOCALAPPDATA%\DualPad.</summary>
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
        var dir = Path.Combine(root, "DualPad");
        MigrateLegacy(Path.Combine(root, LegacyName), dir);
        return dir;
    }

    /// <summary>Folder name used before the project was renamed to DualPad (0.1.x: "iPad Display").</summary>
    public const string LegacyName = "IpadDisplay";

    /// <summary>
    /// Moves the 0.1.x data folder (settings, certificate authority, allowed iPads) to the new name once, so an
    /// update keeps working iPads. Leaves everything where it is if the new folder already exists or the move fails.
    /// </summary>
    public static bool MigrateLegacy(string legacyDir, string dir)
    {
        try
        {
            if (Directory.Exists(dir) || !Directory.Exists(legacyDir)) return false;
            Directory.Move(legacyDir, dir);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
