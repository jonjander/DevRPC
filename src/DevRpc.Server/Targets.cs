using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using DevRpc.Protocol;

namespace DevRpc.Server;

/// <summary>Connected (and recently disconnected) targets. A target has up to two endpoints: app and host.</summary>
internal sealed class TargetRegistry
{
    private readonly ConcurrentDictionary<string, Target> _targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly LogStore _logs;
    private readonly ILogger<TargetRegistry> _log;
    private readonly int _maxTargets;
    private readonly object _admission = new();

    public TargetRegistry(LogStore logs, ILogger<TargetRegistry> log, Microsoft.Extensions.Options.IOptions<ServerOptions> options)
    {
        _logs = logs;
        _log = log;
        _maxTargets = options.Value.MaxTargets;
    }

    internal sealed class Target
    {
        public string Name = "";
        public Endpoint? App;
        public Endpoint? Host;

        public Endpoint? Get(string kind) => kind == EndpointKinds.Host ? Host : App;
    }

    internal sealed class Endpoint
    {
        public TargetSocket? Socket;
        public HelloInfo Hello = new();
        public DateTimeOffset ConnectedAt;
        public DateTimeOffset? DisconnectedAt;
        public string? RemoteIp;
    }

    public int Count => _targets.Count;

    /// <summary>
    /// Registers the endpoint. A live endpoint is only replaced by the same process reconnecting (same instance id,
    /// e.g. after a network drop left the old socket half-open). Another process using the same name is rejected
    /// until the live one disconnects, so nobody can take over a connected target.
    /// </summary>
    public bool TryAttach(TargetSocket socket, out string? rejection)
    {
        var hello = socket.Hello;
        rejection = null;
        Target target;
        lock (_admission)
        {
            if (!_targets.TryGetValue(hello.Name, out target!))
            {
                if (_targets.Count >= _maxTargets && !ForgetOldestDisconnected())
                {
                    rejection = $"the server already tracks {_maxTargets} targets";
                    return false;
                }
                target = _targets.GetOrAdd(hello.Name, n => new Target { Name = n });
            }
        }
        TargetSocket? replaced = null;
        lock (target)
        {
            var old = target.Get(hello.Kind);
            if (old?.Socket != null)
            {
                if (old.Hello.InstanceId != hello.InstanceId)
                {
                    rejection = $"the name '{hello.Name}' is already connected as {hello.Kind} by pid {old.Hello.Pid} on {old.Hello.Machine}; use a different DEVRPC_NAME";
                    return false;
                }
                replaced = old.Socket;
            }
            var ep = new Endpoint { Socket = socket, Hello = hello, ConnectedAt = DateTimeOffset.UtcNow, RemoteIp = socket.RemoteIp };
            if (hello.Kind == EndpointKinds.Host) target.Host = ep;
            else target.App = ep;
        }
        _logs.Append(target.Name, "server", new LogEntry
        {
            Type = EntryTypes.Lifecycle,
            Level = Levels.Info,
            Source = "server",
            Message = $"{hello.Kind} {(replaced != null ? "reconnected" : "connected")}: {(hello.Kind == EndpointKinds.Host ? "devrpc-host " + hello.AppVersion : hello.AppVersion ?? hello.ProcessName)} pid {hello.Pid} on {hello.Machine} ({hello.Runtime}) from {socket.RemoteIp}"
                      + (hello.Hosted ? ", hosted" : "") + (socket.BoundKey ? ", target-bound key" : ""),
            Data = new JsonObject { ["kind"] = hello.Kind, ["instanceId"] = hello.InstanceId, ["pid"] = hello.Pid },
        });
        _log.LogInformation("{Kind} '{Name}' connected from {Ip} (pid {Pid} on {Machine})", hello.Kind, hello.Name, socket.RemoteIp, hello.Pid, hello.Machine);
        replaced?.Close("replaced by a reconnect of the same process");
        return true;
    }

    private bool ForgetOldestDisconnected()
    {
        var oldest = _targets.Values
            .Where(t => t.App?.Socket == null && t.Host?.Socket == null)
            .OrderBy(t => new[] { t.App?.DisconnectedAt, t.Host?.DisconnectedAt }.Max() ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
        return oldest != null && _targets.TryRemove(oldest.Name, out _);
    }

    public void Detach(TargetSocket socket, string reason)
    {
        if (!_targets.TryGetValue(socket.Hello.Name, out var target)) return;
        lock (target)
        {
            var ep = target.Get(socket.Hello.Kind);
            if (ep == null || !ReferenceEquals(ep.Socket, socket)) return; // already replaced
            ep.Socket = null;
            ep.DisconnectedAt = DateTimeOffset.UtcNow;
        }
        _logs.Append(target.Name, "server", new LogEntry
        {
            Type = EntryTypes.Lifecycle,
            Level = Levels.Warn,
            Source = "server",
            Message = $"{socket.Hello.Kind} disconnected (pid {socket.Hello.Pid}): {reason}",
        });
        _log.LogInformation("{Kind} '{Name}' disconnected: {Reason}", socket.Hello.Kind, socket.Hello.Name, reason);
    }

    /// <summary>On shutdown: tell every target to reconnect now (to the new instance during a deploy) instead of
    /// keeping them on a dying process until it is killed.</summary>
    public void CloseAll(string reason)
    {
        foreach (var t in _targets.Values)
        {
            TargetSocket?[] sockets;
            lock (t) sockets = new[] { t.App?.Socket, t.Host?.Socket };
            foreach (var s in sockets) s?.CloseGoingAway(reason);
        }
    }

    public TargetSocket? GetSocket(string name, string kind)
        => _targets.TryGetValue(name, out var t) ? t.Get(kind)?.Socket : null;

    public bool Exists(string name) => _targets.ContainsKey(name);

    public bool Forget(string name)
    {
        if (!_targets.TryGetValue(name, out var t)) return false;
        lock (t)
        {
            if (t.App?.Socket != null || t.Host?.Socket != null) return false;
        }
        return _targets.TryRemove(name, out _);
    }

    public List<TargetInfo> Snapshot()
    {
        var list = new List<TargetInfo>();
        foreach (var t in _targets.Values.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            lock (t)
            {
                list.Add(new TargetInfo
                {
                    Name = t.Name,
                    App = Info(t.App),
                    Host = Info(t.Host),
                    LastLogAt = _logs.LastAt(t.Name),
                });
            }
        }
        return list;
    }

    private static EndpointInfo? Info(Endpoint? ep) => ep == null
        ? null
        : new EndpointInfo
        {
            Connected = ep.Socket != null,
            ConnectedAt = ep.ConnectedAt,
            DisconnectedAt = ep.DisconnectedAt,
            LastSeen = ep.Socket?.LastSeen ?? ep.DisconnectedAt ?? ep.ConnectedAt,
            RemoteIp = ep.RemoteIp,
            Hello = ep.Hello,
        };
}

/// <summary>One target WebSocket (app or host).</summary>
internal sealed class TargetSocket
{
    /// <summary>Largest frame accepted from a target (responses such as read_file can be a few MB).</summary>
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    private readonly WebSocket _ws;
    private readonly TargetRegistry _registry;
    private readonly LogStore _logs;
    private readonly Auth _auth;
    private readonly string? _boundKey;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<WireMessage>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private long _lastReceivedTicks = DateTime.UtcNow.Ticks;
    private long _requestIds;
    private string _closeReason = "connection closed";

    public TargetSocket(WebSocket ws, string remoteIp, TargetRegistry registry, LogStore logs, Auth auth, string? boundKey, ILogger log)
    {
        _ws = ws;
        RemoteIp = remoteIp;
        _registry = registry;
        _logs = logs;
        _auth = auth;
        _boundKey = boundKey;
        _log = log;
    }

    public HelloInfo Hello { get; private set; } = new();
    public string RemoteIp { get; }
    public bool BoundKey => _boundKey != null;
    public DateTimeOffset LastSeen => new(new DateTime(Interlocked.Read(ref _lastReceivedTicks), DateTimeKind.Utc));

    public async Task RunAsync(CancellationToken requestAborted)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _cts.Token);
        var ct = linked.Token;

        // 1. Hello within 15 seconds.
        WireMessage? hello;
        using (var helloCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            helloCts.CancelAfter(TimeSpan.FromSeconds(15));
            try { hello = await ReceiveAsync(helloCts.Token); }
            catch (OperationCanceledException) { hello = null; }
        }
        if (hello?.Type != WireTypes.Hello || hello.Hello == null || string.IsNullOrWhiteSpace(hello.Hello.Name))
        {
            await CloseAsync(WebSocketCloseStatus.PolicyViolation, "expected hello");
            return;
        }
        var info = hello.Hello;
        info.Name = Sanitize(info.Name);
        info.Kind = info.Kind == EndpointKinds.Host ? EndpointKinds.Host : EndpointKinds.App;
        info.InstanceId = Cap(info.InstanceId, 64) ?? "";
        info.Machine = Cap(info.Machine, 128);
        info.User = Cap(info.User, 128);
        info.Os = Cap(info.Os, 256);
        info.Runtime = Cap(info.Runtime, 128);
        info.ProcessName = Cap(info.ProcessName, 128);
        info.AppVersion = Cap(info.AppVersion, 256);
        info.WorkingDirectory = Cap(info.WorkingDirectory, 512);
        if (info.Capabilities != null && info.Capabilities.ToJsonString().Length > 8192) info.Capabilities = null;
        Hello = info;

        if (_boundKey != null && !_auth.VerifyBound(_boundKey, info.Name))
        {
            _auth.RegisterFailure(RemoteIp);
            _log.LogWarning("Rejected {Ip}: target-bound key does not match the name '{Name}'", RemoteIp, info.Name);
            await CloseAsync(WebSocketCloseStatus.PolicyViolation, "the key is not valid for this target name");
            return;
        }
        if (!_registry.TryAttach(this, out var rejection))
        {
            _log.LogWarning("Rejected {Kind} '{Name}' from {Ip}: {Reason}", info.Kind, info.Name, RemoteIp, rejection);
            await CloseAsync(WebSocketCloseStatus.PolicyViolation, Cap(rejection, 120)!);
            return;
        }

        try
        {
            await SendAsync(new WireMessage { Type = WireTypes.Welcome }, ct);
            var heartbeat = HeartbeatLoopAsync(ct);
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                var msg = await ReceiveAsync(ct);
                if (msg == null) break;
                Handle(msg);
            }
            _cts.Cancel();
            await heartbeat;
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex) { _closeReason = ex.Message; }
        catch (Exception ex)
        {
            _closeReason = ex.GetType().Name + ": " + ex.Message;
            _log.LogWarning(ex, "Target socket {Name} failed", Hello.Name);
        }
        finally
        {
            foreach (var p in _pending.Values) p.TrySetException(new InvalidOperationException($"{Hello.Kind} '{Hello.Name}' disconnected ({_closeReason})."));
            _pending.Clear();
            _registry.Detach(this, _closeReason);
            if (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.CloseReceived)
                await CloseAsync(WebSocketCloseStatus.NormalClosure, "bye");
        }
    }

    private void Handle(WireMessage msg)
    {
        switch (msg.Type)
        {
            case WireTypes.Logs:
                if (msg.Entries is { Count: > 0 }) _logs.Append(Hello.Name, Hello.Kind, msg.Entries, fromTarget: true);
                break;
            case WireTypes.Response:
                if (msg.Id != null && _pending.TryRemove(msg.Id, out var tcs)) tcs.TrySetResult(msg);
                break;
            case WireTypes.CatalogChanged:
                _logs.Append(Hello.Name, "server", new LogEntry
                {
                    Type = EntryTypes.Lifecycle,
                    Level = Levels.Debug,
                    Source = "server",
                    Message = "app catalog changed (new instrumented assembly loaded)",
                });
                break;
        }
    }

    public async Task<WireMessage> RequestAsync(string op, JsonObject? args, TimeSpan timeout, CancellationToken ct)
    {
        var id = "r" + Interlocked.Increment(ref _requestIds);
        var tcs = new TaskCompletionSource<WireMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await SendAsync(new WireMessage { Type = WireTypes.Request, Id = id, Op = op, Args = args ?? new JsonObject() }, ct);
            return await tcs.Task.WaitAsync(timeout, ct);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public void Close(string reason)
    {
        _closeReason = reason;
        _cts.Cancel();
    }

    /// <summary>Sends a proper close frame ("going away") first so the target reconnects immediately, then stops.</summary>
    public void CloseGoingAway(string reason)
    {
        _closeReason = reason;
        _ = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                acquired = await _send.WaitAsync(TimeSpan.FromSeconds(2));
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, reason, cts.Token);
            }
            catch { }
            finally
            {
                if (acquired) _send.Release();
                _cts.Cancel();
            }
        });
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
                if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastReceivedTicks) > TimeSpan.FromSeconds(60).Ticks)
                {
                    _closeReason = "no traffic for 60 s";
                    _ws.Abort();
                    return;
                }
                await SendAsync(new WireMessage { Type = WireTypes.Heartbeat }, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { _ws.Abort(); }
    }

    private async Task<WireMessage?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await _ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close)
            {
                _closeReason = string.IsNullOrEmpty(_ws.CloseStatusDescription) ? "closed by target" : "closed by target: " + _ws.CloseStatusDescription;
                return null;
            }
            ms.Write(buffer, 0, r.Count);
            if (ms.Length > MaxMessageBytes) throw new InvalidOperationException("message too large");
            if (r.EndOfMessage) break;
        }
        Interlocked.Exchange(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);
        try
        {
            return JsonSerializer.Deserialize<WireMessage>(ms.GetBuffer().AsSpan(0, (int)ms.Length), Json.Options) ?? new WireMessage();
        }
        catch (JsonException ex)
        {
            _log.LogWarning("Malformed message from {Name}: {Error}", Hello.Name, ex.Message);
            return new WireMessage();
        }
    }

    private async Task SendAsync(WireMessage msg, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, Json.Options);
        await _send.WaitAsync(ct);
        try { await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
        finally { _send.Release(); }
    }

    private async Task CloseAsync(WebSocketCloseStatus status, string reason)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _ws.CloseOutputAsync(status, reason, cts.Token);
        }
        catch { }
    }

    private static string? Cap(string? s, int max) => s == null || s.Length <= max ? s : s[..max];

    public static string Sanitize(string name)
    {
        var chars = name.Trim().Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '@' ? c : '-').ToArray();
        var s = new string(chars).Trim('-');
        return s.Length == 0 ? "unnamed" : s.Length > 100 ? s[..100] : s;
    }
}
