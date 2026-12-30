using System.Collections.Concurrent;
using System.Security.Cryptography;
using DevRpc.Protocol;
using Microsoft.Extensions.Options;

namespace DevRpc.Server;

/// <summary>
/// Files on their way from a target to the agent machine. The target uploads in chunks (each request is short,
/// which keeps far below Azure's 230 s request limit and lets a broken chunk be retried); the agent downloads the
/// finished file as one stream. Content is kept on disk, never in memory, and removed after download or expiry.
/// </summary>
internal sealed class TransferStore : IDisposable
{
    private const int MaxChunkBytes = 8 * 1024 * 1024;
    private readonly string _dir;
    private readonly ConcurrentDictionary<string, Transfer> _transfers = new();
    private readonly long _maxBytes;
    private readonly Timer _cleanup;

    internal sealed class Transfer
    {
        public readonly object Lock = new();
        public TransferInfo Info = new();
        public string FilePath = "";
        public IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public DateTimeOffset LastActivity = DateTimeOffset.UtcNow;
    }

    public TransferStore(IOptions<ServerOptions> options)
    {
        _maxBytes = (long)options.Value.MaxTransferMb * 1024 * 1024;
        _dir = Path.Combine(Path.GetTempPath(), "devrpc-transfers", Environment.ProcessId.ToString());
        Directory.CreateDirectory(_dir);
        _cleanup = new Timer(_ => Cleanup(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    public long MaxBytes => _maxBytes;

    public Transfer Create(string target, string path)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var t = new Transfer
        {
            Info = new TransferInfo { Id = id, Target = target, Path = path, Name = System.IO.Path.GetFileName(path.Replace('\\', '/').TrimEnd('/')) },
            FilePath = Path.Combine(_dir, id + ".bin"),
        };
        File.Create(t.FilePath).Dispose();
        _transfers[id] = t;
        return t;
    }

    public bool TryGet(string id, out Transfer transfer) => _transfers.TryGetValue(id, out transfer!);

    /// <summary>Sets what the target announced (size, local name, zip) and marks the transfer as uploading.</summary>
    public void Begin(Transfer t, long size, string? name, bool zip, int files)
    {
        lock (t.Lock)
        {
            if (size > _maxBytes) throw new InvalidOperationException($"The file is {size / 1048576} MB; the limit is {_maxBytes / 1048576} MB (DevRpc:MaxTransferMb).");
            t.Info.Size = size;
            if (!string.IsNullOrWhiteSpace(name)) t.Info.Name = SafeName(name);
            t.Info.Zip = zip;
            t.Info.Files = files;
            t.Info.State = "uploading";
            t.LastActivity = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>Appends one chunk. Idempotent for retries of a chunk the server already has.</summary>
    public async Task<(bool Ok, long Received, string? Error)> AppendAsync(Transfer t, long offset, Stream body, CancellationToken ct)
    {
        // The host starts sending right after answering; the server may not have recorded the announced size yet.
        for (int i = 0; i < 100 && t.Info.State == "pending"; i++) await Task.Delay(50, ct);

        // Read the whole chunk first, so a broken request never leaves half a chunk behind.
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        int n;
        while ((n = await body.ReadAsync(block, ct)) > 0)
        {
            buffer.Write(block, 0, n);
            if (buffer.Length > MaxChunkBytes) return (false, t.Info.Received, $"chunk larger than {MaxChunkBytes / 1048576} MB");
        }
        lock (t.Lock)
        {
            if (t.Info.State != "uploading") return (false, t.Info.Received, "transfer is " + t.Info.State);
            if (offset + buffer.Length <= t.Info.Received) return (true, t.Info.Received, null); // retry of a chunk we have
            if (offset != t.Info.Received) return (false, t.Info.Received, $"expected offset {t.Info.Received}");
            if (t.Info.Received + buffer.Length > _maxBytes || t.Info.Received + buffer.Length > t.Info.Size)
                return (false, t.Info.Received, "more data than announced");
            using (var file = new FileStream(t.FilePath, FileMode.Append, FileAccess.Write, FileShare.Read))
                buffer.WriteTo(file);
            t.Hash.AppendData(buffer.GetBuffer(), 0, (int)buffer.Length);
            t.Info.Received += buffer.Length;
            t.LastActivity = DateTimeOffset.UtcNow;
            return (true, t.Info.Received, null);
        }
    }

    public string? Complete(Transfer t, string? sha256)
    {
        lock (t.Lock)
        {
            if (t.Info.State != "uploading") return "transfer is " + t.Info.State;
            if (t.Info.Received != t.Info.Size) return $"received {t.Info.Received} of {t.Info.Size} bytes";
            var hash = Convert.ToHexString(t.Hash.GetHashAndReset()).ToLowerInvariant();
            if (sha256 != null && !string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase))
            {
                t.Info.State = "failed";
                t.Info.Error = "checksum mismatch";
                return t.Info.Error;
            }
            t.Info.Sha256 = hash;
            t.Info.State = "complete";
            t.LastActivity = DateTimeOffset.UtcNow;
            return null;
        }
    }

    public void Fail(Transfer t, string error)
    {
        lock (t.Lock)
        {
            if (t.Info.State == "complete") return;
            t.Info.State = "failed";
            t.Info.Error = error.Length > 500 ? error[..500] : error;
        }
        TryDelete(t.FilePath);
    }

    public void Remove(string id)
    {
        if (_transfers.TryRemove(id, out var t)) TryDelete(t.FilePath);
    }

    public TransferInfo Snapshot(Transfer t)
    {
        lock (t.Lock)
        {
            return new TransferInfo
            {
                Id = t.Info.Id, Target = t.Info.Target, Path = t.Info.Path, Name = t.Info.Name, State = t.Info.State, Size = t.Info.Size,
                Received = t.Info.Received, Sha256 = t.Info.Sha256, Zip = t.Info.Zip, Files = t.Info.Files, Error = t.Info.Error,
            };
        }
    }

    private static string SafeName(string name)
    {
        var n = System.IO.Path.GetFileName(name.Replace('\\', '/'));
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        return string.IsNullOrWhiteSpace(n) ? "download.bin" : n;
    }

    private void Cleanup()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _transfers)
        {
            // Finished transfers wait 2 h for the agent; stalled uploads are dropped after 15 minutes.
            var limit = kv.Value.Info.State == "complete" ? TimeSpan.FromHours(2) : TimeSpan.FromMinutes(15);
            if (now - kv.Value.LastActivity > limit) Remove(kv.Key);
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
