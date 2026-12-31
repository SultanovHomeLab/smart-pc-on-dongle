namespace AlicePC.Firmware.Rom;

/// <summary>
/// v0.5.2: DTR/RTS line control used by the USB-Serial/JTAG download-mode pulse. The semantics match
/// pyserial as used by esptool: <c>true</c> = asserted (line low, PIN_LOW), <c>false</c> = de-asserted (PIN_HIGH).
/// </summary>
public interface IUsbJtagLines
{
    /// <summary>Current DTR state (needed by <see cref="SetRts"/> for the esptool <c>set_rts</c> re-write).</summary>
    bool Dtr { get; }

    /// <summary>Sets DTR only (<c>port.setDTR(state)</c>).</summary>
    void SetDtr(bool state);

    /// <summary>
    /// Sets RTS and then re-writes the CURRENT DTR value — esptool's <c>set_rts</c> workaround for Windows
    /// <c>usbser.sys</c>, which only emits <c>SET_CONTROL_LINE_STATE</c> when DTR and RTS are written together.
    /// </summary>
    void SetRts(bool state);
}

/// <summary>
/// The exact esptool 5.7.0 <c>usb_jtag_bootloader_reset</c> pulse train for the ESP32-S3 USB-Serial/JTAG
/// (VID:PID 303A:1001), mirrored from <c>esp_pylib/serial_reset.py</c> (usb_jtag_bootloader_reset + set_rts).
///
/// In pyserial/DtrEnable-RtsEnable terms (True = asserted/low):
/// <code>
/// set_rts(HIGH): RTS=false (+ DTR re-write); set_dtr(HIGH): DTR=false;  sleep(100 ms)   // idle (both high)
/// set_dtr(LOW):  DTR=true;  set_rts(HIGH): RTS=false (+ DTR=true re-write); sleep(100 ms) // IO0 low, EN high
/// set_rts(LOW):  RTS=true (+ DTR=true re-write); set_dtr(HIGH): DTR=false;
/// set_rts(LOW):  RTS=true (+ DTR=false re-write); sleep(100 ms)                          // EN low (reset) with IO0 low
/// set_dtr(HIGH): DTR=false; set_rts(HIGH): RTS=false (+ DTR=false re-write)              // out of reset (idle)
/// </code>
/// The trailing RTS re-writes are intentional (esptool walks through (1,1) instead of (0,0) because Windows
/// usbser.sys only flushes SET_CONTROL_LINE_STATE on an RTS change).
/// Verified on the live boot-looping board (v0.5.2): the pulse on an open ("live") ROM port
/// left the port stable for 6 s and SYNC answered on the first attempt (0x20120707, ROM, stub=False).
/// The 0.5.1 sequence (RTS=true, DTR=true, 120 ms, RTS=false, 70 ms, DTR=false) was wrong and, more importantly,
/// was issued to a dead handle; see .
/// </summary>
public static class UsbJtagResetSequence
{
    /// <summary>Pause between the phases, ms (esptool <c>settle_delay=0.1</c>).</summary>
    public const int SettleMs = 100;

    /// <summary>
    /// Runs the esptool <c>usb_jtag_bootloader_reset</c> sequence. Line I/O may throw (device disappeared while
    /// the pulse was being sent); the caller maps that to <c>TransportLost</c>. <paramref name="sleep"/> is
    /// injectable so tests can assert the pauses without waiting.
    /// </summary>
    public static void Run(IUsbJtagLines lines, Action<int>? sleep = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        sleep ??= Thread.Sleep;

        lines.SetRts(false);   // esptool: set_rts(PIN_HIGH) — RTS=false, re-writes current DTR
        lines.SetDtr(false);   // esptool: set_dtr(PIN_HIGH) — idle
        sleep(SettleMs);

        lines.SetDtr(true);    // esptool: set_dtr(PIN_LOW) — set IO0
        lines.SetRts(false);   // esptool: set_rts(PIN_HIGH) — RTS=false, re-writes current DTR (true)
        sleep(SettleMs);

        lines.SetRts(true);    // esptool: set_rts(PIN_LOW) — RTS=true, re-writes current DTR (true)
        lines.SetDtr(false);   // esptool: set_dtr(PIN_HIGH) — DTR=false (traverse (1,1))
        lines.SetRts(true);    // esptool: set_rts(PIN_LOW) — RTS re-write so Windows propagates the DTR change
        sleep(SettleMs);

        lines.SetDtr(false);   // esptool: set_dtr(PIN_HIGH)
        lines.SetRts(false);   // esptool: set_rts(PIN_HIGH) — chip out of reset (RTS=false, re-writes DTR=false)
    }
}
