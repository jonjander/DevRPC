using System.Net;
using System.Net.Sockets;
using System.Text;
using DevRpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SampleDevice;

if (args.Contains("--simulator"))
{
    var port = args.SkipWhile(a => a != "--simulator").Skip(1).Select(a => int.TryParse(a, out var p) ? p : 0).FirstOrDefault();
    await DeviceZSimulator.RunAsync(port == 0 ? 5099 : port);
    return;
}

// A normal worker service. Nothing DevRpc-specific is needed here: the package's weaver injects the
// auto-start, and the agent connects when DEVRPC_URL / DEVRPC_KEY are set.
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddFilter("SampleDevice", LogLevel.Debug);
builder.Services.AddSingleton<DeviceLink>();
builder.Services.AddHostedService<DeviceService>();
builder.Services.AddHostedService<OperatorNotes>();
await builder.Build().RunAsync();

/// <summary>Lines typed by the operator (under devrpc-host: --stdin console) become log notes.</summary>
internal sealed class OperatorNotes(ILogger<OperatorNotes> log) : BackgroundService
{
    // ReadLine blocks until a line arrives: a background thread, so it never holds up a graceful shutdown.
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        new Thread(() =>
        {
            while (true)
            {
                var line = Console.In.ReadLine();
                if (line == null) return; // no stdin
                if (line.Trim().Length > 0) log.LogInformation("Operator note: {Note}", line.Trim());
            }
        })
        { IsBackground = true, Name = "operator-notes" }.Start();
        return Task.CompletedTask;
    }
}

/// <summary>Keeps the link up and polls the temperature.</summary>
internal sealed class DeviceService(DeviceLink link, ILogger<DeviceService> log) : BackgroundService
{
    [DevRpc("Seconds between connection attempts.")]
    public static int RetrySeconds = 3;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("Device service starting (device Z at {Host}:{Port})", link.Host, link.Port);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!link.Connected)
                {
                    if (!await link.ConnectAsync())
                    {
                        await Task.Delay(TimeSpan.FromSeconds(RetrySeconds), stoppingToken);
                        continue;
                    }
                }
                var t = await link.ReadTemperatureAsync();
                log.LogInformation("Temperature from Z: {Temperature} °C", t);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Device loop failed");
                link.Disconnect();
                await Task.Delay(TimeSpan.FromSeconds(RetrySeconds), stoppingToken);
            }
        }
        log.LogInformation("Device service stopped gracefully");
    }
}

/// <summary>Device Z: answers "HELLO 115200\n" with "OK &lt;serial&gt;\n" and "READ\n" with a temperature. Wrong baud: silence.</summary>
internal static class DeviceZSimulator
{
    public static async Task RunAsync(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"Device Z simulator listening on 127.0.0.1:{port} (expects 115200 baud, '\\n' line endings)");
        var rnd = new Random();
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync();
            _ = Task.Run(async () =>
            {
                using var c = client;
                var stream = c.GetStream();
                var line = new List<byte>();
                var one = new byte[1];
                bool ok = false;
                try
                {
                    // Like the real device: only "\n" ends a line.
                    while (await stream.ReadAsync(one) > 0)
                    {
                        if (one[0] != (byte)'\n')
                        {
                            line.Add(one[0]);
                            continue;
                        }
                        var text = Encoding.ASCII.GetString(line.ToArray());
                        line.Clear();
                        if (text == "HELLO 115200")
                        {
                            ok = true;
                            await Write(stream, "OK Z-4711\n");
                        }
                        else if (ok && text == "READ")
                        {
                            await Write(stream, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"TEMP {20 + rnd.NextDouble() * 5:0.0}\n"));
                        }
                        // Anything else (e.g. wrong baud rate): a real device only sees garbage and stays silent.
                    }
                }
                catch (IOException) { }
            });
        }
    }

    private static Task Write(NetworkStream s, string text) => s.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();
}
