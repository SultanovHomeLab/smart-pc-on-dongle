using System.IO.Ports;

namespace AlicePC.Firmware.Rom;

/// <summary>Windows COM-port transport for the ESP32-S3 ROM bootloader (USB Serial/JTAG CDC).</summary>
public sealed class SerialByteTransport : IByteTransport, IRepositionableTransport
{
    private string _portName;
    private SerialPort? _port;

    public SerialByteTransport(string portName)
    {
        _portName = portName;
    }

    public string Name => _portName;
    public bool IsOpen => _port is { IsOpen: true };

    /// <summary>v0.5.1: re-targets the next Open() when the chip re-enumerated on another COM port.</summary>
    public void SetPortName(string portName)
    {
        var name = (portName ?? string.Empty).Trim();
        if (name.Length > 0)
        {
            _portName = name;
        }
    }

    public void Open()
    {
        if (_port != null)
        {
            return;
        }

        try
        {
            var port = new SerialPort(_portName, 115200, Parity.None, 8, StopBits.One)
            {
                Handshake = Handshake.None,
                // Idle = both lines de-asserted. Do NOT toggle DTR/RTS on open: the chip may already be
                // in ROM download mode (user pressed BOOT+RESET) and must simply answer SYNC.
                DtrEnable = false,
                RtsEnable = false,
                ReadTimeout = 200,
                WriteTimeout = 5000,
                ReadBufferSize = 65536,
                WriteBufferSize = 65536,
            };
            port.Open();
            port.DiscardInBuffer();
            port.DiscardOutBuffer();
            _port = port;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new FlasherException(FlasherErrorCode.PortBusy,
                $"Порт {_portName} занят другим приложением (возможно, монитор/esptool/служба). Закройте его и повторите.", ex);
        }
        catch (IOException ex)
        {
            throw new FlasherException(FlasherErrorCode.PortOpenFailed,
                $"Не удалось открыть {_portName}: {ex.Message}. Проверьте кабель/порт.", ex);
        }
        catch (ArgumentException ex)
        {
            throw new FlasherException(FlasherErrorCode.PortNotFound, $"Порт {_portName} не найден: {ex.Message}", ex);
        }
    }

    public void Close()
    {
        var port = _port;
        _port = null;
        if (port == null)
        {
            return;
        }
        try
        {
            // Leave DTR/RTS de-asserted so closing does not reset the chip.
            if (port.IsOpen)
            {
                port.RtsEnable = false;
                port.DtrEnable = false;
                port.Close();
            }
        }
        catch
        {
            // best effort
        }
        port.Dispose();
    }

    public void DiscardInput()
    {
        var port = _port ?? throw new FlasherException(FlasherErrorCode.TransportLost, "Порт не открыт.");
        try
        {
            port.DiscardInBuffer();
        }
        catch (IOException)
        {
            // ignore; a subsequent read will surface the real problem
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        var port = _port ?? throw new FlasherException(FlasherErrorCode.TransportLost, "Порт не открыт.");
        try
        {
            var buffer = data.ToArray();
            port.Write(buffer, 0, buffer.Length);
        }
        catch (TimeoutException ex)
        {
            throw new FlasherException(FlasherErrorCode.TransportLost, "Запись в порт не завершилась (таймаут USB).", ex);
        }
        catch (IOException ex)
        {
            throw new FlasherException(FlasherErrorCode.TransportLost, $"Порт отключён при записи: {ex.Message}", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new FlasherException(FlasherErrorCode.TransportLost, $"Порт недоступен: {ex.Message}", ex);
        }
    }

    public int Read(byte[] buffer, int offset, int count, int timeoutMs)
    {
        var port = _port ?? throw new FlasherException(FlasherErrorCode.TransportLost, "Порт не открыт.");
        // Do NOT rely on SerialPort.Read + ReadTimeout to bound the wait: on Windows a USB CDC read can
        // stay blocked (or block on a disappearing device), which leaves the port handle stuck and makes
        // the caller hang forever. Poll BytesToRead (non-blocking) until the deadline, and only call
        // Read when bytes are actually available. Short spin first (low latency), then light sleeping.
        var deadline = Environment.TickCount64 + Math.Max(1, timeoutMs);
        var spin = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (true)
            {
                var available = port.BytesToRead;
                if (available > 0)
                {
                    port.ReadTimeout = 1000; // bytes are already buffered -> returns immediately
                    return port.Read(buffer, offset, Math.Min(count, available));
                }

                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    return 0;
                }

                if (spin.ElapsedMilliseconds < 25)
                {
                    Thread.SpinWait(200);
                }
                else
                {
                    Thread.Sleep((int)Math.Min(2, remaining));
                }
            }
        }
        catch (TimeoutException)
        {
            return 0;
        }
        catch (IOException ex)
        {
            // USB CDC device disappeared (reset / cable) — normal right after FLASH_END.
            throw new FlasherException(FlasherErrorCode.TransportLost, $"Порт отключён: {ex.Message}", ex);
        }
        catch (InvalidOperationException ex)
        {
            // Includes ObjectDisposedException: the port/transport was closed underneath us.
            throw new FlasherException(FlasherErrorCode.TransportLost, $"Порт закрыт: {ex.Message}", ex);
        }
    }

    public void PulseReset()
    {
        var port = _port ?? throw new FlasherException(FlasherErrorCode.TransportLost, "Порт не открыт.");
        // USB Serial/JTAG maps RTS to EN (active low): assert RTS for ~200 ms, then release.
        port.RtsEnable = true;
        Thread.Sleep(200);
        port.RtsEnable = false;
        Thread.Sleep(200);
    }

    public void EnterDownloadMode()
    {
        var port = _port ?? throw new FlasherException(FlasherErrorCode.TransportLost, "Порт не открыт.");
        // v0.5.2: the exact esptool 5.7.0 usb_jtag_bootloader_reset pulse train (esp_pylib/serial_reset.py
        // :367 + set_rts :111; PIN_LOW=True = asserted). Verified on the live board (v0.5.2):
        // the pulse on an OPEN ROM port left the chip stable in download mode for 6 s and SYNC answered on the
        // first attempt. The 0.5.1 sequence was wrong (and was issued to a dead handle); see UsbJtagResetSequence.
        // The pulse must only be called on a live, just-opened port (the flasher closes the old handle, waits for
        // the port by VID/PID and reopens it before calling this).
        try
        {
            UsbJtagResetSequence.Run(new SerialPortJtagLines(port));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The device vanished while the pulse was being sent (the boot-loop port can disappear at any moment).
            // The flasher closes the dead handle, waits for the port to come back, reopens it and repeats the pulse.
            throw new FlasherException(FlasherErrorCode.TransportLost, $"Не удалось перевести плату в режим загрузки: {ex.Message}", ex);
        }

        try
        {
            port.DiscardInBuffer();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // the port may already be re-enumerating; the caller reopens it
        }
    }

    /// <summary>
    /// v0.5.2: adapts <see cref="SerialPort"/> to the esptool line semantics. <c>SetRts</c> re-writes the
    /// current DTR after every RTS change (esptool's <c>set_rts</c> workaround for Windows usbser.sys), exactly like
    /// the diagnostic probe that caught the live boot-looping board (RtS/DTR bools: True = asserted/low).
    /// </summary>
    private sealed class SerialPortJtagLines : IUsbJtagLines
    {
        private readonly SerialPort _port;

        public SerialPortJtagLines(SerialPort port) => _port = port;

        public bool Dtr => _port.DtrEnable;

        public void SetDtr(bool state) => _port.DtrEnable = state;

        public void SetRts(bool state)
        {
            _port.RtsEnable = state;
            _port.DtrEnable = _port.DtrEnable; // re-write the current DTR (esptool set_rts)
        }
    }

    public void Dispose() => Close();
}
