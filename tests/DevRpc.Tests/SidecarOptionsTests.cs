using System.Text.Json;
using DevRpc.Host;
using Xunit;

namespace DevRpc.Tests;

/// <summary>devrpc-host settings, including requirement K4 (relative "command" in devrpc-host.json).</summary>
public class SidecarOptionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "devrpc-options-" + Guid.NewGuid().ToString("N")[..8]);

    public SidecarOptionsTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "App"));
        File.WriteAllText(Path.Combine(_dir, "App", "Tool.exe"), "");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private SidecarOptions Parse(object config, params string[] extra)
    {
        var path = Path.Combine(_dir, "devrpc-host.json");
        File.WriteAllText(path, JsonSerializer.Serialize(config));
        return SidecarOptions.Parse(new[] { "--config", path }.Concat(extra).ToArray());
    }

    [Fact]
    public void Relative_command_with_a_directory_is_relative_to_the_config_file()
    {
        // The current directory is the test runner's, not the config file's.
        var o = Parse(new { url = "https://cc.example", key = "k", name = "t", command = "App\\Tool.exe", args = new[] { "--bench" }, appDir = "App", dataDir = "data" });
        Assert.Equal(Path.Combine(_dir, "App", "Tool.exe"), o.Command);
        Assert.Equal(Path.Combine(_dir, "App"), o.AppDir);
        Assert.Equal(new[] { "--bench" }, o.Args);

        o = Parse(new { url = "https://cc.example", key = "k", name = "t", command = "App/Tool.exe", appDir = "App", dataDir = "data" });
        Assert.Equal(Path.Combine(_dir, "App", "Tool.exe"), o.Command);
    }

    [Fact]
    public void Bare_and_absolute_commands_are_left_alone()
    {
        var o = Parse(new { url = "https://cc.example", key = "k", name = "t", command = "dotnet", args = new[] { "App.dll" }, appDir = "App", dataDir = "data" });
        Assert.Equal("dotnet", o.Command);
        var abs = Path.Combine(_dir, "App", "Tool.exe");
        o = Parse(new { url = "https://cc.example", key = "k", name = "t", command = abs, appDir = "App", dataDir = "data" });
        Assert.Equal(abs, o.Command);
    }

    [Fact]
    public void Stdin_and_tunnel_settings()
    {
        var o = Parse(new { url = "https://cc.example", key = "k", name = "t", command = "dotnet", appDir = "App", dataDir = "data", stdin = "console", allowTunnel = true });
        Assert.Equal("console", o.Stdin);
        Assert.True(o.AllowTunnel);
        Assert.False(o.AllowShell);

        o = Parse(new { url = "https://cc.example", key = "k", name = "t", command = "dotnet", appDir = "App", dataDir = "data" }, "--stdin", "console", "--allow-tunnel");
        Assert.Equal("console", o.Stdin);
        Assert.True(o.AllowTunnel);

        Assert.Throws<ArgumentException>(() => Parse(new { url = "https://cc.example", key = "k", name = "t", command = "dotnet", appDir = "App", dataDir = "data", stdin = "keyboard" }));
    }
}
