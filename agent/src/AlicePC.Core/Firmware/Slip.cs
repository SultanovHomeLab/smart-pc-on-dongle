namespace AlicePC.Firmware;

/// <summary>
/// SLIP framing as used by the ESP32 ROM bootloader over USB Serial/JTAG (and UART):
/// 0xC0 = frame delimiter, 0xDB 0xDC = escaped 0xC0, 0xDB 0xDD = escaped 0xDB.
/// Implemented from the public wire format; no esptool code is copied.
/// </summary>
public static class Slip
{
    public const byte End = 0xC0;
    public const byte Esc = 0xDB;
    public const byte EscEnd = 0xDC;
    public const byte EscEsc = 0xDD;

    public static byte[] Encode(ReadOnlySpan<byte> payload)
    {
        // Worst case: every byte escaped + two delimiters.
        var buf = new byte[payload.Length * 2 + 2];
        var n = 0;
        buf[n++] = End;
        foreach (var b in payload)
        {
            switch (b)
            {
                case End:
                    buf[n++] = Esc;
                    buf[n++] = EscEnd;
                    break;
                case Esc:
                    buf[n++] = Esc;
                    buf[n++] = EscEsc;
                    break;
                default:
                    buf[n++] = b;
                    break;
            }
        }
        buf[n++] = End;
        return buf.AsSpan(0, n).ToArray();
    }

    /// <summary>Decode one complete SLIP frame (without delimiters). Returns null for malformed input.</summary>
    public static byte[]? TryDecode(ReadOnlySpan<byte> framed)
    {
        var output = new List<byte>(framed.Length);
        var escape = false;
        foreach (var b in framed)
        {
            if (escape)
            {
                escape = false;
                if (b == EscEnd) output.Add(End);
                else if (b == EscEsc) output.Add(Esc);
                else return null;
            }
            else if (b == Esc)
            {
                escape = true;
            }
            else
            {
                output.Add(b);
            }
        }
        return escape ? null : output.ToArray();
    }
}

/// <summary>
/// Incremental SLIP decoder. Tolerates non-SLIP noise before a frame (ROM boot log text,
/// leftover bytes) and empty frames. Each <see cref="Feed"/> call may complete several frames.
/// </summary>
public sealed class SlipDecoder
{
    private readonly List<byte> _frame = new();
    private bool _inFrame;
    private bool _escape;

    public void Reset()
    {
        _frame.Clear();
        _inFrame = false;
        _escape = false;
    }

    /// <summary>Feeds received bytes and returns every completed frame (caller owns the arrays).</summary>
    public List<byte[]> Feed(ReadOnlySpan<byte> data)
    {
        var frames = new List<byte[]>();
        foreach (var b in data)
        {
            if (!_inFrame)
            {
                if (b == Slip.End)
                {
                    _inFrame = true;
                    _escape = false;
                    _frame.Clear();
                }
                // else: noise before frame start — ignore
                continue;
            }

            if (_escape)
            {
                _escape = false;
                if (b == Slip.EscEnd) _frame.Add(Slip.End);
                else if (b == Slip.EscEsc) _frame.Add(Slip.Esc);
                else
                {
                    // Malformed escape: drop the partial frame and resynchronise on the next delimiter.
                    _inFrame = false;
                    _frame.Clear();
                }
                continue;
            }

            if (b == Slip.Esc)
            {
                _escape = true;
            }
            else if (b == Slip.End)
            {
                if (_frame.Count > 0) frames.Add(_frame.ToArray());
                _frame.Clear();
                _escape = false;
                // Stay in-frame: the trailing 0xC0 is also the potential start delimiter of the next frame.
            }
            else
            {
                _frame.Add(b);
            }
        }
        return frames;
    }
}
