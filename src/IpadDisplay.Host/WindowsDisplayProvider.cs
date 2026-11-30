using System.Runtime.InteropServices;
using IpadDisplay.Core.Capture;

namespace IpadDisplay.Host;

/// <summary>
/// Enumerates monitors the way ddagrab sees them (DXGI adapter index + output index) and joins them with
/// EnumDisplayDevices names (driver/monitor strings, used to recognise virtual displays) and the current mode.
/// Also lists and switches display modes for the auto-resolution feature.
/// </summary>
internal sealed unsafe class WindowsDisplayProvider : IDisplayProvider
{
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private static Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public int Left, Top, Right, Bottom;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string lpszDeviceName, ref Native.DEVMODE lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    // Applies changes staged with CDS_NORESET (device and mode both null).
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
    private static extern int ApplyDisplaySettings(IntPtr lpszDeviceName, IntPtr lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    private const int DM_POSITION = 0x20;
    private const uint CDS_NORESET = 0x10000000;
    private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1;

    private const int DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000;
    private const uint CDS_UPDATEREGISTRY = 0x1;

    // COM vtable slots (IUnknown 0-2, IDXGIObject 3-6)
    private const int Slot_Release = 2;
    private const int Factory1_EnumAdapters1 = 12;   // IDXGIFactory 7-11, IDXGIFactory1 12-13
    private const int Adapter_EnumOutputs = 7;       // IDXGIAdapter 7-9, IDXGIAdapter1 10
    private const int Adapter1_GetDesc1 = 10;
    private const int Output_GetDesc = 7;

    private static void* Slot(IntPtr obj, int index) => (*(void***)obj)[index];

    private static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(obj, Slot_Release))(obj);
    }

    public IReadOnlyList<DisplayOutput> GetDisplays()
    {
        var drivers = DisplayDeviceNames();
        var list = new List<DisplayOutput>();
        var adBuf = stackalloc byte[Marshal.SizeOf<DXGI_ADAPTER_DESC1>()];
        var odBuf = stackalloc byte[Marshal.SizeOf<DXGI_OUTPUT_DESC>()];
        var iid = IID_IDXGIFactory1;
        Marshal.ThrowExceptionForHR(CreateDXGIFactory1(ref iid, out var factory));
        try
        {
            for (uint a = 0; ; a++)
            {
                IntPtr adapter;
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(factory, Factory1_EnumAdapters1))(factory, a, &adapter);
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    DXGI_ADAPTER_DESC1 ad;
                    Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, void*, int>)Slot(adapter, Adapter1_GetDesc1))(adapter, adBuf));
                    ad = Marshal.PtrToStructure<DXGI_ADAPTER_DESC1>((IntPtr)adBuf);

                    for (uint o = 0; ; o++)
                    {
                        IntPtr output;
                        hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(adapter, Adapter_EnumOutputs))(adapter, o, &output);
                        if (hr == DXGI_ERROR_NOT_FOUND) break;
                        Marshal.ThrowExceptionForHR(hr);
                        try
                        {
                            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, void*, int>)Slot(output, Output_GetDesc))(output, odBuf));
                            var od = Marshal.PtrToStructure<DXGI_OUTPUT_DESC>((IntPtr)odBuf);
                            if (od.AttachedToDesktop == 0) continue;
                            drivers.TryGetValue(od.DeviceName, out var names);
                            var mode = Native.CurrentMode(od.DeviceName);
                            list.Add(new DisplayOutput(
                                od.DeviceName, (int)a, (int)o, ad.Description.Trim(),
                                names.Driver ?? "", names.Monitor ?? "",
                                mode?.W ?? od.Right - od.Left, mode?.H ?? od.Bottom - od.Top, mode?.Hz ?? 0,
                                od.Left, od.Top, od.Left == 0 && od.Top == 0));
                        }
                        finally { Release(output); }
                    }
                }
                finally { Release(adapter); }
            }
        }
        finally { Release(factory); }
        return list;
    }

    /// <summary>\\.\DISPLAYn -> (adapter/driver string, monitor string) from EnumDisplayDevices.</summary>
    private static Dictionary<string, (string? Driver, string? Monitor)> DisplayDeviceNames()
    {
        var map = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        for (uint i = 0; i < 64; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
            var mon = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            string? monitor = EnumDisplayDevices(dd.DeviceName, 0, ref mon, 0) ? mon.DeviceString : null;
            map[dd.DeviceName] = (dd.DeviceString, monitor);
        }
        return map;
    }

    public IReadOnlyList<string> GetDetachedVirtualDevices()
    {
        var list = new List<string>();
        for (uint i = 0; i < 64; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
            if ((dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0) continue;
            var mon = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            string? monitor = EnumDisplayDevices(dd.DeviceName, 0, ref mon, 0) ? mon.DeviceString : null;
            if (DisplayOutput.LooksVirtual(dd.DeviceString, monitor)) list.Add(dd.DeviceName);
        }
        return list;
    }

    public bool TryAttach(string deviceName, DisplayMode mode, int x, int y, out string error)
    {
        var dm = new Native.DEVMODE { dmSize = (short)Marshal.SizeOf<Native.DEVMODE>() };
        dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        dm.dmPositionX = x;
        dm.dmPositionY = y;
        dm.dmPelsWidth = mode.Width;
        dm.dmPelsHeight = mode.Height;
        dm.dmDisplayFrequency = mode.RefreshHz;
        return Stage(deviceName, ref dm, out error);
    }

    public bool TryDetach(string deviceName, out string error)
    {
        // Width/height 0 at the origin detaches the monitor from the desktop (it stays installed).
        var dm = new Native.DEVMODE { dmSize = (short)Marshal.SizeOf<Native.DEVMODE>() };
        dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;
        return Stage(deviceName, ref dm, out error);
    }

    private static bool Stage(string deviceName, ref Native.DEVMODE dm, out string error)
    {
        int r = ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
        if (r == 0) r = ApplyDisplaySettings(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        error = r == 0 ? "" : DispChange(r);
        return r == 0;
    }

    private static string DispChange(int r) => r switch
    {
        1 => "restart required (DISP_CHANGE_RESTART)",
        -1 => "DISP_CHANGE_FAILED",
        -2 => "mode not supported (DISP_CHANGE_BADMODE)",
        -3 => "registry write failed (DISP_CHANGE_NOTUPDATED)",
        -4 => "bad flags",
        -5 => "bad parameters",
        -6 => "bad dual view",
        _ => $"ChangeDisplaySettingsEx returned {r}",
    };

    public IReadOnlyList<DisplayMode> GetModes(string deviceName)
    {
        var modes = new HashSet<DisplayMode>();
        for (int i = 0; i < 4096; i++)
        {
            var dm = new Native.DEVMODE { dmSize = (short)Marshal.SizeOf<Native.DEVMODE>() };
            if (!Native.EnumDisplaySettings(deviceName, i, ref dm)) break;
            if (dm.dmBitsPerPel >= 24) modes.Add(new DisplayMode(dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency));
        }
        return modes.OrderByDescending(m => m.Width * m.Height).ThenByDescending(m => m.RefreshHz).ToList();
    }

    public bool TrySetMode(string deviceName, DisplayMode mode, out string error)
    {
        var dm = new Native.DEVMODE { dmSize = (short)Marshal.SizeOf<Native.DEVMODE>() };
        if (!Native.EnumDisplaySettings(deviceName, Native.ENUM_CURRENT_SETTINGS, ref dm))
        {
            error = "EnumDisplaySettings failed";
            return false;
        }
        dm.dmPelsWidth = mode.Width;
        dm.dmPelsHeight = mode.Height;
        dm.dmDisplayFrequency = mode.RefreshHz;
        dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        int r = ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        error = r switch
        {
            0 => "",
            1 => "restart required (DISP_CHANGE_RESTART)",
            -1 => "DISP_CHANGE_FAILED",
            -2 => "mode not supported (DISP_CHANGE_BADMODE)",
            -3 => "registry write failed (DISP_CHANGE_NOTUPDATED)",
            -4 => "bad flags",
            -5 => "bad parameters",
            _ => $"ChangeDisplaySettingsEx returned {r}",
        };
        return r == 0;
    }
}
