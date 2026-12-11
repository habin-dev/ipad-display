using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace DualPad.Host;

/// <summary>
/// "Start with Windows": a per-user Run entry (no admin rights). Re-applied on every start so it follows the
/// exe if it was moved, and removed when the option is turned off.
/// </summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DualPad";
    private const string LegacyValueName = "IpadDisplay"; // 0.1.x

    public static void Apply(bool enabled, string? dataDirArg, ILogger log)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            var current = key.GetValue(ValueName) as string;
            if (!enabled)
            {
                if (current != null)
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                    log.LogInformation("Start with Windows: removed");
                }
                return;
            }
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            var command = $"\"{exe}\" --autostart" + (dataDirArg != null ? $" --data \"{dataDirArg}\"" : "");
            if (current != command)
            {
                key.SetValue(ValueName, command);
                log.LogInformation("Start with Windows: registered {Command}", command);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning("Could not update the Windows start-up entry: {Message}", ex.Message);
        }
    }
}
