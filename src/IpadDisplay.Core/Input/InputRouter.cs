using System.Text.Json;
using IpadDisplay.Core.Capture;
using IpadDisplay.Core.Config;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Input;

public enum MouseButton
{
    Left = 0,
    Right = 1,
    Middle = 2,
}

/// <summary>Injects mouse input into the desktop (SendInput on Windows). Coordinates are desktop pixels.</summary>
public interface IInputInjector
{
    void MoveTo(int x, int y);
    void Button(MouseButton button, bool down);
    /// <summary>Wheel deltas in WHEEL_DELTA units (120 = one notch); positive dy scrolls up, positive dx scrolls right.</summary>
    void Wheel(int dy, int dx);
}

/// <summary>Desktop rectangle of the captured monitor, in the injector's coordinate space.</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height);

/// <summary>
/// P2: turns the iPad's input messages into desktop mouse input on the captured monitor.
///
/// Gestures (tap = click, drag, long press = right click, two-finger scroll) are recognised on the iPad;
/// the wire carries only primitives, with positions normalised to the video frame (0..1):
///   {"t":"in","e":"move","x":..,"y":..}
///   {"t":"in","e":"down"|"up","b":0|1|2,"x":..,"y":..}
///   {"t":"in","e":"wheel","x":..,"y":..,"dx":..,"dy":..}     (WHEEL_DELTA units)
/// Buttons a client leaves pressed (disconnect mid-drag, lost "up") are released automatically.
/// </summary>
public sealed class InputRouter
{
    private static readonly TimeSpan StuckButtonTimeout = TimeSpan.FromSeconds(20);

    private readonly HostOptions _options;
    private readonly IInputInjector? _injector;
    private readonly Func<ScreenRect?> _target;
    private readonly ILogger _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, Dictionary<MouseButton, DateTime>> _held = new();
    private long _events;
    private DateTime _lastWarn;

    public InputRouter(HostOptions options, IInputInjector? injector, Func<ScreenRect?> target, ILogger log)
    {
        _options = options;
        _injector = injector;
        _target = target;
        _log = log;
    }

    public bool Available => _injector != null;
    public long EventCount => Interlocked.Read(ref _events);

    public void Handle(string clientId, JsonElement msg)
    {
        if (_injector == null) return;
        if (!_options.AllowInput)
        {
            WarnOnce("Input from the iPad ignored: AllowInput is off");
            return;
        }
        var kind = msg.TryGetProperty("e", out var e) ? e.GetString() : null;
        var rect = _target();
        if (rect is not { Width: > 0, Height: > 0 } r)
        {
            WarnOnce("Input ignored: capture target rectangle unknown");
            return;
        }

        lock (_lock)
        {
            try
            {
                if (TryPoint(msg, r, out var x, out var y)) _injector.MoveTo(x, y);
                switch (kind)
                {
                    case "move":
                        break;
                    case "down":
                    {
                        var b = ButtonOf(msg);
                        var held = HeldFor(clientId);
                        if (held.ContainsKey(b)) _injector.Button(b, false); // missed "up": release first
                        _injector.Button(b, true);
                        held[b] = DateTime.UtcNow;
                        break;
                    }
                    case "up":
                    {
                        var b = ButtonOf(msg);
                        _injector.Button(b, false);
                        HeldFor(clientId).Remove(b);
                        break;
                    }
                    case "wheel":
                    {
                        int dy = Clamp(msg, "dy"), dx = Clamp(msg, "dx");
                        if (dy != 0 || dx != 0) _injector.Wheel(dy, dx);
                        break;
                    }
                    default:
                        return;
                }
                Interlocked.Increment(ref _events);
            }
            catch (Exception ex)
            {
                WarnOnce("Input injection failed: " + ex.Message);
            }
        }
    }

    /// <summary>Releases everything a client still holds (disconnect, or a lost "up" after a long time).</summary>
    public void ReleaseAll(string clientId, string reason)
    {
        if (_injector == null) return;
        lock (_lock)
        {
            if (!_held.Remove(clientId, out var held) || held.Count == 0) return;
            foreach (var b in held.Keys)
            {
                try { _injector.Button(b, false); } catch { }
            }
            _log.LogInformation("Released {Buttons} held by {Client} ({Reason})", string.Join(",", held.Keys), clientId, reason);
        }
    }

    /// <summary>Called periodically: releases buttons held far longer than any real drag.</summary>
    public void ReleaseStuck()
    {
        if (_injector == null) return;
        List<string> stale;
        lock (_lock)
        {
            stale = _held.Where(kv => kv.Value.Values.Any(t => DateTime.UtcNow - t > StuckButtonTimeout)).Select(kv => kv.Key).ToList();
        }
        foreach (var c in stale) ReleaseAll(c, $"button held > {StuckButtonTimeout.TotalSeconds:0} s");
    }

    private Dictionary<MouseButton, DateTime> HeldFor(string clientId)
    {
        if (!_held.TryGetValue(clientId, out var h)) _held[clientId] = h = new Dictionary<MouseButton, DateTime>();
        return h;
    }

    /// <summary>Normalised (0..1) frame position -> desktop pixel on the captured monitor (clamped inside it).</summary>
    internal static bool TryPoint(JsonElement msg, ScreenRect r, out int x, out int y)
    {
        x = y = 0;
        if (!msg.TryGetProperty("x", out var xe) || !msg.TryGetProperty("y", out var ye)) return false;
        if (!xe.TryGetDouble(out var nx) || !ye.TryGetDouble(out var ny) || double.IsNaN(nx) || double.IsNaN(ny)) return false;
        nx = Math.Clamp(nx, 0, 1);
        ny = Math.Clamp(ny, 0, 1);
        // +0.01 px: the decimal rounding on the wire must not push an exact pixel position to the one before it.
        x = r.X + (int)Math.Min(r.Width - 1, Math.Floor(nx * r.Width + 0.01));
        y = r.Y + (int)Math.Min(r.Height - 1, Math.Floor(ny * r.Height + 0.01));
        return true;
    }

    private static MouseButton ButtonOf(JsonElement msg) =>
        msg.TryGetProperty("b", out var b) && b.TryGetInt32(out var i) && i is >= 0 and <= 2 ? (MouseButton)i : MouseButton.Left;

    private static int Clamp(JsonElement msg, string name) =>
        msg.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) && !double.IsNaN(d) ? (int)Math.Clamp(Math.Round(d), -12000, 12000) : 0;

    private void WarnOnce(string message)
    {
        if (DateTime.UtcNow - _lastWarn < TimeSpan.FromSeconds(30)) return;
        _lastWarn = DateTime.UtcNow;
        _log.LogWarning("{Message}", message);
    }
}
