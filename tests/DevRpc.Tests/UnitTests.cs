using System.Text.Json.Nodes;
using DevRpc.Protocol;
using DevRpc.Runtime;
using Xunit;

namespace DevRpc.Tests;

public class ConsoleLogParserTests
{
    private static List<LogEntry> Parse(params string[] lines)
    {
        var list = new List<LogEntry>();
        var p = new ConsoleLogParser("app", "console", Levels.Info, list.Add);
        foreach (var l in lines) p.Line(l);
        p.Flush();
        return list;
    }

    [Fact]
    public void Folds_console_logger_format()
    {
        var e = Parse(
            "\u001b[40m\u001b[32minfo\u001b[39m\u001b[22m\u001b[49m: Sample.Device[0]",
            "      Connecting to COM3",
            "warn: Sample.Device[12]",
            "      Retry 2",
            "      second line").ToList();
        Assert.Equal(2, e.Count);
        Assert.Equal("info", e[0].Level);
        Assert.Equal("Sample.Device", e[0].Category);
        Assert.Equal("Connecting to COM3", e[0].Message);
        Assert.Equal("warn", e[1].Level);
        Assert.Equal("Retry 2\nsecond line", e[1].Message);
    }

    [Fact]
    public void Folds_stack_traces_and_raises_level()
    {
        var e = Parse(
            "plain line",
            "System.InvalidOperationException: boom",
            "   at Foo.Bar() in C:\\x.cs:line 3",
            "   at Foo.Baz()").ToList();
        Assert.Equal(2, e.Count);
        Assert.Equal("plain line", e[0].Message);
        Assert.Equal("error", e[1].Level);
        Assert.Equal("System.InvalidOperationException: boom", e[1].Message);
        Assert.Contains("at Foo.Baz()", e[1].Exception);
    }
}

public class DumperTests
{
    private sealed class Node
    {
        public Node? Next;
        public int Value { get; set; }
        private readonly string _secret = "s";
        public int Computed => Value * 2;
        public int Throws => throw new InvalidOperationException("nope");
        public override string ToString() => "Node" + Value + _secret;
    }

    [Fact]
    public void Handles_cycles_private_fields_and_throwing_getters()
    {
        var a = new Node { Value = 1 };
        a.Next = a;
        var j = (JsonObject)Dumper.Dump(a, 3)!;
        Assert.Equal(1, j["Value"]!.GetValue<int>());
        Assert.Equal("s", j["_secret"]!.GetValue<string>());
        Assert.Equal(2, j["Computed"]!.GetValue<int>());
        Assert.Contains("InvalidOperationException", j["Throws"]!.GetValue<string>());
        Assert.StartsWith("<cycle", j["Next"]!.GetValue<string>());
    }

    [Fact]
    public void Limits_collections_and_formats_bytes()
    {
        var j = (JsonArray)Dumper.Dump(Enumerable.Range(0, 100).ToList(), 2, maxItems: 5)!;
        Assert.Equal(6, j.Count);
        var b = (JsonObject)Dumper.Dump(new byte[] { 0x48, 0x49, 0x0D })!;
        Assert.Equal("48 49 0D", b["hex"]!.GetValue<string>());
        Assert.Equal("HI.", b["ascii"]!.GetValue<string>());
        Assert.Contains("lazy sequence", Dumper.Dump(Enumerable.Range(0, 3).Select(x => x))!.GetValue<string>());
    }
}

public class ConnectionUriTests
{
    [Theory]
    [InlineData("https://cc.example.com", "wss://cc.example.com/ws", "https://cc.example.com/")]
    [InlineData("http://localhost:5080/", "ws://localhost:5080/ws", "http://localhost:5080/")]
    [InlineData("wss://cc.example.com/ws", "wss://cc.example.com/ws", "https://cc.example.com/")]
    [InlineData("https://host/sub", "wss://host/sub/ws", "https://host/sub")]
    public void Normalizes(string input, string ws, string http)
    {
        Assert.Equal(ws, CcConnection.ToWebSocketUri(input).ToString());
        Assert.Equal(http, CcConnection.ToHttpBase(input).ToString());
    }
}
