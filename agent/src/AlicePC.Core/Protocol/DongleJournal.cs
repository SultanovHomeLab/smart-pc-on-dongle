using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AlicePC.Protocol;

/// <summary>One event of the dongle's ring journal (firmware 0.7.7+; agent 0.7.14).</summary>
public sealed record JournalEvent
{
    /// <summary>Journal sequence number (seq=); unique within a dongle boot.</summary>
    public long Seq { get; init; }

    /// <summary>Dongle uptime at the event, ms since boot (t=). The dongle has no RTC — this is the only time it knows.</summary>
    public long UptimeMs { get; init; }

    /// <summary>Event type (ev=), e.g. ALICE_CMD, WAKE_START, WOL, HID, WAKE, WAKE_TIMEOUT, AGENT_STATE, MAIN_OFF, WIFI_UP.</summary>
    public string EventType { get; init; } = string.Empty;

    /// <summary>Additional k=v fields in wire order (everything except seq/t/ev), e.g. sent=12, failed=0, retry=0.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Fields { get; init; } = Array.Empty<KeyValuePair<string, string>>();
}

/// <summary>
/// v0.7.14: the dongle's ring event journal — wire format agreed with firmware 0.7.7 (protocol v2, ASCII,
/// lines &lt;= 192 B):
/// <code>
/// dongle → agent: @A|JOURNAL|seq=&lt;n&gt;|t=&lt;uptime_ms&gt;|ev=&lt;TYPE&gt;|k=v...     one event
///                 @A|JOURNAL|end=1|last_seq=&lt;n&gt;                       end of the batch
/// agent → dongle: @A|JOURNAL|ACK|last_seq=&lt;n&gt;                       the batch is logged; the dongle may drop it
/// </code>
/// The parser is deliberately tolerant: unknown extra fields are passed through to the log (never fatal); a malformed
/// event (missing/invalid seq, t or ev) is not an event; an end line is valid only with end=1 and a numeric last_seq.
/// Time base: the dongle has no RTC. Both the journal t and the ESP_LOG prefix "I (&lt;n&gt;) tag: text" are MILLISECONDS
/// since boot, but from different clocks: t is esp_timer ms, the ESP_LOG prefix is esp_log_timestamp, which is quantised
/// by the RTOS tick (CONFIG_LOG_TIMESTAMP_SOURCE_RTOS=y, FREERTOS_HZ=100 → 10 ms). The two may therefore differ by up
/// to ~0.1 s — irrelevant for the journal's local time. Verified on the real dongle.log (ESP_LOG to ESP_LOG): I
/// (31662107) at 08:59:01.243 and I (31672197) at 08:59:11.333 differ by 10 090 ms, exactly the sampler interval.
/// </summary>
public static class DongleJournal
{
    public const string LogTag = "[JOURNAL]";

    /// <summary>v0.7.14 (review m1): an uptime (ms) above this is not plausible (≈317 years) and would overflow
    /// the wall-time arithmetic (TimeSpan / DateTimeOffset). A journal event with such a t is still logged, but only with
    /// its raw uptime ("t=&lt;ms&gt;ms"), never turned into a wall time; an ESP_LOG sample above this is not an anchor.</summary>
    public const long MaxUptimeMs = 10_000_000_000_000;

    /// <summary>Local-time format of an event (matches the agent's own log prefix: yyyy-MM-dd HH:mm:ss.fff +zz:zz).</summary>
    public const string LocalTimeFormat = "yyyy-MM-dd HH:mm:ss.fff zzz";

    // ESP_LOG info line from the dongle, e.g. "I (46207687) alicepc: HEAP_FREE_NOW ..." — the ESP-IDF log timestamp in
    // MILLISECONDS since boot at the start of the line (RTOS ticks: 10 ms with CONFIG_LOG_TIMESTAMP_SOURCE_RTOS=y and
    // FREERTOS_HZ=100; the dongle's own log reaches the agent over the same stream).
    private static readonly Regex EspInfoUptime = new(@"^I \((\d{1,15})\) ", RegexOptions.CultureInvariant);

    /// <summary>True when the message is a valid end marker with a numeric last_seq &gt;= 0 (firmware 0.7.7 format;
    /// a first_seq, if present, is validated but ignored here).</summary>
    public static bool TryParseEnd(ProtocolMessage message, out long lastSeq) =>
        TryParseEnd(message, out lastSeq, out _);

    /// <summary>
    /// v0.7.15: the end marker of firmware 0.7.8+ also carries first_seq — the seq of the first event of the
    /// batch: <c>@A|JOURNAL|end=1|first_seq=&lt;n&gt;|last_seq=&lt;n&gt;</c>. It lets the agent verify that the batch covers
    /// every seq from first_seq to last_seq exactly once before it writes anything or acknowledges it (the dongle then
    /// drops only what the agent really received). first_seq is OPTIONAL: an end from 0.7.7 has none (firstSeq = null)
    /// and the agent keeps the old behaviour — such a batch cannot be verified. An end with a malformed first_seq, or
    /// with first_seq &gt; last_seq, is not a valid end marker.
    /// </summary>
    public static bool TryParseEnd(ProtocolMessage message, out long lastSeq, out long? firstSeq)
    {
        lastSeq = 0;
        firstSeq = null;
        if (message.Kind != "JOURNAL" || message.Get("end") != "1")
        {
            return false;
        }

        if (!TryLong(message.Get("last_seq"), out var parsedLast) || parsedLast < 0)
        {
            return false;
        }

        var rawFirst = message.Get("first_seq");
        if (rawFirst != null)
        {
            if (!TryLong(rawFirst, out var parsedFirst) || parsedFirst < 0 || parsedFirst > parsedLast)
            {
                return false;
            }

            firstSeq = parsedFirst;
        }

        lastSeq = parsedLast;
        return true;
    }

    /// <summary>
    /// Tries to read one event frame. Requires kind JOURNAL, a non-negative numeric seq and t and a non-empty event type
    /// (letters, digits, '_', '-', '.'). Unknown extra k=v fields are kept in wire order for the log; a malformed token
    /// without a value is skipped, never fatal. An end=1 frame (and an ACK line, if it ever came back) is not an event.
    /// </summary>
    public static bool TryParseEvent(ProtocolMessage message, out JournalEvent journalEvent)
    {
        journalEvent = Empty;
        if (message.Kind != "JOURNAL" || message.Get("end") == "1")
        {
            return false;
        }

        if (!TryLong(message.Get("seq"), out var seq) || seq < 0)
        {
            return false;
        }

        if (!TryLong(message.Get("t"), out var uptimeMs) || uptimeMs < 0)
        {
            return false;
        }

        var eventType = message.Get("ev") ?? string.Empty;
        if (!IsEventType(eventType))
        {
            return false;
        }

        var fields = new List<KeyValuePair<string, string>>();
        foreach (var token in message.Raw.Split('|'))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0 || eq == token.Length - 1)
            {
                continue;
            }

            var key = token[..eq];
            if (key is "seq" or "t" or "ev" or "end")
            {
                continue;
            }

            fields.Add(new KeyValuePair<string, string>(key, token[(eq + 1)..]));
        }

        journalEvent = new JournalEvent
        {
            Seq = seq,
            UptimeMs = uptimeMs,
            EventType = eventType,
            Fields = fields,
        };
        return true;
    }

    /// <summary>Reads the uptime (milliseconds, ESP-IDF log timestamp) from a dongle ESP_LOG info line
    /// "I (&lt;ms&gt;) tag: text".</summary>
    public static bool TryParseUptimeMilliseconds(string? line, out long uptimeMilliseconds)
    {
        uptimeMilliseconds = 0;
        if (string.IsNullOrEmpty(line))
        {
            return false;
        }

        var match = EspInfoUptime.Match(line);
        if (!match.Success)
        {
            return false;
        }

        if (!long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out uptimeMilliseconds))
        {
            uptimeMilliseconds = 0;
            return false;
        }

        if (uptimeMilliseconds > MaxUptimeMs)
        {
            uptimeMilliseconds = 0;
            return false;
        }

        return true;
    }

    /// <summary>v0.7.14 (review m1): an uptime (ms) that may be turned into a wall time.</summary>
    public static bool IsPlausibleUptime(long uptimeMs) => uptimeMs >= 0 && uptimeMs <= MaxUptimeMs;

    /// <summary>v0.7.14 (review m1): safe bootWall = localNow − uptime; false for an implausible uptime or an
    /// out-of-range subtraction (never throws).</summary>
    public static bool TryBootWall(DateTimeOffset localNow, long uptimeMilliseconds, out DateTimeOffset bootWall)
    {
        bootWall = default;
        if (!IsPlausibleUptime(uptimeMilliseconds))
        {
            return false;
        }

        try
        {
            bootWall = localNow - TimeSpan.FromMilliseconds(uptimeMilliseconds);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>v0.7.14 (review m1): safe event wall time = bootWall + uptime; false for an implausible uptime
    /// or an out-of-range result (never throws) — the caller then logs the raw uptime instead.</summary>
    public static bool TryEventLocalTime(DateTimeOffset bootWall, long uptimeMs, out DateTimeOffset eventLocal)
    {
        eventLocal = default;
        if (!IsPlausibleUptime(uptimeMs))
        {
            return false;
        }

        try
        {
            eventLocal = bootWall + TimeSpan.FromMilliseconds(uptimeMs);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// bootWall = localNow − dongle uptime at the sample: the local wall clock of the dongle's boot. The dongle has no
    /// RTC; its ESP_LOG "I (&lt;ms&gt;)" lines carry the uptime (milliseconds, ESP-IDF log timestamp, RTOS-tick quantised —
    /// up to ~0.1 s at a 10 ms tick) and the local arrival time closes the gap. Recompute on every fresh sample: the
    /// estimate stays anchored to the same boot (and follows a dongle reboot, where the uptime restarts); a PC sleep does
    /// not change bootWall as long as the dongle kept running.
    /// </summary>
    public static DateTimeOffset BootWall(DateTimeOffset localNow, long uptimeMilliseconds) =>
        TryBootWall(localNow, uptimeMilliseconds, out var bootWall)
            ? bootWall
            : throw new ArgumentOutOfRangeException(nameof(uptimeMilliseconds), "implausible or overflowing uptime (ms)");

    /// <summary>Local wall time of a journal event: bootWall + the event's uptime (ms).</summary>
    public static DateTimeOffset EventLocalTime(DateTimeOffset bootWall, long uptimeMs) =>
        TryEventLocalTime(bootWall, uptimeMs, out var eventLocal)
            ? eventLocal
            : throw new ArgumentOutOfRangeException(nameof(uptimeMs), "implausible or overflowing uptime (ms)");

    /// <summary>
    /// Formats one dongle.log line: the [JOURNAL] tag, the event's LOCAL time when the boot anchor is known, otherwise
    /// the raw uptime honestly ("t=&lt;ms&gt;ms"), then seq/ev and all extra k=v fields in wire order.
    /// </summary>
    public static string FormatEvent(JournalEvent journalEvent, DateTimeOffset? eventLocal)
    {
        var sb = new StringBuilder(LogTag).Append(' ');
        if (eventLocal is DateTimeOffset at)
        {
            sb.Append(at.ToString(LocalTimeFormat, CultureInfo.InvariantCulture));
        }
        else
        {
            sb.Append("t=").Append(journalEvent.UptimeMs.ToString(CultureInfo.InvariantCulture)).Append("ms");
        }

        sb.Append(" seq=").Append(journalEvent.Seq.ToString(CultureInfo.InvariantCulture))
          .Append(" ev=").Append(journalEvent.EventType);
        foreach (var field in journalEvent.Fields)
        {
            sb.Append(' ').Append(field.Key).Append('=').Append(field.Value);
        }

        return sb.ToString();
    }

    private static bool TryLong(string? text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static bool IsEventType(string value)
    {
        if (value.Length == 0 || value.Length > 40)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static readonly JournalEvent Empty = new();
}
