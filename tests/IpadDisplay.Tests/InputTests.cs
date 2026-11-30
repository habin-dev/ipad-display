using System.Text.Json;
using IpadDisplay.Core.Config;
using IpadDisplay.Core.Input;
using Microsoft.Extensions.Logging.Abstractions;

namespace IpadDisplay.Tests;

internal sealed class RecordingInjector : IInputInjector
{
    public List<string> Log { get; } = new();
    public void MoveTo(int x, int y) => Log.Add($"move {x} {y}");
    public void Button(MouseButton button, bool down) => Log.Add($"{button} {(down ? "down" : "up")}");
    public void Wheel(int dy, int dx) => Log.Add($"wheel {dy} {dx}");
}

public class InputTests
{
    private static JsonElement Msg(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static (InputRouter Router, RecordingInjector Inj) Make(bool allow = true, ScreenRect? rect = null)
    {
        var inj = new RecordingInjector();
        var r = rect ?? new ScreenRect(-2752, -383, 2752, 1936);
        var router = new InputRouter(new HostOptions { AllowInput = allow }.Normalize(), inj, () => r, NullLogger.Instance);
        return (router, inj);
    }

    [Fact]
    public void MapsEveryPixelExactlyAtOneToOne()
    {
        // The iPad sends canvas pixel / width with 6 decimals; at 1:1 every pixel must map back to itself.
        var r = new ScreenRect(-2752, -383, 2752, 1936);
        for (int px = 0; px < 2752; px++)
        {
            var nx = Math.Round(px / 2752.0, 6);
            Assert.True(InputRouter.TryPoint(Msg($"{{\"x\":{nx.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"y\":0.5}}"), r, out var x, out _));
            Assert.Equal(-2752 + px, x);
        }
    }

    [Fact]
    public void ClampsOutsideTheFrame()
    {
        var r = new ScreenRect(100, 200, 1000, 500);
        InputRouter.TryPoint(Msg("{\"x\":-0.2,\"y\":1.7}"), r, out var x, out var y);
        Assert.Equal((100, 699), (x, y));
    }

    [Fact]
    public void ClickDragAndWheel()
    {
        var (router, inj) = Make(rect: new ScreenRect(0, 0, 1000, 1000));
        router.Handle("c1", Msg("{\"t\":\"in\",\"e\":\"down\",\"b\":0,\"x\":0.1,\"y\":0.2}"));
        router.Handle("c1", Msg("{\"t\":\"in\",\"e\":\"move\",\"x\":0.3,\"y\":0.4}"));
        router.Handle("c1", Msg("{\"t\":\"in\",\"e\":\"up\",\"b\":0,\"x\":0.3,\"y\":0.4}"));
        router.Handle("c1", Msg("{\"t\":\"in\",\"e\":\"wheel\",\"x\":0.5,\"y\":0.5,\"dy\":-240,\"dx\":30}"));
        router.Handle("c1", Msg("{\"t\":\"in\",\"e\":\"down\",\"b\":1,\"x\":0.5,\"y\":0.5}"));
        router.Handle("c1", Msg("{\"t\":\"in\",\"e\":\"up\",\"b\":1}"));
        Assert.Equal(new[]
        {
            "move 100 200", "Left down", "move 300 400", "move 300 400", "Left up",
            "move 500 500", "wheel -240 30", "move 500 500", "Right down", "Right up",
        }, inj.Log);
        Assert.Equal(6, router.EventCount);
    }

    [Fact]
    public void ReleasesButtonsOnDisconnectAndRepeatedDown()
    {
        var (router, inj) = Make();
        router.Handle("c1", Msg("{\"e\":\"down\",\"b\":0,\"x\":0.5,\"y\":0.5}"));
        router.Handle("c1", Msg("{\"e\":\"down\",\"b\":0,\"x\":0.5,\"y\":0.5}")); // lost "up": release before pressing again
        Assert.Equal(new[] { "Left down", "Left up", "Left down" }, inj.Log.Where(l => !l.StartsWith("move")));
        inj.Log.Clear();
        router.ReleaseAll("c1", "disconnected");
        Assert.Equal(new[] { "Left up" }, inj.Log);
        inj.Log.Clear();
        router.ReleaseAll("c1", "again");
        Assert.Empty(inj.Log);
    }

    [Fact]
    public void IgnoredWhenDisallowedOrNoTarget()
    {
        var (router, inj) = Make(allow: false);
        router.Handle("c1", Msg("{\"e\":\"down\",\"b\":0,\"x\":0.5,\"y\":0.5}"));
        Assert.Empty(inj.Log);

        var inj2 = new RecordingInjector();
        var noTarget = new InputRouter(new HostOptions().Normalize(), inj2, () => null, NullLogger.Instance);
        noTarget.Handle("c1", Msg("{\"e\":\"down\",\"b\":0,\"x\":0.5,\"y\":0.5}"));
        Assert.Empty(inj2.Log);
    }

    [Fact]
    public void RejectsGarbage()
    {
        var (router, inj) = Make();
        router.Handle("c1", Msg("{\"e\":\"teleport\",\"x\":0.5,\"y\":0.5}"));
        router.Handle("c1", Msg("{\"e\":\"wheel\",\"dy\":\"lots\"}"));
        router.Handle("c1", Msg("{\"e\":\"down\",\"b\":9}"));
        Assert.DoesNotContain(inj.Log, l => l.StartsWith("wheel"));
        Assert.Contains("Left down", inj.Log); // unknown button index falls back to left
    }
}
