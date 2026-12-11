using System.Text.Json;
using IpadDisplay.Core.Config;
using Microsoft.Extensions.Logging;

namespace IpadDisplay.Core.Capture;

/// <summary>
/// P1: decides which monitor ddagrab captures (re-evaluated before every ffmpeg start, so a virtual display
/// that appears or disappears is picked up on the next restart) and, for a virtual display, switches its
/// resolution to match the iPad's screen and orientation.
/// </summary>
public sealed class DisplayManager
{
    private static readonly TimeSpan RetryFailedModeAfter = TimeSpan.FromSeconds(60);

    private readonly HostOptions _options;
    private readonly IDisplayProvider? _provider;
    private readonly ILogger _log;
    private readonly object _lock = new();
    private string? _lastChoiceKey;
    private (string Device, DisplayMode Mode, DateTime At)? _lastFailedSet;
    private string? _lastWarningLogged;

    private readonly Func<bool> _wanted;
    private readonly string? _statePath;
    private VirtualState? _lastVirtual;

    /// <summary>Last known place and mode of the virtual display, kept so re-attaching restores the user's layout.</summary>
    private sealed record VirtualState(string Device, int X, int Y, int Width, int Height, int RefreshHz);

    /// <param name="wanted">True while an iPad is connected: only then is a detached virtual display attached.</param>
    /// <param name="statePath">File remembering the virtual display's position/mode between runs.</param>
    public DisplayManager(HostOptions options, IDisplayProvider? provider, ILogger log, Func<bool>? wanted = null, string? statePath = null)
    {
        _options = options;
        _provider = provider;
        _log = log;
        _wanted = wanted ?? (() => true);
        _statePath = statePath;
        _lastVirtual = LoadState();
    }

    /// <summary>Whether a virtual display is currently attached to the desktop (null when unknown).</summary>
    public bool? VirtualAttached { get; private set; }

    private bool SettingAllowsVirtual(string device)
    {
        var s = _options.Display;
        if (string.Equals(s, "auto", StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(s.Replace(@"\\.\", ""), device.Replace(@"\\.\", ""), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// iPad connected: attach the virtual display if it is detached (at the remembered position, in the iPad's
    /// resolution when known). Real monitors are never touched. Caller holds the lock.
    /// </summary>
    private void EnsureVirtualAttachedLocked()
    {
        if (_provider == null || !_options.ManageVirtualDisplay || !_wanted()) return;
        var attached = Refresh();
        var virt = attached.FirstOrDefault(d => d.IsVirtual);
        if (virt != null)
        {
            Remember(virt);
            VirtualAttached = true;
            return;
        }
        IReadOnlyList<string> detached;
        try { detached = _provider.GetDetachedVirtualDevices(); }
        catch (Exception ex) { _log.LogWarning(ex, "Listing detached displays failed"); return; }
        var device = detached.FirstOrDefault(SettingAllowsVirtual);
        if (device == null)
        {
            VirtualAttached = detached.Count > 0 ? false : null;
            return;
        }

        var modes = _provider.GetModes(device);
        DisplayMode? mode = null;
        if (ClientResolution is { } want) mode = DisplaySelector.PickMode(modes, want.Width, want.Height, _options.FrameRate);
        if (mode == null && _lastVirtual is { } last) mode = DisplaySelector.PickMode(modes, last.Width, last.Height, last.RefreshHz);
        mode ??= modes.Count > 0 ? modes[0] : null;
        if (mode == null)
        {
            _log.LogWarning("Virtual display {Device} reports no modes; cannot attach it", device);
            return;
        }

        int x, y;
        if (_lastVirtual is { } l && string.Equals(l.Device, device, StringComparison.OrdinalIgnoreCase)) (x, y) = (l.X, l.Y);
        else
        {
            var primary = attached.FirstOrDefault(d => d.Primary) ?? attached.FirstOrDefault();
            (x, y) = primary != null ? (primary.X - mode.Value.Width, primary.Y) : (0, 0); // left of the primary
        }

        if (_provider.TryAttach(device, mode.Value, x, y, out var error))
        {
            _log.LogInformation("iPad connected: attached virtual display {Device} at {X},{Y} as {Mode}", device.Replace(@"\\.\", ""), x, y, mode.Value);
            VirtualAttached = true;
            var now = Refresh().FirstOrDefault(d => d.IsVirtual);
            if (now != null) Remember(now);
            ModeChanged?.Invoke($"attached {device}");
        }
        else
        {
            _log.LogWarning("Could not attach virtual display {Device} ({Mode} at {X},{Y}): {Error}", device, mode.Value, x, y, error);
        }
    }

    /// <summary>No iPad for a while (or host exit): detach virtual displays from the desktop.</summary>
    public void DetachVirtual(string reason)
    {
        if (_provider == null || !_options.ManageVirtualDisplay) return;
        lock (_lock)
        {
            foreach (var d in Refresh().Where(d => d.IsVirtual))
            {
                Remember(d);
                if (_provider.TryDetach(d.DeviceName, out var error))
                {
                    _log.LogInformation("Detached virtual display {Display} ({Reason})", d.ShortName, reason);
                    VirtualAttached = false;
                    ModeChanged?.Invoke($"detached {d.ShortName}");
                }
                else
                {
                    _log.LogWarning("Could not detach virtual display {Display}: {Error}", d.ShortName, error);
                }
            }
            Refresh();
        }
    }

    private void Remember(DisplayOutput d)
    {
        var st = new VirtualState(d.DeviceName, d.X, d.Y, d.Width, d.Height, d.RefreshHz);
        if (st == _lastVirtual) return;
        _lastVirtual = st;
        if (_statePath == null) return;
        try
        {
            File.WriteAllText(_statePath, JsonSerializer.Serialize(st));
        }
        catch (Exception ex)
        {
            _log.LogDebug("Could not save virtual display state: {Message}", ex.Message);
        }
    }

    private VirtualState? LoadState()
    {
        try
        {
            return _statePath != null && File.Exists(_statePath) ? JsonSerializer.Deserialize<VirtualState>(File.ReadAllText(_statePath)) : null;
        }
        catch
        {
            return null;
        }
    }

    public bool Available => _provider != null;
    public DisplayChoice? LastChoice { get; private set; }

    /// <summary>Desktop rectangle of the monitor being captured (input target), if known.</summary>
    public Input.ScreenRect? CurrentRect => LastChoice?.Display is { } d ? new Input.ScreenRect(d.X, d.Y, d.Width, d.Height) : null;
    public IReadOnlyList<DisplayOutput> LastDisplays { get; private set; } = Array.Empty<DisplayOutput>();

    /// <summary>Last requested iPad resolution (device pixels, current orientation).</summary>
    public (int Width, int Height)? ClientResolution { get; private set; }

    /// <summary>Human-readable problem with the resolution match, or null when it matches.</summary>
    public string? ResolutionWarning { get; private set; }

    /// <summary>
    /// Raised (once per size) when the virtual display has no mode for the iPad's resolution, so the host can
    /// offer to add it to the driver's settings. Arguments: width, height.
    /// </summary>
    public event Action<int, int>? ResolutionMissing;
    private readonly HashSet<(int, int)> _missingReported = new();

    /// <summary>Raised after the display mode was changed (the capture must restart).</summary>
    public event Action<string>? ModeChanged;

    public IReadOnlyList<DisplayOutput> Refresh()
    {
        if (_provider == null) return Array.Empty<DisplayOutput>();
        try
        {
            var displays = _provider.GetDisplays();
            LastDisplays = displays;
            return displays;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Display enumeration failed");
            return LastDisplays;
        }
    }

    /// <summary>Called right before ffmpeg starts (and for each encoder probe).</summary>
    public CaptureTarget ResolveTarget()
    {
        if (_provider == null) return new CaptureTarget(0, _options.OutputIndex);
        lock (_lock)
        {
            EnsureVirtualAttachedLocked();
            var displays = Refresh();
            var choice = DisplaySelector.Choose(_options.Display, displays);
            LastChoice = choice;
            var key = choice.Display?.Describe() + "|" + choice.Reason;
            if (key != _lastChoiceKey)
            {
                _lastChoiceKey = key;
                _log.LogInformation("Capture target: {Display} ({Reason}). All displays: {All}",
                    choice.Display?.Describe() ?? "-", choice.Reason, string.Join(" | ", displays.Select(d => d.Describe())));
                if (choice.Warning != null) _log.LogWarning("{Warning}", choice.Warning);
            }
            UpdateWarning(choice.Display);
            return choice.Display == null
                ? new CaptureTarget(0, _options.OutputIndex)
                : new CaptureTarget(choice.Display.AdapterIndex, choice.Display.OutputIndex);
        }
    }

    /// <summary>
    /// A client told us its screen (hello or rotation). If we capture a virtual display and auto-resolution is
    /// on, switch it to the iPad's resolution in the current orientation.
    /// </summary>
    public void OnClientScreen(JsonElement? screen)
    {
        if (screen is not { ValueKind: JsonValueKind.Object } s) return;
        int Get(string name) => s.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
        var desired = DisplaySelector.DesiredResolution(Get("w"), Get("h"), Get("vw"), Get("vh"), Get("cw"), Get("ch"));
        if (desired == null) return;
        ClientResolution = desired;
        Refit();
    }

    /// <summary>
    /// Re-applies resolution fitting for the last known iPad size, e.g. after the frame rate setting changed
    /// (60 -> 120 Hz needs a different mode of the virtual display).
    /// </summary>
    public void Refit()
    {
        if (_provider == null || ClientResolution is not { } desired) return;
        lock (_lock)
        {
            EnsureVirtualAttachedLocked();
            var displays = Refresh();
            var choice = DisplaySelector.Choose(_options.Display, displays);
            LastChoice = choice;
            var d = choice.Display;
            if (d == null) return;
            var (w, h) = desired;
            if (!d.IsVirtual || !_options.AutoResolution)
            {
                UpdateWarning(d);
                return;
            }
            var modes = _provider.GetModes(d.DeviceName);
            var mode = DisplaySelector.PickMode(modes, w, h, _options.FrameRate);
            if (mode is { } m && m.Width == d.Width && m.Height == d.Height && m.RefreshHz == d.RefreshHz)
            {
                UpdateWarning(d); // already in the best mode (size and refresh rate)
                return;
            }
            if (mode == null && d.Width == w && d.Height == h)
            {
                UpdateWarning(d); // right size; the driver just has no better refresh rate
                return;
            }
            if (mode == null)
            {
                ResolutionWarning = $"가상 디스플레이({d.ShortName})에 {w}x{h} 모드가 없습니다. 트레이 메뉴의 'iPad 해상도 추가'로 추가하세요.";
                LogWarningOnce($"Virtual display {d.ShortName} offers no {w}x{h} mode (available: {string.Join(", ", modes.Take(12))}). Add it to vdd_settings.xml.");
                if (_missingReported.Add((w, h))) ResolutionMissing?.Invoke(w, h);
                return;
            }
            if (_lastFailedSet is { } f && f.Device == d.DeviceName && f.Mode == mode.Value && DateTime.UtcNow - f.At < RetryFailedModeAfter) return;

            if (_provider.TrySetMode(d.DeviceName, mode.Value, out var error))
            {
                _log.LogInformation("Switched {Display} from {Old}x{OldH}@{OldHz}Hz to {Mode} to match the iPad",
                    d.ShortName, d.Width, d.Height, d.RefreshHz, mode.Value);
                ResolutionWarning = null;
                _lastFailedSet = null;
                LastChoice = DisplaySelector.Choose(_options.Display, Refresh());
                ModeChanged?.Invoke($"{d.ShortName} -> {mode.Value}");
            }
            else
            {
                _lastFailedSet = (d.DeviceName, mode.Value, DateTime.UtcNow);
                ResolutionWarning = $"{d.ShortName}를 {mode.Value}로 바꾸지 못했습니다: {error}";
                _log.LogWarning("Could not switch {Display} to {Mode}: {Error}", d.ShortName, mode.Value, error);
            }
        }
    }

    private void UpdateWarning(DisplayOutput? d)
    {
        if (d == null || ClientResolution is not { } want)
        {
            ResolutionWarning = null;
            return;
        }
        if (d.Width == want.Width && d.Height == want.Height)
        {
            ResolutionWarning = null;
            return;
        }
        ResolutionWarning = d.IsVirtual
            ? (_options.AutoResolution ? ResolutionWarning : $"가상 디스플레이 {d.Width}x{d.Height} ≠ iPad {want.Width}x{want.Height} (AutoResolution 꺼짐)")
            : $"미러링 중: {d.ShortName} {d.Width}x{d.Height}를 iPad {want.Width}x{want.Height}에 맞춰 늘려 표시합니다 (선명하게 보려면 가상 디스플레이 사용).";
    }

    private void LogWarningOnce(string message)
    {
        if (message == _lastWarningLogged) return;
        _lastWarningLogged = message;
        _log.LogWarning("{Message}", message);
    }

    public object Status() => new
    {
        setting = _options.Display,
        autoResolution = _options.AutoResolution,
        selected = LastChoice?.Display?.Describe(),
        reason = LastChoice?.Reason,
        selectionWarning = LastChoice?.Warning,
        ipadResolution = ClientResolution is { } r ? $"{r.Width}x{r.Height}" : null,
        resolutionWarning = ResolutionWarning,
        displays = LastDisplays.Select(d => d.Describe()),
        manageVirtualDisplay = _options.ManageVirtualDisplay,
        virtualAttached = VirtualAttached,
    };
}
