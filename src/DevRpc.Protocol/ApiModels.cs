#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

// REST models between the agent side (DevRpc.Cli / MCP) and the CC server.
namespace DevRpc.Protocol
{
    internal sealed class TargetInfo
    {
        public string Name { get; set; } = "";
        public EndpointInfo? App { get; set; }
        public EndpointInfo? Host { get; set; }
        public DateTimeOffset? LastLogAt { get; set; }
    }

    internal sealed class EndpointInfo
    {
        public bool Connected { get; set; }
        public DateTimeOffset ConnectedAt { get; set; }
        public DateTimeOffset? DisconnectedAt { get; set; }
        public DateTimeOffset LastSeen { get; set; }
        public string? RemoteIp { get; set; }
        public HelloInfo Hello { get; set; } = new HelloInfo();
    }

    internal sealed class RpcRequest
    {
        public string Op { get; set; } = "";
        public JsonObject? Args { get; set; }
        public int? TimeoutMs { get; set; }
    }

    internal sealed class RpcResponse
    {
        public bool Ok { get; set; }
        public JsonNode? Result { get; set; }
        public string? Error { get; set; }
        public long DurationMs { get; set; }
    }

    internal sealed class LogQueryResult
    {
        public List<LogEntry> Entries { get; set; } = new List<LogEntry>();
        /// <summary>Pass as "after" to continue reading.</summary>
        public long Next { get; set; }
        /// <summary>Oldest sequence number still held by the server.</summary>
        public long Oldest { get; set; }
        /// <summary>Newest sequence number on the server.</summary>
        public long Latest { get; set; }
        /// <summary>More matching entries exist after the last returned one.</summary>
        public bool More { get; set; }
        /// <summary>Changes when the server restarts (sequence numbers start over).</summary>
        public string? Epoch { get; set; }
        /// <summary>The given cursor was ahead of the server (it restarted); reading started from the beginning.</summary>
        public bool CursorReset { get; set; }
    }

    internal sealed class PatchInfo
    {
        public string Id { get; set; } = "";
        /// <summary>The target the patch is meant for (target-bound keys may only download their own patches).</summary>
        public string? Target { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
    }

    /// <summary>A file on its way from a target to the agent machine (download_file / devrpc pull).</summary>
    internal sealed class TransferInfo
    {
        public string Id { get; set; } = "";
        public string Target { get; set; } = "";
        public string Path { get; set; } = "";
        /// <summary>File name to use locally (a .zip for directories and patterns).</summary>
        public string Name { get; set; } = "";
        /// <summary>pending | uploading | complete | failed</summary>
        public string State { get; set; } = "pending";
        public long Size { get; set; }
        public long Received { get; set; }
        public string? Sha256 { get; set; }
        public bool Zip { get; set; }
        public int Files { get; set; }
        public string? Error { get; set; }
    }

    internal sealed class TransferRequest
    {
        public string Target { get; set; } = "";
        public string Path { get; set; } = "";
    }

    internal sealed class ServerInfo
    {
        public string Version { get; set; } = "";
        public DateTimeOffset StartedAt { get; set; }
        public int Targets { get; set; }
        public long LatestSeq { get; set; }
        public int LogCapacity { get; set; }
    }
}
