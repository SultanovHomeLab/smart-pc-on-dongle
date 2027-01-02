using System.Text;

namespace AlicePC.Firmware.Rom;

/// <summary>
/// Best-effort read of the dongle's HELLO line (<c>@A|HELLO|fw=0.4.2|proto=2|...|ota=1|net=1|net_ver=1</c>) over the
/// TinyUSB CDC port (303A:82A0). Uses the same non-blocking read path as the flasher. If the installed
/// agent service already owns the port, opening fails with PortBusy — callers should then use the service
/// status instead of treating it as a flash failure.
/// </summary>
public static class DongleHello
{
    /// <summary>Sends <c>@A|HELLO|agent=&lt;ver&gt;|journal=1</c> (v0.7.14, : journal=1 asks firmware 0.7.7+ for its
    /// ring journal; older firmware ignores the field) and returns the first <c>@A|HELLO|...</c> line, or null.</summary>
    public static string? TryRead(string port, int timeoutMs = 5000, string agentVersion = "agent", CancellationToken ct = default)
    {
        try
        {
            using var transport = new SerialByteTransport(port);
            transport.Open();
            transport.Write(Encoding.ASCII.GetBytes($"@A|HELLO|agent={agentVersion}|journal=1\n"));
            var buffer = new List<byte>();
            var chunk = new byte[512];
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                int n;
                try
                {
                    n = transport.Read(chunk, 0, chunk.Length, 100);
                }
                catch (FlasherException)
                {
                    break; // device disappeared / port closed
                }
                if (n <= 0)
                {
                    continue;
                }
                buffer.AddRange(chunk.AsSpan(0, n).ToArray());
                var text = Encoding.UTF8.GetString(buffer.ToArray());
                foreach (var raw in text.Split('\n', '\r'))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("@A|HELLO|", StringComparison.Ordinal))
                    {
                        return line;
                    }
                }
                if (buffer.Count > 8192)
                {
                    buffer.RemoveRange(0, buffer.Count - 2048); // keep memory bounded on noisy logs
                }
            }
            return null;
        }
        catch (FlasherException)
        {
            return null; // busy / absent port: caller falls back to the service status
        }
    }

    /// <summary>Parses <c>@A|HELLO|fw=...|proto=2|...|ota=1</c> into a field dictionary ({fw, proto, ota, ...}).</summary>
    public static IReadOnlyDictionary<string, string> ParseFields(string helloLine)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(helloLine))
        {
            return result;
        }
        foreach (var part in helloLine.Split('|'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }
            var key = part[..eq].Trim();
            var value = part[(eq + 1)..].Trim();
            if (key.Length > 0 && !string.Equals(key, "@A", StringComparison.OrdinalIgnoreCase) && !string.Equals(key, "HELLO", StringComparison.OrdinalIgnoreCase))
            {
                result[key] = value;
            }
        }
        return result;
    }

    /// <summary>True when the HELLO line advertises OTA capability (fw 0.3.0+): <c>ota=1</c>.</summary>
    public static bool HasOta(string? helloLine)
    {
        if (helloLine == null) return false;
        return ParseFields(helloLine).TryGetValue("ota", out var v) && v == "1";
    }
}
