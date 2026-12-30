using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace DevRpc.Server;

/// <summary>
/// TCP tunnels from the agent machine into the target's network. The agent opens a WebSocket, the server asks the
/// target's devrpc-host to connect to host:port and to dial back on /ws/tunnel/{id}; the two WebSockets are then
/// relayed frame by frame. One tunnel = one TCP connection.
/// </summary>
internal sealed class TunnelBroker
{
    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private readonly ConcurrentDictionary<string, int> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxPerTarget;

    internal sealed class Pending
    {
        public string Target = "";
        public readonly TaskCompletionSource<WebSocket> HostSocket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Completed when the relay ends; keeps the host's request alive until then.</summary>
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public TunnelBroker(IOptions<ServerOptions> options) => _maxPerTarget = options.Value.MaxTunnelsPerTarget;

    public (string Id, Pending Pending)? TryOpen(string target)
    {
        var count = _active.AddOrUpdate(target, 1, (_, n) => n + 1);
        if (count > _maxPerTarget)
        {
            Release(target);
            return null;
        }
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var p = new Pending { Target = target };
        _pending[id] = p;
        return (id, p);
    }

    public void Release(string target) => _active.AddOrUpdate(target, 0, (_, n) => Math.Max(0, n - 1));

    public bool TryClaim(string id, out Pending pending) => _pending.TryRemove(id, out pending!);

    public void Forget(string id) => _pending.TryRemove(id, out _);

    /// <summary>Copies frames in both directions until one side closes. Returns bytes (agent→target, target→agent).</summary>
    public static async Task<(long Up, long Down)> RelayAsync(WebSocket agent, WebSocket target, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var up = Pump(agent, target, cts.Token);
        var down = Pump(target, agent, cts.Token);
        await Task.WhenAny(up, down);
        // Give the other direction a moment to drain its close, then stop.
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        long u = 0, d = 0;
        try { u = await up; } catch { }
        try { d = await down; } catch { }
        return (u, d);
    }

    private static async Task<long> Pump(WebSocket from, WebSocket to, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        try
        {
            while (from.State == WebSocketState.Open && to.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                var r = await from.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    await CloseQuietly(to, "peer closed");
                    break;
                }
                total += r.Count;
                await to.SendAsync(buffer.AsMemory(0, r.Count), WebSocketMessageType.Binary, r.EndOfMessage, ct);
            }
        }
        catch
        {
            await CloseQuietly(to, "peer failed");
        }
        return total;
    }

    public static async Task CloseQuietly(WebSocket ws, string reason)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason.Length > 120 ? reason[..120] : reason, cts.Token);
            }
        }
        catch { }
    }
}
