using System.Text.Json.Nodes;
using DevRpc.Protocol;
using DevRpc.Runtime;
using WeaveSubject;
using Xunit;
using static DevRpc.Tests.AgentFixture;

namespace DevRpc.Tests;

[Collection("agent")]
public class OperationsTests
{
    private static JsonObject A(object anon) => JsonNode.Parse(Json.Serialize(anon))!.AsObject();

    private static async Task<JsonObject> Ok(string op, object args) => (JsonObject)(await Op(op, A(args)))!;

    [Fact]
    public async Task Catalog_lists_exposed_members_with_values()
    {
        var holder = new Holder();
        var result = await Ok(Ops.Catalog, new { });
        var types = result["types"]!.AsArray().Select(t => t!["type"]!.GetValue<string>()).ToList();
        Assert.Contains("Device", types);
        Assert.Contains("Statics", types);
        Assert.DoesNotContain("DerivedDevice", types); // no attribute of its own
        var device = result["types"]!.AsArray().First(t => t!["type"]!.GetValue<string>() == "Device")!;
        var ids = device["members"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).ToList();
        Assert.Contains("Device.Add", ids);
        Assert.Contains("Device.BaudRate", ids);
        Assert.Contains("Device.DataReceived", ids);
        Assert.DoesNotContain("Device.Ignored", ids);
        Assert.DoesNotContain("Device.ToString", ids);
        Assert.DoesNotContain("Device._port", ids); // private, not attributed
        var statics = result["types"]!.AsArray().First(t => t!["type"]!.GetValue<string>() == "Statics")!;
        Assert.True(statics["static"]!.GetValue<bool>());
        var counter = statics["members"]!.AsArray().First(m => m!["id"]!.GetValue<string>() == "Statics.Counter")!;
        Assert.NotNull(counter["value"]);
        GC.KeepAlive(holder);
    }

    [Fact]
    public async Task Invoke_static_instance_async_out_and_overloads()
    {
        var r = await Ok(Ops.Invoke, new { member = "Statics.Fact", args = new { n = 5 } });
        Assert.Equal("completed", r["status"]!.GetValue<string>());
        Assert.Equal(120, r["result"]!.GetValue<long>());

        var d = new WithLock();
        r = await Ok(Ops.Invoke, new { member = "WithLock.Locked", instance = InstanceRegistry.IdOf(d) });
        Assert.Equal(1, r["result"]!.GetValue<int>());

        var dev = new Device();
        var id = InstanceRegistry.IdOf(dev);
        r = await Ok(Ops.Invoke, new { member = "Device.AddAsync", instance = id, args = new[] { 20, 22 } });
        Assert.Equal(42, r["result"]!.GetValue<int>());

        r = await Ok(Ops.Invoke, new { member = "Device.TryParse", instance = id, args = new { s = "17" } });
        Assert.True(r["result"]!.GetValue<bool>());
        Assert.Equal(17, r["out"]!["value"]!.GetValue<int>());

        r = await Ok(Ops.Invoke, new { member = "Device.Greet", instance = id });
        Assert.Equal("hi world", r["result"]!.GetValue<string>());

        r = await Ok(Ops.Invoke, new { member = "Device.Fail", instance = id });
        Assert.Equal("threw", r["status"]!.GetValue<string>());
        Assert.Equal("boom", r["exception"]!["message"]!.GetValue<string>());

        var o = new Overloads();
        r = await Ok(Ops.Invoke, new { member = "Overloads.Do", instance = InstanceRegistry.IdOf(o), args = new { s = "a" } });
        Assert.Equal("string a", r["result"]!.GetValue<string>());
        r = await Ok(Ops.Invoke, new { member = "Overloads.Do", instance = InstanceRegistry.IdOf(o), args = new { x = 1, y = 2 } });
        Assert.Equal("two 3", r["result"]!.GetValue<string>());
        r = await Ok(Ops.Invoke, new { member = "Overloads.Do(int)", instance = InstanceRegistry.IdOf(o), args = new[] { 5 } });
        Assert.Equal("int 5", r["result"]!.GetValue<string>());

        // Numbers as strings are accepted.
        r = await Ok(Ops.Invoke, new { member = "Statics.Fact", args = new { n = "4" } });
        Assert.Equal(24, r["result"]!.GetValue<long>());
    }

    [Fact]
    public async Task Invoke_reports_long_calls_as_running()
    {
        var dev = new Device();
        var r = await Ok(Ops.Invoke, new { member = "Device.Slow", instance = InstanceRegistry.IdOf(dev), args = new { ms = 3000 }, timeoutMs = 300 });
        // CancellationToken is cancelled at the RPC timeout, so the call either completes cancelled or is reported as running.
        Assert.Contains(r["status"]!.GetValue<string>(), new[] { "running", "threw" });
    }

    [Fact]
    public async Task Invoke_errors_are_helpful()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(() => Op(Ops.Invoke, A(new { member = "Nope.Nothing" })));
        Assert.Contains("No exposed method", ex.Message);
        ex = await Assert.ThrowsAsync<RpcException>(() => Op(Ops.Invoke, A(new { member = "Device.BaudRate" })));
        Assert.Contains("use get/set", ex.Message);
        ex = await Assert.ThrowsAsync<RpcException>(() => Op(Ops.Invoke, A(new { member = "Statics.Fact", args = new { n = "abc" } })));
        Assert.Contains("cannot convert", ex.Message);
        new Device(); new Device();
        ex = await Assert.ThrowsAsync<RpcException>(() => Op(Ops.Invoke, A(new { member = "Device.Add", args = new[] { 1, 2 } })));
        Assert.Contains("live instances of Device", ex.Message);
    }

    [Fact]
    public async Task Get_and_set_with_paths_struct_writeback_and_readonly()
    {
        var h = new Holder();
        var id = InstanceRegistry.IdOf(h);
        var r = await Ok(Ops.Get, new { path = "Holder.Settings.Baud", instance = id });
        Assert.Equal(1200, r["value"]!.GetValue<int>());

        // Settings is a struct field: the change must be written back into the holder.
        r = await Ok(Ops.Set, new { path = "Holder.Settings.Baud", instance = id, value = 115200 });
        Assert.Equal(115200, h.Settings.Baud);

        r = await Ok(Ops.Set, new { path = "Holder.Map[\"a\"]", instance = id, value = 99 });
        Assert.Equal(99, h.Map["a"]);
        r = await Ok(Ops.Set, new { path = "Holder.List[0].Name", instance = id, value = "changed" });
        Assert.Equal("changed", h.List[0].Name);

        r = await Ok(Ops.Get, new { path = "Holder", instance = id, depth = 2 });
        Assert.Equal("Holder", r["value"]!["$type"]!.GetValue<string>());

        await Assert.ThrowsAsync<RpcException>(() => Op(Ops.Set, A(new { path = "Holder.Locked", instance = id, value = 1 })));
        // Get-only auto property is writable through its backing field.
        await Ok(Ops.Set, new { path = "Holder.GetOnly", instance = id, value = 8 });
        Assert.Equal(8, h.GetOnly);

        await Ok(Ops.Set, new { path = "Statics.Counter", value = 41 });
        Assert.Equal(42, Statics.Inc());

        // Private state of an exposed instance is reachable for reading and writing.
        var dev = new Device();
        r = await Ok(Ops.Get, new { path = "Device._port", instance = InstanceRegistry.IdOf(dev) });
        Assert.Equal("COM3", r["value"]!.GetValue<string>());
        await Ok(Ops.Set, new { path = "Device._port", instance = InstanceRegistry.IdOf(dev), value = "COM7" });
        Assert.Equal("Device(COM7@9600)", dev.ToString());
    }

    [Fact]
    public async Task Watch_events_and_values()
    {
        var p = new Publisher();
        await Ok(Ops.Watch, new { member = "Publisher.Tick" });
        await Ok(Ops.Watch, new { member = "Publisher.Changed" });
        Publisher.FireTick(3);
        WaitFor(e => e.Type == EntryTypes.Event && e.Message.Contains("Publisher.Tick raised") && e.Message.Contains("\"t3\""));
        p.FireChanged();
        WaitFor(e => e.Type == EntryTypes.Event && e.Message.Contains("Publisher.Changed"));
        // Instances created after the subscription are attached automatically.
        var p2 = new Publisher();
        p2.FireChanged();
        WaitFor(e => e.Type == EntryTypes.Event && e.Message.Contains("Publisher.Changed#" + InstanceRegistry.IdOf(p2)));
        await Ok(Ops.Watch, new { member = "Publisher.Tick", on = false });
        await Ok(Ops.Watch, new { member = "Publisher.Changed", on = false });

        Statics.Counter = 100;
        await Ok(Ops.Watch, new { member = "Statics.Counter", intervalMs = 50 });
        WaitFor(e => e.Type == EntryTypes.Watch && e.Message.Contains("Statics.Counter = 100"));
        Statics.Counter = 101;
        WaitFor(e => e.Type == EntryTypes.Watch && e.Message.Contains("100 → 101"));
        await Ok(Ops.Watch, new { member = "Statics.Counter", on = false });
        GC.KeepAlive(p);
    }

    [Fact]
    public async Task Dumping_never_forces_lazies_or_reads_pending_work()
    {
        var d = new Device();
        var r = await Ok(Ops.Get, new { path = "Device", instance = InstanceRegistry.IdOf(d) });
        Assert.False(r["value"]!["Lazy"]!["isValueCreated"]!.GetValue<bool>());
        Assert.False(d.Lazy.IsValueCreated);
    }

    [Fact]
    public async Task Events_with_return_values_are_not_listened_to()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(() => Op(Ops.Watch, A(new { member = "Publisher.Validate" })));
        Assert.Contains("returns a value", ex.Message);
        Assert.True(new Publisher().RaiseValidate(1));
    }

    [Fact]
    public async Task Configure_and_process()
    {
        var r = await Ok(Ops.Configure, new { minLevel = "info", firstChance = true });
        Assert.Equal("info", r["minLevel"]!.GetValue<string>());
        try { throw new FormatException("first chance probe"); } catch { }
        WaitFor(e => e.Source == "firstchance" && e.Message.Contains("first chance probe"));
        await Ok(Ops.Configure, new { minLevel = "debug", firstChance = false });

        var p = await Ok(Ops.Process, new { env = true });
        Assert.True(p["process"]!["pid"]!.GetValue<int>() > 0);
        Assert.NotNull(p["network"]);
    }

    [Fact]
    public void Console_and_trace_output_is_captured()
    {
        Console.WriteLine("hello from console åäö");
        WaitFor(e => e.Source == "console" && e.Message == "hello from console åäö");
        System.Diagnostics.Trace.TraceWarning("trace warning {0}", 7);
        WaitFor(e => e.Source == "trace" && e.Level == "warn" && e.Message.Contains("trace warning 7"));
        DevRpcLog.Data("snapshot", new { a = 1, b = "two" });
        var entry = WaitFor(e => e.Source == "api" && e.Message == "snapshot");
        Assert.Equal(1, entry.Data!["a"]!.GetValue<int>());
    }
}
