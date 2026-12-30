namespace DevRpc.Server;

/// <summary>Configuration section "DevRpc" (env: DevRpc__ApiKey etc.).</summary>
public sealed class ServerOptions
{
    public const string Section = "DevRpc";

    /// <summary>Key for the agent side (MCP/CLI). Full control. Required, at least 32 characters.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// Key for targets (apps and devrpc-host): may only connect as a target and download patches. Also the secret
    /// that target-bound keys ("dt1.…", one per target name) are derived from. Defaults to <see cref="ApiKey"/>
    /// when empty — set it so the agent key never has to leave your machine.
    /// </summary>
    public string? TargetKey { get; set; }

    /// <summary>Timeline entries kept per target.</summary>
    public int LogCapacity { get; set; } = 50_000;

    /// <summary>Memory budget for the timeline of all targets together (each target gets at most a quarter).</summary>
    public int LogMaxMb { get; set; } = 256;

    /// <summary>Distinct target names the server tracks; the oldest disconnected ones are forgotten first.</summary>
    public int MaxTargets { get; set; } = 200;

    public int MaxPatchMb { get; set; } = 512;

    /// <summary>Largest file (or zip) a target can hand to the agent with download_file / devrpc pull.</summary>
    public int MaxTransferMb { get; set; } = 1024;

    /// <summary>Concurrent TCP tunnels per target.</summary>
    public int MaxTunnelsPerTarget { get; set; } = 16;

    public int PatchRetentionMinutes { get; set; } = 120;

    public int DefaultRpcTimeoutMs { get; set; } = 30_000;

    /// <summary>Azure App Service cuts HTTP requests at 230 s; stay below.</summary>
    public int MaxRpcTimeoutMs { get; set; } = 200_000;

    /// <summary>
    /// Take the client IP from the last X-Forwarded-For entry (the nearest proxy). Only enable behind a proxy that
    /// sets it, such as Azure App Service (the Bicep template does); otherwise clients could spoof their IP.
    /// </summary>
    public bool TrustForwardedHeaders { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || ApiKey.Trim().Length < 32)
            throw new InvalidOperationException("DevRpc:ApiKey must be set to a random string of at least 32 characters (env DevRpc__ApiKey). "
                                                + "Generate one with: devrpc keygen");
        if (!string.IsNullOrWhiteSpace(TargetKey) && TargetKey.Trim().Length < 32)
            throw new InvalidOperationException("DevRpc:TargetKey must be at least 32 characters when set.");
        ApiKey = ApiKey.Trim();
        TargetKey = string.IsNullOrWhiteSpace(TargetKey) ? null : TargetKey.Trim();
        if (TargetKey == ApiKey) TargetKey = null;
        LogCapacity = Math.Max(1000, LogCapacity);
        LogMaxMb = Math.Max(16, LogMaxMb);
        MaxTargets = Math.Max(10, MaxTargets);
    }
}
