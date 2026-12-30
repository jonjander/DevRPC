using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DevRpc.Protocol;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace DevRpc.Server;

/// <summary>The DevRpc CC server: targets dial in over WebSocket, the agent side uses the REST API.</summary>
public static class ServerApp
{
    public static readonly string Version =
        typeof(ServerApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;

    /// <summary>Operations that change state on the target; they are recorded in the timeline.</summary>
    private static readonly HashSet<string> AuditedOps = new(StringComparer.Ordinal)
    {
        Ops.Invoke, Ops.Set, Ops.Watch, Ops.Configure, Ops.Start, Ops.Stop, Ops.Restart, Ops.Deploy, Ops.Rollback, Ops.Shell,
    };

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddOptions<ServerOptions>().Bind(builder.Configuration.GetSection(ServerOptions.Section)).PostConfigure(o => o.Validate());
        builder.Services.AddSingleton<Auth>();
        builder.Services.AddSingleton<LogStore>();
        builder.Services.AddSingleton<TargetRegistry>();
        builder.Services.AddSingleton<PatchStore>();
        builder.Services.AddSingleton<TransferStore>();
        builder.Services.AddSingleton<TunnelBroker>();
        builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);
        configure?.Invoke(builder);

        var app = builder.Build();
        var options = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value; // validates at startup
        var registry = app.Services.GetRequiredService<TargetRegistry>();
        app.Lifetime.ApplicationStopping.Register(() => registry.CloseAll("server is restarting"));

        if (options.TrustForwardedHeaders)
        {
            var fwd = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, ForwardLimit = 1 };
            fwd.KnownIPNetworks.Clear();
            fwd.KnownProxies.Clear();
            app.UseForwardedHeaders(fwd);
        }
        app.Use(SecurityHeaders);
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.Use(AuthMiddleware);
        Map(app, options);
        return app;
    }

    private static Task SecurityHeaders(HttpContext ctx, RequestDelegate next)
    {
        var h = ctx.Response.Headers;
        h["X-Content-Type-Options"] = "nosniff";
        h["Referrer-Policy"] = "no-referrer";
        h["X-Frame-Options"] = "DENY";
        h["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        h["Cache-Control"] = "no-store";
        return next(ctx);
    }

    private static async Task AuthMiddleware(HttpContext ctx, RequestDelegate next)
    {
        var path = ctx.Request.Path;
        if (!path.StartsWithSegments("/api") && !path.StartsWithSegments("/ws"))
        {
            await next(ctx);
            return;
        }
        var auth = ctx.RequestServices.GetRequiredService<Auth>();
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
        var role = auth.Check(ctx, out var key);
        if (role == Role.None)
        {
            // A valid key always gets through; only failing clients are throttled.
            if (auth.IsBlocked(ip))
            {
                ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await ctx.Response.WriteAsJsonAsync(new { error = "Too many failed authentication attempts. Try again later." });
                return;
            }
            auth.RegisterFailure(ip);
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(new { error = "Missing or invalid API key." });
            return;
        }
        bool targetPath = path.StartsWithSegments("/ws")
                          || (HttpMethods.IsGet(ctx.Request.Method) && path.StartsWithSegments("/api/patches"))
                          || IsTransferUpload(ctx.Request.Method, path);
        if (role != Role.Agent && !targetPath)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "A target key cannot use this endpoint." });
            return;
        }
        ctx.Items[RoleItem] = role;
        if (role == Role.BoundTarget) ctx.Items[BoundKeyItem] = key;
        await next(ctx);
    }

    /// <summary>The calls a target makes to deliver a file the agent asked for: PUT .../content, POST .../complete|fail.</summary>
    private static bool IsTransferUpload(string method, PathString path)
    {
        var p = path.Value ?? "";
        if (!p.StartsWith("/api/transfers/", StringComparison.Ordinal)) return false;
        return HttpMethods.IsPut(method) && p.EndsWith("/content", StringComparison.Ordinal)
               || HttpMethods.IsPost(method) && (p.EndsWith("/complete", StringComparison.Ordinal) || p.EndsWith("/fail", StringComparison.Ordinal));
    }

    private const string RoleItem = "devrpc.role";
    private const string BoundKeyItem = "devrpc.boundKey";

    private static IResult J(object? value, int status = 200) => Results.Json(value, Json.Options, statusCode: status);

    private static void Map(WebApplication app, ServerOptions options)
    {
        app.MapGet("/health", () => J(new { status = "ok", version = Version }));

        // Dashboard: static files embedded in this assembly. The page calls the API with the key the user types in.
        app.MapGet("/", () => Dashboard("index.html", "text/html; charset=utf-8"));
        app.MapGet("/app.js", () => Dashboard("app.js", "text/javascript; charset=utf-8"));
        app.MapGet("/app.css", () => Dashboard("app.css", "text/css; charset=utf-8"));

        // ---- targets (apps and devrpc-host) ------------------------------------------------------
        app.Map("/ws", async (HttpContext ctx, TargetRegistry registry, LogStore logs, Auth auth, ILoggerFactory lf) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("WebSocket expected");
                return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var socket = new TargetSocket(ws, ctx.Connection.RemoteIpAddress?.ToString() ?? "?", registry, logs, auth,
                ctx.Items[BoundKeyItem] as string, lf.CreateLogger("DevRpc.Target"));
            await socket.RunAsync(ctx.RequestAborted);
        });

        // ---- agent API ----------------------------------------------------------------------------
        app.MapGet("/api/info", (TargetRegistry registry, LogStore logs) => J(new ServerInfo
        {
            Version = Version,
            StartedAt = StartedAt,
            Targets = registry.Count,
            LatestSeq = logs.Latest,
            LogCapacity = logs.Capacity,
        }));

        app.MapGet("/api/targets", (TargetRegistry registry) => J(registry.Snapshot()));

        app.MapGet("/api/targets/{name}", (string name, TargetRegistry registry) =>
        {
            var t = registry.Snapshot().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            return t == null ? J(new { error = $"Unknown target '{name}'." }, 404) : J(t);
        });

        // For the dashboard: the target key to hand out (agent key only; the agent key is the stronger one anyway).
        app.MapGet("/api/keys", () => J(new { targetKey = options.TargetKey }));

        // A key that only works for one target name: give it to machines you don't fully trust.
        app.MapGet("/api/targets/{name}/key", (string name, Auth auth) =>
        {
            var sanitized = TargetSocket.Sanitize(name);
            return J(new { name = sanitized, key = auth.DeriveTargetKey(sanitized) });
        });

        app.MapDelete("/api/targets/{name}", (string name, TargetRegistry registry) =>
            registry.Forget(name) ? J(new { removed = name }) : J(new { error = $"'{name}' is unknown or still connected." }, 409));

        app.MapPost("/api/targets/{name}/{endpoint}/rpc", async (string name, string endpoint, HttpContext ctx, TargetRegistry registry, LogStore logs) =>
        {
            RpcRequest? req;
            try { req = await JsonSerializer.DeserializeAsync<RpcRequest>(ctx.Request.Body, Json.Options, ctx.RequestAborted); }
            catch (JsonException ex) { return J(new RpcResponse { Ok = false, Error = "Invalid request body: " + ex.Message }, 400); }
            if (req == null || string.IsNullOrWhiteSpace(req.Op)) return J(new RpcResponse { Ok = false, Error = "'op' is required." }, 400);
            var kind = endpoint == EndpointKinds.Host ? EndpointKinds.Host : endpoint == EndpointKinds.App ? EndpointKinds.App : null;
            if (kind == null) return J(new RpcResponse { Ok = false, Error = "endpoint must be 'app' or 'host'." }, 400);

            var socket = registry.GetSocket(name, kind);
            if (socket == null)
            {
                var why = registry.Exists(name) ? $"The {kind} endpoint of '{name}' is not connected." : $"Unknown target '{name}'.";
                if (kind == EndpointKinds.Host) why += " (Is devrpc-host running on the target machine?)";
                return J(new RpcResponse { Ok = false, Error = why });
            }

            var timeout = TimeSpan.FromMilliseconds(Math.Clamp(req.TimeoutMs ?? options.DefaultRpcTimeoutMs, 100, options.MaxRpcTimeoutMs));
            var sw = Stopwatch.StartNew();
            RpcResponse response;
            try
            {
                var res = await socket.RequestAsync(req.Op, req.Args, timeout, ctx.RequestAborted);
                response = new RpcResponse { Ok = res.Ok == true, Result = res.Result, Error = res.Error };
            }
            catch (TimeoutException)
            {
                response = new RpcResponse { Ok = false, Error = $"No answer from the {kind} within {timeout.TotalSeconds:0.#} s." };
            }
            catch (OperationCanceledException)
            {
                response = new RpcResponse { Ok = false, Error = "Request cancelled." };
            }
            catch (Exception ex)
            {
                response = new RpcResponse { Ok = false, Error = ex.Message };
            }
            response.DurationMs = sw.ElapsedMilliseconds;

            if (AuditedOps.Contains(req.Op))
            {
                var what = DescribeRequest(req);
                logs.Append(socket.Hello.Name, "server", new LogEntry
                {
                    Type = EntryTypes.Rpc,
                    Level = response.Ok ? Levels.Info : Levels.Warn,
                    Source = "agent",
                    Message = $"agent → {kind}: {what} → {(response.Ok ? "ok" : "failed: " + response.Error)} ({response.DurationMs} ms)",
                    Data = new JsonObject { ["op"] = req.Op, ["args"] = req.Args?.DeepClone() },
                });
            }
            return J(response);
        });

        app.MapGet("/api/logs", async (HttpContext ctx, LogStore logs) =>
        {
            var q = ctx.Request.Query;
            LogQuery query;
            try
            {
                query = new LogQuery
                {
                    Target = Str(q["target"]),
                    After = long.TryParse(q["after"], out var after) ? after : 0,
                    Limit = int.TryParse(q["limit"], out var limit) ? limit : 100,
                    MinLevel = Str(q["minLevel"]),
                    Types = Set(q["types"]),
                    Sources = Set(q["sources"]),
                    Origin = Str(q["origin"]),
                    Contains = Str(q["contains"]),
                    Regex = Str(q["regex"]) is { } rx ? new Regex(rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)) : null,
                    Tail = string.Equals(q["tail"], "true", StringComparison.OrdinalIgnoreCase),
                };
            }
            catch (ArgumentException ex)
            {
                return J(new { error = "Invalid regex: " + ex.Message }, 400);
            }
            var wait = TimeSpan.FromSeconds(Math.Clamp(double.TryParse(q["wait"], System.Globalization.CultureInfo.InvariantCulture, out var w) ? w : 0, 0, 120));
            try
            {
                return J(await logs.QueryAsync(query, wait, ctx.RequestAborted));
            }
            catch (RegexMatchTimeoutException)
            {
                return J(new { error = "Regex too slow." }, 400);
            }
        });

        app.MapDelete("/api/logs", (HttpContext ctx, LogStore logs) =>
        {
            logs.Clear(Str(ctx.Request.Query["target"]));
            return J(new { cleared = true });
        });

        app.MapPost("/api/patches", async (HttpContext ctx, PatchStore patches) =>
        {
            var max = (long)options.MaxPatchMb * 1024 * 1024;
            var feature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = max;
            var target = Str(ctx.Request.Query["target"]);
            try
            {
                return J(await patches.SaveAsync(ctx.Request.Body, max, target != null ? TargetSocket.Sanitize(target) : null, ctx.RequestAborted));
            }
            catch (InvalidOperationException ex)
            {
                return J(new { error = ex.Message }, 400);
            }
        });

        app.MapGet("/api/patches/{id}", (string id, HttpContext ctx, PatchStore patches, Auth auth) =>
        {
            if (!patches.TryGet(id, out var r)) return J(new { error = "Unknown or expired patch." }, 404);
            // A target-bound key may only fetch patches uploaded for its own target.
            if (ctx.Items[BoundKeyItem] is string bound && (r.Info.Target == null || !auth.VerifyBound(bound, r.Info.Target)))
                return J(new { error = "This key may not download this patch." }, 403);
            return Results.File(r.Path, "application/zip", id + ".zip");
        });

        MapTransfers(app);
        MapTunnels(app);
    }

    // ---- files from targets to the agent (download_file / devrpc pull) ------------------------------------
    private static void MapTransfers(WebApplication app)
    {
        // Agent: start. The host validates the path, prepares the file (or a zip) and then uploads it in chunks.
        app.MapPost("/api/transfers", async (HttpContext ctx, TransferStore transfers, TargetRegistry registry, LogStore logs) =>
        {
            TransferRequest? req;
            try { req = await JsonSerializer.DeserializeAsync<TransferRequest>(ctx.Request.Body, Json.Options, ctx.RequestAborted); }
            catch (JsonException ex) { return J(new { error = "Invalid request body: " + ex.Message }, 400); }
            if (req == null || string.IsNullOrWhiteSpace(req.Target) || string.IsNullOrWhiteSpace(req.Path)) return J(new { error = "'target' and 'path' are required." }, 400);
            var socket = registry.GetSocket(req.Target, EndpointKinds.Host);
            if (socket == null) return J(new { error = $"The host endpoint (devrpc-host) of '{req.Target}' is not connected; files are fetched through it." }, 409);

            var t = transfers.Create(socket.Hello.Name, req.Path);
            WireMessage res;
            try
            {
                // Zipping a directory happens before the answer, so allow some time.
                res = await socket.RequestAsync(Ops.Upload, new JsonObject { ["transferId"] = t.Info.Id, ["path"] = req.Path, ["maxBytes"] = transfers.MaxBytes },
                    TimeSpan.FromSeconds(180), ctx.RequestAborted);
            }
            catch (Exception ex)
            {
                transfers.Remove(t.Info.Id);
                return J(new { error = ex is TimeoutException ? "devrpc-host did not answer in time." : ex.Message }, 502);
            }
            if (res.Ok != true)
            {
                transfers.Remove(t.Info.Id);
                return J(new { error = res.Error ?? "devrpc-host refused the request." }, 422);
            }
            var r = res.Result as JsonObject;
            try
            {
                transfers.Begin(t, (long?)Json.GetInt(r, "size") ?? r?["size"]?.GetValue<long>() ?? 0, Json.GetString(r, "name"), Json.GetBool(r, "zip") ?? false, Json.GetInt(r, "files") ?? 1);
            }
            catch (InvalidOperationException ex)
            {
                transfers.Fail(t, ex.Message);
                return J(new { error = ex.Message }, 413);
            }
            logs.Append(socket.Hello.Name, "server", new LogEntry
            {
                Type = EntryTypes.Rpc, Level = Levels.Info, Source = "agent",
                Message = $"agent → host: download {Short(req.Path)} ({t.Info.Size} bytes{(t.Info.Zip ? $", zip of {t.Info.Files} files" : "")})",
            });
            return J(transfers.Snapshot(t));
        });

        app.MapGet("/api/transfers/{id}", (string id, TransferStore transfers) =>
            transfers.TryGet(id, out var t) ? J(transfers.Snapshot(t)) : J(new { error = "Unknown or expired transfer." }, 404));

        app.MapGet("/api/transfers/{id}/content", (string id, TransferStore transfers) =>
        {
            if (!transfers.TryGet(id, out var t)) return J(new { error = "Unknown or expired transfer." }, 404);
            var info = transfers.Snapshot(t);
            if (info.State != "complete") return J(new { error = "The transfer is " + info.State + "." }, 409);
            return Results.File(t.FilePath, "application/octet-stream", info.Name, enableRangeProcessing: true);
        });

        app.MapDelete("/api/transfers/{id}", (string id, TransferStore transfers) =>
        {
            transfers.Remove(id);
            return J(new { removed = id });
        });

        // Target: one chunk.
        app.MapPut("/api/transfers/{id}/content", async (string id, long offset, HttpContext ctx, TransferStore transfers, Auth auth) =>
        {
            if (!transfers.TryGet(id, out var t)) return J(new { error = "Unknown or expired transfer." }, 404);
            if (ctx.Items[BoundKeyItem] is string bound && !auth.VerifyBound(bound, t.Info.Target)) return J(new { error = "This key may not upload to this transfer." }, 403);
            var feature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = 9 * 1024 * 1024;
            var (ok, received, error) = await transfers.AppendAsync(t, offset, ctx.Request.Body, ctx.RequestAborted);
            return ok ? J(new { received }) : J(new { error, received }, 409);
        });

        app.MapPost("/api/transfers/{id}/complete", (string id, string? sha256, HttpContext ctx, TransferStore transfers, Auth auth) =>
        {
            if (!transfers.TryGet(id, out var t)) return J(new { error = "Unknown or expired transfer." }, 404);
            if (ctx.Items[BoundKeyItem] is string bound && !auth.VerifyBound(bound, t.Info.Target)) return J(new { error = "This key may not complete this transfer." }, 403);
            var error = transfers.Complete(t, sha256);
            return error == null ? J(transfers.Snapshot(t)) : J(new { error }, 409);
        });

        app.MapPost("/api/transfers/{id}/fail", async (string id, HttpContext ctx, TransferStore transfers, Auth auth) =>
        {
            if (!transfers.TryGet(id, out var t)) return J(new { error = "Unknown or expired transfer." }, 404);
            if (ctx.Items[BoundKeyItem] is string bound && !auth.VerifyBound(bound, t.Info.Target)) return J(new { error = "This key may not change this transfer." }, 403);
            string reason;
            using (var reader = new StreamReader(ctx.Request.Body)) reason = await reader.ReadToEndAsync(ctx.RequestAborted);
            transfers.Fail(t, string.IsNullOrWhiteSpace(reason) ? "upload failed" : reason);
            return J(new { failed = id });
        });
    }

    // ---- TCP tunnels into the target's network ----------------------------------------------------------------
    private static void MapTunnels(WebApplication app)
    {
        // Agent side: WebSocket. Failures are answered before the upgrade, with the reason in X-DevRpc-Error.
        app.Map("/api/tunnel", async (HttpContext ctx, TargetRegistry registry, TunnelBroker broker, LogStore logs) =>
        {
            IResult Fail(int status, string error)
            {
                // URL-encoded: header values must be ASCII and OS messages are often localized (å, ö ...).
                ctx.Response.Headers["X-DevRpc-Error"] = Uri.EscapeDataString(error.Length > 300 ? error[..300] : error);
                return J(new { error }, status);
            }

            if (!ctx.WebSockets.IsWebSocketRequest) return Fail(400, "WebSocket expected.");
            var target = Str(ctx.Request.Query["target"]);
            var host = Str(ctx.Request.Query["host"]);
            if (target == null || host == null || !int.TryParse(ctx.Request.Query["port"], out var port) || port is < 1 or > 65535)
                return Fail(400, "'target', 'host' and 'port' (1-65535) are required.");
            if (host.Length > 253 || host.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '_'))) return Fail(400, "Invalid host name.");
            var socket = registry.GetSocket(target, EndpointKinds.Host);
            if (socket == null) return Fail(409, $"The host endpoint (devrpc-host) of '{target}' is not connected; tunnels go through it.");
            var open = broker.TryOpen(socket.Hello.Name);
            if (open == null) return Fail(429, "Too many open tunnels for this target.");
            var (id, pending) = open.Value;
            try
            {
                var res = await socket.RequestAsync(Ops.Tunnel, new JsonObject { ["id"] = id, ["host"] = host, ["port"] = port }, TimeSpan.FromSeconds(25), ctx.RequestAborted);
                if (res.Ok != true) return Fail(502, res.Error ?? "devrpc-host could not open the tunnel.");
                WebSocket hostWs;
                try { hostWs = await pending.HostSocket.Task.WaitAsync(TimeSpan.FromSeconds(20), ctx.RequestAborted); }
                catch (TimeoutException) { return Fail(504, "devrpc-host did not connect the tunnel back to the server."); }

                using var agentWs = await ctx.WebSockets.AcceptWebSocketAsync();
                logs.Append(socket.Hello.Name, "server", new LogEntry { Type = EntryTypes.Rpc, Level = Levels.Info, Source = "agent", Message = $"agent → host: tunnel to {host}:{port} opened" });
                var (up, down) = await TunnelBroker.RelayAsync(agentWs, hostWs, ctx.RequestAborted);
                logs.Append(socket.Hello.Name, "server", new LogEntry { Type = EntryTypes.Rpc, Level = Levels.Debug, Source = "agent", Message = $"agent → host: tunnel to {host}:{port} closed ({up} bytes sent, {down} received)" });
                await TunnelBroker.CloseQuietly(agentWs, "tunnel closed");
                return Results.Empty;
            }
            catch (TimeoutException)
            {
                return Fail(504, "devrpc-host did not answer in time.");
            }
            finally
            {
                pending.Done.TrySetResult();
                broker.Forget(id);
                broker.Release(socket.Hello.Name);
            }
        });

        // Target side: devrpc-host dials back after connecting to host:port.
        app.Map("/ws/tunnel/{id}", async (string id, HttpContext ctx, TunnelBroker broker, Auth auth) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) return J(new { error = "WebSocket expected." }, 400);
            if (!broker.TryClaim(id, out var pending)) return J(new { error = "Unknown tunnel." }, 404);
            if (ctx.Items[BoundKeyItem] is string bound && !auth.VerifyBound(bound, pending.Target)) return J(new { error = "This key may not serve this tunnel." }, 403);
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            pending.HostSocket.TrySetResult(ws);
            try { await pending.Done.Task.WaitAsync(ctx.RequestAborted); } catch (OperationCanceledException) { }
            return Results.Empty;
        });
    }

    private static IResult Dashboard(string file, string contentType)
    {
        var stream = typeof(ServerApp).Assembly.GetManifestResourceStream("dashboard/" + file);
        return stream == null ? Results.NotFound() : Results.Stream(stream, contentType);
    }

    private static string DescribeRequest(RpcRequest req)
    {
        var a = req.Args;
        var member = Json.GetString(a, "member") ?? Json.GetString(a, "path");
        var text = req.Op + (member != null ? " " + member : "");
        if (req.Op == Ops.Set && a != null && a.TryGetPropertyValue("value", out var v)) text += " = " + Short(v?.ToJsonString() ?? "null");
        if (req.Op == Ops.Invoke && a != null && a.TryGetPropertyValue("args", out var args) && args != null) text += " " + Short(args.ToJsonString());
        if (req.Op == Ops.Watch) text += Json.GetBool(a, "on") == false ? " off" : " on";
        if (req.Op == Ops.Shell) text += ": " + Short(Json.GetString(a, "command") ?? "");
        return text;
    }

    private static string Short(string s) => s.Length > 200 ? s[..200] + "…" : s;

    private static string? Str(Microsoft.Extensions.Primitives.StringValues v) => string.IsNullOrWhiteSpace(v) ? null : v.ToString();

    private static HashSet<string>? Set(Microsoft.Extensions.Primitives.StringValues v)
    {
        var s = Str(v);
        if (s == null) return null;
        return new HashSet<string>(s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
    }
}
