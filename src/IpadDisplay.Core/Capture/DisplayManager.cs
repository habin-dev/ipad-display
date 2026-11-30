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

    public DisplayManager(HostOptions options, IDisplayProvider? provider, ILogger log)
    {
        _options = options;
        _provider = provider;
        _log = log;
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
        if (_provider == null) return;

        lock (_lock)
        {
            var displays = Refresh();
            var choice = DisplaySelector.Choose(_options.Display, displays);
            LastChoice = choice;
            var d = choice.Display;
            if (d == null) return;
            var (w, h) = desired.Value;
            if (d.Width == w && d.Height == h)
            {
                UpdateWarning(d);
                return;
            }
            if (!d.IsVirtual || !_options.AutoResolution)
            {
                UpdateWarning(d);
                return;
            }
            var modes = _provider.GetModes(d.DeviceName);
            var mode = DisplaySelector.PickMode(modes, w, h, _options.FrameRate);
            if (mode == null)
            {
                ResolutionWarning = $"가상 디스플레이({d.ShortName})에 {w}x{h} 모드가 없습니다. vdd_settings.xml에 해상도를 추가하세요.";
                LogWarningOnce($"Virtual display {d.ShortName} offers no {w}x{h} mode (available: {string.Join(", ", modes.Take(12))}). Add it to vdd_settings.xml.");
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
    };
}
