using System.Globalization;

namespace AlicePC.Protocol;

/// <summary>One inbound @A|OTA|... frame (dongle → agent), see docs/protocol.md §4.2.</summary>
public sealed record OtaFrame(
    string Type,
    string Raw,
    int Seq = -1,
    int Chunk = 0,
    string? Slot = null,
    long Size = -1,
    string? Sha256 = null,
    string? Version = null,
    bool Reboot = false,
    string? Code = null,
    int Window = 0);

/// <summary>Builders/parser for the OTA extension of protocol v2 (proto stays 2; capability ota=1 in HELLO).</summary>
public static class OtaFrames
{
    /// <summary>Max decoded bytes per DATA frame: 128 (base64 172 chars; @A|OTA|DATA| + seq + | + 172 ≤ 190 ≤ 192).
    /// Firmware 0.3.0 announces chunk=120; 0.3.1 announces chunk=128|window=8. The agent takes the effective chunk
    /// and window from READY, so both are supported.</summary>
    public const int MaxChunk = 128;

    public static string Begin(long size, string sha256, string version) =>
        $"@A|OTA|BEGIN|size={size.ToString(CultureInfo.InvariantCulture)}|sha256={sha256.ToLowerInvariant()}|version={version}";

    public static string Data(int seq, string base64) =>
        $"@A|OTA|DATA|{seq.ToString(CultureInfo.InvariantCulture)}|{base64}";

    public const string End = "@A|OTA|END";
    public const string Abort = "@A|OTA|ABORT";

    public static OtaFrame? Parse(ProtocolMessage message)
    {
        if (message.Kind != "OTA")
        {
            return null;
        }

        var tokens = message.Raw.Split('|');
        if (tokens.Length < 3 || tokens[2].Length == 0)
        {
            return null;
        }

        var type = tokens[2];
        switch (type)
        {
            case "READY":
                return new OtaFrame(type, message.Raw, Chunk: message.GetInt("chunk") ?? 0, Slot: message.Get("slot"), Window: message.GetInt("window") ?? 0);

            case "ACK":
            {
                var seq = tokens.Length >= 4 && int.TryParse(tokens[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
                return new OtaFrame(type, message.Raw, Seq: seq);
            }

            case "OK":
            {
                long size = -1;
                var sizeText = message.Get("size");
                if (sizeText != null)
                {
                    long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out size);
                }

                return new OtaFrame(
                    type,
                    message.Raw,
                    Size: size,
                    Sha256: message.Get("sha256"),
                    Slot: message.Get("slot"),
                    Version: message.Get("version"),
                    Reboot: message.Get("reboot") == "1");
            }

            case "ERR":
                return new OtaFrame(
                    type,
                    message.Raw,
                    Code: message.Get("code") ?? (tokens.Length >= 4 ? tokens[3] : "err"),
                    Seq: message.GetInt("seq") ?? -1);

            default:
                return new OtaFrame(type, message.Raw);
        }
    }
}
