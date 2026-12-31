using System.Diagnostics;
using System.Text;
using AlicePC.Agent;
using AlicePC.Connectivity;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.3.0 (real link-loss bug): SerialChannel must never block the engine loop when a USB CDC device disappears
/// or stops answering, and must report -1 on removal/close/error so the engine disconnects and reconnects.
/// </summary>
public class SerialChannelTests
{
    internal sealed class FakeSerialPort : ISerialPort
    {
        private readonly Queue<byte> _rx = new();

        public bool OpenState { get; set; } = true;
        public bool FailRead { get; set; }
        public bool FailWrite { get; set; }
        public List<byte> Written { get; } = new();

        public bool IsOpen => OpenState;

        public int BytesToRead => FailRead ? throw new IOException("device removed") : _rx.Count;

        public void Open() => OpenState = true;

        public int Read(byte[] buffer, int offset, int count)
        {
            if (FailRead)
            {
                throw new IOException("read failed");
            }

            var n = Math.Min(count, _rx.Count);
            for (var i = 0; i < n; i++)
            {
                buffer[offset + i] = _rx.Dequeue();
            }

            return n;
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            if (FailWrite)
            {
                throw new IOException("write failed");
            }

            for (var i = 0; i < count; i++)
            {
                Written.Add(buffer[offset + i]);
            }
        }

        public void Close() => OpenState = false;

        public void Dispose() => OpenState = false;

        public void Enqueue(string text)
        {
            foreach (var b in Encoding.ASCII.GetBytes(text))
            {
                _rx.Enqueue(b);
            }
        }
    }

    [Fact]
    public void Read_PollsWithoutBlocking_ReturnsAvailableBytes_AndZeroOnTimeout()
    {
        var fake = new FakeSerialPort();
        using var channel = new SerialChannel("COM99", 115200, fake, _ => true);
        Assert.True(channel.IsOpen);

        var buffer = new byte[64];
        var sw = Stopwatch.StartNew();
        Assert.Equal(0, channel.Read(buffer, 0, buffer.Length, 60));
        Assert.True(sw.ElapsedMilliseconds >= 30, $"Read returned too early ({sw.ElapsedMilliseconds} ms)");
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Read blocked for {sw.ElapsedMilliseconds} ms");
        Assert.True(channel.IsOpen); // no data is not a failure: the engine's LinkStaleAfter watchdog handles silence

        fake.Enqueue("@A|HELLO|fw=0.3.0\n");
        var n = channel.Read(buffer, 0, buffer.Length, 200);
        Assert.True(n > 0);
        Assert.StartsWith("@A|HELLO", Encoding.ASCII.GetString(buffer, 0, n));
    }

    [Fact]
    public void Read_ReturnsMinusOne_WhenPortDisappears_WhenClosed_OrWhenBytesToReadFails()
    {
        // The COM port vanished from GetPortNames() while IsOpen may still be true (driver lag after unplug).
        var gone = new FakeSerialPort { OpenState = true };
        using (var channel = new SerialChannel("COM16", 115200, gone, _ => false))
        {
            Assert.Equal(-1, channel.Read(new byte[8], 0, 8, 50));
            Assert.False(channel.IsOpen);
        }

        // The driver closed the port (the constructor opens it, so close it afterwards).
        var closed = new FakeSerialPort();
        using (var channel = new SerialChannel("COM16", 115200, closed, _ => true))
        {
            closed.OpenState = false;
            Assert.Equal(-1, channel.Read(new byte[8], 0, 8, 50));
            Assert.False(channel.IsOpen);
        }

        // BytesToRead throws (device removed) — must not escape as an exception.
        var failing = new FakeSerialPort { FailRead = true };
        using (var channel = new SerialChannel("COM16", 115200, failing, _ => true))
        {
            Assert.Equal(-1, channel.Read(new byte[8], 0, 8, 50));
            Assert.False(channel.IsOpen);
        }
    }

    [Fact]
    public void Write_Fails_OnDeviceError_AndMarksChannelClosed()
    {
        var fake = new FakeSerialPort { FailWrite = true };
        using var channel = new SerialChannel("COM16", 115200, fake, _ => true);
        Assert.False(channel.Write(new byte[] { 1, 2, 3 }, 0, 3));
        Assert.False(channel.IsOpen);
        Assert.Equal(-1, channel.Read(new byte[8], 0, 8, 20));
    }

    [Fact]
    public void Write_SendsBytes_WhenPresent()
    {
        var fake = new FakeSerialPort();
        using var channel = new SerialChannel("COM16", 115200, fake, _ => true);
        var bytes = Encoding.ASCII.GetBytes("PING\n");
        Assert.True(channel.Write(bytes, 0, bytes.Length));
        Assert.Equal("PING\n", Encoding.ASCII.GetString(fake.Written.ToArray()));
    }

    [Fact]
    public void Read_ManyTimeouts_NeverBlock()
    {
        // A silent device: 10 reads of 20 ms must return quickly (no blocking SerialPort.Read); the engine loop
        // stays alive, so Tick() can run the stale-RX watchdog and heartbeat/reconnect.
        var fake = new FakeSerialPort();
        using var channel = new SerialChannel("COM16", 115200, fake, _ => true);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(0, channel.Read(new byte[16], 0, 16, 20));
        }

        Assert.True(sw.ElapsedMilliseconds < 1500, $"10 timed reads took {sw.ElapsedMilliseconds} ms; must not block");
        Assert.True(channel.IsOpen);
    }
}

/// <summary>v0.3.0: a link that goes silent WITHOUT an error must be declared lost after LinkStaleAfter and reconnect.</summary>
public class LinkStaleTests
{
    [Fact]
    public async Task Engine_StaleLink_NoRxForThreshold_Disconnects_AndReconnects_WhenDataReturns()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m =>
            {
                m.Mac = "02A1B2C3D4E5";
                m.Pc = true; // heartbeat STATE ON produces no echo (state unchanged), so RX stops completely
                m.RespondToHello = true;
                m.RespondToGet = true;
            },
            configureOptions: o =>
            {
                o.LinkStaleAfter = TimeSpan.FromMilliseconds(900);
                o.WatchdogGetAfter = TimeSpan.FromMilliseconds(500);
                o.WatchdogDeadAfter = TimeSpan.FromSeconds(10);
                o.GetMinInterval = TimeSpan.FromMilliseconds(200);
            });
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 5000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn, 3000), h.Log.All);

        // The dongle goes silent but the TCP connection stays open and reads never error (the real bug: USB CDC
        // removal at 20:33 — no WARN, connected stayed true forever). GETs get no answer either.
        h.Mock.RespondToHello = false;
        h.Mock.RespondToGet = false;
        var lastRxBefore = h.Engine.GetStatus().Connection.LastRxUtc;

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("DONGLE stale (no RX for"), 5000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected == false, 3000), h.Log.All);
        var status = h.Engine.GetStatus();
        Assert.False(status.Connection.Connected);
        Assert.Contains("stale", status.Connection.LastError ?? string.Empty);
        Assert.Null(status.Dongle);
        Assert.Null(status.Pc);
        Assert.True(h.Log.Contains("DONGLE disconnected: stale: no RX for"), h.Log.All); // normal HandleDisconnect path
        Assert.NotNull(lastRxBefore);

        // Data returns: the engine reconnects by itself (HELLO/STATE) and status is connected again.
        h.Mock.RespondToHello = true;
        h.Mock.RespondToGet = true;
        Assert.True(
            await h.WaitUntilAsync(
                () => h.Engine.GetStatus().Connection.Connected == true && h.Engine.GetStatus().Dongle?.Firmware == "0.2.0",
                7000),
            h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Mock.ConnectionCount >= 2, 3000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn, 3000), h.Log.All);
        await Task.Delay(300);
        Assert.True(h.Engine.GetStatus().Connection.Connected);
    }
}
