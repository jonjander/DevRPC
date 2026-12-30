using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DevRpc.Protocol;

namespace DevRpc.Cli;

/// <summary>
/// Agent-side operations shared by the MCP tools and the CLI. Results are compact, readable text:
/// that is what an LLM reads best and what a human wants in a terminal.
/// </summary>
internal sealed class AgentOps(CcClient cc)
{
    /// <summary>Never deployed (source control, IDE state).</summary>
    public static readonly string[] AlwaysExcluded = { ".git/**", ".vs/**", ".idea/**" };

    /// <summary>Not deployed unless send_config is set: target-specific configuration must survive patches.</summary>
    public static readonly string[] ConfigExcludes =
    {
        "appsettings*.json", "web.config", "*.exe.config", "devrpc.json", "devrpc-host.json", "*.log", "logs/**",
    };

    // ------------------------------------------------------------------------------------ targets

    public async Task<string> ListTargetsAsync(CancellationToken ct)
    {
        var targets = await cc.TargetsAsync(ct);
        if (targets.Count == 0)
            return "No targets have connected to the CC server yet. A target appears when an app with the DevRpc package (DEVRPC_URL/DEVRPC_KEY set) or devrpc-host connects.";
        var sb = new StringBuilder();
        foreach (var t in targets)
        {
            sb.Append(t.Name).Append('\n');
            sb.Append("  app:  ").Append(Endpoint(t.App)).Append('\n');
            sb.Append("  host: ").Append(Endpoint(t.Host)).Append('\n');
            if (t.LastLogAt.HasValue) sb.Append("  last log: ").Append(Ago(t.LastLogAt.Value)).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private static string Endpoint(EndpointInfo? e)
    {
        if (e == null) return "never connected";
        var h = e.Hello;
        var state = e.Connected
            ? $"connected {Ago(e.ConnectedAt)}"
            : $"DISCONNECTED {(e.DisconnectedAt.HasValue ? Ago(e.DisconnectedAt.Value) : "")}";
        var what = h.Kind == EndpointKinds.Host
            ? $"devrpc-host {h.AppVersion} on {h.Machine} ({h.Os}), mode {Json.GetString(h.Capabilities, "mode")}, app dir {Json.GetString(h.Capabilities, "appDir")}"
              + (Json.GetBool(h.Capabilities, "allowShell") == true ? ", shell allowed" : "")
            : $"{h.AppVersion} pid {h.Pid} on {h.Machine} ({h.Runtime}, {h.Os}), started {Ago(h.StartedAt)}" + (h.Hosted ? ", hosted" : "");
        return $"{state}; {what}; from {e.RemoteIp}";
    }

    /// <summary>Picks the only (connected) target when none is given.</summary>
    public async Task<string> ResolveTargetAsync(string? target, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(target)) return target.Trim();
        var targets = await cc.TargetsAsync(ct);
        var connected = targets.Where(t => t.App?.Connected == true || t.Host?.Connected == true).ToList();
        if (connected.Count == 1) return connected[0].Name;
        if (connected.Count == 0 && targets.Count == 1) return targets[0].Name;
        if (connected.Count == 0) throw new CcException("No target is connected. " + (targets.Count > 0 ? "Known: " + string.Join(", ", targets.Select(t => t.Name)) : ""));
        throw new CcException("Several targets are connected; pass 'target' with one of: " + string.Join(", ", connected.Select(t => t.Name)));
    }

    // ------------------------------------------------------------------------------ app endpoint

    public async Task<string> DescribeAsync(string? target, string? filter, bool values, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var sb = new StringBuilder();
        var info = (await cc.TargetsAsync(ct)).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        sb.Append("Target ").Append(name).Append('\n');
        if (info != null)
        {
            sb.Append("  app:  ").Append(Endpoint(info.App)).Append('\n');
            sb.Append("  host: ").Append(Endpoint(info.Host)).Append('\n');
        }
        if (info?.Host?.Connected == true)
        {
            try
            {
                var status = await cc.CallAsync(name, EndpointKinds.Host, Ops.Status, null, 15000, ct);
                var app = status?["app"];
                sb.Append("  supervised app: ").Append(app?["running"]?.GetValue<bool>() == true ? $"running (pid {app["pid"]}, up {app["uptime"]})" : $"NOT running (last exit code {app?["lastExitCode"]?.ToJsonString() ?? "-"})")
                  .Append(", restart policy ").Append(app?["restartPolicy"]).Append('\n');
            }
            catch (Exception ex) { sb.Append("  host status failed: ").Append(ex.Message).Append('\n'); }
        }
        if (info?.App?.Connected != true)
        {
            sb.Append("\nThe app endpoint is not connected, so no catalog is available.");
            return sb.ToString();
        }

        var args = new JsonObject { ["values"] = values };
        if (filter != null) args["filter"] = filter;
        var cat = await cc.CallAsync(name, EndpointKinds.App, Ops.Catalog, args, 30000, ct);
        var types = cat?["types"]?.AsArray() ?? new JsonArray();
        sb.Append($"\nCatalog ({cat?["members"]} members, DevRpc {cat?["devrpc"]}):\n");
        if (types.Count == 0) sb.Append("  (nothing exposed" + (filter != null ? " matching '" + filter + "'" : "") + ". Mark members with [DevRpc].)\n");
        foreach (var t in types)
        {
            sb.Append("\n").Append(t!["type"]).Append(t["static"]?.GetValue<bool>() == true ? " (static)" : "");
            if (t["description"] != null) sb.Append(" — ").Append(t["description"]);
            sb.Append('\n');
            if (t["instances"] is JsonArray inst)
            {
                sb.Append("  instances: ");
                sb.Append(inst.Count == 0 ? "none tracked" : string.Join(", ", inst.Select(i => i is JsonObject o ? "#" + o["id"] + " " + o["preview"] : i?.ToString())));
                sb.Append('\n');
            }
            foreach (var m in t["members"]!.AsArray())
            {
                sb.Append("  ").Append(m!["id"]).Append("  ").Append(m["signature"]);
                var flags = new List<string>();
                if (m["readOnly"]?.GetValue<bool>() == true) flags.Add("read-only");
                if (m["traceable"]?.GetValue<bool>() == false) flags.Add("not traceable");
                if (m["listening"] != null) flags.Add("listening: " + m["listening"]);
                if (flags.Count > 0) sb.Append("  [").Append(string.Join(", ", flags)).Append(']');
                if (m.AsObject().ContainsKey("value")) sb.Append("\n      = ").Append(Shorten(m["value"]?.ToJsonString(Json.Options) ?? "null", 300));
                if (m["description"] != null) sb.Append("\n      ").Append(m["description"]);
                sb.Append('\n');
            }
        }
        return sb.ToString().TrimEnd();
    }

    public async Task<string> InvokeAsync(string? target, string member, JsonNode? args, int? instance, int timeoutSeconds, int depth, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var a = new JsonObject { ["member"] = member, ["timeoutMs"] = Math.Clamp(timeoutSeconds, 1, 190) * 1000, ["depth"] = depth };
        if (args != null) a["args"] = args.DeepClone();
        if (instance.HasValue) a["instance"] = instance.Value;
        var r = await cc.CallAsync(name, EndpointKinds.App, Ops.Invoke, a, (Math.Clamp(timeoutSeconds, 1, 190) + 10) * 1000, ct);
        var status = r?["status"]?.GetValue<string>();
        var sb = new StringBuilder();
        sb.Append(r?["member"]).Append(": ").Append(status);
        if (r?["durationMs"] != null) sb.Append(" in ").Append(r["durationMs"]).Append(" ms (thread ").Append(r["thread"]).Append(')');
        sb.Append('\n');
        if (status == "completed")
        {
            sb.Append(r!.AsObject().ContainsKey("result") ? "result: " + Pretty(r["result"]) : "result: (void)").Append('\n');
        }
        else if (status == "threw")
        {
            sb.Append("exception: ").Append(Pretty(r!["exception"])).Append('\n');
        }
        else if (status == "running")
        {
            sb.Append(r!["message"]).Append('\n');
        }
        if (r?["out"] != null) sb.Append("out: ").Append(Pretty(r["out"])).Append('\n');
        return sb.ToString().TrimEnd();
    }

    public async Task<string> GetAsync(string? target, string path, int? instance, int depth, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var a = new JsonObject { ["path"] = path, ["depth"] = depth };
        if (instance.HasValue) a["instance"] = instance.Value;
        var r = await cc.CallAsync(name, EndpointKinds.App, Ops.Get, a, 30000, ct);
        return $"{r?["path"]} ({r?["type"]}) = {Pretty(r?["value"])}";
    }

    public async Task<string> SetAsync(string? target, string path, JsonNode? value, int? instance, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var a = new JsonObject { ["path"] = path, ["value"] = value?.DeepClone() };
        if (instance.HasValue) a["instance"] = instance.Value;
        var r = await cc.CallAsync(name, EndpointKinds.App, Ops.Set, a, 30000, ct);
        return $"{r?["path"]}: {Compact(r?["old"])} → {Compact(r?["new"])}";
    }

    public async Task<string> WatchAsync(string? target, string? member, bool enabled, int? intervalMs, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var a = new JsonObject();
        if (member != null)
        {
            a["member"] = member;
            a["on"] = enabled;
            if (intervalMs.HasValue) a["intervalMs"] = intervalMs.Value;
        }
        var r = await cc.CallAsync(name, EndpointKinds.App, Ops.Watch, a, 30000, ct);
        var sb = new StringBuilder();
        if (r?["changed"] is JsonArray changed)
            foreach (var c in changed) sb.Append(c!["member"]).Append(": ").Append(c["kind"]).Append(c["listening"]!.GetValue<bool>() ? " ON" : " OFF").Append('\n');
        var active = r?["active"]?.AsArray() ?? new JsonArray();
        sb.Append(active.Count == 0 ? "Nothing is being watched." : "Active: " + string.Join("; ", active.Select(x => x!["member"] + " (" + x["kind"] + ")")));
        if (member != null && enabled) sb.Append("\nResults appear in read_logs (types call/event/watch).");
        return sb.ToString();
    }

    public async Task<string> ConfigureAsync(string? target, JsonObject settings, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var r = await cc.CallAsync(name, EndpointKinds.App, Ops.Configure, settings, 15000, ct);
        return "Capture settings: " + Compact(r);
    }

    public async Task<string> ProcessInfoAsync(string? target, bool assemblies, bool env, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var r = await cc.CallAsync(name, EndpointKinds.App, Ops.Process, new JsonObject { ["assemblies"] = assemblies, ["env"] = env }, 30000, ct);
        return Pretty(r);
    }

    // -------------------------------------------------------------------------------------- logs

    public async Task<(string Text, long Next)> ReadLogsAsync(LogQueryArgs q, bool verbose, CancellationToken ct)
    {
        var r = await ReadLogsDetailedAsync(q, verbose, ct);
        return (r.Text, r.Result.Next);
    }

    public async Task<(string Text, LogQueryResult Result)> ReadLogsDetailedAsync(LogQueryArgs q, bool verbose, CancellationToken ct)
    {
        if (q.Target != null && q.Target.Length == 0) q.Target = null;
        var r = await cc.LogsAsync(q, ct);
        var multi = q.Target == null && r.Entries.Select(e => e.Target).Distinct().Count() > 1;
        var sb = new StringBuilder();
        if (r.CursorReset) sb.Append("(the CC server restarted since that cursor; reading from the start of its new timeline)\n");
        foreach (var e in r.Entries) FormatEntry(sb, e, multi, verbose);
        if (r.Entries.Count == 0) sb.Append(q.WaitSeconds > 0 ? "(no new entries within the wait time)\n" : "(no matching entries)\n");
        sb.Append($"-- {r.Entries.Count} entries; next cursor: {r.Next}" + (r.More ? " (more available: call again with after=" + r.Next + ")" : "")
                  + (!r.CursorReset && q.After.HasValue && q.After.Value > 0 && q.After.Value < r.Oldest - 1 ? $" (warning: entries before #{r.Oldest} were dropped from the server buffer)" : ""));
        return (sb.ToString(), r);
    }

    public static void FormatEntry(StringBuilder sb, LogEntry e, bool showTarget, bool verbose)
    {
        sb.Append('#').Append(e.Seq).Append(' ').Append(e.Ts.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(' ');
        sb.Append(e.Level.ToUpperInvariant().PadRight(5)).Append(' ');
        if (showTarget) sb.Append('[').Append(e.Target).Append("] ");
        sb.Append(e.Origin).Append('/').Append(e.Type == EntryTypes.Log ? e.Source : e.Type);
        if (!string.IsNullOrEmpty(e.Category)) sb.Append(' ').Append(ShortCategory(e.Category));
        sb.Append(": ").Append(Indent(e.Message, 2)).Append('\n');
        if (!string.IsNullOrEmpty(e.Exception))
        {
            var ex = verbose ? e.Exception! : FirstLines(e.Exception!, 8);
            sb.Append("    ").Append(Indent(ex, 4)).Append('\n');
        }
        if (verbose && e.Data != null) sb.Append("    data: ").Append(Shorten(e.Data.ToJsonString(Json.Options), 2000)).Append('\n');
    }

    private static string ShortCategory(string c)
    {
        var parts = c.Split('.');
        return parts.Length <= 2 ? c : string.Join(".", parts.Skip(parts.Length - 2));
    }

    public async Task<string> ClearLogsAsync(string? target, CancellationToken ct)
    {
        await cc.ClearLogsAsync(string.IsNullOrWhiteSpace(target) ? null : target, ct);
        return target == null ? "Cleared all logs on the CC server." : $"Cleared logs of {target}.";
    }

    // ------------------------------------------------------------------------------ host endpoint

    public async Task<string> AppControlAsync(string? target, string action, int waitSeconds, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        action = action.ToLowerInvariant();
        if (action is not (Ops.Status or Ops.Start or Ops.Stop or Ops.Restart)) throw new CcException("action must be status, start, stop or restart.");
        var before = await AppInstanceAsync(name, ct);
        var since = (await cc.InfoAsync(ct)).LatestSeq;
        var r = await cc.CallAsync(name, EndpointKinds.Host, action, null, 120_000, ct);
        var sb = new StringBuilder();
        sb.Append(action == Ops.Status ? "Host status: " : $"{action}: ").Append(Pretty(r)).Append('\n');
        if (action is Ops.Start or Ops.Restart && waitSeconds > 0)
            sb.Append(await WaitForAppAsync(name, before, since, waitSeconds, ct));
        return sb.ToString().TrimEnd();
    }

    private async Task<string?> AppInstanceAsync(string name, CancellationToken ct)
    {
        var t = (await cc.TargetsAsync(ct)).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        return t?.App?.Connected == true ? t.App.Hello.InstanceId : null;
    }

    /// <summary>After a (re)start: wait until the app's DevRpc endpoint reconnects, then summarize startup logs.</summary>
    private async Task<string> WaitForAppAsync(string name, string? previousInstance, long sinceSeq, int waitSeconds, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
        string? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            var t = (await cc.TargetsAsync(ct)).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (t?.App?.Connected == true && t.App.Hello.InstanceId != previousInstance)
            {
                instance = t.App.Hello.InstanceId;
                break;
            }
            await Task.Delay(500, ct);
        }
        await Task.Delay(1500, ct); // let startup logs arrive
        var logs = await cc.LogsAsync(new LogQueryArgs { Target = name, After = sinceSeq, Limit = 40, MinLevel = "info" }, ct);
        var sb = new StringBuilder();
        sb.Append(instance != null
            ? "App reconnected to the CC server (new instance " + instance + ").\n"
            : $"The app's DevRpc endpoint did not (re)connect within {waitSeconds} s (it may not use the DevRpc package, or it failed to start; check the logs below).\n");
        if (logs.Entries.Count > 0)
        {
            sb.Append("Logs since the action:\n");
            foreach (var e in logs.Entries) FormatEntry(sb, e, false, false);
            if (logs.More) sb.Append($"… more: read_logs after={logs.Next}\n");
        }
        return sb.ToString();
    }

    public async Task<string> DeployAsync(string? target, string path, string mode, bool restart, bool deleteExtra, string[]? exclude,
        bool sendConfig, string? subDir, int waitSeconds, bool dryRun, string? note, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var full = Path.GetFullPath(path);
        // Extra excludes add to the defaults; config files are only sent when explicitly asked for.
        var excludes = AlwaysExcluded.Concat(sendConfig ? Array.Empty<string>() : ConfigExcludes).Concat(exclude ?? Array.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(Glob).ToList();
        var sb = new StringBuilder();

        // Build the list of files to send.
        var send = new List<(string Rel, string Source)>();
        var delete = new List<string>();
        if (File.Exists(full) && full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            if (deleteExtra) throw new CcException("delete_extra needs a directory, not a zip.");
            send.Add(("", full)); // the zip itself
        }
        else if (File.Exists(full))
        {
            send.Add((Path.GetFileName(full), full));
        }
        else if (Directory.Exists(full))
        {
            var local = Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                .Select(f => (Rel: Path.GetRelativePath(full, f).Replace('\\', '/'), Source: f))
                .Where(f => !excludes.Any(rx => rx.IsMatch(f.Rel)))
                .ToList();
            if (local.Count == 0) throw new CcException($"No files to deploy in {full} (after excludes).");
            if (mode == "full" && !deleteExtra)
            {
                send.AddRange(local);
            }
            else
            {
                var manifestArgs = new JsonObject();
                if (subDir != null) manifestArgs["subDir"] = subDir;
                var manifest = await cc.CallAsync(name, EndpointKinds.Host, Ops.Manifest, manifestArgs, 120_000, ct);
                // Ordinal: Linux targets may hold names that differ only in case.
                var remote = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var f in manifest!["files"]!.AsArray())
                    remote.TryAdd(f!["path"]!.GetValue<string>(), f["sha256"]!.GetValue<string>());
                foreach (var f in local)
                {
                    if (mode == "full") { send.Add(f); continue; }
                    if (!remote.TryGetValue(f.Rel, out var remoteHash) || remoteHash != await HashFileAsync(f.Source, ct)) send.Add(f);
                }
                if (deleteExtra)
                {
                    var localSet = new HashSet<string>(local.Select(l => l.Rel), StringComparer.Ordinal);
                    delete = remote.Keys.Where(k => !localSet.Contains(k) && !excludes.Any(rx => rx.IsMatch(k))).OrderBy(k => k).ToList();
                }
                sb.Append($"Compared {local.Count} local files with {remote.Count} on the target: {send.Count} to upload, {delete.Count} to delete.\n");
            }
        }
        else throw new CcException($"'{full}' does not exist.");

        if (send.Count == 0 && delete.Count == 0) return sb.Append("Nothing to deploy: the target already has these files.").ToString();
        if (send.Count > 0 && send[0].Rel != "")
            sb.Append("Files: ").Append(string.Join(", ", send.Take(30).Select(s => s.Rel))).Append(send.Count > 30 ? $" … (+{send.Count - 30})" : "").Append('\n');
        if (delete.Count > 0) sb.Append("Delete: ").Append(string.Join(", ", delete.Take(30))).Append('\n');
        if (dryRun) return sb.Append("Dry run: nothing was changed.").ToString();

        // Package and upload.
        var tmp = Path.Combine(Path.GetTempPath(), "devrpc-patch-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            if (send.Count == 1 && send[0].Rel == "") File.Copy(send[0].Source, tmp);
            else
            {
                using var zip = ZipFile.Open(tmp, ZipArchiveMode.Create);
                foreach (var (rel, source) in send) zip.CreateEntryFromFile(source, rel, CompressionLevel.Optimal);
            }
            PatchInfo patch;
            await using (var fs = File.OpenRead(tmp)) patch = await cc.UploadPatchAsync(fs, name, ct);
            sb.Append($"Uploaded patch {patch.Id} ({patch.Size / 1024.0:0.#} KB).\n");

            var before = await AppInstanceAsync(name, ct);
            var since = (await cc.InfoAsync(ct)).LatestSeq;
            var args = new JsonObject
            {
                ["patchId"] = patch.Id,
                ["sha256"] = patch.Sha256,
                ["restart"] = restart,
                ["verifySeconds"] = restart ? 3 : 0,
                ["delete"] = new JsonArray(delete.Select(d => (JsonNode?)d).ToArray()),
            };
            if (subDir != null) args["subDir"] = subDir;
            if (note != null) args["note"] = note;
            var r = await cc.CallAsync(name, EndpointKinds.Host, Ops.Deploy, args, 190_000, ct);
            sb.Append($"Deployment {r?["deploymentId"]}: {r?["modified"]?.AsArray().Count ?? 0} modified, {r?["added"]?.AsArray().Count ?? 0} added, {r?["deleted"]?.AsArray().Count ?? 0} deleted.\n");
            if (r?["healthy"] is JsonNode healthy)
                sb.Append(healthy.GetValue<bool>() ? "Process is running.\n" : "WARNING: the process is NOT running after the deployment (rollback restores the previous files).\n");
            if (restart && waitSeconds > 0) sb.Append(await WaitForAppAsync(name, before, since, waitSeconds, ct));
            return sb.ToString().TrimEnd();
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    public async Task<string> RollbackAsync(string? target, string? deploymentId, int waitSeconds, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var before = await AppInstanceAsync(name, ct);
        var since = (await cc.InfoAsync(ct)).LatestSeq;
        var args = new JsonObject();
        if (deploymentId != null) args["deploymentId"] = deploymentId;
        var r = await cc.CallAsync(name, EndpointKinds.Host, Ops.Rollback, args, 190_000, ct);
        var text = $"Rolled back {r?["rolledBack"]}: restored {Compact(r?["restored"])}, removed {Compact(r?["removed"])}.\n";
        if (waitSeconds > 0 && r?["start"] != null) text += await WaitForAppAsync(name, before, since, waitSeconds, ct);
        return text.TrimEnd();
    }

    public async Task<string> DeploymentsAsync(string? target, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var r = await cc.CallAsync(name, EndpointKinds.Host, Ops.Deployments, null, 30000, ct);
        var list = r?["deployments"]?.AsArray() ?? new JsonArray();
        if (list.Count == 0) return "No deployments yet.";
        var sb = new StringBuilder();
        foreach (var d in list)
            sb.Append(d!["id"]).Append("  ").Append(d["status"]).Append("  ").Append(d["modified"]).Append(" modified, ").Append(d["added"]).Append(" added, ")
              .Append(d["deleted"]).Append(" deleted").Append(d["note"] != null ? "  — " + d["note"] : "").Append('\n')
              .Append("    ").Append(Compact(d["files"])).Append('\n');
        return sb.ToString().TrimEnd();
    }

    public async Task<string> RunCommandAsync(string? target, string command, string? shell, int timeoutSeconds, string? cwd, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var args = new JsonObject { ["command"] = command, ["timeoutSeconds"] = Math.Clamp(timeoutSeconds, 1, 180) };
        if (shell != null) args["shell"] = shell;
        if (cwd != null) args["cwd"] = cwd;
        var r = await cc.CallAsync(name, EndpointKinds.Host, Ops.Shell, args, (Math.Clamp(timeoutSeconds, 1, 180) + 10) * 1000, ct);
        var sb = new StringBuilder();
        sb.Append(r?["timedOut"]?.GetValue<bool>() == true ? "TIMED OUT" : "exit code " + r?["exitCode"]).Append($" ({r?["durationMs"]} ms)\n");
        var stdout = r?["stdout"]?.GetValue<string>();
        var stderr = r?["stderr"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(stdout)) sb.Append(stdout.TrimEnd()).Append('\n');
        if (!string.IsNullOrEmpty(stderr)) sb.Append("stderr:\n").Append(stderr.TrimEnd()).Append('\n');
        return sb.ToString().TrimEnd();
    }

    public async Task<string> ListFilesAsync(string? target, string? path, string? pattern, bool recursive, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var args = new JsonObject { ["recursive"] = recursive };
        if (path != null) args["path"] = path;
        if (pattern != null) args["pattern"] = pattern;
        var r = await cc.CallAsync(name, EndpointKinds.Host, Ops.ListFiles, args, 30000, ct);
        var sb = new StringBuilder().Append(r?["dir"]).Append('\n');
        foreach (var e in r?["entries"]?.AsArray() ?? new JsonArray())
        {
            if (e is JsonObject o)
                sb.Append("  ").Append(o["path"]).Append(o["size"] != null ? $"  {o["size"]} B  {o["modified"]}" : "").Append('\n');
            else sb.Append("  ").Append(e).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    public async Task<string> ReadFileAsync(string? target, string path, int? tailLines, int? maxBytes, int? offset, CancellationToken ct)
    {
        var name = await ResolveTargetAsync(target, ct);
        var args = new JsonObject { ["path"] = path };
        if (tailLines.HasValue) args["tail"] = tailLines.Value;
        if (maxBytes.HasValue) args["maxBytes"] = maxBytes.Value;
        if (offset.HasValue) args["offset"] = offset.Value;
        var r = await cc.CallAsync(name, EndpointKinds.Host, Ops.ReadFile, args, 60000, ct);
        if (r?["binary"]?.GetValue<bool>() == true) return $"{r["path"]} ({r["size"]} bytes) is binary.";
        return $"{r?["path"]} ({r?["size"]} bytes, modified {r?["modified"]}{(r?["truncated"]?.GetValue<bool>() == true ? ", truncated" : "")})\n{r?["content"]}";
    }

    // ----------------------------------------------------------------------------------- helpers

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var s = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
    }

    /// <summary>Glob → regex: "*" within a segment, "**" across segments; patterns without "/" match the file name anywhere.</summary>
    internal static Regex Glob(string pattern)
    {
        var p = pattern.Replace('\\', '/').Trim();
        var anywhere = !p.Contains('/');
        var rx = new StringBuilder("^");
        if (anywhere) rx.Append("(?:.*/)?");
        for (int i = 0; i < p.Length; i++)
        {
            var c = p[i];
            if (c == '*' && i + 1 < p.Length && p[i + 1] == '*')
            {
                rx.Append(".*");
                i++;
                if (i + 1 < p.Length && p[i + 1] == '/') i++;
            }
            else if (c == '*') rx.Append("[^/]*");
            else if (c == '?') rx.Append("[^/]");
            else rx.Append(Regex.Escape(c.ToString()));
        }
        rx.Append('$');
        return new Regex(rx.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static string Pretty(JsonNode? node) => node == null ? "null" : Shorten(node.ToJsonString(Json.Indented), 20000);

    private static string Compact(JsonNode? node) => node == null ? "null" : Shorten(node.ToJsonString(Json.Options), 2000);

    private static string Shorten(string s, int max) => s.Length > max ? s[..max] + $"…(+{s.Length - max} chars)" : s;

    private static string Indent(string s, int n) => s.Replace("\n", "\n" + new string(' ', n));

    private static string FirstLines(string s, int n)
    {
        var lines = s.Split('\n');
        return lines.Length <= n ? s : string.Join("\n", lines.Take(n)) + $"\n…(+{lines.Length - n} lines; verbose=true shows all)";
    }

    private static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.UtcNow - t.ToUniversalTime();
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        return d.TotalSeconds < 90 ? $"{d.TotalSeconds:0} s ago"
            : d.TotalMinutes < 90 ? $"{d.TotalMinutes:0} min ago"
            : d.TotalHours < 48 ? $"{d.TotalHours:0.#} h ago"
            : $"{d.TotalDays:0.#} days ago";
    }
}
