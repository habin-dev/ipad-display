using System.Runtime.InteropServices;
using IpadDisplay.Core.Input;

namespace IpadDisplay.Host;

/// <summary>
/// Mouse injection with SendInput. The host is per-monitor DPI aware, so desktop and virtual-screen
/// coordinates are physical pixels, matching the DXGI output rectangles used for capture.
/// Note: Windows blocks injection into windows of elevated (administrator) programs unless the host itself
/// runs elevated (UIPI); SendInput then reports success for nothing, or fails, depending on the target.
/// </summary>
internal sealed class WindowsInputInjector : IInputInjector
{
    private const int INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public MOUSEINPUT mi; // largest member of the native union; IntPtr alignment puts it at offset 8 on x64
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private static readonly int InputSize = Marshal.SizeOf<INPUT>(); // 40 on x64, 28 on x86 (== native sizeof(INPUT))

    public void MoveTo(int x, int y)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        // Absolute coordinates are 0..65535 across the whole virtual desktop.
        int nx = (int)Math.Round((x - vx) * 65535.0 / (vw - 1));
        int ny = (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
        Send(new MOUSEINPUT { dx = nx, dy = ny, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK });
    }

    public void Button(MouseButton button, bool down)
    {
        uint flags = button switch
        {
            MouseButton.Right => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            MouseButton.Middle => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
        };
        Send(new MOUSEINPUT { dwFlags = flags });
    }

    public void Wheel(int dy, int dx)
    {
        if (dy != 0) Send(new MOUSEINPUT { mouseData = unchecked((uint)dy), dwFlags = MOUSEEVENTF_WHEEL });
        if (dx != 0) Send(new MOUSEINPUT { mouseData = unchecked((uint)dx), dwFlags = MOUSEEVENTF_HWHEEL });
    }

    private static void Send(MOUSEINPUT mi)
    {
        var inputs = new[] { new INPUT { type = INPUT_MOUSE, mi = mi } };
        if (SendInput(1, inputs, InputSize) != 1)
            throw new InvalidOperationException($"SendInput failed (error {Marshal.GetLastWin32Error()}); an elevated window may be in front");
    }
}
