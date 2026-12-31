namespace AlicePC.Firmware.Rom;

/// <summary>
/// Minimal byte transport for the ROM protocol. The production implementation wraps SerialPort;
/// tests use an in-memory ESP32-S3 ROM emulator.
/// </summary>
public interface IByteTransport : IDisposable
{
    bool IsOpen { get; }

    /// <summary>Port name (diagnostics only; "mock" for the emulator).</summary>
    string Name { get; }

    void Open();

    void Close();

    /// <summary>Drops buffered input and decoder state before a command exchange.</summary>
    void DiscardInput();

    void Write(ReadOnlySpan<byte> data);

    /// <summary>Reads available bytes, waiting up to <paramref name="timeoutMs"/>; returns 0 on timeout.</summary>
    int Read(byte[] buffer, int offset, int count, int timeoutMs);

    /// <summary>Pulses the chip reset line (RTS/EN) to reboot the board out of the bootloader.</summary>
    void PulseReset();

    /// <summary>
    /// Optional software sequence to enter ROM download mode over the built-in USB Serial/JTAG
    /// (DTR/RTS → GPIO0/EN). Only meaningful when the port is the chip's own 303A:1001 USB-Serial/JTAG,
    /// not the TinyUSB CDC of the product firmware. v0.5.2: must be called on a LIVE, just-opened port
    /// (a pulse on a dead handle never reaches the chip); the sequence is the exact esptool 5.7.0
    /// <c>usb_jtag_bootloader_reset</c> (see <see cref="UsbJtagResetSequence"/>).
    /// </summary>
    void EnterDownloadMode();
}

/// <summary>
/// v0.5.1: optional transport capability. After a DTR/RTS reset the ESP32-S3 USB-Serial/JTAG may
/// re-enumerate on another COM port; the flasher re-targets the transport before reopening.
/// </summary>
public interface IRepositionableTransport
{
    /// <summary>Sets the COM port name used by the next <see cref="IByteTransport.Open"/> (transport must be closed).</summary>
    void SetPortName(string portName);
}
