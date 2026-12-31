using System.IO.Ports;
using System.Net.Sockets;

namespace AlicePC.Connectivity;

/// <summary>Minimal bidirectional byte channel used by the engine (real serial port or dev TCP mock).</summary>
public interface IByteChannel : IDisposable
{
    string Description { get; }

    bool IsOpen { get; }

    /// <summary>Reads bytes. Returns &gt;0 bytes read, 0 on timeout, -1 when the channel is closed/failed.</summary>
    int Read(byte[] buffer, int offset, int count, int timeoutMs);

    /// <summary>Writes all bytes. Returns false when the write failed (e.g. device removed).</summary>
    bool Write(byte[] data, int offset, int count);

    void Close();
}

public static class ChannelExtensions
{
    public static bool WriteLine(this IByteChannel channel, string line)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(line + "\n");
        return channel.Write(bytes, 0, bytes.Length);
    }
}

/// <summary>
/// Minimal serial-port abstraction (v0.3.0) so SerialChannel's non-blocking read and device-presence logic can
/// be tested without hardware. The production implementation wraps System.IO.Ports.SerialPort.
/// </summary>
public interface ISerialPort : IDisposable
{
    bool IsOpen { get; }

    int BytesToRead { get; }

    void Open();

    int Read(byte[] buffer, int offset, int count);

    void Write(byte[] buffer, int offset, int count);

    void Close();
}

/// <summary>Production serial port wrapper (USB CDC ACM appears as a virtual COM port).</summary>
public sealed class SystemSerialPort : ISerialPort
{
    private readonly SerialPort _port;

    public SystemSerialPort(string portName, int baudRate = 115200)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false,
            ReadTimeout = 250,
            WriteTimeout = 1000,
        };
    }

    public bool IsOpen => _port.IsOpen;

    public int BytesToRead => _port.BytesToRead;

    public void Open()
    {
        _port.Open();
        try
        {
            _port.DiscardInBuffer();
            _port.DiscardOutBuffer();
        }
        catch
        {
            // Best effort; some drivers do not support discarding.
        }
    }

    public int Read(byte[] buffer, int offset, int count) => _port.Read(buffer, offset, count);

    public void Write(byte[] buffer, int offset, int count)
    {
        _port.WriteTimeout = 1000;
        _port.Write(buffer, offset, count);
    }

    public void Close()
    {
        if (_port.IsOpen)
        {
            _port.Close();
        }
    }

    public void Dispose()
    {
        try
        {
            Close();
        }
        catch
        {
            // ignore
        }

        try
        {
            _port.Dispose();
        }
        catch
        {
            // ignore
        }
    }
}

/// <summary>
/// Real serial port channel. v0.3.0 (link-loss bug): SerialPort.Read with ReadTimeout proved unreliable when a
/// USB CDC device disappears — the read could block forever, freezing the engine loop ("connected" forever, no
/// RX, no reconnect). Read now polls BytesToRead (never a blocking Read without data), checks IsOpen and that the
/// COM port still exists (SerialPort.GetPortNames) every 500 ms, and returns -1 on any failure so the engine
/// disconnects and reconnects. A device that silently stops answering is covered by AgentOptions.LinkStaleAfter.
/// </summary>
public sealed class SerialChannel : IByteChannel
{
    private readonly ISerialPort _port;
    private readonly string _portName;
    private readonly Func<string, bool> _portExists;
    private bool _failed;
    private bool _presenceKnown;
    private long _lastPresenceCheckMs;
    private bool _lastPresence;

    public SerialChannel(string portName, int baudRate = 115200)
        : this(portName, baudRate, null, null)
    {
    }

    public SerialChannel(string portName, int baudRate, ISerialPort? port, Func<string, bool>? portExists)
    {
        Description = portName;
        _portName = portName;
        _port = port ?? new SystemSerialPort(portName, baudRate);
        _portExists = portExists ?? DefaultPortExists;
        _port.Open();
    }

    public string Description { get; }

    public bool IsOpen => !_failed && _port.IsOpen;

    private static bool DefaultPortExists(string name)
    {
        try
        {
            foreach (var existing in SerialPort.GetPortNames())
            {
                if (string.Equals(existing, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            // Enumeration failed: do not treat it as a removal; the stale-RX watchdog in the engine still applies.
            return true;
        }
    }

    private bool CheckPresence(long nowMs, bool force)
    {
        if (!force && _presenceKnown && nowMs - _lastPresenceCheckMs < 500)
        {
            return _lastPresence;
        }

        _presenceKnown = true;
        _lastPresenceCheckMs = nowMs;
        try
        {
            _lastPresence = _portExists(_portName);
        }
        catch
        {
            _lastPresence = true;
        }

        return _lastPresence;
    }

    public int Read(byte[] buffer, int offset, int count, int timeoutMs)
    {
        if (_failed)
        {
            return -1;
        }

        var deadline = Environment.TickCount64 + Math.Max(1, timeoutMs);
        try
        {
            while (true)
            {
                if (!_port.IsOpen)
                {
                    _failed = true;
                    return -1;
                }

                var nowMs = Environment.TickCount64;
                // First call always checks; afterwards every 500 ms while there is no data.
                if (!CheckPresence(nowMs, force: !_presenceKnown))
                {
                    _failed = true;
                    return -1;
                }

                var available = _port.BytesToRead;
                if (available > 0)
                {
                    var n = _port.Read(buffer, offset, Math.Min(count, available));
                    return n > 0 ? n : 0;
                }

                if (nowMs >= deadline)
                {
                    return 0;
                }

                Thread.Sleep(1);
            }
        }
        catch (TimeoutException)
        {
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _failed = true;
            return -1;
        }
    }

    public bool Write(byte[] data, int offset, int count)
    {
        if (_failed)
        {
            return false;
        }

        try
        {
            _port.Write(data, offset, count);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _failed = true;
            return false;
        }
    }

    public void Close()
    {
        try
        {
            if (_port.IsOpen)
            {
                _port.Close();
            }
        }
        catch
        {
            // ignore
        }
    }

    public void Dispose()
    {
        Close();
        try
        {
            _port.Dispose();
        }
        catch
        {
            // ignore
        }
    }
}

/// <summary>Development/test transport: raw TCP stream to the mock dongle. Never used by the installed service.</summary>
public sealed class TcpChannel : IByteChannel
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private bool _closed;

    private TcpChannel(TcpClient client, string description)
    {
        _client = client;
        _stream = client.GetStream();
        Description = description;
    }

    public string Description { get; }

    public bool IsOpen => !_closed && _client.Connected;

    public static TcpChannel? TryOpen(string host, int port, int connectTimeoutMs = 1500, CancellationToken ct = default)
    {
        TcpClient? client = null;
        try
        {
            client = new TcpClient { NoDelay = true };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(connectTimeoutMs);
            client.ConnectAsync(host, port, timeoutCts.Token).AsTask().GetAwaiter().GetResult();
            return new TcpChannel(client, $"tcp://{host}:{port}");
        }
        catch
        {
            try
            {
                client?.Dispose();
            }
            catch
            {
                // ignore
            }

            return null;
        }
    }

    public int Read(byte[] buffer, int offset, int count, int timeoutMs)
    {
        if (_closed)
        {
            return -1;
        }

        try
        {
            _stream.ReadTimeout = Math.Max(1, timeoutMs);
            var n = _stream.Read(buffer, offset, count);
            return n > 0 ? n : -1; // 0 bytes means the peer closed the connection
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut } ||
                                     ex.InnerException is SocketException { SocketErrorCode: SocketError.WouldBlock })
        {
            return 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            _closed = true;
            return -1;
        }
    }

    public bool Write(byte[] data, int offset, int count)
    {
        if (_closed)
        {
            return false;
        }

        try
        {
            _stream.WriteTimeout = 1000;
            _stream.Write(data, offset, count);
            _stream.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            _closed = true;
            return false;
        }
    }

    public void Close()
    {
        _closed = true;
        try
        {
            _stream.Close();
        }
        catch
        {
            // ignore
        }

        try
        {
            _client.Close();
        }
        catch
        {
            // ignore
        }
    }

    public void Dispose()
    {
        Close();
        try
        {
            _client.Dispose();
        }
        catch
        {
            // ignore
        }
    }
}
