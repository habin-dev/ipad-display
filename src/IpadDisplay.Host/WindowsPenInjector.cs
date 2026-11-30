using System.Buffers.Binary;
using System.Runtime.InteropServices;
using IpadDisplay.Core.Input;

namespace IpadDisplay.Host;

/// <summary>
/// Real pen input via a synthetic pointer device (Windows 10 1809+): pressure, tilt, rotation and hover reach
/// Windows Ink apps exactly like a hardware pen. Any failure is thrown to PenRouter, which then switches the
/// pencil to mouse emulation.
///
/// POINTER_TYPE_INFO is written into a byte buffer at fixed x64 offsets:
///   0   POINTER_INPUT_TYPE type (PT_PEN = 3), 4 bytes padding, then the union at 8:
///   8   POINTER_PEN_INFO.pointerInfo (POINTER_INFO, 96 bytes):
///         +0 pointerType  +4 pointerId  +8 frameId  +12 pointerFlags  +16 sourceDevice  +24 hwndTarget
///         +32 ptPixelLocation  +40 ptHimetricLocation  +48 ptPixelLocationRaw  +56 ptHimetricLocationRaw
///         +64 dwTime  +68 historyCount  +72 InputData  +76 dwKeyStates  +80 PerformanceCount  +88 ButtonChangeType
///   104 penFlags  108 penMask  112 pressure  116 rotation  120 tiltX  124 tiltY
///   total 152 bytes (the union's largest member, POINTER_TOUCH_INFO, is 144 bytes).
/// </summary>
internal sealed class WindowsPenInjector : IPenInjector, IDisposable
{
    private const int PT_PEN = 3;
    private const int POINTER_FEEDBACK_DEFAULT = 1;
    private const uint POINTER_FLAG_INRANGE = 0x2, POINTER_FLAG_INCONTACT = 0x4, POINTER_FLAG_PRIMARY = 0x2000;
    private const uint POINTER_FLAG_DOWN = 0x10000, POINTER_FLAG_UPDATE = 0x20000, POINTER_FLAG_UP = 0x40000;
    private const uint PEN_MASK_PRESSURE = 0x1, PEN_MASK_ROTATION = 0x2, PEN_MASK_TILT_X = 0x4, PEN_MASK_TILT_Y = 0x8;
    private const int Size = 152, Union = 8;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateSyntheticPointerDevice(int pointerType, uint maxCount, int mode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectSyntheticPointerInput(IntPtr device, byte[] pointerInfo, uint count);

    [DllImport("user32.dll")]
    private static extern void DestroySyntheticPointerDevice(IntPtr device);

    private readonly byte[] _buf = new byte[Size];
    private IntPtr _device;

    public void Inject(PenPhase phase, PenSample s)
    {
        if (IntPtr.Size != 8) throw new PlatformNotSupportedException("pen injection layout is x64-only");
        if (_device == IntPtr.Zero)
        {
            _device = CreateSyntheticPointerDevice(PT_PEN, 1, POINTER_FEEDBACK_DEFAULT);
            if (_device == IntPtr.Zero)
                throw new InvalidOperationException($"CreateSyntheticPointerDevice failed (error {Marshal.GetLastWin32Error()}); needs Windows 10 1809+");
        }

        uint flags = phase switch
        {
            PenPhase.Hover => POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE,
            PenPhase.Down => POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN,
            PenPhase.Move => POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE,
            PenPhase.Up => POINTER_FLAG_INRANGE | POINTER_FLAG_UP,
            _ => POINTER_FLAG_UPDATE, // Leave: out of range
        } | POINTER_FLAG_PRIMARY;

        var b = _buf.AsSpan();
        b.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(b[0..], PT_PEN);
        BinaryPrimitives.WriteInt32LittleEndian(b[(Union + 0)..], PT_PEN);   // pointerInfo.pointerType
        BinaryPrimitives.WriteUInt32LittleEndian(b[(Union + 4)..], 0);       // pointerId
        BinaryPrimitives.WriteUInt32LittleEndian(b[(Union + 12)..], flags);  // pointerFlags
        BinaryPrimitives.WriteInt32LittleEndian(b[(Union + 32)..], s.X);     // ptPixelLocation
        BinaryPrimitives.WriteInt32LittleEndian(b[(Union + 36)..], s.Y);
        BinaryPrimitives.WriteInt32LittleEndian(b[(Union + 48)..], s.X);     // ptPixelLocationRaw
        BinaryPrimitives.WriteInt32LittleEndian(b[(Union + 52)..], s.Y);
        bool contact = phase is PenPhase.Down or PenPhase.Move;
        BinaryPrimitives.WriteUInt32LittleEndian(b[(Union + 100)..], PEN_MASK_PRESSURE | PEN_MASK_ROTATION | PEN_MASK_TILT_X | PEN_MASK_TILT_Y);
        BinaryPrimitives.WriteUInt32LittleEndian(b[(Union + 104)..], (uint)(contact ? Math.Clamp(s.Pressure, 1, 1024) : 0));
        BinaryPrimitives.WriteUInt32LittleEndian(b[(Union + 108)..], (uint)Math.Clamp(s.Rotation, 0, 359));
        BinaryPrimitives.WriteInt32LittleEndian(b[(Union + 112)..], Math.Clamp(s.TiltX, -90, 90));
        BinaryPrimitives.WriteInt32LittleEndian(b[(Union + 116)..], Math.Clamp(s.TiltY, -90, 90));

        if (!InjectSyntheticPointerInput(_device, _buf, 1))
            throw new InvalidOperationException($"InjectSyntheticPointerInput({phase}) failed (error {Marshal.GetLastWin32Error()})");
    }

    public void Dispose()
    {
        if (_device != IntPtr.Zero) DestroySyntheticPointerDevice(_device);
        _device = IntPtr.Zero;
    }
}
