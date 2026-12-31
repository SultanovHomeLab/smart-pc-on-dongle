using AlicePC.Firmware.Rom;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.5.2 (review 0.5.1 m1): the ESP32-S3 USB-Serial/JTAG download-mode pulse must be the exact esptool
/// 5.7.0 <c>usb_jtag_bootloader_reset</c> train — <c>esp_pylib/serial_reset.py:367</c> plus <c>set_rts</c>
/// (<c>:111</c>, re-writes the current DTR after every RTS change; Windows usbser.sys workaround). In pyserial /
/// DtrEnable-RtsEnable terms True = asserted (line low): RTS=false, DTR=false, 100 ms; DTR=true, RTS=false,
/// 100 ms; RTS=true, DTR=false, RTS=true, 100 ms; DTR=false, RTS=false. The recording fake mirrors the SerialPort
/// semantics; the expected trace is the actual esptool line-write order (DTR is released while RTS is still
/// asserted, then RTS is released — the 0.5.1 sequence and the old description here were wrong).
/// </summary>
public class UsbJtagResetTests
{
    private sealed class RecordingLines : IUsbJtagLines
    {
        private bool _dtr;
        private bool _rts;

        public List<string> Events { get; } = new();
        public List<(bool Rts, bool Dtr)> StatesAfterEachPause { get; } = new();

        public bool Dtr => _dtr;

        public void SetDtr(bool state)
        {
            _dtr = state;
            Events.Add(state ? "DTR=1" : "DTR=0");
        }

        public void SetRts(bool state)
        {
            _rts = state;
            Events.Add(state ? "RTS=1" : "RTS=0");
            // esptool set_rts: port.setRTS(state); port.setDTR(port.dtr) — re-write the CURRENT DTR value.
            Events.Add(_dtr ? "DTR=1(rw)" : "DTR=0(rw)");
        }

        public void SnapshotPause() => StatesAfterEachPause.Add((_rts, _dtr));
    }

    private sealed class ThrowingLines : IUsbJtagLines
    {
        private readonly int _failOnCall;
        private int _calls;
        private bool _dtr;

        public ThrowingLines(int failOnCall) => _failOnCall = failOnCall;

        public bool Dtr => _dtr;

        public void SetDtr(bool state)
        {
            if (++_calls == _failOnCall)
            {
                throw new IOException("device vanished while the pulse was being sent");
            }

            _dtr = state;
        }

        public void SetRts(bool state)
        {
            if (++_calls == _failOnCall)
            {
                throw new IOException("device vanished while the pulse was being sent");
            }

            _dtr = Dtr; // re-write (no-op state-wise)
        }
    }

    [Fact]
    public void Run_ProducesExactEsptoolUsbJtagBootloaderResetOrder_AndPauses()
    {
        // Initial line state as in SerialByteTransport.Open(): DTR=false, RTS=false (idle; the board in ROM is not reset).
        var lines = new RecordingLines();
        var sleeps = new List<int>();

        UsbJtagResetSequence.Run(lines, ms =>
        {
            sleeps.Add(ms);
            lines.SnapshotPause();
        });

        // Exact esptool 5.7.0 line-write order, including the set_rts DTR re-writes and the RTS re-write that
        // makes Windows usbser.sys flush SET_CONTROL_LINE_STATE.
        Assert.Equal(new[]
        {
            "RTS=0", "DTR=0(rw)",                      // set_rts(PIN_HIGH) + re-write current DTR
            "DTR=0",                                   // set_dtr(PIN_HIGH): idle
            "DTR=1",                                   // set_dtr(PIN_LOW): IO0 asserted (low)
            "RTS=0", "DTR=1(rw)",                      // set_rts(PIN_HIGH): EN high, IO0 still low
            "RTS=1", "DTR=1(rw)",                      // set_rts(PIN_LOW): EN low (reset), IO0 low
            "DTR=0",                                   // set_dtr(PIN_HIGH): IO0 released while RTS is still asserted
            "RTS=1", "DTR=0(rw)",                      // set_rts(PIN_LOW) re-write: Windows propagates the DTR change
            "DTR=0",                                   // set_dtr(PIN_HIGH)
            "RTS=0", "DTR=0(rw)",                      // set_rts(PIN_HIGH): EN high (out of reset), both idle
        }, lines.Events);

        // Three 100 ms settle pauses (esptool settle_delay=0.1).
        Assert.Equal(new[] { 100, 100, 100 }, sleeps);

        // Effective line levels at the end of each pause (True = asserted/low):
        //   idle (EN high, IO0 high) -> IO0 low while EN high -> EN low (reset) with IO0 low; final: both high.
        Assert.Equal(new[] { (false, false), (false, true), (true, false) }, lines.StatesAfterEachPause);
        // Final state is idle again: the last two writes are RTS=0 and the DTR re-write to 0 (see the exact trace above).
        Assert.Equal(new[] { "RTS=0", "DTR=0(rw)" }, lines.Events.TakeLast(2));
    }

    [Fact]
    public void Run_ReleasesDtrBeforeReleasingRts_NotTheOld0x51Order()
    {
        // The 0.5.1 sequence was RTS=true, DTR=true, 120 ms, RTS=false, 70 ms, DTR=false — i.e. RTS was released
        // while DTR was still asserted. esptool 5.7.0 releases DTR (writes DTR=0) while RTS is asserted, then
        // releases RTS. Guard the order explicitly so the old train cannot come back.
        var lines = new RecordingLines();
        UsbJtagResetSequence.Run(lines, _ => { });

        var firstRtsOne = lines.Events.FindIndex(e => e == "RTS=1");
        var dtrZeroWhileRtsAsserted = lines.Events.FindIndex(firstRtsOne + 1, e => e == "DTR=0");
        var lastRtsOne = lines.Events.FindLastIndex(e => e == "RTS=1");
        var rtsZeroAfterPulse = lines.Events.FindLastIndex(e => e == "RTS=0");
        Assert.True(firstRtsOne >= 0 && dtrZeroWhileRtsAsserted > firstRtsOne,
            "DTR must be released while RTS is still asserted (a DTR=0 write after RTS=1)");
        Assert.True(lastRtsOne > dtrZeroWhileRtsAsserted,
            "the DTR release must happen before the last RTS=1 re-write / RTS release");
        Assert.True(rtsZeroAfterPulse > lastRtsOne, "RTS must be released after DTR (out of reset)");
    }

    [Fact]
    public void Run_WhenTheDeviceVanishesMidPulse_PropagatesTheIoException()
    {
        // SerialByteTransport.EnterDownloadMode maps IOException/InvalidOperationException/UnauthorizedAccessException
        // to FlasherException(TransportLost); the flasher then closes the dead handle, reopens and repeats the pulse.
        var lines = new ThrowingLines(failOnCall: 5);
        var ex = Assert.Throws<IOException>(() => UsbJtagResetSequence.Run(lines, _ => { }));
        Assert.Contains("vanished", ex.Message);
    }
}
