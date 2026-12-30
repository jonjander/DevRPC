#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

// Shared source: compiled into DevRpc (the NuGet runtime), DevRpc.Server, DevRpc.Host and DevRpc.Cli.
// Everything here must compile for netstandard2.0.
namespace DevRpc.Protocol
{
    /// <summary>Message types on the target WebSocket (/ws).</summary>
    internal static class WireTypes
    {
        public const string Hello = "hello";        // target -> server, first message
        public const string Welcome = "welcome";    // server -> target, after hello was accepted
        public const string Request = "req";        // server -> target
        public const string Response = "res";       // target -> server
        public const string Logs = "logs";          // target -> server
        public const string Heartbeat = "hb";       // both directions
        public const string CatalogChanged = "catalog-changed"; // target -> server
    }

    internal static class EndpointKinds
    {
        public const string App = "app";
        public const string Host = "host";
    }

    /// <summary>One frame on the target WebSocket. Only the fields relevant to <see cref="Type"/> are set.</summary>
    internal sealed class WireMessage
    {
        [JsonPropertyName("t")] public string Type { get; set; } = "";
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("op")] public string? Op { get; set; }
        [JsonPropertyName("args")] public JsonObject? Args { get; set; }
        [JsonPropertyName("ok")] public bool? Ok { get; set; }
        [JsonPropertyName("result")] public JsonNode? Result { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("entries")] public List<LogEntry>? Entries { get; set; }
        [JsonPropertyName("hello")] public HelloInfo? Hello { get; set; }
    }

    internal sealed class HelloInfo
    {
        public int ProtocolVersion { get; set; } = 1;
        /// <summary>"app" (in-process library) or "host" (devrpc-host sidecar).</summary>
        public string Kind { get; set; } = EndpointKinds.App;
        public string Name { get; set; } = "";
        /// <summary>Unique per process start.</summary>
        public string InstanceId { get; set; } = "";
        public string? Machine { get; set; }
        public string? User { get; set; }
        public string? Os { get; set; }
        public string? Runtime { get; set; }
        public string? Arch { get; set; }
        public int Pid { get; set; }
        public string? ProcessName { get; set; }
        public string? AppVersion { get; set; }
        public string? DevRpcVersion { get; set; }
        public string? WorkingDirectory { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        /// <summary>True when the app was launched by devrpc-host.</summary>
        public bool Hosted { get; set; }
        public string? HostInstanceId { get; set; }
        /// <summary>Kind-specific capabilities (host: appDir, mode, allowShell ...).</summary>
        public JsonObject? Capabilities { get; set; }
    }

    /// <summary>
    /// One entry in the unified timeline: log lines, traced calls, events, value changes,
    /// lifecycle notices and audited agent actions all share this shape.
    /// </summary>
    internal sealed class LogEntry
    {
        /// <summary>Global sequence number, assigned by the server.</summary>
        public long Seq { get; set; }
        /// <summary>Target name, assigned by the server.</summary>
        public string? Target { get; set; }
        public DateTimeOffset Ts { get; set; }
        /// <summary>app | host | server</summary>
        public string? Origin { get; set; }
        /// <summary>log | call | event | watch | exception | lifecycle | rpc</summary>
        public string Type { get; set; } = EntryTypes.Log;
        /// <summary>trace | debug | info | warn | error | fatal</summary>
        public string Level { get; set; } = Levels.Info;
        /// <summary>console | stderr | ilogger | trace | api | stdout | firstchance | unhandled | devrpc ...</summary>
        public string? Source { get; set; }
        public string? Category { get; set; }
        public string Message { get; set; } = "";
        public string? Exception { get; set; }
        public JsonNode? Data { get; set; }
        public int? Thread { get; set; }
        /// <summary>Short process-instance id of the producer.</summary>
        public string? Instance { get; set; }
    }

    internal static class EntryTypes
    {
        public const string Log = "log";
        public const string Call = "call";
        public const string Event = "event";
        public const string Watch = "watch";
        public const string Exception = "exception";
        public const string Lifecycle = "lifecycle";
        public const string Rpc = "rpc";
        /// <summary>A line typed by the operator at the target machine (devrpc-host --stdin console).</summary>
        public const string Operator = "operator";
    }

    internal static class Levels
    {
        public const string Trace = "trace";
        public const string Debug = "debug";
        public const string Info = "info";
        public const string Warn = "warn";
        public const string Error = "error";
        public const string Fatal = "fatal";

        public static int Rank(string? level)
        {
            switch (level?.ToLowerInvariant())
            {
                case "trace": case "verbose": case "trce": return 0;
                case "debug": case "dbug": return 1;
                case "info": case "information": return 2;
                case "warn": case "warning": return 3;
                case "error": case "fail": return 4;
                case "fatal": case "critical": case "crit": return 5;
                default: return 2;
            }
        }

        public static string Normalize(string? level)
        {
            switch (Rank(level))
            {
                case 0: return Trace;
                case 1: return Debug;
                case 3: return Warn;
                case 4: return Error;
                case 5: return Fatal;
                default: return Info;
            }
        }

        /// <summary>Maps Microsoft.Extensions.Logging.LogLevel (0..5) to a DevRpc level.</summary>
        public static string FromLogLevel(int logLevel)
        {
            switch (logLevel)
            {
                case 0: return Trace;
                case 1: return Debug;
                case 2: return Info;
                case 3: return Warn;
                case 4: return Error;
                case 5: return Fatal;
                default: return Info;
            }
        }
    }

    /// <summary>Operation names. The server relays them without interpreting them.</summary>
    internal static class Ops
    {
        // In-process library ("app")
        public const string Catalog = "catalog";
        public const string Instances = "instances";
        public const string Invoke = "invoke";
        public const string Get = "get";
        public const string Set = "set";
        public const string Watch = "watch";
        public const string Configure = "configure";
        public const string Process = "process";
        public const string Ping = "ping";

        // Sidecar ("host")
        public const string Status = "status";
        public const string Start = "start";
        public const string Stop = "stop";
        public const string Restart = "restart";
        public const string Manifest = "manifest";
        public const string Deploy = "deploy";
        public const string Rollback = "rollback";
        public const string Deployments = "deployments";
        public const string Shell = "shell";
        public const string ListFiles = "ls";
        public const string ReadFile = "read";
        /// <summary>Upload a file, directory or pattern (as zip) to a server transfer (added in 1.1).</summary>
        public const string Upload = "upload";
        /// <summary>Connect to host:port from the target machine and relay it through /ws/tunnel/{id} (added in 1.1).</summary>
        public const string Tunnel = "tunnel";
    }

    /// <summary>Thrown by request handlers for expected, user-facing failures (bad member name, bad arguments...).</summary>
    internal sealed class RpcException : Exception
    {
        public RpcException(string message) : base(message) { }
    }
}
