using System;
using System.Diagnostics;
using DevRpc.Protocol;
using DevRpc.Runtime;

namespace DevRpc
{
    /// <summary>
    /// Optional control of the in-process agent. Normally nothing is needed: the agent starts by itself
    /// when DEVRPC_URL and DEVRPC_KEY are set (environment or devrpc.json next to the executable).
    /// All members compile away when DevRpc is disabled.
    /// </summary>
    public static class DevRpcAgent
    {
        /// <summary>Starts the agent with explicit settings (overrides environment/devrpc.json). No-op if already running.</summary>
        /// <param name="url">CC server, e.g. https://my-devrpc.azurewebsites.net</param>
        /// <param name="key">API key (the server's target key).</param>
        /// <param name="name">Target name shown to the agent. Defaults to process@machine.</param>
        [Conditional("DEVRPC")]
        public static void Start(string url, string key, string? name = null)
        {
            Agent.StartExplicit(url, key, name);
        }

        /// <summary>Disconnects and stops all capture. The process continues normally.</summary>
        [Conditional("DEVRPC")]
        public static void Stop()
        {
            Agent.Stop();
        }

        /// <summary>
        /// Makes an object reachable for instance members. Only needed when the build-time weaver is off
        /// (it tracks instances of [DevRpc] types automatically) or for objects created before the agent started.
        /// </summary>
        [Conditional("DEVRPC")]
        public static void Track(object instance)
        {
            InstanceRegistry.Track(instance);
        }
    }

    /// <summary>
    /// Writes straight into the DevRpc timeline (in addition to whatever logging the app already does,
    /// which is captured automatically). All members compile away when DevRpc is disabled.
    /// </summary>
    public static class DevRpcLog
    {
        [Conditional("DEVRPC")]
        public static void Debug(string message) => Agent.Log(Levels.Debug, message, null, null);

        [Conditional("DEVRPC")]
        public static void Info(string message) => Agent.Log(Levels.Info, message, null, null);

        [Conditional("DEVRPC")]
        public static void Warn(string message, Exception? exception = null) => Agent.Log(Levels.Warn, message, exception, null);

        [Conditional("DEVRPC")]
        public static void Error(string message, Exception? exception = null) => Agent.Log(Levels.Error, message, exception, null);

        /// <summary>Logs a message together with a structured snapshot of <paramref name="data"/> (any object).</summary>
        [Conditional("DEVRPC")]
        public static void Data(string message, object? data) => Agent.Log(Levels.Info, message, null, data);
    }
}
