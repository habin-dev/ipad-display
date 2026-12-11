using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using DualPad.Core.Capture;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DualPad.Host;

/// <summary>
/// Installs, updates, restarts and removes the bundled open-source Virtual Display Driver (MttVDD, MIT).
/// It is a root-enumerated device, so installing means what devcon/"Add legacy hardware" do: create a
/// Root\MttVDD device node and install the INF on it. Every method here needs administrator rights; the
/// installer runs them through "DualPad.exe --install-driver" and friends.
/// </summary>
internal static class VirtualDisplayDriver
{
    public const string HardwareId = @"Root\MttVDD";
    private const string OurKey = @"SOFTWARE\DualPad";
    private const string LegacyKey = @"SOFTWARE\IpadDisplay";          // 0.1.x ("iPad Display")
    private const string Marker = "created-by-dualpad.txt";
    private const string LegacyMarker = "created-by-ipad-display.txt"; // 0.1.x
    private const string VddKey = @"SOFTWARE\MikeTheTech\VirtualDisplayDriver";
    private static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

    /// <summary>Folder holding vdd_settings.xml (the driver's registry setting, else C:\VirtualDisplayDriver).</summary>
    public static string SettingsDirectory()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(VddKey);
            if (k?.GetValue("VDDPATH") is string p && !string.IsNullOrWhiteSpace(p)) return p.Trim();
        }
        catch { }
        return VddSettings.DefaultDirectory;
    }

    public static string SettingsFile() => Path.Combine(SettingsDirectory(), VddSettings.FileName);

    /// <summary>True when our installer installed the driver (this version, or 0.1.x under the old name).</summary>
    private static bool InstalledByUs()
    {
        foreach (var key in new[] { OurKey, LegacyKey })
        {
            using var k = Registry.LocalMachine.OpenSubKey(key);
            if (k?.GetValue("DriverInstalledByUs") is int v && v == 1) return true;
        }
        return false;
    }

    /// <summary>Driver state and settings for the diagnostics zip (works without administrator rights).</summary>
    public static string Describe()
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            var devices = FindDevices().Count;
            var ours = InstalledByUs();
            sb.AppendLine($"devices: {devices}{(ours ? " (installed by DualPad)" : "")}");
        }
        catch (Exception ex) { sb.AppendLine("devices: ? " + ex.Message); }
        var file = SettingsFile();
        sb.AppendLine("settings: " + file);
        try { sb.AppendLine("modes: " + (File.Exists(file) ? VddSettings.Summary(File.ReadAllText(file)) : "(no file)")); }
        catch (Exception ex) { sb.AppendLine("modes: ? " + ex.Message); }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Settings file and the newest driver logs (the driver writes them next to its settings when logging is on).</summary>
    public static IEnumerable<(string Name, string Path)> DiagnosticFiles()
    {
        var dir = SettingsDirectory();
        yield return ("vdd/" + VddSettings.FileName, Path.Combine(dir, VddSettings.FileName));
        List<FileInfo> recent;
        try
        {
            recent = Directory.Exists(dir)
                ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)
                    .Where(f => f.Extension is ".log" or ".txt" && f.Name != Marker && f.Name != LegacyMarker)
                    .OrderByDescending(f => f.LastWriteTime).Take(3).ToList()
                : new List<FileInfo>();
        }
        catch { recent = new List<FileInfo>(); }
        foreach (var f in recent) yield return ("vdd/logs/" + f.Name, f.FullName);
        var ours = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DualPad", "driver.log");
        yield return ("vdd/driver-install.log", ours);
    }

    /// <summary>Every display adapter Windows knows (also GPUs without a monitor, e.g. the NVIDIA chip of a laptop).</summary>
    public static string GraphicsAdapters()
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{" + DisplayClass + "}");
            foreach (var name in cls?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                if (name.Length != 4 || !name.All(char.IsDigit)) continue;
                try
                {
                    using var k = cls!.OpenSubKey(name);
                    if (k == null) continue;
                    sb.AppendLine($"{k.GetValue("DriverDesc")} | driver {k.GetValue("DriverVersion")} ({k.GetValue("DriverDate")}) | {k.GetValue("MatchingDeviceId")}");
                }
                catch { }
            }
        }
        catch (Exception ex) { sb.AppendLine("? " + ex.Message); }
        return sb.Length == 0 ? "-" : sb.ToString().TrimEnd();
    }

    /// <summary>True when a Root\MttVDD device exists (installed by us or by the user).</summary>
    public static bool IsInstalled() => FindDevices().Count > 0;

    /// <summary>
    /// Makes sure vdd_settings.xml lists the given modes (copying the package's file or a minimal one first).
    /// Returns what was added.
    /// </summary>
    public static List<string> EnsureSettings(string? packageDir, IEnumerable<(int Width, int Height)> modes, TextWriter log)
    {
        var dir = SettingsDirectory();
        var file = Path.Combine(dir, VddSettings.FileName);
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, Marker),
                "Created by the DualPad installer; removed again when DualPad is uninstalled.\r\n");
        }
        if (!File.Exists(file))
        {
            var shipped = packageDir != null ? Path.Combine(packageDir, VddSettings.FileName) : null;
            if (shipped != null && File.Exists(shipped)) File.Copy(shipped, file);
            else File.WriteAllText(file, VddSettings.MinimalTemplate);
            log.WriteLine($"settings: created {file}");
        }
        var xml = File.ReadAllText(file);
        var updated = VddSettings.Ensure(xml, modes, VddSettings.RefreshRates, out var added);
        if (updated != null)
        {
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, updated);
            File.Copy(file, file + ".bak", overwrite: true);
            File.Move(tmp, file, overwrite: true);
            log.WriteLine($"settings: added {string.Join(", ", added)}");
        }
        else log.WriteLine("settings: all modes already present");
        return added;
    }

    /// <summary>
    /// Installs (or updates) the driver from the INF in <paramref name="packageDir"/> and creates the device
    /// node if there is none. Returns true when Windows asks for a reboot.
    /// </summary>
    public static bool Install(string packageDir, TextWriter log)
    {
        var inf = Path.Combine(packageDir, "MttVDD.inf");
        if (!File.Exists(inf)) throw new FileNotFoundException("driver package not found", inf);

        // The package is Authenticode-signed (SignPath Foundation), not by Microsoft, so Windows would ask
        // "Would you like to install this device software?" and a silent install would hang. Trust exactly
        // that signer for the duration of the install, then take the trust away again.
        using var trust = TemporaryPublisherTrust.For(Path.Combine(packageDir, "MttVDD.cat"), log);

        var existing = FindDevices();
        bool created = false;
        if (existing.Count == 0)
        {
            CreateDeviceNode();
            created = true;
            log.WriteLine($"device: created {HardwareId}");
        }
        else log.WriteLine($"device: {HardwareId} already present ({existing.Count})");

        bool reboot;
        if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, HardwareId, inf, 0, out reboot))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorNoMoreItems) log.WriteLine("driver: installed version is already current");
            else
            {
                if (created) RemoveDevices(log); // do not leave a driverless device behind
                throw new Win32Exception(err, $"UpdateDriverForPlugAndPlayDevices failed (0x{err:X})");
            }
        }
        else log.WriteLine("driver: installed " + inf);

        if (created)
        {
            using var k = Registry.LocalMachine.CreateSubKey(OurKey);
            k.SetValue("DriverInstalledByUs", 1, RegistryValueKind.DWord);
        }
        return reboot;
    }

    /// <summary>Restarts the device so it re-reads vdd_settings.xml (new resolutions).</summary>
    public static void Restart(TextWriter log)
    {
        var set = SetupDiGetClassDevs(DisplayClass, null, IntPtr.Zero, DigcfPresent);
        if (set == InvalidHandle) throw new Win32Exception();
        try
        {
            int n = 0;
            foreach (var data in Enumerate(set))
            {
                if (!Matches(set, data)) continue;
                var d = data;
                var p = new SP_PROPCHANGE_PARAMS
                {
                    Header = new SP_CLASSINSTALL_HEADER { cbSize = (uint)Marshal.SizeOf<SP_CLASSINSTALL_HEADER>(), InstallFunction = DifPropertyChange },
                    StateChange = DicsPropChange,
                    Scope = DicsFlagGlobal,
                };
                if (!SetupDiSetClassInstallParams(set, ref d, ref p, Marshal.SizeOf<SP_PROPCHANGE_PARAMS>()) ||
                    !SetupDiCallClassInstaller(DifPropertyChange, set, ref d))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "restarting the virtual display failed");
                n++;
            }
            log.WriteLine(n > 0 ? $"device: restarted {n}" : "device: none running");
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    /// <summary>
    /// Removes the device and its driver package, but only when our installer created it (a driver the
    /// user installed themselves stays). Also removes the settings folder if we created it.
    /// </summary>
    public static void Uninstall(TextWriter log, bool force = false)
    {
        var ours = InstalledByUs();
        if (!ours && !force)
        {
            log.WriteLine("driver: not installed by DualPad, left alone");
            return;
        }
        var infs = RemoveDevices(log);
        foreach (var inf in infs)
        {
            if (SetupUninstallOEMInf(inf, SuoiForceDelete, IntPtr.Zero)) log.WriteLine("driver: removed package " + inf);
            else log.WriteLine($"driver: could not remove package {inf} (0x{Marshal.GetLastWin32Error():X})");
        }
        foreach (var key in new[] { OurKey, LegacyKey })
            try { Registry.LocalMachine.DeleteSubKeyTree(key, throwOnMissingSubKey: false); } catch { }

        var dir = SettingsDirectory();
        if (File.Exists(Path.Combine(dir, Marker)) || File.Exists(Path.Combine(dir, LegacyMarker)))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
                log.WriteLine("settings: removed " + dir);
            }
            catch (Exception ex) { log.WriteLine($"settings: could not remove {dir}: {ex.Message}"); }
        }
    }

    // ---------------------------------------------------------------------------------------------------

    private static List<string> FindDevices()
    {
        var found = new List<string>();
        var set = SetupDiGetClassDevs(DisplayClass, null, IntPtr.Zero, 0); // present and not present
        if (set == InvalidHandle) return found;
        try
        {
            foreach (var data in Enumerate(set))
                if (Matches(set, data)) found.Add(data.DevInst.ToString());
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return found;
    }

    private static void CreateDeviceNode()
    {
        var guid = DisplayClass;
        var set = SetupDiCreateDeviceInfoList(ref guid, IntPtr.Zero);
        if (set == InvalidHandle) throw new Win32Exception();
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiCreateDeviceInfo(set, "Display", ref guid, null, IntPtr.Zero, DicdGenerateId, ref data))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetupDiCreateDeviceInfo failed");
            var ids = System.Text.Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryProperty(set, ref data, SpdrpHardwareId, ids, ids.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "setting the hardware id failed");
            if (!SetupDiCallClassInstaller(DifRegisterDevice, set, ref data))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "registering the device failed");
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    /// <summary>Removes every Root\MttVDD device; returns the driver packages (oemNN.inf) they used.</summary>
    private static List<string> RemoveDevices(TextWriter log)
    {
        var infs = new List<string>();
        var set = SetupDiGetClassDevs(DisplayClass, null, IntPtr.Zero, 0);
        if (set == InvalidHandle) return infs;
        try
        {
            foreach (var data in Enumerate(set))
            {
                if (!Matches(set, data)) continue;
                var d = data;
                var inf = DriverInfName(set, d);
                if (inf != null && !infs.Contains(inf, StringComparer.OrdinalIgnoreCase)) infs.Add(inf);
                if (DiUninstallDevice(IntPtr.Zero, set, ref d, 0, out _)) log.WriteLine("device: removed");
                else log.WriteLine($"device: could not remove (0x{Marshal.GetLastWin32Error():X})");
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return infs;
    }

    private static string? DriverInfName(IntPtr set, SP_DEVINFO_DATA data)
    {
        var h = SetupDiOpenDevRegKey(set, ref data, DicsFlagGlobal, 0, DiregDrv, KeyRead);
        if (h == InvalidHandle) return null;
        using var safe = new SafeRegistryHandle(h, ownsHandle: true);
        using var key = RegistryKey.FromHandle(safe);
        return key.GetValue("InfPath") as string;
    }

    private static IEnumerable<SP_DEVINFO_DATA> Enumerate(IntPtr set)
    {
        for (uint i = 0; ; i++)
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiEnumDeviceInfo(set, i, ref data)) yield break;
            yield return data;
        }
    }

    private static bool Matches(IntPtr set, SP_DEVINFO_DATA data)
    {
        var buf = new byte[2048];
        if (!SetupDiGetDeviceRegistryProperty(set, ref data, SpdrpHardwareId, out _, buf, buf.Length, out var size)) return false;
        var ids = System.Text.Encoding.Unicode.GetString(buf, 0, Math.Max(0, Math.Min(size, buf.Length))).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return ids.Any(id => string.Equals(id, HardwareId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Adds the catalog's signer to LocalMachine\TrustedPublisher until disposed (unless it was already trusted).</summary>
    private sealed class TemporaryPublisherTrust : IDisposable
    {
        private readonly X509Certificate2? _added;
        private readonly TextWriter _log;

        private TemporaryPublisherTrust(X509Certificate2? added, TextWriter log)
        {
            _added = added;
            _log = log;
        }

        public static TemporaryPublisherTrust For(string catalog, TextWriter log)
        {
            try
            {
                var cms = new SignedCms();
                cms.Decode(File.ReadAllBytes(catalog));
                var signer = cms.SignerInfos.Count > 0 ? cms.SignerInfos[0].Certificate : null;
                if (signer == null) return new TemporaryPublisherTrust(null, log);
                using var store = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadWrite);
                if (store.Certificates.Find(X509FindType.FindByThumbprint, signer.Thumbprint, false).Count > 0)
                    return new TemporaryPublisherTrust(null, log);
                store.Add(signer);
                log.WriteLine($"trust: temporarily trusting {signer.GetNameInfo(X509NameType.SimpleName, false)}");
                return new TemporaryPublisherTrust(signer, log);
            }
            catch (Exception ex)
            {
                log.WriteLine("trust: " + ex.Message + " (Windows may ask to confirm the driver publisher)");
                return new TemporaryPublisherTrust(null, log);
            }
        }

        public void Dispose()
        {
            if (_added == null) return;
            try
            {
                using var store = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadWrite);
                store.Remove(_added);
                _log.WriteLine("trust: removed again");
            }
            catch (Exception ex) { _log.WriteLine("trust: could not remove: " + ex.Message); }
        }
    }

    // --- SetupAPI / newdev ------------------------------------------------------------------------------

    private static readonly IntPtr InvalidHandle = new(-1);
    private const int ErrorNoMoreItems = 259;
    private const uint DigcfPresent = 0x2;
    private const uint DicdGenerateId = 0x1;
    private const uint SpdrpHardwareId = 0x1;
    private const uint DifRegisterDevice = 0x19;
    private const uint DifPropertyChange = 0x12;
    private const uint DicsPropChange = 0x3;
    private const uint DicsFlagGlobal = 0x1;
    private const uint DiregDrv = 0x2;
    private const uint KeyRead = 0x20019;
    private const uint SuoiForceDelete = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_CLASSINSTALL_HEADER
    {
        public uint cbSize;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_PROPCHANGE_PARAMS
    {
        public SP_CLASSINSTALL_HEADER Header;
        public uint StateChange;
        public uint Scope;
        public uint HwProfile;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevs(in Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiCreateDeviceInfo(IntPtr set, string deviceName, ref Guid classGuid, string? description,
        IntPtr hwndParent, uint flags, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiSetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property, byte[] buffer, int size);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property,
        out uint regType, byte[] buffer, int size, out int required);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiSetClassInstallParams(IntPtr set, ref SP_DEVINFO_DATA data, ref SP_PROPCHANGE_PARAMS p, int size);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(IntPtr set, ref SP_DEVINFO_DATA data, uint scope, uint hwProfile, uint keyType, uint access);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupUninstallOEMInf(string infFileName, uint flags, IntPtr reserved);

    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr hwndParent, string hardwareId, string fullInfPath, uint flags, out bool rebootRequired);

    [DllImport("newdev.dll", SetLastError = true)]
    private static extern bool DiUninstallDevice(IntPtr hwndParent, IntPtr set, ref SP_DEVINFO_DATA data, uint flags, out bool needReboot);
}
