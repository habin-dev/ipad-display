using IpadDisplay.Core.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace IpadDisplay.Tests;

public class PairingTests
{
    private static readonly string TokenA = new('a', 43);
    private static readonly string TokenB = new('b', 43);
    private static readonly string TokenC = new('c', 43);
    private static readonly string TokenD = new('d', 43);

    private static (DevicePairing p, string path) Make()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "paired-devices.json");
        return (new DevicePairing(path, NullLogger.Instance, () => true), path);
    }

    [Fact]
    public async Task ApprovedDeviceIsRememberedAcrossRestartsByTokenHashOnly()
    {
        var (p, path) = Make();
        Assert.Null(p.Authorize(TokenA, "192.168.0.23"));
        var req = p.Begin(TokenA, "192.168.0.23", out _)!;
        Assert.Matches("^[0-9]{6}$", req.Code);
        Assert.Equal(7, req.DisplayCode.Length); // "482 913"
        var wait = p.WaitAsync(req, CancellationToken.None);
        Assert.True(p.Approve(req.DeviceId));
        Assert.Equal(PairingOutcome.Approved, await wait);
        Assert.Empty(p.Pending);

        // The file has the hash, never the token itself.
        var json = File.ReadAllText(path);
        Assert.DoesNotContain(TokenA, json);
        Assert.Contains(DevicePairing.HashToken(TokenA), json);

        var again = new DevicePairing(path, NullLogger.Instance, () => true);
        var d = again.Authorize(TokenA, "192.168.0.30");
        Assert.NotNull(d);
        Assert.Equal(req.DeviceId, d!.Id);
        Assert.Equal("192.168.0.30", again.Devices.Single().LastAddress);
        Assert.Null(again.Authorize(TokenB, "192.168.0.30"));
    }

    [Fact]
    public async Task DenyEndsTheRequestAndCoolsDownThatAddress()
    {
        var (p, _) = Make();
        var ended = new List<PairingOutcome>();
        p.RequestEnded += (_, o) => ended.Add(o);
        var req = p.Begin(TokenA, "192.168.0.50", out _)!;
        var wait = p.WaitAsync(req, CancellationToken.None);
        Assert.True(p.Deny(req.DeviceId));
        Assert.Equal(PairingOutcome.Denied, await wait);
        Assert.Equal(new[] { PairingOutcome.Denied }, ended);
        Assert.Null(p.Authorize(TokenA, "192.168.0.50"));

        // Same address asking again right away: refused without a new popup.
        Assert.Null(p.Begin(TokenB, "192.168.0.50", out var refusal));
        Assert.Equal(PairingOutcome.Busy, refusal);
        // Another address is unaffected.
        Assert.NotNull(p.Begin(TokenB, "192.168.0.51", out _));
    }

    [Fact]
    public void ReconnectWhileWaitingJoinsTheSameRequestAndLimitsPending()
    {
        var (p, _) = Make();
        var started = 0;
        p.RequestStarted += _ => started++;
        var r1 = p.Begin(TokenA, "10.0.0.2", out _)!;
        var r1b = p.Begin(TokenA, "10.0.0.2", out _)!;
        Assert.Same(r1, r1b);
        Assert.Equal(1, started);

        Assert.NotNull(p.Begin(TokenB, "10.0.0.3", out _));
        Assert.NotNull(p.Begin(TokenC, "10.0.0.4", out _));
        Assert.Null(p.Begin(TokenD, "10.0.0.5", out var refusal)); // MaxPending = 3
        Assert.Equal(PairingOutcome.Busy, refusal);
        Assert.Equal(3, p.Pending.Count);
    }

    [Fact]
    public void InvalidTokensAreRejected()
    {
        var (p, _) = Make();
        Assert.Null(p.Begin(null, "10.0.0.2", out var r1));
        Assert.Equal(PairingOutcome.Denied, r1);
        Assert.Null(p.Begin("short", "10.0.0.2", out _));
        Assert.Null(p.Begin(new string('a', 30) + "<script>", "10.0.0.2", out _));
        Assert.Null(p.Authorize("../../etc", "10.0.0.2"));
    }

    [Fact]
    public async Task RevokeRaisesEventAndForgetsTheDevice()
    {
        var (p, _) = Make();
        var req = p.Begin(TokenA, "10.0.0.2", out _)!;
        var wait = p.WaitAsync(req, CancellationToken.None);
        p.Approve(req.DeviceId);
        await wait;
        string? revoked = null;
        p.DeviceRevoked += id => revoked = id;
        Assert.True(p.Revoke(req.DeviceId));
        Assert.Equal(req.DeviceId, revoked);
        Assert.Null(p.Authorize(TokenA, "10.0.0.2"));
        Assert.Empty(p.Devices);
        Assert.False(p.Revoke(req.DeviceId));
    }

    [Fact]
    public void BrokenFileStartsEmptyAndKeepsACopy()
    {
        var (_, path) = Make();
        File.WriteAllText(path, "{ not json");
        var p = new DevicePairing(path, NullLogger.Instance, () => true);
        Assert.Empty(p.Devices);
        Assert.True(File.Exists(path + ".broken"));
    }

    [Fact]
    public async Task CancelledWaitReturnsCancelledAndRequestEndsAfterTheLastWaiterLeaves()
    {
        var (p, _) = Make();
        var ended = new TaskCompletionSource<PairingOutcome>();
        p.RequestEnded += (_, o) => ended.TrySetResult(o);
        var req = p.Begin(TokenA, "10.0.0.2", out _)!;
        using var cts = new CancellationTokenSource();
        var wait = p.WaitAsync(req, cts.Token);
        cts.Cancel();
        Assert.Equal(PairingOutcome.Cancelled, await wait);
        p.Leave(req);
        // Grace period for a reconnecting iPad, then the popup closes.
        Assert.Equal(PairingOutcome.Cancelled, await ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(p.Pending);
    }
}
