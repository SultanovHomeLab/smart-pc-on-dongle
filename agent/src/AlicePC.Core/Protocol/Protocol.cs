using System.Globalization;
using System.Text;

namespace AlicePC.Protocol;

/// <summary>Constants from docs/protocol.md (protocol v2).</summary>
public static class ProtocolConstants
{
    public const string Prefix = "@A|";
    public const int MaxFrameBytes = 192;
    public const int ProtocolVersion = 2;
    public const int HeartbeatSeconds = 5;
    public const int HeartbeatTimeoutSeconds = 20;
    public const int WakePendingSeconds = 120;
    public const int HelloRepeatSeconds = 30;
    public const string MacNone = "-";

    public static readonly IReadOnlyList<string> HidKeys = new[] { "SPACE", "ESC", "RCLICK", "NONE" };
}

/// <summary>A single protocol line (@A|...) parsed into kind/subtype/fields.</summary>
public sealed class ProtocolMessage
{
    public string Kind { get; init; } = string.Empty;
    public string? Event { get; init; }
    public string? Status { get; init; }
    public Dictionary<string, string> Fields { get; init; } = new(StringComparer.Ordinal);
    public string Raw { get; init; } = string.Empty;

    public string? Get(string key) => Fields.TryGetValue(key, out var value) ? value : null;

    public bool? GetBool(string key)
    {
        return Get(key) switch
        {
            "1" => true,
            "0" => false,
            _ => null,
        };
    }

    public int? GetInt(string key)
    {
        var value = Get(key);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }
}

/// <summary>Parses inbound dongle lines. Never throws on garbage.</summary>
public static class ProtocolParser
{
    public static bool IsProtocolLine(string? line) =>
        !string.IsNullOrEmpty(line) && line.StartsWith(ProtocolConstants.Prefix, StringComparison.Ordinal);

    /// <summary>
    /// Parses a line that starts with "@A|". Returns false for malformed/oversized/non-ASCII
    /// protocol-looking lines and for non-protocol lines. Never throws.
    /// </summary>
    public static bool TryParse(string? line, out ProtocolMessage message)
    {
        message = Empty;
        if (string.IsNullOrEmpty(line) || !IsProtocolLine(line))
        {
            return false;
        }

        // Protocol frames are ASCII and limited to 192 bytes.
        if (line.Length > ProtocolConstants.MaxFrameBytes)
        {
            return false;
        }

        foreach (var ch in line)
        {
            if (ch < 0x20 || ch > 0x7E)
            {
                return false;
            }
        }

        var tokens = line.Split('|');
        if (tokens.Length < 2 || tokens[0] != "@A" || tokens[1].Length == 0)
        {
            return false;
        }

        var kind = tokens[1];
        string? ev = null;
        string? status = null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var start = 2;

        switch (kind)
        {
            case "EV":
                // @A|EV|<NAME>|<key=value>...
                if (tokens.Length < 3 || tokens[2].Length == 0)
                {
                    return false;
                }

                ev = tokens[2];
                start = 3;
                break;
            case "CONFIG":
                // @A|CONFIG|ok|key=value...
                if (tokens.Length >= 3 && !tokens[2].Contains('='))
                {
                    status = tokens[2];
                    start = 3;
                }

                break;
        }

        for (var i = start; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length == 0)
            {
                continue;
            }

            var eq = token.IndexOf('=');
            if (eq <= 0 || eq == token.Length - 1)
            {
                continue; // malformed field: ignore, do not fail the whole frame
            }

            fields[token[..eq]] = token[(eq + 1)..];
        }

        message = new ProtocolMessage
        {
            Kind = kind,
            Event = ev,
            Status = status,
            Fields = fields,
            Raw = line,
        };
        return true;
    }

    private static readonly ProtocolMessage Empty = new();
}

/// <summary>A line assembled from the byte stream. Overflow means the line exceeded the assembly limit.</summary>
public readonly record struct AssembledLine(string Text, bool Overflow);

/// <summary>
/// Splits an arbitrary byte stream into lines. Handles CRLF/LF, arbitrary garbage, CJK and
/// partial reads. Very long lines are truncated at MaxLineBytes and flagged as overflow.
/// </summary>
public sealed class LineAssembler
{
    public const int DefaultMaxLineBytes = 2048;

    private readonly byte[] _buffer;
    private int _length;
    private bool _overflow;

    public LineAssembler(int maxLineBytes = DefaultMaxLineBytes)
    {
        if (maxLineBytes < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLineBytes));
        }

        _buffer = new byte[maxLineBytes];
    }

    public List<AssembledLine> Feed(ReadOnlySpan<byte> data)
    {
        var lines = new List<AssembledLine>();
        foreach (var b in data)
        {
            if (b == (byte)'\n')
            {
                var text = Encoding.UTF8.GetString(_buffer, 0, _length);
                if (text.EndsWith('\r'))
                {
                    text = text[..^1];
                }

                lines.Add(new AssembledLine(text, _overflow));
                _length = 0;
                _overflow = false;
            }
            else if (_length < _buffer.Length)
            {
                _buffer[_length++] = b;
            }
            else
            {
                _overflow = true;
            }
        }

        return lines;
    }

    public void Reset()
    {
        _length = 0;
        _overflow = false;
    }
}
