using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using DevRpc.Protocol;

namespace DevRpc.Host;

/// <summary>Runs shell commands on the target machine (opt-in with --allow-shell).</summary>
internal static class Shell
{
    private const int MaxOutput = 256 * 1024;

    public static async Task<JsonObject> RunAsync(SidecarOptions o, JsonObject args, CancellationToken ct)
    {
        if (!o.AllowShell) throw new RpcException("Shell access is disabled on this host. Start devrpc-host with --allow-shell to enable it.");
        var command = Json.GetString(args, "command") ?? throw new RpcException("'command' is required.");
        var shell = (Json.GetString(args, "shell") ?? (OperatingSystem.IsWindows() ? "powershell" : "sh")).ToLowerInvariant();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(Json.GetInt(args, "timeoutSeconds") ?? 60, 1, 600));
        var cwd = Json.GetString(args, "cwd") is { } dir ? Path.GetFullPath(Path.Combine(o.AppDir, dir)) : o.AppDir;

        ProcessStartInfo psi;
        switch (shell)
        {
            case "powershell":
            case "pwsh":
                var exe = shell == "pwsh" || !OperatingSystem.IsWindows() ? "pwsh" : "powershell.exe";
                psi = new ProcessStartInfo(exe);
                foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command })
                    psi.ArgumentList.Add(a);
                break;
            case "cmd":
                psi = new ProcessStartInfo("cmd.exe");
                psi.ArgumentList.Add("/d");
                psi.ArgumentList.Add("/s");
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add(command);
                break;
            case "sh":
            case "bash":
                psi = new ProcessStartInfo(shell == "bash" ? "/bin/bash" : "/bin/sh");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(command);
                break;
            default:
                throw new RpcException($"Unknown shell '{shell}' (use powershell, pwsh, cmd, sh or bash).");
        }
        psi.WorkingDirectory = cwd;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;

        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi) ?? throw new RpcException("Could not start " + psi.FileName);
        p.StandardInput.Close();
        // Background children may keep the pipes open after the command exits: reading stops shortly after exit.
        using var readCts = new CancellationTokenSource();
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var readOut = ReadCapped(p.StandardOutput, stdout, readCts.Token);
        var readErr = ReadCapped(p.StandardError, stderr, readCts.Token);
        bool timedOut = false;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(timeout);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { p.Kill(entireProcessTree: true); } catch { }
            }
        }
        readCts.CancelAfter(TimeSpan.FromSeconds(2));
        try { await Task.WhenAll(readOut, readErr); } catch (OperationCanceledException) { }
        string Text(StringBuilder sb) { lock (sb) return sb.ToString(); }
        return new JsonObject
        {
            ["exitCode"] = timedOut ? null : p.ExitCode,
            ["timedOut"] = timedOut,
            ["durationMs"] = sw.ElapsedMilliseconds,
            ["stdout"] = Text(stdout),
            ["stderr"] = Text(stderr),
        };
    }

    private static async Task ReadCapped(StreamReader reader, StringBuilder sb, CancellationToken ct)
    {
        var buffer = new char[8192];
        int n;
        bool truncated = false;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            lock (sb)
            {
                if (sb.Length < MaxOutput) sb.Append(buffer, 0, Math.Min(n, MaxOutput - sb.Length));
                else if (!truncated)
                {
                    truncated = true;
                    sb.Append("\n…(output truncated)");
                }
            }
        }
    }
}

/// <summary>Lists and reads files in the app directory (anywhere with --allow-shell).</summary>
internal static class Files
{
    /// <summary>
    /// The real size. On NTFS the directory entry is not updated while a file is open for writing (a log being
    /// written shows 0 bytes); an opened handle has the current size. Files are opened with full sharing.
    /// </summary>
    public static long FileLength(FileInfo info)
    {
        try
        {
            using var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            return fs.Length;
        }
        catch
        {
            return info.Exists ? info.Length : 0;
        }
    }

    internal static string Resolve(SidecarOptions o, string? path)
    {
        var p = Path.GetFullPath(Path.Combine(o.AppDir, path ?? "."));
        if (!o.AllowShell && !SidecarOptions.IsInsideReal(p, o.AppDir))
            throw new RpcException($"'{path}' is outside the app directory ({o.AppDir}). Start devrpc-host with --allow-shell to read anywhere.");
        return p;
    }

    public static JsonObject List(SidecarOptions o, JsonObject args)
    {
        var dir = Resolve(o, Json.GetString(args, "path"));
        if (!Directory.Exists(dir)) throw new RpcException($"Directory '{dir}' does not exist.");
        var pattern = Json.GetString(args, "pattern") ?? "*";
        // A pattern may only match names: directory parts ("../*") would escape the checked directory.
        if (pattern.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || pattern.Contains("..", StringComparison.Ordinal))
            throw new RpcException("'pattern' must be a file name pattern such as *.log (no directories); use 'path' for the directory.");
        var recursive = Json.GetBool(args, "recursive") ?? false;
        var items = new JsonArray();
        var opts = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        int count = 0;
        foreach (var d in Directory.EnumerateDirectories(dir, pattern, opts).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (++count > 2000) break;
            items.Add(new JsonObject { ["path"] = Path.GetRelativePath(dir, d).Replace('\\', '/') + "/", ["type"] = "dir" });
        }
        foreach (var f in Directory.EnumerateFiles(dir, pattern, opts).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (++count > 2000) { items.Add("…(truncated at 2000 entries)"); break; }
            var fi = new FileInfo(f);
            items.Add(new JsonObject
            {
                ["path"] = Path.GetRelativePath(dir, f).Replace('\\', '/'),
                ["size"] = FileLength(fi),
                ["modified"] = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
            });
        }
        return new JsonObject { ["dir"] = dir, ["entries"] = items };
    }

    public static async Task<JsonObject> ReadAsync(SidecarOptions o, JsonObject args, CancellationToken ct)
    {
        var path = Resolve(o, Json.GetString(args, "path") ?? throw new RpcException("'path' is required."));
        if (!File.Exists(path)) throw new RpcException($"File '{path}' does not exist.");
        var tail = Json.GetInt(args, "tail");
        var maxBytes = Math.Clamp(Json.GetInt(args, "maxBytes") ?? 64 * 1024, 1, 4 * 1024 * 1024);
        var info = new FileInfo(path);
        var length = FileLength(info);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        string text;
        bool truncated;
        if (tail.HasValue)
        {
            // Read the end of the file and keep the last N lines.
            var start = Math.Max(0, length - maxBytes);
            fs.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, Encoding.UTF8, true);
            var all = await reader.ReadToEndAsync(ct);
            var lines = all.Split('\n');
            if (start > 0 && lines.Length > 1) lines = lines.Skip(1).ToArray(); // first line may be partial
            var take = lines.TakeLast(Math.Max(1, tail.Value)).ToArray();
            text = string.Join("\n", take);
            truncated = take.Length < lines.Length || start > 0;
        }
        else
        {
            var offset = Math.Max(0, Json.GetInt(args, "offset") ?? 0);
            fs.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[Math.Min(maxBytes, Math.Max(0, length - offset))];
            int read = 0, n;
            while (read < buffer.Length && (n = await fs.ReadAsync(buffer.AsMemory(read), ct)) > 0) read += n;
            if (buffer.Take(Math.Min(read, 8000)).Any(b => b == 0))
                return new JsonObject { ["path"] = path, ["size"] = length, ["binary"] = true, ["message"] = "Binary file; not shown." };
            text = Encoding.UTF8.GetString(buffer, 0, read);
            truncated = offset + read < length;
        }
        return new JsonObject
        {
            ["path"] = path,
            ["size"] = length,
            ["modified"] = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
            ["truncated"] = truncated,
            ["content"] = text,
        };
    }
}
