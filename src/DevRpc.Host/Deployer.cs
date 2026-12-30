using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DevRpc.Protocol;

namespace DevRpc.Host;

/// <summary>
/// Applies patch archives to the app directory: download, verify, stop, back up, extract, start, verify.
/// Every deployment can be rolled back exactly (modified files restored, added files removed).
/// </summary>
internal sealed class Deployer
{
    private readonly SidecarOptions _o;
    private readonly IAppControl _app;
    private readonly HttpClient _http;
    private readonly Action<LogEntry> _emit;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (long Length, DateTime Mtime, string Hash)> _hashCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _historyFile;
    private readonly string _backupRoot;

    internal sealed class Deployment
    {
        public string Id { get; set; } = "";
        public DateTimeOffset At { get; set; }
        public string? PatchId { get; set; }
        public string? Sha256 { get; set; }
        public string? Note { get; set; }
        public List<string> Added { get; set; } = new();
        public List<string> Modified { get; set; } = new();
        public List<string> Deleted { get; set; } = new();
        public string BackupDir { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTimeOffset? RolledBackAt { get; set; }
    }

    public Deployer(SidecarOptions options, IAppControl app, Action<LogEntry> emit)
    {
        _o = options;
        _app = app;
        _emit = emit;
        _http = ServerHttp.Create(options, TimeSpan.FromMinutes(10));
        _historyFile = Path.Combine(options.DataDir, "deployments.json");
        _backupRoot = Path.Combine(options.DataDir, "backups");
        Directory.CreateDirectory(_backupRoot);
    }

    // --------------------------------------------------------------------------------- manifest

    public JsonObject Manifest(JsonObject args)
    {
        var sub = Json.GetString(args, "subDir");
        var root = ResolveInApp(sub ?? ".");
        var files = new JsonArray();
        long total = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (SidecarOptions.IsInside(path, _o.DataDir)) continue;
            var rel = Rel(root, path);
            if (rel.StartsWith(".git/", StringComparison.Ordinal)) continue;
            var info = new FileInfo(path);
            var length = Files.FileLength(info);
            string hash;
            try { hash = Hash(info); }
            catch (IOException) { hash = "locked"; }
            total += length;
            files.Add(new JsonObject { ["path"] = rel, ["size"] = length, ["sha256"] = hash });
        }
        return new JsonObject { ["root"] = root, ["count"] = files.Count, ["totalBytes"] = total, ["files"] = files };
    }

    private string Hash(FileInfo info)
    {
        lock (_hashCache)
        {
            if (_hashCache.TryGetValue(info.FullName, out var c) && c.Length == Files.FileLength(info) && c.Mtime == info.LastWriteTimeUtc) return c.Hash;
        }
        using var s = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var h = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
        lock (_hashCache) _hashCache[info.FullName] = (s.Length, info.LastWriteTimeUtc, h);
        return h;
    }

    // ----------------------------------------------------------------------------------- deploy

    /// <summary>
    /// Serializes everything that starts, stops or changes the app (deploy, rollback, start, stop, restart),
    /// so a restart request can never run in the middle of a deployment.
    /// </summary>
    public async Task<T> ExclusiveAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await action(); }
        finally { _gate.Release(); }
    }

    public async Task<JsonObject> DeployAsync(JsonObject args, CancellationToken ct)
    {
        var patchId = Json.GetString(args, "patchId") ?? throw new RpcException("'patchId' is required.");
        var expectedSha = Json.GetString(args, "sha256");
        var restart = Json.GetBool(args, "restart") ?? true;
        var verifySeconds = Math.Clamp(Json.GetInt(args, "verifySeconds") ?? 5, 0, 120);
        var sub = Json.GetString(args, "subDir") ?? ".";
        var note = Json.GetString(args, "note");
        var deletes = (args["delete"] as JsonArray)?.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList() ?? new List<string>();
        var targetRoot = ResolveInApp(sub);

        await _gate.WaitAsync(ct);
        string? zipPath = null;
        try
        {
            // 1. Download and verify (still cancellable: nothing has been touched yet).
            zipPath = Path.Combine(_o.DataDir, "incoming-" + patchId + ".zip");
            using (var resp = await _http.GetAsync("api/patches/" + Uri.EscapeDataString(patchId), HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!resp.IsSuccessStatusCode) throw new RpcException($"Downloading patch {patchId} failed: HTTP {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync(ct)}");
                await using var file = File.Create(zipPath);
                await resp.Content.CopyToAsync(file, ct);
            }
            string sha;
            await using (var s = File.OpenRead(zipPath)) sha = Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
            if (expectedSha != null && !string.Equals(sha, expectedSha, StringComparison.OrdinalIgnoreCase))
                throw new RpcException($"Patch checksum mismatch (expected {expectedSha}, got {sha}).");

            // 2. Validate every entry before touching anything (no "..", no absolute paths, no links leading outside).
            using var zip = ZipFile.OpenRead(zipPath);
            var entries = new List<(ZipArchiveEntry Entry, string Rel, string Target)>();
            foreach (var e in zip.Entries)
            {
                if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) continue; // directory entry
                var rel = e.FullName.Replace('\\', '/').TrimStart('/');
                var target = Path.GetFullPath(Path.Combine(targetRoot, rel));
                if (Path.IsPathRooted(rel) || rel.Split('/').Contains("..") || !SidecarOptions.IsInsideReal(target, _o.AppDir))
                    throw new RpcException($"Patch entry '{e.FullName}' would be written outside the app directory.");
                entries.Add((e, Rel(_o.AppDir, target), target));
            }
            var deleteTargets = deletes.Select(d =>
            {
                var t = Path.GetFullPath(Path.Combine(targetRoot, d.Replace('\\', '/').TrimStart('/')));
                if (!SidecarOptions.IsInsideReal(t, _o.AppDir)) throw new RpcException($"Delete path '{d}' is outside the app directory.");
                return t;
            }).Where(File.Exists).ToList();
            if (entries.Count == 0 && deleteTargets.Count == 0) throw new RpcException("The patch contains no files.");

            // 3. Stop the app. Always: it may be between restart attempts and must not come up mid-copy.
            var wasRunning = _app.IsRunning;
            await _app.StopAsync(ct);

            // From here on the operation is not cancellable: a dropped connection must not leave a half-patched directory.
            var none = CancellationToken.None;
            var dep = new Deployment
            {
                Id = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss") + "-" + patchId[..Math.Min(6, patchId.Length)],
                At = DateTimeOffset.Now,
                PatchId = patchId,
                Sha256 = sha,
                Note = note,
                Status = "applying",
            };
            dep.BackupDir = Path.Combine(_backupRoot, dep.Id);
            Directory.CreateDirectory(dep.BackupDir);
            Save(dep); // recorded before any file changes, so a crash here can still be rolled back

            var result = new JsonObject { ["deploymentId"] = dep.Id, ["sha256"] = sha };
            Exception? failure = null;
            try
            {
                foreach (var (entry, rel, target) in entries)
                {
                    if (File.Exists(target))
                    {
                        Backup(target, rel, dep.BackupDir);
                        dep.Modified.Add(rel);
                    }
                    else dep.Added.Add(rel);
                    Save(dep);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await Retry(() => entry.ExtractToFile(target, overwrite: true), none);
                    File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
                }
                foreach (var target in deleteTargets)
                {
                    var rel = Rel(_o.AppDir, target);
                    Backup(target, rel, dep.BackupDir);
                    dep.Deleted.Add(rel);
                    Save(dep);
                    await Retry(() => File.Delete(target), none);
                }
                dep.Status = "applied";
                Save(dep);
                Prune();
                Emit(Levels.Info, $"deployment {dep.Id}: {dep.Modified.Count} modified, {dep.Added.Count} added, {dep.Deleted.Count} deleted" + (note != null ? $" ({note})" : ""));
            }
            catch (Exception ex)
            {
                failure = ex;
                var restoreError = await TryRestoreAsync(dep);
                dep.Status = restoreError == null ? "failed (reverted)" : "failed (revert incomplete: " + restoreError + ")";
                dep.RolledBackAt = restoreError == null ? DateTimeOffset.Now : null;
                Save(dep);
                Emit(Levels.Error, $"deployment {dep.Id} {dep.Status}: {ex.Message}");
            }
            finally
            {
                // Bring the app back whatever happened above.
                if (restart || wasRunning)
                {
                    try { result["start"] = await _app.StartAsync(none); }
                    catch (Exception ex) { result["startError"] = ex.Message; Emit(Levels.Error, "starting the app after deployment failed: " + ex.Message); }
                }
            }
            if (failure != null) throw new RpcException($"Applying the patch failed ({failure.Message}); deployment {dep.Id} is {dep.Status}.");

            result["modified"] = ToArray(dep.Modified);
            result["added"] = ToArray(dep.Added);
            result["deleted"] = ToArray(dep.Deleted);
            if ((restart || wasRunning) && verifySeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(verifySeconds), none);
                result["status"] = _app.Status();
                result["healthy"] = _app.IsRunning;
                if (!_app.IsRunning)
                {
                    dep.Status = "applied, app not running";
                    Save(dep);
                    Emit(Levels.Error, $"app is not running {verifySeconds} s after deployment {dep.Id}; consider rollback");
                }
            }
            return result;
        }
        finally
        {
            if (zipPath != null) try { File.Delete(zipPath); } catch { }
            _gate.Release();
        }
    }

    // --------------------------------------------------------------------------------- rollback

    public async Task<JsonObject> RollbackAsync(JsonObject args, CancellationToken ct)
    {
        var id = Json.GetString(args, "deploymentId");
        var restart = Json.GetBool(args, "restart") ?? true;
        await _gate.WaitAsync(ct);
        try
        {
            var history = Load();
            var dep = id != null
                ? history.FirstOrDefault(d => d.Id == id) ?? throw new RpcException($"Unknown deployment '{id}'.")
                : history.LastOrDefault(d => d.RolledBackAt == null) ?? throw new RpcException("Nothing to roll back.");
            if (dep.RolledBackAt != null) throw new RpcException($"Deployment {dep.Id} was already rolled back.");
            var later = history.Where(d => d.At > dep.At && d.RolledBackAt == null).ToList();
            if (later.Count > 0) throw new RpcException($"Roll back the later deployments first: {string.Join(", ", later.Select(d => d.Id))}.");

            var wasRunning = _app.IsRunning;
            await _app.StopAsync(ct);
            var none = CancellationToken.None;
            var result = new JsonObject { ["rolledBack"] = dep.Id, ["restored"] = ToArray(dep.Modified.Concat(dep.Deleted)), ["removed"] = ToArray(dep.Added) };
            string? restoreError;
            try
            {
                restoreError = await TryRestoreAsync(dep);
                if (restoreError == null)
                {
                    dep.RolledBackAt = DateTimeOffset.Now;
                    dep.Status = "rolled back";
                }
                else dep.Status = "rollback incomplete: " + restoreError;
                Save(dep);
                Emit(restoreError == null ? Levels.Info : Levels.Error, $"deployment {dep.Id}: {dep.Status}");
            }
            finally
            {
                if (restart || wasRunning)
                {
                    try { result["start"] = await _app.StartAsync(none); }
                    catch (Exception ex) { result["startError"] = ex.Message; }
                }
            }
            if (restoreError != null) throw new RpcException($"Rollback of {dep.Id} is incomplete: {restoreError}. Run rollback again once the files are no longer locked.");
            return result;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Restores a deployment's backup; returns null on success or a description of what failed.</summary>
    private async Task<string?> TryRestoreAsync(Deployment dep)
    {
        var errors = new List<string>();
        foreach (var rel in dep.Modified.Concat(dep.Deleted))
        {
            var backup = Path.Combine(dep.BackupDir, rel);
            var target = Path.Combine(_o.AppDir, rel);
            if (!File.Exists(backup)) continue;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await Retry(() => File.Copy(backup, target, overwrite: true), CancellationToken.None);
            }
            catch (Exception ex) { errors.Add(rel + ": " + ex.Message); }
        }
        foreach (var rel in dep.Added)
        {
            var target = Path.Combine(_o.AppDir, rel);
            try
            {
                if (File.Exists(target)) await Retry(() => File.Delete(target), CancellationToken.None);
            }
            catch (Exception ex) { errors.Add(rel + ": " + ex.Message); }
        }
        return errors.Count == 0 ? null : string.Join("; ", errors.Take(5)) + (errors.Count > 5 ? $" (+{errors.Count - 5} more)" : "");
    }

    public JsonObject List()
    {
        var arr = new JsonArray();
        foreach (var d in Load().OrderByDescending(d => d.At))
        {
            arr.Add(new JsonObject
            {
                ["id"] = d.Id,
                ["at"] = d.At.ToString("o"),
                ["status"] = d.Status,
                ["note"] = d.Note,
                ["modified"] = d.Modified.Count,
                ["added"] = d.Added.Count,
                ["deleted"] = d.Deleted.Count,
                ["files"] = ToArray(d.Modified.Concat(d.Added).Concat(d.Deleted).Take(50)),
                ["rolledBackAt"] = d.RolledBackAt?.ToString("o"),
            });
        }
        return new JsonObject { ["deployments"] = arr };
    }

    // ---------------------------------------------------------------------------------- helpers

    private string ResolveInApp(string sub)
    {
        var p = Path.GetFullPath(Path.Combine(_o.AppDir, sub));
        if (!SidecarOptions.IsInside(p, _o.AppDir)) throw new RpcException($"'{sub}' is outside the app directory.");
        if (!Directory.Exists(p)) Directory.CreateDirectory(p);
        return p;
    }

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static void Backup(string source, string rel, string backupDir)
    {
        var dest = Path.Combine(backupDir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Copy(source, dest, overwrite: true);
    }

    private static async Task Retry(Action action, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 10)
            {
                // Antivirus scanners and slow process teardown briefly hold file locks.
                await Task.Delay(200 * attempt, ct);
            }
        }
    }

    private List<Deployment> Load()
    {
        try
        {
            return File.Exists(_historyFile) ? JsonSerializer.Deserialize<List<Deployment>>(File.ReadAllText(_historyFile), Json.Options) ?? new() : new();
        }
        catch { return new(); }
    }

    private void Save(Deployment dep)
    {
        var all = Load();
        var i = all.FindIndex(d => d.Id == dep.Id);
        if (i >= 0) all[i] = dep;
        else all.Add(dep);
        var tmp = _historyFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all, Json.Indented));
        File.Move(tmp, _historyFile, overwrite: true);
    }

    private void Prune()
    {
        var all = Load().OrderBy(d => d.At).ToList();
        var excess = all.Count - _o.KeepBackups;
        if (excess <= 0) return;
        foreach (var d in all.Take(excess))
        {
            try { if (Directory.Exists(d.BackupDir)) Directory.Delete(d.BackupDir, true); } catch { }
        }
        var keep = all.Skip(excess).ToList();
        File.WriteAllText(_historyFile, JsonSerializer.Serialize(keep, Json.Indented));
    }

    private static JsonArray ToArray(IEnumerable<string> items) => new(items.Select(s => (JsonNode?)s).ToArray());

    private void Emit(string level, string message)
    {
        _emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = level, Source = "host", Message = message });
        Console.WriteLine("[devrpc-host] " + message);
    }
}
