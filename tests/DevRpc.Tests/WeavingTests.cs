using System.Reflection;
using DevRpc.Runtime;
using DevRpc.Woven;
using WeaveSubject;
using Xunit;

namespace DevRpc.Tests;

/// <summary>Woven methods must behave exactly like the originals, traced or not.</summary>
[Collection("agent")]
public class WeavingTests
{
    private static void Trace(string member, bool on = true)
    {
        foreach (var m in Catalog.FindMembers(member)) Listeners.Set(m, on, null);
    }

    [Fact]
    public void Assembly_is_marked_and_methods_are_woven()
    {
        var asm = typeof(Device).Assembly;
        Assert.NotNull(asm.GetCustomAttribute<DevRpcWovenAttribute>());
        Assert.True(typeof(Device).GetMethod("Add")!.IsDefined(typeof(DevRpcWovenAttribute)));
        Assert.False(typeof(Device).GetMethod("Ignored")!.IsDefined(typeof(DevRpcWovenAttribute)));
        Assert.False(typeof(Device).GetMethod("ToString")!.IsDefined(typeof(DevRpcWovenAttribute)));
        // The body lives in a private implementation method.
        Assert.NotNull(typeof(Device).GetMethod("<Add>devrpc", BindingFlags.NonPublic | BindingFlags.Instance));
    }

    [Fact]
    public async Task Untraced_methods_behave_normally()
    {
        var d = new Device(115200);
        Assert.Equal(115200, d.BaudRate);
        Assert.Equal(5, d.Add(2, 3));
        Assert.Equal("x", d.Echo("x"));
        Assert.Equal(7, await d.AddAsync(3, 4));
        Assert.True(d.TryParse("42", out var v));
        Assert.Equal(42, v);
        int a = 1, b = 2;
        d.Swap(ref a, ref b);
        Assert.Equal((2, 1), (a, b));
        Assert.Equal(8, d.ReadIn(4));
        Assert.Equal("q", d.Identity("q"));
        Assert.Equal(9, d.Max(3, 9));
        Assert.Equal(new[] { 0, 1, 2 }, d.Range(3).ToArray());
        Assert.Equal(6, d.SumSpan(new[] { 1, 2, 3 }));
        Assert.Equal(6, await d.VtAsync(5));
        Assert.Equal(10, d.Branchy(5));
        Assert.Equal(-1, d.Branchy(-5));
        Assert.Equal(3, d.Count(1, 2, 3));
        Assert.Equal("hi world", d.Greet());
        Assert.Equal("derived:base", new DerivedDevice().Virt());
        Assert.Equal(5, Device.StaticAdd(2, 3));
        Assert.Equal(7, new Generic<int>().Echo(7));
        Assert.Equal("b", new Generic<int>().Pair(1, "b"));
        Assert.Equal(new List<string> { "w" }, new Generic<string>().Wrap("w"));
        Assert.Equal(6, Point.Make(1, 2).Sum(3));
        Assert.Equal(12, ((IRunner)new Runner()).Run(4));
        Assert.Equal(120, Statics.Fact(5));
        Assert.Equal(1, new WithLock().Locked());
        Assert.Equal(11, DerefViaPointer(d, 11));
        Assert.Throws<InvalidOperationException>(() => d.Fail());
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.FailAsync());
    }

    private static unsafe int DerefViaPointer(Device d, int value) => d.Deref(&value);

    [Fact]
    public async Task Traced_methods_behave_normally_and_are_logged()
    {
        Trace("Device.Add");
        Trace("Device.AddAsync");
        Trace("Device.TryParse");
        Trace("Device.Swap");
        Trace("Device.Fail");
        Trace("Device.FailAsync");
        Trace("Device.Identity");
        Trace("Device.SumSpan");
        Trace("Generic.Pair");
        Trace("Point.Sum");
        Trace("Runner.WeaveSubject.IRunner.Run");
        Trace("Device.Range");
        try
        {
            var d = new Device();
            Assert.Equal(5, d.Add(2, 3));
            AgentFixture.WaitFor(e => e.Message.StartsWith("Device.Add#") && e.Message.Contains("(a: 2, b: 3) → 5"));

            Assert.Equal(7, await d.AddAsync(3, 4));
            AgentFixture.WaitFor(e => e.Message.Contains("Device.AddAsync") && e.Message.Contains("→ 7"));

            Assert.True(d.TryParse("42", out var v));
            Assert.Equal(42, v);
            AgentFixture.WaitFor(e => e.Message.Contains("Device.TryParse") && e.Message.Contains("out value: 42"));

            int a = 1, b = 2;
            d.Swap(ref a, ref b);
            Assert.Equal((2, 1), (a, b));
            AgentFixture.WaitFor(e => e.Message.Contains("Device.Swap") && e.Message.Contains("a: 1, b: 2") && e.Message.Contains("out a: 2, b: 1"));

            var ex = Assert.Throws<InvalidOperationException>(() => d.Fail());
            Assert.Equal("boom", ex.Message);
            AgentFixture.WaitFor(e => e.Message.Contains("Device.Fail") && e.Message.Contains("threw InvalidOperationException: boom") && e.Level == "error");

            await Assert.ThrowsAsync<InvalidOperationException>(() => d.FailAsync());
            AgentFixture.WaitFor(e => e.Message.Contains("Device.FailAsync") && e.Message.Contains("async boom"));

            Assert.Equal("q", d.Identity("q"));
            AgentFixture.WaitFor(e => e.Message.Contains("Device.Identity") && e.Message.Contains("\"q\""));

            Assert.Equal(6, d.SumSpan(new[] { 1, 2, 3 }));
            AgentFixture.WaitFor(e => e.Message.Contains("Device.SumSpan") && e.Message.Contains("→ 6"));

            Assert.Equal("b", new Generic<int>().Pair(1, "b"));
            AgentFixture.WaitFor(e => e.Message.Contains("Generic.Pair") && e.Message.Contains("→ \"b\""));

            Assert.Equal(6, Point.Make(1, 2).Sum(3));
            AgentFixture.WaitFor(e => e.Message.Contains("Point.Sum") && e.Message.Contains("→ 6"));

            Assert.Equal(12, ((IRunner)new Runner()).Run(4));
            AgentFixture.WaitFor(e => e.Message.Contains("IRunner.Run") && e.Message.Contains("→ 12"));

            Assert.Equal(new[] { 0, 1 }, d.Range(2).ToArray());
        }
        finally
        {
            foreach (var p in Tracing.EnabledProbes()) Tracing.SetEnabled(p.Method, p.DisplayName, false);
        }
    }

    [Fact]
    public async Task Traced_pending_ValueTask_is_neither_blocked_on_nor_consumed()
    {
        Trace("Device.PendingVtAsync");
        try
        {
            var d = new Device();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var vt = d.PendingVtAsync(500);
            Assert.True(sw.ElapsedMilliseconds < 300, "the traced call blocked for " + sw.ElapsedMilliseconds + " ms");
            Assert.Equal("done", await vt);
            AgentFixture.WaitFor(e => e.Message.Contains("Device.PendingVtAsync") && e.Message.Contains("→ \"done\""));
        }
        finally
        {
            Trace("Device.PendingVtAsync", false);
        }
    }

    [Fact]
    public void Tracing_does_not_change_exception_filter_semantics()
    {
        // .NET runs "when" filters before inner finally blocks; a catch/rethrow wrapper would flip that.
        Trace("Device.ThrowWithFinally");
        try
        {
            var d = new Device();
            int seen = -1;
            try { d.ThrowWithFinally(); }
            catch (InvalidOperationException) when ((seen = Device.FinallyState) >= 0) { }
            Assert.Equal(1, seen);
            Assert.Equal(2, Device.FinallyState);
            AgentFixture.WaitFor(e => e.Message.Contains("Device.ThrowWithFinally") && e.Message.Contains("threw InvalidOperationException: filtered"));
        }
        finally
        {
            Trace("Device.ThrowWithFinally", false);
        }
    }

    [Fact]
    public void In_parameters_of_virtual_methods_are_traced_with_their_value()
    {
        Trace("Device.VirtIn");
        try
        {
            Assert.Equal(50, new Device().VirtIn(5));
            AgentFixture.WaitFor(e => e.Message.Contains("Device.VirtIn") && e.Message.Contains("x: 5") && e.Message.Contains("→ 50"));
        }
        finally
        {
            Trace("Device.VirtIn", false);
        }
    }

    [Fact]
    public async Task Slow_calls_are_reported_while_running()
    {
        Trace("Device.Slow");
        try
        {
            var task = new Device().Slow(3000, CancellationToken.None);
            AgentFixture.WaitFor(e => e.Message.Contains("Device.Slow") && e.Message.Contains("still running"), 6000);
            Assert.Equal(3000, await task);
        }
        finally
        {
            Trace("Device.Slow", false);
        }
    }

    [Fact]
    public void Instances_are_tracked_by_woven_constructors()
    {
        var d = new Device(1234);
        Assert.True(InstanceRegistry.IdOf(d) > 0);
        var derived = new DerivedDevice();
        Assert.True(InstanceRegistry.IdOf(derived) > 0);
        Assert.Contains(InstanceRegistry.Of(typeof(Device)), kv => ReferenceEquals(kv.Value, derived));
        var g = new Generic<int>();
        Assert.True(InstanceRegistry.IdOf(g) > 0);
        Assert.Contains(InstanceRegistry.Of(typeof(Generic<>)), kv => ReferenceEquals(kv.Value, g));
        GC.KeepAlive(d);
    }
}
