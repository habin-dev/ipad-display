using QRCoder;

namespace IpadDisplay.Core.Web;

/// <summary>
/// What the PC can see of an iPad going through first-time setup (D3), so the "Connect an iPad" window can show
/// which step it is on: opened the setup page (HTTP), trusts the certificate (HTTPS works), opened the display.
/// </summary>
public sealed class SetupProgress
{
    public enum Step { None = 0, SetupPageOpened = 1, CertificateTrusted = 2, DisplayOpened = 3 }

    private readonly object _lock = new();
    private readonly Dictionary<string, (Step Step, DateTime At)> _byAddress = new();

    public event Action? Changed;

    public void Report(string address, Step step)
    {
        bool changed;
        lock (_lock)
        {
            _byAddress.TryGetValue(address, out var cur);
            changed = step > cur.Step;
            if (changed || cur.Step == step) _byAddress[address] = (changed ? step : cur.Step, DateTime.Now);
            foreach (var k in _byAddress.Where(kv => DateTime.Now - kv.Value.At > TimeSpan.FromHours(1)).Select(kv => kv.Key).ToList())
                _byAddress.Remove(k);
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>The furthest step any iPad reached in the last hour, and its address.</summary>
    public (Step Step, string? Address) Latest
    {
        get
        {
            lock (_lock)
            {
                var best = _byAddress.OrderByDescending(kv => kv.Value.Step).ThenByDescending(kv => kv.Value.At).FirstOrDefault();
                return best.Key == null ? (Step.None, null) : (best.Value.Step, best.Key);
            }
        }
    }

    /// <summary>PNG of a QR code for <paramref name="text"/> (black on white, quiet zone included).</summary>
    public static byte[] QrPng(string text, int pixelsPerModule = 8)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return new PngByteQRCode(data).GetGraphic(pixelsPerModule);
    }
}
