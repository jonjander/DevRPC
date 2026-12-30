using System.Collections.Concurrent;
using System.Security.Cryptography;
using DevRpc.Protocol;
using Microsoft.Extensions.Options;

namespace DevRpc.Server;

/// <summary>Temporary storage for uploaded patch archives until the sidecar downloads them.</summary>
internal sealed class PatchStore : IDisposable
{
    private readonly string _dir;
    private readonly ConcurrentDictionary<string, Record> _patches = new();
    private readonly TimeSpan _retention;
    private readonly Timer _cleanup;

    internal sealed record Record(string Path, PatchInfo Info, DateTimeOffset Created);

    public PatchStore(IOptions<ServerOptions> options)
    {
        _retention = TimeSpan.FromMinutes(Math.Max(5, options.Value.PatchRetentionMinutes));
        _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "devrpc-patches", Environment.ProcessId.ToString());
        Directory.CreateDirectory(_dir);
        _cleanup = new Timer(_ => Cleanup(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    public async Task<PatchInfo> SaveAsync(Stream body, long maxBytes, string? target, CancellationToken ct)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var path = System.IO.Path.Combine(_dir, id + ".zip");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        try
        {
            await using (var file = File.Create(path))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = await body.ReadAsync(buffer, ct)) > 0)
                {
                    size += n;
                    if (size > maxBytes) throw new InvalidOperationException($"Patch exceeds the limit of {maxBytes / 1048576} MB.");
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                }
            }
            if (size == 0) throw new InvalidOperationException("Empty patch.");
        }
        catch
        {
            TryDelete(path);
            throw;
        }
        var info = new PatchInfo { Id = id, Target = target, Size = size, Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() };
        _patches[id] = new Record(path, info, DateTimeOffset.UtcNow);
        return info;
    }

    public bool TryGet(string id, out Record record) => _patches.TryGetValue(id, out record!);

    private void Cleanup()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _patches)
        {
            if (now - kv.Value.Created < _retention) continue;
            if (_patches.TryRemove(kv.Key, out var r)) TryDelete(r.Path);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        _cleanup.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }
}
