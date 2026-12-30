using System.Net.Sockets;
using System.Text;
using DevRpc;
using Microsoft.Extensions.Logging;

namespace SampleDevice;

/// <summary>Link to device Z. Everything public is reachable by the agent because of the class attribute.</summary>
[DevRpc("TCP link to device Z (stands in for a serial line). Connect performs the handshake; ReadTemperature queries the device.")]
public sealed class DeviceLink : IDisposable
{
    private readonly ILogger<DeviceLink> _log;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private string? _serial;

    public DeviceLink(ILogger<DeviceLink> log) => _log = log;

    public string Host { get; set; } = "127.0.0.1";

    public int Port { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("DEVICE_Z_PORT"), out var p) ? p : 5099;

#if FIXED
    public int BaudRate { get; set; } = 115200;
#else
    public int BaudRate { get; set; } = 9600;
#endif

    public int TimeoutMs { get; set; } = 1500;

    public bool Connected => _client?.Connected == true && _serial != null;

    public string? LastError { get; private set; }

    /// <summary>Raised for every line received from the device.</summary>
    public event EventHandler<string>? LineReceived;

    public async Task<bool> ConnectAsync()
    {
        Disconnect();
        try
        {
            _client = new TcpClient();
            using (var cts = new CancellationTokenSource(TimeoutMs))
                await _client.ConnectAsync(Host, Port, cts.Token);
            _stream = _client.GetStream();

            var handshake = Protocol.Handshake(BaudRate);
            _log.LogDebug("Handshake → Z: {Bytes}", Convert.ToHexString(Encoding.ASCII.GetBytes(handshake)));
            await _stream.WriteAsync(Encoding.ASCII.GetBytes(handshake));

            var reply = await ReadLineAsync();
            if (reply == null)
            {
                LastError = $"No response from Z within {TimeoutMs} ms (baud {BaudRate})";
                _log.LogWarning("No response from device Z at {Host}:{Port} within {Timeout} ms (baud {Baud})", Host, Port, TimeoutMs, BaudRate);
                Disconnect();
                return false;
            }
            if (!reply.StartsWith("OK ", StringComparison.Ordinal))
            {
                LastError = "Unexpected handshake reply: " + reply;
                _log.LogWarning("Device Z rejected the handshake: {Reply}", reply);
                Disconnect();
                return false;
            }
            _serial = reply[3..];
            LastError = null;
            _log.LogInformation("Connected to device Z (serial {Serial}) at {Host}:{Port}, baud {Baud}", _serial, Host, Port, BaudRate);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            LastError = ex.Message;
            _log.LogWarning(ex, "Cannot reach device Z at {Host}:{Port}", Host, Port);
            Disconnect();
            return false;
        }
    }

    public async Task<double> ReadTemperatureAsync()
    {
        if (!Connected || _stream == null) throw new InvalidOperationException("Not connected to device Z.");
        await _stream.WriteAsync(Encoding.ASCII.GetBytes(Protocol.Command("READ")));
        var reply = await ReadLineAsync() ?? throw new TimeoutException("Device Z did not answer READ.");
        if (!reply.StartsWith("TEMP ", StringComparison.Ordinal)) throw new InvalidDataException("Unexpected reply: " + reply);
        return double.Parse(reply[5..], System.Globalization.CultureInfo.InvariantCulture);
    }

    public void Disconnect()
    {
        _serial = null;
        try { _stream?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        _stream = null;
        _client = null;
    }

    private async Task<string?> ReadLineAsync()
    {
        var sb = new StringBuilder();
        var buffer = new byte[1];
        using var cts = new CancellationTokenSource(TimeoutMs);
        try
        {
            while (true)
            {
                var n = await _stream!.ReadAsync(buffer, cts.Token);
                if (n == 0) return null;
                var c = (char)buffer[0];
                if (c == '\n')
                {
                    var line = sb.ToString().TrimEnd('\r');
                    LineReceived?.Invoke(this, line);
                    return line;
                }
                sb.Append(c);
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public void Dispose() => Disconnect();
}

public static class Protocol
{
#if FIXED
    private const string Terminator = "\n";
#else
    private const string Terminator = "\r"; // bug: device Z expects "\n"
#endif

    [DevRpc("Builds the handshake line sent to device Z.")]
    public static string Handshake(int baud) => "HELLO " + baud + Terminator;

    public static string Command(string cmd) => cmd + Terminator;
}
