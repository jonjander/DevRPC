using DevRpc.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Internal helper mode used to deliver Ctrl+C to a console child process on Windows.
if (args.Length == 2 && args[0] == "--send-ctrl-c" && int.TryParse(args[1], out var ctrlPid))
    return Native.SendCtrlC(ctrlPid);

SidecarOptions options;
try
{
    options = SidecarOptions.Parse(args);
}
catch (HelpRequested)
{
    Console.WriteLine(SidecarOptions.Usage);
    return 0;
}
catch (Exception ex) when (ex is ArgumentException or IOException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine("devrpc-host: " + ex.Message);
    Console.Error.WriteLine("Run devrpc-host --help for usage.");
    return 2;
}

Native.EnableCtrlCForChildren();

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = Array.Empty<string>(), // our own parsing; the app's arguments must not become configuration
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Services.AddWindowsService(o => o.ServiceName = "DevRpcHost");
builder.Services.AddSystemd();
builder.Services.AddSingleton(options);
builder.Services.AddHostedService<Sidecar>();
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
// The supervised app may need time to stop gracefully.
builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(options.StopTimeoutSeconds + 15));

await builder.Build().RunAsync();
return 0;

