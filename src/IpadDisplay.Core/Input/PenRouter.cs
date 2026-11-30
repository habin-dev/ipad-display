using System.Text.Json;
using IpadDisplay.Core.Config;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Input;

public enum PenPhase
{
    Hover,
    Down,
    Move,
    Up,
    Leave,
}

/// <summary>One pen sample in desktop pixels. Pressure 0..1024, tilt -90..90 degrees, rotation 0..359.</summary>
public readonly record struct PenSample(int X, int Y, int Pressure, int TiltX, int TiltY, int Rotation);

/// <summary>Real pen input (Windows Ink: InjectSyntheticPointerInput with PT_PEN).</summary>
public interface IPenInjector
{
    void Inject(PenPhase phase, PenSample sample);
}

/// <summary>
/// P3: Apple Pencil -> Windows pen with pressure, tilt and hover. Falls back to mouse input when pen injection
/// is unavailable or fails (older Windows, PenMode = "mouse").
///
/// Wire format (positions normalised to the video frame, several samples per message from coalesced events):
///   {"t":"pen","e":"hover"|"down"|"move"|"up"|"leave","pts":[[x,y,pressure0to1,tiltX,tiltY,twist],...]}
/// </summary>
public sealed class PenRouter
{
    private readonly HostOptions _options;
    private readonly IPenInjector? _pen;
    private readonly IInputInjector? _mouse;
    private readonly Func<ScreenRect?> _target;
    private readonly ILogger _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, ClientPen> _clients = new();
    private bool _penBroken;
    private long _samples;
    private DateTime _lastWarn;

    private sealed class ClientPen
    {
        public bool InContact;
        public bool InRange;
        public bool ViaMouse;
        public PenSample Last;
    }

    public PenRouter(HostOptions options, IPenInjector? pen, IInputInjector? mouse, Func<ScreenRect?> target, ILogger log)
    {
        _options = options;
        _pen = pen;
        _mouse = mouse;
        _target = target;
        _log = log;
    }

    public long SampleCount => Interlocked.Read(ref _samples);

    /// <summary>"pen" (Windows Ink), "mouse" (fallback/forced) or "off".</summary>
    public string Mode => !_options.AllowInput ? "off" : UsePen ? "pen" : _mouse != null ? "mouse" : "off";

    private bool UsePen => _pen != null && !_penBroken && !string.Equals(_options.PenMode, "mouse", StringComparison.OrdinalIgnoreCase);

    public void Handle(string clientId, JsonElement msg)
    {
        if (!_options.AllowInput || (_pen == null && _mouse == null)) return;
        if (_target() is not { Width: > 0, Height: > 0 } rect) return;
        var kind = msg.TryGetProperty("e", out var e) ? e.GetString() : null;
        var samples = ParseSamples(msg, rect);

        lock (_lock)
        {
            if (!_clients.TryGetValue(clientId, out var st)) _clients[clientId] = st = new ClientPen();
            if (samples.Count == 0)
            {
                if (kind is "up" or "leave") samples.Add(st.Last);
                else return;
            }
            try
            {
                switch (kind)
                {
                    case "hover":
                        if (st.InContact) Emit(st, PenPhase.Up, samples[0]);
                        foreach (var s in samples) Emit(st, PenPhase.Hover, s);
                        break;
                    case "down":
                        if (st.InContact) Emit(st, PenPhase.Up, st.Last);
                        Emit(st, PenPhase.Down, samples[0]);
                        foreach (var s in samples.Skip(1)) Emit(st, PenPhase.Move, s);
                        break;
                    case "move":
                        foreach (var s in samples) Emit(st, st.InContact ? PenPhase.Move : PenPhase.Down, s);
                        break;
                    case "up":
                        if (st.InContact) Emit(st, PenPhase.Up, samples[^1]);
                        break;
                    case "leave":
                        if (st.InContact) Emit(st, PenPhase.Up, samples[^1]);
                        if (st.InRange) Emit(st, PenPhase.Leave, samples[^1]);
                        break;
                    default:
                        return;
                }
            }
            catch (Exception ex)
            {
                Warn("Pen input failed: " + ex.Message);
            }
        }
    }

    private void Emit(ClientPen st, PenPhase phase, PenSample s)
    {
        if (UsePen && !st.ViaMouse)
        {
            try
            {
                _pen!.Inject(phase, s);
            }
            catch (Exception ex)
            {
                // Windows Ink injection not possible here: switch to mouse emulation for good (logged once).
                _penBroken = true;
                _log.LogWarning("Pen injection failed ({Message}); using mouse emulation for the Apple Pencil from now on", ex.Message);
                st.InContact = st.InRange = false;
                if (phase is PenPhase.Up or PenPhase.Leave) return;
                EmitMouse(st, phase == PenPhase.Move ? PenPhase.Down : phase, s);
                return;
            }
        }
        else
        {
            EmitMouse(st, phase, s);
        }
        st.Last = s;
        st.InContact = phase is PenPhase.Down or PenPhase.Move;
        st.InRange = phase != PenPhase.Leave;
        Interlocked.Increment(ref _samples);
    }

    private void EmitMouse(ClientPen st, PenPhase phase, PenSample s)
    {
        if (_mouse == null) return;
        st.ViaMouse = !UsePen;
        switch (phase)
        {
            case PenPhase.Hover:
            case PenPhase.Move:
                _mouse.MoveTo(s.X, s.Y);
                break;
            case PenPhase.Down:
                _mouse.MoveTo(s.X, s.Y);
                _mouse.Button(MouseButton.Left, true);
                break;
            case PenPhase.Up:
                _mouse.MoveTo(s.X, s.Y);
                _mouse.Button(MouseButton.Left, false);
                break;
        }
        st.Last = s;
        st.InContact = phase is PenPhase.Down or PenPhase.Move;
        st.InRange = phase != PenPhase.Leave;
    }

    /// <summary>Lift the pen / release the button if the client disconnects mid-stroke.</summary>
    public void ReleaseAll(string clientId, string reason)
    {
        lock (_lock)
        {
            if (!_clients.Remove(clientId, out var st)) return;
            try
            {
                if (st.InContact) Emit(st, PenPhase.Up, st.Last);
                if (st.InRange) Emit(st, PenPhase.Leave, st.Last);
            }
            catch { }
            if (st.InContact) _log.LogInformation("Lifted pen of {Client} ({Reason})", clientId, reason);
        }
    }

    internal static List<PenSample> ParseSamples(JsonElement msg, ScreenRect r)
    {
        var list = new List<PenSample>();
        if (!msg.TryGetProperty("pts", out var pts) || pts.ValueKind != JsonValueKind.Array) return list;
        foreach (var p in pts.EnumerateArray().Take(64))
        {
            if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() < 2) continue;
            double Get(int i) => i < p.GetArrayLength() && p[i].TryGetDouble(out var d) && !double.IsNaN(d) ? d : 0;
            double nx = Math.Clamp(Get(0), 0, 1), ny = Math.Clamp(Get(1), 0, 1);
            int x = r.X + (int)Math.Min(r.Width - 1, Math.Floor(nx * r.Width + 0.01));
            int y = r.Y + (int)Math.Min(r.Height - 1, Math.Floor(ny * r.Height + 0.01));
            int pressure = (int)Math.Round(Math.Clamp(Get(2), 0, 1) * 1024);
            int tx = (int)Math.Round(Math.Clamp(Get(3), -90, 90));
            int ty = (int)Math.Round(Math.Clamp(Get(4), -90, 90));
            int rot = ((int)Math.Round(Get(5)) % 360 + 360) % 360;
            list.Add(new PenSample(x, y, pressure, tx, ty, rot));
        }
        return list;
    }

    private void Warn(string message)
    {
        if (DateTime.UtcNow - _lastWarn < TimeSpan.FromSeconds(30)) return;
        _lastWarn = DateTime.UtcNow;
        _log.LogWarning("{Message}", message);
    }
}
