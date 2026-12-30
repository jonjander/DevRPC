using System.Text.Json.Nodes;
using DevRpc.Protocol;
using DevRpc.Runtime;
using Xunit;

namespace DevRpc.Tests;

/// <summary>
/// Starts the in-process agent against an unreachable server so captures, tracing and operations
/// run for real while entries stay in the local buffer where tests can inspect them.
/// </summary>
public sealed class AgentFixture
{
    private static readonly object Lock = new();
    private static bool s_started;

    public AgentFixture()
    {
        lock (Lock)
        {
            if (s_started) return;
            Environment.SetEnvironmentVariable("DEVRPC_QUIET", "1");
            Agent.StartExplicit("http://127.0.0.1:9", "test-key", "unit-tests");
            // Make sure the subject assembly is registered (module initializer ran when it loaded).
            Catalog.Register(typeof(WeaveSubject.Device).Assembly);
            s_started = true;
        }
    }

    internal static Task<JsonNode?> Op(string op, JsonObject args) => Operations.HandleAsync(op, args, CancellationToken.None);

    /// <summary>Waits for an entry matching the predicate to appear in the agent buffer.</summary>
    internal static LogEntry WaitFor(Func<LogEntry, bool> predicate, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var seen = new List<LogEntry>();
        while (Environment.TickCount64 < deadline)
        {
            foreach (var e in Agent.Buffer.Take(1000))
            {
                seen.Add(e);
            }
            var hit = seen.FirstOrDefault(predicate);
            if (hit != null) return hit;
            Thread.Sleep(20);
        }
        throw new Xunit.Sdk.XunitException("No matching entry. Seen:\n" + string.Join("\n", seen.Select(e => $"[{e.Type}/{e.Level}] {e.Message}")));
    }
}

[CollectionDefinition("agent")]
public sealed class AgentCollection : ICollectionFixture<AgentFixture>;
