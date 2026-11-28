using IpadDisplay.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace IpadDisplay.Host;

/// <summary>
/// Restarts capture when the monitor layout/resolution/refresh rate changes, after unlocking the session and
/// after resume from sleep. Uses system events plus a 2 s polling fallback (events are not always delivered,
/// e.g. when a virtual display driver changes modes).
/// </summary>
internal sealed class DisplayWatcher : IDisposable
{
    private readonly HostRuntime _rt;
    private readonly ILogger _log;
    private readonly System.Windows.Forms.Timer _poll;
    private readonly System.Windows.Forms.Timer _debounce;
    private string _signature;
    private string _pendingReason = "";
    private long _selfChangeTicks; // UTC ticks of our own last mode switch (auto-resolution)

    public DisplayWatcher(HostRuntime rt)
    {
        _rt = rt;
        _log = rt.Loggers.CreateLogger("DisplayWatcher");
        _signature = Signature();
        _log.LogInformation("Displays: {Sig}", _signature);

        _debounce = new System.Windows.Forms.Timer { Interval = 1500 };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            var sig = Signature();
            _log.LogInformation("Display change ({Reason}): {Old} -> {New}", _pendingReason, _signature, sig);
            _signature = sig;
            // Our own auto-resolution switch: the capture already (re)started on the new mode (ddagrab fails with
            // "Output parameters changed" and restarts, or it had not started yet). Restarting again would only
            // cause a second hiccup.
            var self = new DateTime(Interlocked.Read(ref _selfChangeTicks), DateTimeKind.Utc);
            if (DateTime.UtcNow - self < TimeSpan.FromSeconds(15) && _rt.Supervisor.LastStartAtUtc > self)
            {
                _log.LogInformation("Display change was our own resolution switch and capture already restarted on it; no extra restart");
                return;
            }
            _rt.Supervisor.RequestRestart("display configuration changed");
        };

        _poll = new System.Windows.Forms.Timer { Interval = 2000 };
        _poll.Tick += (_, _) =>
        {
            var sig = Signature();
            if (sig != _signature && !_debounce.Enabled) Schedule("poll");
        };
        _poll.Start();

        _rt.Displays.ModeChanged += _ => Interlocked.Exchange(ref _selfChangeTicks, DateTime.UtcNow.Ticks);
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void Schedule(string reason)
    {
        _pendingReason = reason;
        _debounce.Stop();
        _debounce.Start();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Schedule("DisplaySettingsChanged");

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        _log.LogInformation("Session switch: {Reason}", e.Reason);
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            // Capture was blocked on the secure desktop; retry right away (encoders were not blamed for it).
            _rt.Supervisor.RequestRestart("session " + e.Reason);
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        _log.LogInformation("Power mode: {Mode}", e.Mode);
        if (e.Mode == PowerModes.Resume) _rt.Supervisor.RequestRestart("resume from sleep", reprobeEncoders: true);
    }

    public static string Signature()
    {
        try
        {
            return string.Join(" | ", Screen.AllScreens.OrderBy(s => s.DeviceName).Select(s =>
            {
                var mode = Native.CurrentMode(s.DeviceName);
                var hz = mode?.Hz ?? 0;
                var px = mode is { } m ? $"{m.W}x{m.H}" : $"{s.Bounds.Width}x{s.Bounds.Height}";
                return $"{s.DeviceName.Replace(@"\\.\", "")} {px}@{hz}Hz at {s.Bounds.X},{s.Bounds.Y}{(s.Primary ? " primary" : "")}";
            }));
        }
        catch (Exception ex)
        {
            return "error: " + ex.Message;
        }
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _poll.Dispose();
        _debounce.Dispose();
    }
}
