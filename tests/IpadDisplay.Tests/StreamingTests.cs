using IpadDisplay.Core.Media;
using IpadDisplay.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace IpadDisplay.Tests;

/// <summary>Sink that records messages and can be "stalled" to simulate a slow network.</summary>
internal sealed class FakeSink : IMessageSink
{
    private readonly object _lock = new();
    private TaskCompletionSource _gate = CompletedGate();
    public List<(byte[] Data, bool Text)> Sent { get; } = new();

    private static TaskCompletionSource CompletedGate()
    {
        var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        t.SetResult();
        return t;
    }

    public void Stall() { lock (_lock) _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); }
    public void Release() { lock (_lock) _gate.TrySetResult(); }

    public async Task SendAsync(ReadOnlyMemory<byte> data, bool text, CancellationToken ct)
    {
        Task gate;
        lock (_lock) gate = _gate.Task;
        await gate.WaitAsync(ct);
        lock (_lock) Sent.Add((data.ToArray(), text));
    }

    public void Abort() { }

    public List<(byte Flags, uint Gen)> Videos()
    {
        lock (_lock) return Sent.Where(s => !s.Text).Select(s => (s.Data[1], BitConverter.ToUInt32(s.Data, 4))).ToList();
    }

    public List<string> Texts()
    {
        lock (_lock) return Sent.Where(s => s.Text).Select(s => System.Text.Encoding.UTF8.GetString(s.Data)).ToList();
    }
}

public class StreamingTests
{
    private static readonly VideoConfig H264 = VideoConfig.FromAvcC(new byte[] { 1, 0x64, 0, 0x29, 0xFF, 0xE1, 0, 0 });

    private static async Task Until(Func<bool> cond, int timeoutMs = 3000)
    {
        var t0 = Environment.TickCount64;
        while (!cond())
        {
            if (Environment.TickCount64 - t0 > timeoutMs) throw new TimeoutException();
            await Task.Delay(10);
        }
    }

    private static (StreamHub Hub, ClientSession Session, FakeSink Sink, CancellationTokenSource Cts) Setup(int maxDelayMs = 100, long maxBytes = 1 << 20)
    {
        var hub = new StreamHub(NullLogger.Instance);
        var sink = new FakeSink();
        var s = new ClientSession("t1", "test", sink, maxDelayMs, maxBytes, NullLogger.Instance) { Caps = new ClientCapabilities { H264 = true } };
        var cts = new CancellationTokenSource();
        _ = Task.Run(() => s.RunSendLoopAsync(cts.Token));
        return (hub, s, sink, cts);
    }

    [Fact]
    public async Task LateJoinerGetsConfigAndCachedGop()
    {
        var (hub, s, sink, cts) = Setup();
        hub.PublishConfig(H264, "x");
        hub.PublishFrame(true, new byte[100]);
        hub.PublishFrame(false, new byte[10]);
        hub.PublishFrame(false, new byte[10]);
        hub.Attach(s);
        await Until(() => sink.Videos().Count == 3);
        Assert.Contains(sink.Texts(), t => t.Contains("\"t\":\"config\""));
        var v = sink.Videos();
        Assert.Equal(1, v[0].Flags & 1); // starts with the keyframe
        Assert.All(v, x => Assert.Equal(1u, x.Gen));
        // Live frames continue after the replay.
        hub.PublishFrame(false, new byte[10]);
        await Until(() => sink.Videos().Count == 4);
        cts.Cancel();
    }

    [Fact]
    public async Task GopCacheResetsAtKeyframe()
    {
        var (hub, s, sink, cts) = Setup();
        hub.PublishConfig(H264, "x");
        hub.PublishFrame(true, new byte[10]);
        hub.PublishFrame(false, new byte[10]);
        hub.PublishFrame(true, new byte[10]);
        hub.PublishFrame(false, new byte[10]);
        hub.Attach(s);
        await Until(() => sink.Videos().Count == 2);
        await Task.Delay(50);
        Assert.Equal(2, sink.Videos().Count);
        cts.Cancel();
    }

    [Fact]
    public async Task CongestionDropsUntilKeyframe()
    {
        var (hub, s, sink, cts) = Setup(maxDelayMs: 50);
        hub.PublishConfig(H264, "x");
        hub.Attach(s);
        hub.PublishFrame(true, new byte[10]);
        await Until(() => sink.Videos().Count == 1);

        sink.Stall();                               // network stops draining
        hub.PublishFrame(false, new byte[10]);      // taken by the send loop, blocks in SendAsync
        await Task.Delay(30);
        hub.PublishFrame(false, new byte[10]);      // queued
        await Task.Delay(120);                      // queue now older than 50 ms
        hub.PublishFrame(false, new byte[10]);      // -> congestion: purge + wait for key
        Assert.True(s.WaitingForKey);
        Assert.Equal(1, s.CongestionEvents);
        hub.PublishFrame(false, new byte[10]);      // dropped
        hub.PublishFrame(true, new byte[10]);       // resumes here
        hub.PublishFrame(false, new byte[10]);
        sink.Release();

        await Until(() => sink.Videos().Count == 4);
        await Task.Delay(50);
        var flags = sink.Videos().Select(v => v.Flags & 1).ToArray();
        Assert.Equal(new[] { 1, 0, 1, 0 }, flags);  // key, (in-flight delta), key, delta
        Assert.True(s.FramesDropped >= 3);
        cts.Cancel();
    }

    [Fact]
    public async Task WaitingClientIsResyncedFromGopWhenNoKeyframeComes()
    {
        // Static desktop: after a congestion drop no keyframe arrives, so the hub must replay the GOP.
        var (hub, s, sink, cts) = Setup(maxDelayMs: 30);
        hub.PublishConfig(H264, "x");
        hub.Attach(s);
        hub.PublishFrame(true, new byte[10]);
        await Until(() => sink.Videos().Count == 1);
        sink.Stall();
        hub.PublishFrame(false, new byte[10]);
        await Task.Delay(20);
        hub.PublishFrame(false, new byte[10]);
        await Task.Delay(60);
        hub.PublishFrame(false, new byte[10]);      // congestion -> waiting for key
        Assert.True(s.WaitingForKey);
        sink.Release();
        // How many of the pre-congestion frames got through depends on timing; only count the replay.
        await Task.Delay(100);
        var before = sink.Videos().Count;

        // No new frames at all; after ~700 ms the session asks the hub, which replays key + 3 deltas.
        await Until(() => !s.WaitingForKey, 3000);
        await Until(() => sink.Videos().Count >= before + 4, 3000);
        var v = sink.Videos();
        var tail = v.Skip(v.Count - 4).Select(x => x.Flags & 1).ToArray();
        Assert.Equal(new[] { 1, 0, 0, 0 }, tail);
        Assert.True(s.Resyncs >= 1);
        cts.Cancel();
    }

    [Fact]
    public async Task NewGenerationReplacesOldFramesAndSendsConfig()
    {
        var (hub, s, sink, cts) = Setup();
        hub.PublishConfig(H264, "x");
        hub.Attach(s);
        hub.PublishFrame(true, new byte[10]);
        await Until(() => sink.Videos().Count == 1);
        hub.StreamStopped();
        hub.PublishConfig(H264, "x");
        hub.PublishFrame(false, new byte[10]);  // a delta before any key of gen 2 must not be sent
        hub.PublishFrame(true, new byte[10]);
        await Until(() => sink.Videos().Count == 2);
        Assert.Equal((byte)1, sink.Videos()[1].Flags);
        Assert.Equal(2u, sink.Videos()[1].Gen);
        Assert.Equal(2, sink.Texts().Count(t => t.Contains("\"t\":\"config\"")));
        cts.Cancel();
    }

    [Fact]
    public void CodecMismatchRequestsRenegotiation()
    {
        var hub = new StreamHub(NullLogger.Instance);
        var hevc = new byte[23];
        hevc[0] = 1; hevc[1] = 1; hevc[12] = 93;
        hub.PublishConfig(VideoConfig.FromHvcC(hevc), "x");
        string? reason = null;
        hub.CodecRenegotiationNeeded += r => reason = r;
        var s = new ClientSession("t2", "test", new FakeSink(), 100, 1 << 20, NullLogger.Instance) { Caps = new ClientCapabilities { H264 = true, Hevc = false } };
        hub.Attach(s);
        Assert.NotNull(reason);
        Assert.False(hub.AllClientsSupport(VideoCodec.Hevc));
        Assert.True(hub.AllClientsSupport(VideoCodec.H264));
    }
}
