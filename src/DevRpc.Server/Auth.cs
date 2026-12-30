using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace DevRpc.Server;

internal enum Role
{
    None,
    /// <summary>Key bound to one target name ("dt1.…"); verified against the name in the hello / the patch.</summary>
    BoundTarget,
    /// <summary>Shared target key: any target name.</summary>
    Target,
    Agent,
}

/// <summary>
/// API keys (compared in constant time), target-bound keys derived with HMAC, and a per-IP lockout after repeated
/// failures that never blocks a request carrying a valid key.
/// </summary>
internal sealed class Auth
{
    public const string BoundPrefix = "dt1.";
    private const int MaxFailures = 20;
    private const int MaxTrackedIps = 10_000;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly byte[] _apiKeyHash;
    private readonly byte[]? _targetKeyHash;
    private readonly byte[] _bindingSecret;
    private readonly ConcurrentDictionary<string, Failures> _failures = new();
    private readonly ILogger<Auth> _log;
    private long _lastPrune;

    private sealed class Failures
    {
        public int Count;
        public DateTimeOffset WindowStart;
        public DateTimeOffset BlockedUntil;
    }

    public Auth(IOptions<ServerOptions> options, ILogger<Auth> log)
    {
        _log = log;
        var o = options.Value;
        _apiKeyHash = Hash(o.ApiKey);
        _targetKeyHash = o.TargetKey != null ? Hash(o.TargetKey) : null;
        _bindingSecret = Encoding.UTF8.GetBytes(o.TargetKey ?? o.ApiKey);
        if (o.TargetKey == null)
            log.LogWarning("DevRpc:TargetKey is not set: targets must use the agent key (full control). Set a separate target key, or give targets bound keys (devrpc target-key <name>).");
    }

    private static byte[] Hash(string s) => SHA256.HashData(Encoding.UTF8.GetBytes(s));

    public static string? ExtractKey(HttpContext ctx)
    {
        var auth = ctx.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return auth.Substring(7).Trim();
        var header = ctx.Request.Headers["X-DevRpc-Key"].ToString();
        return string.IsNullOrWhiteSpace(header) ? null : header.Trim();
    }

    /// <summary>Key that only works for the given target name. Derived from the target key, so it can be recomputed and revoked by rotating that key.</summary>
    public string DeriveTargetKey(string targetName)
    {
        using var hmac = new HMACSHA256(_bindingSecret);
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes("devrpc-target:" + targetName.ToLowerInvariant()));
        return BoundPrefix + Convert.ToBase64String(mac).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public bool VerifyBound(string key, string targetName)
        => CryptographicOperations.FixedTimeEquals(Hash(key), Hash(DeriveTargetKey(targetName)));

    /// <summary>Classifies the key. Bound keys are only format-checked here; callers verify them against the name.</summary>
    public Role Check(HttpContext ctx, out string? key)
    {
        key = ExtractKey(ctx);
        if (key == null || key.Length > 512) return Role.None;
        var h = Hash(key);
        if (CryptographicOperations.FixedTimeEquals(h, _apiKeyHash)) return Role.Agent;
        if (_targetKeyHash != null && CryptographicOperations.FixedTimeEquals(h, _targetKeyHash)) return Role.Target;
        if (key.StartsWith(BoundPrefix, StringComparison.Ordinal) && key.Length == BoundPrefix.Length + 43) return Role.BoundTarget;
        return Role.None;
    }

    public bool IsBlocked(string ip)
        => _failures.TryGetValue(ip, out var f) && f.BlockedUntil > DateTimeOffset.UtcNow;

    public void RegisterFailure(string ip)
    {
        var now = DateTimeOffset.UtcNow;
        if (_failures.Count >= MaxTrackedIps) Prune(now);
        var f = _failures.GetOrAdd(ip, _ => new Failures { WindowStart = now });
        lock (f)
        {
            if (now - f.WindowStart > Window)
            {
                f.WindowStart = now;
                f.Count = 0;
            }
            if (++f.Count == MaxFailures)
            {
                f.BlockedUntil = now + Window;
                _log.LogWarning("Blocking {Ip} for {Minutes} minutes after {Count} failed authentication attempts", ip, Window.TotalMinutes, f.Count);
            }
        }
    }

    /// <summary>Keeps the table bounded even when failures come from many addresses. At most once per 10 s.</summary>
    private void Prune(DateTimeOffset now)
    {
        var last = Interlocked.Read(ref _lastPrune);
        if (now.UtcTicks - last < TimeSpan.FromSeconds(10).Ticks || Interlocked.CompareExchange(ref _lastPrune, now.UtcTicks, last) != last) return;
        foreach (var kv in _failures)
            if (kv.Value.BlockedUntil < now && now - kv.Value.WindowStart > Window) _failures.TryRemove(kv.Key, out _);
        if (_failures.Count < MaxTrackedIps) return;
        foreach (var kv in _failures)
            if (kv.Value.BlockedUntil < now) _failures.TryRemove(kv.Key, out _);
        if (_failures.Count >= MaxTrackedIps) _failures.Clear();
    }
}
