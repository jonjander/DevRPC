# DevRpc

Remote debugging for AI agents. Mark code with `[DevRpc]`; when the app runs with `DEVRPC_URL` and
`DEVRPC_KEY` set, it dials out to a DevRpc CC server where an agent (via the `devrpc mcp` server) can:

- invoke methods (async, out/ref, overloads, UI-thread aware) and read/write any value, including private fields below exposed members,
- trace calls (arguments, result, exception, duration; slow calls reported while running), listen to events, watch values,
- read one real-time timeline of Console, ILogger, Trace/Debug, exceptions and lifecycle events,
- deploy patches and roll back through the `devrpc-host` sidecar.

```csharp
using DevRpc;

[DevRpc("Link to device Z")]          // every public member of the class
public class DeviceLink
{
    public int BaudRate { get; set; } = 9600;
    public Task<bool> ConnectAsync() { ... }
}

public class Pump
{
    [DevRpc] private double _pressure;                     // single members, any visibility
    [DevRpc("Starts the pump", Trace = true)] public void Start() { ... }
    [DevRpc] public event EventHandler<double>? Alarm;
}
```

No startup code: a build-time weaver adds the auto-start, instance tracking and call-trace hooks.
Without `DEVRPC_URL`/`DEVRPC_KEY` (environment or `devrpc.json` next to the executable) the agent stays inert.

Build switches:

```xml
<DevRpcEnabled Condition="'$(Configuration)' == 'Release'">false</DevRpcEnabled>  <!-- compile everything out -->
<DevRpcWeave>false</DevRpcWeave>  <!-- attributes only; call DevRpcAgent.Start(...) yourself -->
```

Targets netstandard2.0 (.NET Framework 4.6.2+) and net8.0+. Not for trimmed/NativeAOT apps. Hot reload does not apply to woven methods.
