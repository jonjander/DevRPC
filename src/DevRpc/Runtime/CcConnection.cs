using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>
    /// Outbound WebSocket link to the CC server. Dials out (so it works from private networks behind
    /// NAT/firewalls), reconnects with backoff, ships buffered log entries and answers requests.
    /// Shared by the in-process library and the devrpc-host sidecar.
    /// </summary>
    internal sealed class CcConnection : IDisposable
    {
        public delegate Task<JsonNode?> RequestHandler(string op, JsonObject args, CancellationToken ct);

        private const int MaxMessageBytes = 32 * 1024 * 1024;
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan DeadAfter = TimeSpan.FromSeconds(60);

        private readonly Uri _uri;
        private readonly string _key;
        private readonly Func<HelloInfo> _hello;
        private readonly RequestHandler _handler;
        private readonly LogBuffer _logs;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _drainLock = new SemaphoreSlim(1, 1);
        private readonly Random _random = new Random();

        private volatile ClientWebSocket? _ws;
        private Task? _loop;
        private long _lastReceivedTicks;
        private long _lastSentTicks;
        private volatile bool _connected;

        public CcConnection(string url, string key, Func<HelloInfo> hello, RequestHandler handler, LogBuffer logs)
        {
            _uri = ToWebSocketUri(url);
            _key = key;
            _hello = hello;
            _handler = handler;
            _logs = logs;
        }

        public bool IsConnected => _connected;

        public Uri Uri => _uri;

        /// <summary>Raised on connect (true) and disconnect (false). Never throws into the loop.</summary>
        public event Action<bool>? StateChanged;

        /// <summary>Converts "https://host" / "http://host:5080" / "wss://host/ws" into the /ws endpoint.</summary>
        public static Uri ToWebSocketUri(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("CC server URL is empty.");
            var u = new Uri(url.Trim(), UriKind.Absolute);
            var b = new UriBuilder(u);
            if (u.Scheme == "https") b.Scheme = "wss";
            else if (u.Scheme == "http") b.Scheme = "ws";
            else if (u.Scheme != "ws" && u.Scheme != "wss") throw new ArgumentException("Unsupported URL scheme: " + u.Scheme);
            if (b.Port == 443 && b.Scheme == "wss" || b.Port == 80 && b.Scheme == "ws") b.Port = -1;
            var path = b.Path.TrimEnd('/');
            if (!path.EndsWith("/ws", StringComparison.OrdinalIgnoreCase)) path += "/ws";
            b.Path = path;
            return b.Uri;
        }

        /// <summary>The HTTP(S) base URL of the CC server (no trailing slash).</summary>
        public static Uri ToHttpBase(string url)
        {
            var ws = ToWebSocketUri(url);
            var b = new UriBuilder(ws) { Scheme = ws.Scheme == "wss" ? "https" : "http" };
            if (b.Port == 443 && b.Scheme == "https" || b.Port == 80 && b.Scheme == "http") b.Port = -1;
            var path = b.Path;
            path = path.Substring(0, path.Length - 3); // strip "/ws"
            b.Path = path.Length == 0 ? "/" : path;
            return b.Uri;
        }

        public void Start()
        {
            if (_loop != null) return;
            _loop = Task.Run(RunAsync);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _ws?.Abort(); } catch { }
        }

        /// <summary>Best-effort: closes the socket gracefully after flushing logs.</summary>
        public async Task StopAsync(TimeSpan timeout)
        {
            try { await FlushAsync(timeout).ConfigureAwait(false); } catch { }
            var ws = _ws;
            try
            {
                if (ws != null && ws.State == WebSocketState.Open)
                {
                    using (var cts = new CancellationTokenSource(timeout))
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "stopping", cts.Token).ConfigureAwait(false);
                }
            }
            catch { }
            Dispose();
        }

        /// <summary>Sends everything buffered right now (used before the process exits).</summary>
        public async Task FlushAsync(TimeSpan timeout)
        {
            var ws = _ws;
            if (ws == null || !_connected) return;
            using (var cts = new CancellationTokenSource(timeout))
            {
                try { await DrainLogsAsync(ws, cts.Token, untilEmpty: true).ConfigureAwait(false); }
                catch { }
            }
        }

        public void NotifyCatalogChanged()
        {
            var ws = _ws;
            if (ws == null || !_connected) return;
            _ = SafeSendAsync(ws, new WireMessage { Type = WireTypes.CatalogChanged }, _cts.Token);
        }

        private async Task RunAsync()
        {
            int attempt = 0;
            while (!_cts.IsCancellationRequested)
            {
                bool unauthorized = false;
                try
                {
                    using (var ws = new ClientWebSocket())
                    {
                        ws.Options.SetRequestHeader("Authorization", "Bearer " + _key);
                        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                        {
                            connectCts.CancelAfter(TimeSpan.FromSeconds(20));
                            await ws.ConnectAsync(_uri, connectCts.Token).ConfigureAwait(false);
                        }

                        _ws = ws;
                        Touch(ref _lastReceivedTicks);
                        await SendAsync(ws, new WireMessage { Type = WireTypes.Hello, Hello = _hello() }, _cts.Token).ConfigureAwait(false);
                        attempt = 0;
                        SetConnected(true);
                        SelfLog.Info("connected to " + _uri);

                        using (var session = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                        {
                            var receive = ReceiveLoopAsync(ws, session.Token);
                            var send = SendLoopAsync(ws, session.Token);
                            var first = await Task.WhenAny(receive, send).ConfigureAwait(false);
                            session.Cancel();
                            try { ws.Abort(); } catch { }
                            try { await Task.WhenAll(receive, send).ConfigureAwait(false); } catch { }
                            if (first.IsFaulted && first.Exception != null && !_cts.IsCancellationRequested)
                                SelfLog.Write("connection lost: " + Describe(first.Exception.GetBaseException()));
                            else if (!_cts.IsCancellationRequested && ws.CloseStatus == WebSocketCloseStatus.PolicyViolation)
                                SelfLog.Write("rejected by the CC server: " + ws.CloseStatusDescription); // e.g. name already in use
                            else if (!_cts.IsCancellationRequested)
                                SelfLog.Info("connection closed by server");
                        }
                    }
                }
                catch (Exception ex) when (!_cts.IsCancellationRequested)
                {
                    // .NET: "status code '401'"; .NET Framework: "(401) Unauthorized". Port numbers must not match.
                    var text = ex.ToString();
                    unauthorized = text.IndexOf("'401'", StringComparison.Ordinal) >= 0 || text.IndexOf("'403'", StringComparison.Ordinal) >= 0
                                   || text.IndexOf("(401)", StringComparison.Ordinal) >= 0 || text.IndexOf("(403)", StringComparison.Ordinal) >= 0;
                    SelfLog.Write(unauthorized
                        ? "CC server rejected the API key (401/403). Check DEVRPC_KEY. Retrying in 60 s."
                        : "cannot reach CC server " + _uri + ": " + Describe(ex));
                }
                catch
                {
                    // cancelled
                }
                finally
                {
                    _ws = null;
                    SetConnected(false);
                }

                if (_cts.IsCancellationRequested) break;
                var delay = unauthorized ? TimeSpan.FromSeconds(60) : Backoff(attempt++);
                try { await Task.Delay(delay, _cts.Token).ConfigureAwait(false); }
                catch { break; }
            }
        }

        private TimeSpan Backoff(int attempt)
        {
            int[] steps = { 1, 2, 4, 8, 15, 30 };
            var s = steps[Math.Min(attempt, steps.Length - 1)];
            double jitter;
            lock (_random) jitter = 0.8 + _random.NextDouble() * 0.4;
            return TimeSpan.FromSeconds(s * jitter);
        }

        private void SetConnected(bool connected)
        {
            if (_connected == connected) return;
            _connected = connected;
            try { StateChanged?.Invoke(connected); } catch { }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            using (var ms = new MemoryStream())
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buffer, 0, r.Count);
                        if (ms.Length > MaxMessageBytes) throw new InvalidOperationException("Message from server too large.");
                    } while (!r.EndOfMessage);

                    Touch(ref _lastReceivedTicks);
                    WireMessage? msg;
                    try
                    {
                        msg = JsonSerializer.Deserialize<WireMessage>(new ReadOnlySpan<byte>(ms.GetBuffer(), 0, (int)ms.Length), Json.Options);
                    }
                    catch (Exception ex)
                    {
                        SelfLog.Write("ignoring malformed message from server: " + ex.Message);
                        continue;
                    }
                    if (msg == null) continue;
                    if (msg.Type == WireTypes.Request && msg.Id != null)
                    {
                        var request = msg;
                        _ = Task.Run(() => HandleRequestAsync(ws, request, ct));
                    }
                }
            }
        }

        private async Task HandleRequestAsync(ClientWebSocket ws, WireMessage request, CancellationToken ct)
        {
            var response = new WireMessage { Type = WireTypes.Response, Id = request.Id };
            try
            {
                var result = await _handler(request.Op ?? "", request.Args ?? new JsonObject(), ct).ConfigureAwait(false);
                response.Ok = true;
                response.Result = result;
            }
            catch (RpcException ex)
            {
                response.Ok = false;
                response.Error = ex.Message;
            }
            catch (Exception ex)
            {
                response.Ok = false;
                response.Error = ex.GetType().Name + ": " + ex.Message;
            }
            await SafeSendAsync(ws, response, ct).ConfigureAwait(false);
        }

        private async Task SendLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                await DrainLogsAsync(ws, ct, untilEmpty: false).ConfigureAwait(false);

                if (Elapsed(_lastSentTicks) > HeartbeatInterval)
                    await SendAsync(ws, new WireMessage { Type = WireTypes.Heartbeat }, ct).ConfigureAwait(false);

                if (Elapsed(_lastReceivedTicks) > DeadAfter)
                    throw new TimeoutException("No traffic from the CC server for " + (int)DeadAfter.TotalSeconds + " s.");

                await _logs.WaitAsync(250, ct).ConfigureAwait(false);
                // Small batching window so bursts go out in one frame.
                await Task.Delay(30, ct).ConfigureAwait(false);
            }
        }

        private async Task DrainLogsAsync(ClientWebSocket ws, CancellationToken ct, bool untilEmpty)
        {
            await _drainLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                while (true)
                {
                    var batch = _logs.Take(500);
                    if (batch.Count == 0) return;
                    try
                    {
                        await SendAsync(ws, new WireMessage { Type = WireTypes.Logs, Entries = batch }, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        _logs.Requeue(batch);
                        throw;
                    }
                    if (!untilEmpty && batch.Count < 500) return;
                }
            }
            finally
            {
                _drainLock.Release();
            }
        }

        private async Task SafeSendAsync(ClientWebSocket ws, WireMessage msg, CancellationToken ct)
        {
            try { await SendAsync(ws, msg, ct).ConfigureAwait(false); }
            catch (Exception ex) { SelfLog.Write("send failed: " + Describe(ex)); }
        }

        private async Task SendAsync(ClientWebSocket ws, WireMessage msg, CancellationToken ct)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, Json.Options);
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                Touch(ref _lastSentTicks);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private static void Touch(ref long ticks) => Interlocked.Exchange(ref ticks, DateTime.UtcNow.Ticks);

        private static TimeSpan Elapsed(long ticks) => TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Interlocked.Read(ref ticks));

        private static string Describe(Exception ex)
        {
            var e = ex;
            var sb = new StringBuilder(e.Message);
            while (e.InnerException != null && sb.Length < 400)
            {
                e = e.InnerException;
                sb.Append(" -> ").Append(e.Message);
            }
            return sb.ToString();
        }
    }
}
