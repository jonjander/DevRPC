using System;
using System.Collections;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>Snapshot of the process, runtime and machine ("process" operation).</summary>
    internal static class ProcessInfo
    {
        private static readonly string[] SecretHints = { "KEY", "SECRET", "PASSWORD", "PWD", "TOKEN", "CONNECTIONSTRING", "CREDENTIAL", "SAS" };

        public static JsonNode Snapshot(JsonObject args)
        {
            var o = new JsonObject();
            Try(o, "process", () =>
            {
                var p = Process.GetCurrentProcess();
                var po = new JsonObject
                {
                    ["pid"] = p.Id,
                    ["name"] = p.ProcessName,
                    ["startedAt"] = Agent.ProcessStart.ToString("o"),
                    ["uptime"] = (DateTimeOffset.Now - Agent.ProcessStart).ToString(@"d\.hh\:mm\:ss"),
                    ["commandLine"] = Environment.CommandLine,
                    ["baseDirectory"] = AppContext.BaseDirectory,
                    ["currentDirectory"] = Environment.CurrentDirectory,
                    ["user"] = Environment.UserName,
                    ["is64Bit"] = Environment.Is64BitProcess,
                    ["workingSetMb"] = Math.Round(p.WorkingSet64 / 1048576.0, 1),
                    ["privateMb"] = Math.Round(p.PrivateMemorySize64 / 1048576.0, 1),
                    ["cpuTime"] = p.TotalProcessorTime.ToString(),
                    ["threads"] = p.Threads.Count,
                    ["handles"] = p.HandleCount,
                };
                return po;
            });
            Try(o, "runtime", () =>
            {
                ThreadPool.GetAvailableThreads(out var workers, out var io);
                ThreadPool.GetMaxThreads(out var maxWorkers, out var maxIo);
                ThreadPool.GetMinThreads(out var minWorkers, out var minIo);
                var r = new JsonObject
                {
                    ["framework"] = RuntimeInformation.FrameworkDescription,
                    ["os"] = RuntimeInformation.OSDescription,
                    ["arch"] = RuntimeInformation.ProcessArchitecture.ToString(),
                    ["gcHeapMb"] = Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1),
                    ["gcCollections"] = new JsonArray(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)),
                    ["threadPool"] = new JsonObject
                    {
                        ["busyWorkers"] = maxWorkers - workers,
                        ["busyIo"] = maxIo - io,
                        ["minWorkers"] = minWorkers,
                        ["maxWorkers"] = maxWorkers,
#if NET
                        ["pendingWorkItems"] = ThreadPool.PendingWorkItemCount,
                        ["threadCount"] = ThreadPool.ThreadCount,
#endif
                    },
                };
                return r;
            });
            Try(o, "app", () =>
            {
                var entry = Assembly.GetEntryAssembly();
                return new JsonObject
                {
                    ["entryAssembly"] = entry?.GetName().Name,
                    ["version"] = entry?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? entry?.GetName().Version?.ToString(),
                    ["devrpc"] = Agent.Version,
                    ["hosted"] = Agent.Config?.Hosted ?? false,
                    ["connected"] = Agent.IsConnected,
                    ["capture"] = CaptureSettings.ToJson(),
                    ["trackedInstances"] = InstanceRegistry.AllLive().Count,
                };
            });
            Try(o, "network", () =>
            {
                var arr = new JsonArray();
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var addrs = ni.GetIPProperties().UnicastAddresses
                        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork || a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal)
                        .Select(a => (JsonNode?)a.Address.ToString()).ToArray();
                    if (addrs.Length == 0 && ni.OperationalStatus != OperationalStatus.Up) continue;
                    arr.Add(new JsonObject
                    {
                        ["name"] = ni.Name,
                        ["type"] = ni.NetworkInterfaceType.ToString(),
                        ["status"] = ni.OperationalStatus.ToString(),
                        ["addresses"] = new JsonArray(addrs),
                    });
                }
                return new JsonObject { ["hostName"] = System.Net.Dns.GetHostName(), ["interfaces"] = arr };
            });
            if (Json.GetBool(args, "assemblies") == true)
            {
                Try(o, "assemblies", () =>
                {
                    var arr = new JsonArray();
                    foreach (var a in AppDomain.CurrentDomain.GetAssemblies().OrderBy(a => a.GetName().Name).Take(400))
                    {
                        var n = a.GetName();
                        arr.Add(n.Name + " " + n.Version + (a.IsDynamic ? " (dynamic)" : ""));
                    }
                    return arr;
                });
            }
            if (Json.GetBool(args, "env") == true)
            {
                Try(o, "environment", () =>
                {
                    var env = new JsonObject();
                    foreach (DictionaryEntry kv in Environment.GetEnvironmentVariables())
                    {
                        var k = kv.Key?.ToString() ?? "";
                        var upper = k.ToUpperInvariant();
                        env[k] = SecretHints.Any(h => upper.Contains(h)) ? "***" : kv.Value?.ToString();
                    }
                    return env;
                });
            }
            return o;
        }

        private static void Try(JsonObject o, string name, Func<JsonNode> f)
        {
            try { o[name] = f(); }
            catch (Exception ex) { o[name] = "<" + ex.GetType().Name + ": " + ex.Message + ">"; }
        }
    }
}
