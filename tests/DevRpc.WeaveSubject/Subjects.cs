using System.Runtime.CompilerServices;
using DevRpc;

namespace WeaveSubject;

[DevRpc("A simulated device")]
public class Device
{
    public int BaudRate { get; set; } = 9600;
    private string _port = "COM3";
    public int Calls;
    public event EventHandler<string>? DataReceived;

    public Device() { }

    public Device(int baud) : this() { BaudRate = baud; }

    public int Add(int a, int b) { Calls++; return a + b; }

    public void DoNothing() { Calls++; }

    public string Echo(string s) => s;

    public async Task<int> AddAsync(int a, int b)
    {
        await Task.Delay(10);
        return a + b;
    }

    public async Task FailAsync()
    {
        await Task.Yield();
        throw new InvalidOperationException("async boom");
    }

    public void Fail() => throw new InvalidOperationException("boom");

    public bool TryParse(string s, out int value) => int.TryParse(s, out value);

    public void Swap(ref int a, ref int b) => (a, b) = (b, a);

    public int ReadIn(in int x) => x * 2;

    public T Identity<T>(T value) => value;

    public T Max<T>(T a, T b) where T : IComparable<T> => a.CompareTo(b) >= 0 ? a : b;

    public IEnumerable<int> Range(int n)
    {
        for (int i = 0; i < n; i++) yield return i;
    }

    public int SumSpan(ReadOnlySpan<int> span)
    {
        int s = 0;
        foreach (var x in span) s += x;
        return s;
    }

    public ValueTask<int> VtAsync(int x) => new(x + 1);

    public void Raise(string s) => DataReceived?.Invoke(this, s);

    public int Branchy(int x)
    {
        if (x > 0)
        {
            try { return checked(x * 2); }
            finally { Calls++; }
        }
        return -1;
    }

    public int Count(params int[] xs) => xs.Length;

    public string Greet(string name = "world") => "hi " + name;

    public async Task<int> Slow(int ms, CancellationToken ct)
    {
        await Task.Delay(ms, ct);
        return ms;
    }

    public unsafe int Deref(int* p) => *p;

    [DevRpc(Ignore = true)]
    public void Ignored() { }

    public virtual string Virt() => "base";

    public virtual int VirtIn(in int x) => x * 10;

    public async ValueTask<string> PendingVtAsync(int ms)
    {
        await Task.Delay(ms);
        return "done";
    }

    public static int FinallyState;

    public void ThrowWithFinally()
    {
        try
        {
            FinallyState = 1;
            throw new InvalidOperationException("filtered");
        }
        finally
        {
            FinallyState = 2;
        }
    }

    public Lazy<int> Lazy = new(() => throw new InvalidOperationException("factory must not run"));

    public static int StaticAdd(int a, int b) => a + b;

    public override string ToString() => $"Device({_port}@{BaudRate})";
}

public class DerivedDevice : Device
{
    public override string Virt() => "derived:" + base.Virt();
}

public class Generic<T>
{
    [DevRpc] public T Echo(T v) => v;

    [DevRpc] public U Pair<U>(T a, U b) => b;

    [DevRpc] public List<T> Wrap(T v) => new() { v };
}

public struct Point
{
    public int X;
    public int Y;

    [DevRpc] public int Sum(int z) => X + Y + z;

    [DevRpc] public static Point Make(int x, int y) => new() { X = x, Y = y };
}

public interface IRunner
{
    int Run(int x);
}

public class Runner : IRunner
{
    [DevRpc] int IRunner.Run(int x) => x * 3;
}

public static class Statics
{
    [DevRpc] public static int Counter;

    [DevRpc] public static int Inc() => ++Counter;

    [DevRpc] public static long Fact(int n) => n <= 1 ? 1 : n * Fact(n - 1);
}

public struct Settings
{
    public int Baud;
    public string Name;
}

public class Holder
{
    [DevRpc] public Settings Settings = new() { Baud = 1200, Name = "s" };
    [DevRpc] public Dictionary<string, int> Map = new() { ["a"] = 1 };
    [DevRpc] public List<Settings> List = new() { new Settings { Baud = 1, Name = "x" } };
    [DevRpc(ReadOnly = true)] public int Locked = 5;
    [DevRpc] public int GetOnly { get; } = 7;
}

public class WithLock
{
    [DevRpc]
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Locked() => 1;
}

public abstract class AbstractThing
{
    [DevRpc] public abstract int Abs();
}

public class Overloads
{
    [DevRpc] public string Do(int x) => "int " + x;

    [DevRpc] public string Do(string s) => "string " + s;

    [DevRpc] public string Do(int x, int y) => "two " + (x + y);
}

public class Publisher
{
    [DevRpc] public event Func<int, bool>? Validate;

    public bool RaiseValidate(int n) => Validate?.Invoke(n) ?? true;

    [DevRpc] public static event Action<int, string>? Tick;

    [DevRpc] public event EventHandler? Changed;

    public static void FireTick(int n) => Tick?.Invoke(n, "t" + n);

    public void FireChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
