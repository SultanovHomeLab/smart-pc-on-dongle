using System.Globalization;
using System.Text.RegularExpressions;
using AlicePC.Protocol;
using AlicePC.SystemIntegration;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.14: the dongle's ring event journal (firmware 0.7.7+) — the pure parser/formatter and the
/// end-to-end agent handling: [JOURNAL] lines in dongle.log with the event's LOCAL time restored from the dongle
/// uptime and the boot anchor (ESP_LOG "I (&lt;ms&gt;)" lines), the ACK only after the batch was logged, and no ACK for
/// garbage / unknown frames. The dongle has no RTC; the PC's wall clock is the reference even after a sleep.
/// </summary>
public class DongleJournalTests
{
    private static readonly Regex JournalLocalTime = new(
        @"\[JOURNAL\] (\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) seq=", RegexOptions.CultureInvariant);

    private static ProtocolMessage Parse(string line)
    {
        Assert.True(ProtocolParser.TryParse(line, out var message), "test line must be a valid protocol frame: " + line);
        return message;
    }

    private static DateTimeOffset ExtractJournalTime(string dongleLogLine)
    {
        var m = JournalLocalTime.Match(dongleLogLine);
        Assert.True(m.Success, "no [JOURNAL] local time in: " + dongleLogLine);
        return DateTimeOffset.ParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------ pure: HELLO / ACK

    [Fact]
    public void Hello_AdvertisesJournalSupport_AndStaysWellWithinTheFrameLimit()
    {
        var hello = ProtocolOut.Hello("0.7.14");
        Assert.Equal("@A|HELLO|agent=0.7.14|journal=1", hello);
        Assert.True(hello.Length < ProtocolConstants.MaxFrameBytes);
        // The only HELLO change is the journal=1 field; the version sanitizer is unchanged.
        Assert.Equal("@A|HELLO|agent=0.1.0|journal=1", ProtocolOut.Hello("0.1.0"));
    }

    [Fact]
    public void JournalAck_IsTheAgreedLine_NotAnOtaFrame_AndNotAJournalEventOrEnd()
    {
        Assert.Equal("@A|JOURNAL|ACK|last_seq=120", ProtocolOut.JournalAck(120));
        Assert.Equal("@A|JOURNAL|ACK|last_seq=0", ProtocolOut.JournalAck(0));
        Assert.DoesNotContain("@A|OTA|", ProtocolOut.JournalAck(120), StringComparison.Ordinal);
        Assert.True(ProtocolParser.TryParse(ProtocolOut.JournalAck(120), out var ack));
        Assert.False(DongleJournal.TryParseEvent(ack, out _));
        Assert.False(DongleJournal.TryParseEnd(ack, out _));
    }

    // ------------------------------------------------------------------ pure: events / end / uptime lines

    [Fact]
    public void ParseEvent_ReadsSeqUptimeEventType_AndAllExtraFieldsInWireOrder()
    {
        var msg = Parse("@A|JOURNAL|seq=12|t=37267147|ev=WOL|sent=12|failed=0|retry=0|why=test");
        Assert.True(DongleJournal.TryParseEvent(msg, out var ev));
        Assert.Equal(12, ev.Seq);
        Assert.Equal(37267147, ev.UptimeMs);
        Assert.Equal("WOL", ev.EventType);
        Assert.Equal(
            new[] { "sent=12", "failed=0", "retry=0", "why=test" },
            ev.Fields.Select(f => $"{f.Key}={f.Value}").ToArray());
    }

    [Fact]
    public void ParseEvent_UnknownFieldsAreTolerated_AndMalformedTokensAreSkipped()
    {
        var msg = Parse("@A|JOURNAL|seq=5|t=1000|ev=ALICE_CMD|cmd=ON|future_field=x|garbage|empty=|k=a=b");
        Assert.True(DongleJournal.TryParseEvent(msg, out var ev));
        Assert.Equal("ALICE_CMD", ev.EventType);
        // Unknown fields are kept (they are the event's payload), malformed tokens are skipped, a value may contain '='.
        Assert.Equal(
            new[] { "cmd=ON", "future_field=x", "k=a=b" },
            ev.Fields.Select(f => $"{f.Key}={f.Value}").ToArray());

        // No extra fields at all is a valid event; a stray token without '=' does not invalidate the frame.
        Assert.True(DongleJournal.TryParseEvent(Parse("@A|JOURNAL|seq=1|t=2|ev=HID"), out var plain));
        Assert.Empty(plain.Fields);
        Assert.True(DongleJournal.TryParseEvent(Parse("@A|JOURNAL|seq=1|t=1000|ev=WAKE|extra"), out var stray));
        Assert.Equal("WAKE", stray.EventType);
        Assert.Empty(stray.Fields);
    }

    [Theory]
    [InlineData("@A|JOURNAL|t=1000|ev=WOL")]                 // no seq
    [InlineData("@A|JOURNAL|seq=x|t=1000|ev=WOL")]           // bad seq
    [InlineData("@A|JOURNAL|seq=-1|t=1000|ev=WOL")]          // negative seq
    [InlineData("@A|JOURNAL|seq=1|ev=WOL")]                  // no t
    [InlineData("@A|JOURNAL|seq=1|t=abc|ev=WOL")]            // bad t
    [InlineData("@A|JOURNAL|seq=1|t=-5|ev=WOL")]             // negative t
    [InlineData("@A|JOURNAL|seq=1|t=1000")]                  // no ev
    [InlineData("@A|JOURNAL|seq=1|t=1000|ev=")]              // empty ev
    [InlineData("@A|JOURNAL|seq=1|t=1000|ev=WOL$X")]         // ev with a non-identifier character
    [InlineData("@A|JOURNAL|end=1|last_seq=1")]              // an end marker is not an event
    [InlineData("@A|JOURNAL|end=1|last_seq=x")]              // a malformed end is neither an event nor an end
    [InlineData("@A|JOURNAL|ACK|last_seq=123")]              // our own ACK, if echoed, is not an event
    public void ParseEvent_InvalidFrames_AreRejected(string line)
    {
        Assert.False(DongleJournal.TryParseEvent(Parse(line), out _));
    }

    [Fact]
    public void ParseEnd_AcceptsOnlyTheValidEndMarkerWithNumericLastSeq()
    {
        Assert.True(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|last_seq=120"), out var last));
        Assert.Equal(120, last);
        Assert.True(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|last_seq=0|extra=x"), out var zero));
        Assert.Equal(0, zero);

        Assert.False(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1"), out _));                          // no last_seq
        Assert.False(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|last_seq=abc"), out _));             // bad last_seq
        Assert.False(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|last_seq=-2"), out _));              // negative
        Assert.False(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=0|last_seq=5"), out _));               // not an end
        Assert.False(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|seq=1|t=1000|ev=WOL"), out _));            // an event, not an end
        Assert.False(DongleJournal.TryParseEnd(Parse("@A|STATE|pc=1"), out _));                             // another kind
    }

    [Fact]
    public void ParseEnd_FirstSeq_IsOptional_AndValidatedWhenPresent()
    {
        // v0.7.15: firmware 0.7.8+ ends a batch with first_seq=<n>|last_seq=<n>.
        Assert.True(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|first_seq=6|last_seq=16"), out var last, out var first));
        Assert.Equal(16, last);
        Assert.Equal(6, first);
        Assert.True(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|first_seq=5|last_seq=5"), out var single, out var singleFirst));
        Assert.Equal(5, single);
        Assert.Equal(5, singleFirst);

        // The old 0.7.7 end marker has no first_seq: still a valid end, firstSeq = null (the batch cannot be verified).
        Assert.True(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|last_seq=16"), out var legacyLast, out var legacyFirst));
        Assert.Equal(16, legacyLast);
        Assert.Null(legacyFirst);
        // The 2-argument overload still reads last_seq (it ignores a first_seq that is present).
        Assert.True(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|first_seq=6|last_seq=16"), out var twoArgLast));
        Assert.Equal(16, twoArgLast);

        // A malformed or negative first_seq, first_seq > last_seq, or a missing last_seq is not a valid end marker.
        Assert.False(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|first_seq=abc|last_seq=16"), out _, out _));
        Assert.False(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|first_seq=-1|last_seq=16"), out _, out _));
        Assert.False(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|first_seq=17|last_seq=16"), out _, out _));
        Assert.False(DongleJournal.TryParseEnd(Parse("@A|JOURNAL|end=1|first_seq=6"), out _, out _));
    }

    [Fact]
    public void UptimeAnchor_IsReadOnlyFromDongleEspLogInfoLines_InMilliseconds()
    {
        // Real dongle.log lines: the ESP_LOG prefix is "I (<ms>) tag: ..." — the ESP-IDF log timestamp is MILLISECONDS
        // since boot, quantised to the RTOS tick (10 ms at FREERTOS_HZ=100): I (31662107) at 08:59:01.243 and
        // I (31672197) at 08:59:11.333 differ by 10 090 ms. The journal t is esp_timer ms — both are milliseconds since
        // boot, but from different clocks (up to ~0.1 s apart), which is irrelevant for the journal's local time.
        Assert.True(DongleJournal.TryParseUptimeMilliseconds("I (31662107) alicepc: HEAP_FREE_NOW 108752 reset=POWERON raw=1", out var ms));
        Assert.Equal(31662107, ms);
        Assert.True(DongleJournal.TryParseUptimeMilliseconds("I (123) alice: mock dongle boot, ESP_LOG noise", out var small));
        Assert.Equal(123, small);

        Assert.False(DongleJournal.TryParseUptimeMilliseconds("W (124) alice: warning line", out _));   // not an info line
        Assert.False(DongleJournal.TryParseUptimeMilliseconds("I (abc) alice: x", out _));
        Assert.False(DongleJournal.TryParseUptimeMilliseconds("I (123)", out _));                        // no tag after the uptime
        Assert.False(DongleJournal.TryParseUptimeMilliseconds("  I (123) alice: x", out _));             // not at the start
        Assert.False(DongleJournal.TryParseUptimeMilliseconds("@A|HELLO|fw=0.7.7", out _));
        Assert.False(DongleJournal.TryParseUptimeMilliseconds("plain garbage", out _));
        Assert.False(DongleJournal.TryParseUptimeMilliseconds(null, out _));
    }

    // ------------------------------------------------------------------ pure: boot anchor / local event time

    [Fact]
    public void LocalEventTime_IsBootWallPlusUptime_AndFormattingMatchesTheAgreedShape()
    {
        // Sample: a dongle ESP_LOG line "I (10000000) ..." (= 10 000 s of uptime, a millisecond timestamp) arrived when the
        // PC's local clock was 2027-01-02 10:30:00.000 +05:00. The dongle booted at 07:43:20.000 local. An event with
        // t=37267147 ms (10 h 21 min 7.147 s of uptime) happened at 2027-01-02 18:04:27.147 +05:00 local time.
        var sampleLocal = new DateTimeOffset(2027, 1, 2, 10, 30, 0, 0, TimeSpan.FromHours(5));
        var bootWall = DongleJournal.BootWall(sampleLocal, 10_000_000);
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 7, 43, 20, 0, TimeSpan.FromHours(5)), bootWall);

        // Real dongle.log check: two samples of the same boot give exactly the same bootWall (the millisecond timestamp
        // is the ESP-IDF uptime, so 31 662 107 ms at 08:59:01.243 and 31 672 197 ms at 08:59:11.333 both mean 00:11:19.136).
        var realA = new DateTimeOffset(2027, 1, 2, 8, 59, 1, 243, TimeSpan.FromHours(5));
        var realB = new DateTimeOffset(2027, 1, 2, 8, 59, 11, 333, TimeSpan.FromHours(5));
        var bootA = DongleJournal.BootWall(realA, 31_662_107);
        var bootB = DongleJournal.BootWall(realB, 31_672_197);
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 0, 11, 19, 136, TimeSpan.FromHours(5)), bootA);
        Assert.Equal(bootA, bootB);

        var ev = new JournalEvent
        {
            Seq = 12,
            UptimeMs = 37267147,
            EventType = "WOL",
            Fields = new[]
            {
                new KeyValuePair<string, string>("sent", "12"),
                new KeyValuePair<string, string>("failed", "0"),
                new KeyValuePair<string, string>("retry", "0"),
            },
        };
        var local = DongleJournal.EventLocalTime(bootWall, ev.UptimeMs);
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 18, 4, 27, 147, TimeSpan.FromHours(5)), local);
        Assert.Equal(
            "[JOURNAL] 2027-01-02 18:04:27.147 +05:00 seq=12 ev=WOL sent=12 failed=0 retry=0",
            DongleJournal.FormatEvent(ev, local));

        // No anchor: the uptime is written honestly (no invented wall time).
        Assert.Equal(
            "[JOURNAL] t=37267147ms seq=12 ev=WOL sent=12 failed=0 retry=0",
            DongleJournal.FormatEvent(ev, null));
    }

    [Fact]
    public void BootWall_IsStableAcrossAPcSleep_AndMovesToTheNewBootAfterADongleReboot()
    {
        // PC sleep: the wall clock and the dongle uptime both advance by 1 h → bootWall is unchanged, and an event that
        // happened during the sleep gets the correct local time.
        var before = new DateTimeOffset(2027, 1, 2, 10, 0, 0, 0, TimeSpan.FromHours(5));
        var bootBefore = DongleJournal.BootWall(before, 3_600_000);                 // dongle 1 h up at 10:00 → boot 09:00
        var afterSleep = new DateTimeOffset(2027, 1, 2, 11, 0, 0, 0, TimeSpan.FromHours(5));
        var bootAfter = DongleJournal.BootWall(afterSleep, 7_200_000);              // dongle 2 h up at 11:00 → boot 09:00
        Assert.Equal(bootBefore, bootAfter);
        var eventDuringSleep = DongleJournal.EventLocalTime(bootAfter, 5400_000);   // 1.5 h of uptime → 10:30
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 10, 30, 0, 0, TimeSpan.FromHours(5)), eventDuringSleep);

        // The dongle rebooted while the PC slept: its uptime restarted (small) → a fresh "I (<us>)" line recomputes a NEW
        // bootWall and the events after the reboot get the new boot's wall clock.
        var bootAfterReboot = DongleJournal.BootWall(afterSleep, 30_000);           // 30 s up at 11:00 → boot 10:59:30
        Assert.NotEqual(bootAfter, bootAfterReboot);
        var eventAfterReboot = DongleJournal.EventLocalTime(bootAfterReboot, 20_000);
        Assert.Equal(new DateTimeOffset(2027, 1, 2, 10, 59, 50, 0, TimeSpan.FromHours(5)), eventAfterReboot);
    }

    // ------------------------------------------------------------------ end-to-end: AgentEngine + mock dongle

    [Fact]
    public async Task Journal_Batch_IsLoggedWithLocalEventTime_ThenAcked_AndHeartbeatsContinue()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        // The HELLO on the wire advertises journal=1 (the dongle starts the journal only after seeing it).
        Assert.True(
            await h.Mock.WaitForAsync(lines => lines.Any(l => l.StartsWith("@A|HELLO|agent=0.1.0-test|journal=1", StringComparison.Ordinal)), 4000),
            string.Join("\n", h.Mock.Received));

        // A dongle ESP_LOG line gives the boot anchor: an uptime of 100 000 ms (= 100 s) at ~"now".
        await h.Mock.SendLineAsync("I (100000) alicepc: HEAP_FREE_NOW 108620 reset=POWERON raw=1");
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("I (100000) alicepc: HEAP_FREE_NOW")));
        var anchorAt = DateTimeOffset.Now;

        // Two events of one batch, then the end marker: t=100000 ms (≈ the anchor instant) and t=105000 ms (5 s later).
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=1|t=100000|ev=ALICE_CMD|cmd=ON");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=2|t=105000|ev=WOL|sent=12|failed=0|retry=0");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=2");

        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=2"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("[JOURNAL]") && h.Log.Contains("JOURNAL rx count=2 last_seq=2")));

        var journalLines = h.DongleLog.Lines.Where(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, journalLines.Count);
        Assert.Contains("seq=1 ev=ALICE_CMD cmd=ON", journalLines[0]);
        Assert.Contains("seq=2 ev=WOL sent=12 failed=0 retry=0", journalLines[1]);

        // Local event time restored from the dongle uptime: t=100000 ms ≈ the anchor moment; t=105000 ms is exactly 5 s later.
        var times = journalLines.Select(ExtractJournalTime).ToList();
        Assert.True(times[0] >= anchorAt.AddSeconds(-3) && times[0] <= anchorAt.AddSeconds(3),
            $"event t=100000 should be about the anchor moment ({anchorAt:O}), got {times[0]:O}");
        Assert.Equal(TimeSpan.FromSeconds(5), times[1] - times[0]);

        // The summary is written after SendLine(ACK) returned true, i.e. the ACK is sent only after the whole batch is in
        // dongle.log; heartbeats keep flowing after the journal batch (the ACK does not disturb them).
        var stateOn = h.Mock.Received.Count(l => l == "@A|STATE|ON");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Count(l => l == "@A|STATE|ON") > stateOn, 4000), string.Join("\n", h.Mock.Received));
    }

    [Fact]
    public async Task Journal_AnchorIsRefreshedByEveryFreshUptimeLine()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        await h.Mock.SendLineAsync("I (100000) alicepc: HEAP_FREE_NOW 1 reset=POWERON raw=1");
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("I (100000) alicepc:")));
        var firstAnchorAt = DateTimeOffset.Now;
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=1|t=100000|ev=EV_FIRST");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=1");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=1"), 4000), string.Join("\n", h.Mock.Received));

        // A fresh sample with a later uptime (200 000 ms, 100 s more) arrives later: a new anchor, the same boot — the next
        // event (t=200000 ms) is at ~that later moment, not at the first anchor + 100 s.
        await h.Mock.SendLineAsync("I (200000) alicepc: HEAP_FREE_NOW 2 reset=POWERON raw=1");
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("I (200000) alicepc:")));
        var secondAnchorAt = DateTimeOffset.Now;
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=2|t=200000|ev=EV_SECOND");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=2");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=2"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("seq=2 ev=EV_SECOND")), h.DongleLog.All);

        var journalLines = h.DongleLog.Lines.Where(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, journalLines.Count);
        var first = ExtractJournalTime(journalLines[0]);
        var second = ExtractJournalTime(journalLines[1]);
        Assert.True(first >= firstAnchorAt.AddSeconds(-3) && first <= firstAnchorAt.AddSeconds(3), $"{first:O} vs {firstAnchorAt:O}");
        Assert.True(second >= secondAnchorAt.AddSeconds(-3) && second <= secondAnchorAt.AddSeconds(3), $"{second:O} vs {secondAnchorAt:O}");
    }

    [Fact]
    public async Task Journal_WithoutAnchor_LogsTheUptimeHonestly_AndStillAcks()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        await h.Mock.SendLineAsync("@A|JOURNAL|seq=7|t=37267147|ev=WAKE_TIMEOUT|ms=120000");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=7");

        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=7"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("[JOURNAL] t=37267147ms seq=7 ev=WAKE_TIMEOUT ms=120000")), h.DongleLog.All);
        Assert.Contains("JOURNAL rx count=1 last_seq=7", h.Log.All);
        // No invented wall time: the [JOURNAL] line starts with the raw uptime.
        Assert.DoesNotContain(h.DongleLog.Lines, l => l.Contains("[JOURNAL]", StringComparison.Ordinal) && JournalLocalTime.IsMatch(l));
    }

    [Fact]
    public async Task Journal_BatchArrivingDuringTheHandshake_IsLogged_AndAckedAfterTheChannelIsAccepted()
    {
        // Firmware 0.7.7 flushes the ring journal right after it sees journal=1 in our HELLO — before/instead of waiting for
        // the handshake to complete. Such frames must not be lost: the batch is collected and logged during the handshake
        // and the ACK is sent as soon as the channel is accepted (there is no active channel before that).
        await using var h = await EngineHarness.StartAsync(configureMock: m =>
        {
            m.SendBootNoiseOnConnect = false;
            m.JournalOnHello = new[]
            {
                "I (100000) alicepc: HEAP_FREE_NOW 1 reset=POWERON raw=1",
                "@A|JOURNAL|seq=1|t=100000|ev=ALICE_CMD|cmd=ON",
                "@A|JOURNAL|end=1|last_seq=1",
            };
        });

        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=1"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("seq=1 ev=ALICE_CMD cmd=ON")), h.DongleLog.All);
        Assert.Contains("JOURNAL rx count=1 last_seq=1", h.Log.All);

        // The anchor line arrived before the event (both in the handshake), so the local event time is present.
        var line = h.DongleLog.Lines.Single(l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        Assert.True(JournalLocalTime.IsMatch(line), "the event must have a local-time stamp: " + line);
    }

    [Fact]
    public async Task Journal_MalformedFramesAndUnknownKind_AreIgnored_AndNeverAcked()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        await h.Mock.SendLineAsync("@A|JOURNAL|garbage");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=x|t=1|ev=WOL");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=1|t=1");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=abc");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1");
        await h.Mock.SendLineAsync("@A|FUTURE_KIND|x=1");
        await h.Mock.SendLineAsync("not a protocol line at all");

        Assert.True(await h.WaitUntilAsync(() => h.Log.Lines.Count(l => l.Contains("RX JOURNAL frame ignored", StringComparison.Ordinal)) >= 5));
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("RX unknown protocol kind 'FUTURE_KIND' ignored")));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("not a protocol line at all")));

        // Nothing was logged as a journal event and nothing was acknowledged: the dongle keeps its journal and retries.
        await Task.Delay(250);
        Assert.DoesNotContain(h.DongleLog.Lines, l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        Assert.DoesNotContain("@A|JOURNAL|ACK", string.Join("\n", h.Mock.Received));
        Assert.DoesNotContain("JOURNAL rx", h.Log.All);

        // A valid batch after the garbage is still accepted (garbage does not poison the batch).
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=3|t=3000|ev=HID|key=SPACE");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=3");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=3"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("seq=3 ev=HID key=SPACE")), h.DongleLog.All);
    }

    [Fact]
    public async Task Journal_EmptyBatch_IsAcknowledged_WithoutJournalLines()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=41");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=41"), 4000), string.Join("\n", h.Mock.Received));
        await Task.Delay(150);
        Assert.DoesNotContain(h.DongleLog.Lines, l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        Assert.DoesNotContain("JOURNAL rx", h.Log.All);
    }

    [Fact]
    public async Task Journal_LogWriteFailure_DoesNotAck()
    {
        var throwing = new ThrowingDongleLogger();
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.SendBootNoiseOnConnect = false,
            configureOptions: o => o.DongleLogger = throwing);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        await h.Mock.SendLineAsync("@A|JOURNAL|seq=1|t=1000|ev=WOL");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=1");

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("JOURNAL batch not acknowledged")), h.Log.All);
        await Task.Delay(200);
        // The log could not be written → no ACK (the dongle keeps the journal and retries later).
        Assert.DoesNotContain("@A|JOURNAL|ACK", string.Join("\n", h.Mock.Received));
        Assert.DoesNotContain("JOURNAL rx", h.Log.All);
        Assert.Contains("JOURNAL log write failed seq=1", h.Log.All);
        Assert.Equal(1, throwing.InfoCalls);
    }

    // ------------------------------------------------------------------ review m1: implausible uptimes never crash

    [Fact]
    public void HugeUptimeValues_AreNeverTurnedIntoAWallTime_AndNeverThrow()
    {
        // review m1: t is a uint64 on the wire — a huge value must not overflow EventLocalTime/BootWall (the RX loop would
        // die, the ACK would never be sent and the dongle would keep repeating the batch).
        Assert.True(DongleJournal.TryParseEvent(Parse("@A|JOURNAL|seq=1|t=999999999999999|ev=WOL|sent=1"), out var huge));
        Assert.Equal(999999999999999, huge.UptimeMs);
        Assert.False(DongleJournal.IsPlausibleUptime(huge.UptimeMs));
        var sample = new DateTimeOffset(2027, 1, 2, 10, 30, 0, 0, TimeSpan.FromHours(5));
        Assert.False(DongleJournal.TryEventLocalTime(sample, huge.UptimeMs, out _));
        Assert.False(DongleJournal.TryBootWall(sample, huge.UptimeMs, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = DongleJournal.EventLocalTime(sample, huge.UptimeMs); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = DongleJournal.BootWall(sample, huge.UptimeMs); });

        // long.MaxValue is still a valid long for the parser; the time is simply not computed.
        Assert.True(DongleJournal.TryParseEvent(Parse("@A|JOURNAL|seq=2|t=9223372036854775807|ev=HID"), out var max));
        Assert.False(DongleJournal.TryEventLocalTime(sample, max.UptimeMs, out _));
        // A 20-digit t does not even fit a long → not an event.
        Assert.False(DongleJournal.TryParseEvent(Parse("@A|JOURNAL|seq=3|t=99999999999999999999|ev=WOL"), out _));

        // The ESP_LOG sample bound: 10^13 ms is the edge, 999 999 999 999 999 (15 digits) is not used as an anchor.
        Assert.True(DongleJournal.TryParseUptimeMilliseconds("I (10000000000000) alicepc: x", out var edge));
        Assert.Equal(10_000_000_000_000, edge);
        Assert.False(DongleJournal.TryParseUptimeMilliseconds("I (999999999999999) alicepc: x", out _));

        // The huge event is still formatted with its raw uptime (no wall time).
        Assert.Equal("[JOURNAL] t=999999999999999ms seq=1 ev=WOL sent=1", DongleJournal.FormatEvent(huge, null));
    }

    [Fact]
    public async Task Journal_HugeUptime_IsLoggedWithRawUptime_AndStillAcked_WithoutDroppingTheLink()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        await h.Mock.SendLineAsync("I (100000) alicepc: HEAP_FREE_NOW 1 reset=POWERON raw=1");
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("I (100000) alicepc:")));

        await h.Mock.SendLineAsync("@A|JOURNAL|seq=1|t=999999999999999|ev=WOL|sent=1|failed=0|retry=0");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=2|t=500|ev=HID|sent=1");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=2");

        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=2"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("[JOURNAL] t=999999999999999ms seq=1 ev=WOL sent=1 failed=0 retry=0")), h.DongleLog.All);
        // The second event (t=500 ms) still gets its local time from the same anchor: the huge t did not drop the anchor.
        Assert.Contains(h.DongleLog.Lines, l => l.Contains("seq=2 ev=HID", StringComparison.Ordinal) && JournalLocalTime.IsMatch(l));
        // The link is alive: no AGENT loop error, the connection stays up, heartbeats continue.
        Assert.DoesNotContain("AGENT loop error", h.Log.All);
        Assert.True(h.Engine.GetStatus().Connection.Connected);
        var stateOn = h.Mock.Received.Count(l => l == "@A|STATE|ON");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Count(l => l == "@A|STATE|ON") > stateOn, 4000), string.Join("\n", h.Mock.Received));
    }

    // ------------------------------------------------------------------ review m2: strict logging before the ACK

    [Fact]
    public async Task Journal_StrictLoggerReportsAFailedWrite_DoesNotAck()
    {
        var strict = new StrictFailingLogger();
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.SendBootNoiseOnConnect = false,
            configureOptions: o => o.DongleLogger = strict);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        await h.Mock.SendLineAsync("@A|JOURNAL|seq=1|t=1000|ev=WOL");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=1");

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("JOURNAL batch not acknowledged")), h.Log.All);
        await Task.Delay(200);
        // The strict logger reported a failed write → no ACK, the dongle keeps the journal and retries.
        Assert.DoesNotContain("@A|JOURNAL|ACK", string.Join("\n", h.Mock.Received));
        Assert.DoesNotContain("JOURNAL rx", h.Log.All);
        Assert.Contains("JOURNAL log write failed seq=1: the logger reported a failed write", h.Log.All);
        Assert.Equal(1, strict.TryInfoCalls);
        Assert.Equal(0, strict.InfoCalls); // a strict logger is written through TryInfo, not the legacy Info
    }

    [Fact]
    public void StrictLogging_FileLoggerAndCompositeLogger_ReportWriteFailures()
    {
        using var dir = new TempDir();
        var good = new FileLogger(Path.Combine(dir.Path, "dongle.log"));
        Assert.True(good.TryInfo("line one"));
        Assert.Contains("line one", File.ReadAllText(good.FilePath));
        good.Info("line two"); // the regular Info still works and still never throws
        Assert.Contains("line two", File.ReadAllText(good.FilePath));

        // A regular file where the directory should be: the write cannot succeed. TryInfo must report it; Info must not throw.
        var blocked = Path.Combine(dir.Path, "blocked");
        File.WriteAllText(blocked, "x");
        var bad = new FileLogger(Path.Combine(blocked, "dongle.log"));
        Assert.False(bad.TryInfo("cannot be written"));
        bad.Info("must not throw");

        // CompositeLogger: false when any strict part fails; a non-strict part cannot hide the failure.
        Assert.False(new CompositeLogger(new NullLogger(), bad).TryInfo("x"));
        Assert.True(new CompositeLogger(new NullLogger(), good).TryInfo("line three"));
        Assert.Contains("line three", File.ReadAllText(good.FilePath));
        // All-strict parts: false if any fails, true only when all succeed.
        using var dir2 = new TempDir();
        var good2 = new FileLogger(Path.Combine(dir2.Path, "d.log"));
        Assert.False(new CompositeLogger(good2, bad).TryInfo("y"));
        Assert.True(new CompositeLogger(good2, good).TryInfo("z"));
        Assert.Contains("z", File.ReadAllText(good2.FilePath));
    }

    // ------------------------------------------------------------------ review nits: stale anchor, overflow, reset

    [Fact]
    public async Task Journal_EventFarInTheFuture_DropsTheStaleAnchor_AndLogsTheUptime()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        await h.Mock.SendLineAsync("I (100000) alicepc: HEAP_FREE_NOW 1 reset=POWERON raw=1");
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("I (100000) alicepc:")));

        // t=800000 ms is plausible, but bootWall (anchor: 100 s of uptime) + t is ~11.7 min in the future → the anchor is
        // stale; it is dropped and the event is logged with its raw uptime only.
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=1|t=800000|ev=WOL|sent=1");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=1");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=1"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("[JOURNAL] t=800000ms seq=1 ev=WOL sent=1")), h.DongleLog.All);

        // The anchor is gone: the next event (a small t) is logged with its uptime too.
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=2|t=100000|ev=HID|sent=1");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=2");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=2"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("[JOURNAL] t=100000ms seq=2 ev=HID sent=1")), h.DongleLog.All);

        // A fresh uptime line re-establishes the anchor: the next event gets its local time again.
        await h.Mock.SendLineAsync("I (200000) alicepc: HEAP_FREE_NOW 2 reset=POWERON raw=1");
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("I (200000) alicepc:")));
        var fresh = DateTimeOffset.Now;
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=3|t=200000|ev=WAKE|wol=1");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=3");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=3"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("seq=3 ev=WAKE wol=1")), h.DongleLog.All);
        var line = h.DongleLog.Lines.Single(l => l.Contains("seq=3 ev=WAKE", StringComparison.Ordinal));
        var t = ExtractJournalTime(line);
        Assert.True(t >= fresh.AddSeconds(-3) && t <= fresh.AddSeconds(3), $"{t:O} vs {fresh:O}");
    }

    [Fact]
    public async Task Journal_OversizedBatch_IsDropped_AndNotAcked()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.SendBootNoiseOnConnect = false,
            configureOptions: o => o.JournalBatchMax = 3);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        for (var i = 1; i <= 4; i++)
        {
            await h.Mock.SendLineAsync($"@A|JOURNAL|seq={i}|t={1000 + i}|ev=ALICE_CMD|cmd=ON");
        }

        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=4");
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("JOURNAL batch ignored (too many events)")), h.Log.All);
        await Task.Delay(250);
        Assert.DoesNotContain("@A|JOURNAL|ACK", string.Join("\n", h.Mock.Received));
        Assert.DoesNotContain(h.DongleLog.Lines, l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        Assert.Contains("JOURNAL batch exceeds 3 events; the batch will not be acknowledged", h.Log.All);
        Assert.Contains("JOURNAL batch ignored (too many events); last_seq=4 not acknowledged", h.Log.All);
    }

    [Fact]
    public async Task Journal_FailedHandshake_DropsThePendingAck_AndTheNextConnectionAcksAndLogs()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m =>
        {
            m.SendBootNoiseOnConnect = false;
            m.RespondToHello = false;
            m.JournalOnHello = new[]
            {
                "@A|JOURNAL|seq=1|t=100000|ev=ALICE_CMD|cmd=ON",
                "@A|JOURNAL|end=1|last_seq=1",
            };
        });

        // At least one handshake attempt times out: the batch was logged during the handshake, its deferred ACK is dropped
        // (the dongle never gets an ACK and resends), and no ACK is on the wire.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("handshake timeout"), 4000), h.Log.All);
        Assert.DoesNotContain("@A|JOURNAL|ACK", string.Join("\n", h.Mock.Received));

        // The dongle answers now: the next HELLO delivers the journal in the handshake window; after accept the ACK is sent.
        h.Mock.RespondToHello = true;
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 5000), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=1"), 4000), string.Join("\n", h.Mock.Received));
        Assert.Contains(h.DongleLog.Lines, l => l.Contains("seq=1 ev=ALICE_CMD cmd=ON", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Journal_Disconnect_DropsThePartialBatch_SoTheResentBatchIsLoggedOnce()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        // A partial batch (no end yet) is buffered in the agent and not logged.
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=1|t=100000|ev=ALICE_CMD|cmd=ON");
        await Task.Delay(150);
        Assert.DoesNotContain(h.DongleLog.Lines, l => l.Contains("[JOURNAL]", StringComparison.Ordinal));

        // The link drops; the dongle never got an ACK → on the next HELLO it resends the whole batch (event + end).
        h.Mock.CloseConnection();
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("DONGLE disconnected"), 4000), h.Log.All);
        h.Mock.JournalOnHello = new[]
        {
            "@A|JOURNAL|seq=1|t=100000|ev=ALICE_CMD|cmd=ON",
            "@A|JOURNAL|end=1|last_seq=1",
        };
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 5000), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=1"), 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Lines.Count(l => l.Contains("seq=1 ev=ALICE_CMD cmd=ON", StringComparison.Ordinal)) >= 1), h.DongleLog.All);
        // The partial event from before the disconnect was dropped: the resent batch produced exactly one line, not two.
        Assert.Equal(1, h.DongleLog.Lines.Count(l => l.Contains("seq=1 ev=ALICE_CMD cmd=ON", StringComparison.Ordinal)));
    }

    // ------------------------------------------------------------------ review : first_seq / batch integrity (firmware 0.7.8+)

    [Fact]
    public async Task Journal_MissingFirstEvent_WithFirstSeq_IsNotLoggedAndNotAcked_ThenTheFullBatchIsAcked()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        await h.Mock.SendLineAsync("I (100000) alicepc: HEAP_FREE_NOW 108620 reset=POWERON raw=1");
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("I (100000) alicepc: HEAP_FREE_NOW")));

        // The dongle's batch is seq 6..16 (11 events), but the first line (seq=6) was lost on the wire: the agent
        // receives only seq 7..16. end carries first_seq=6|last_seq=16, so the gap is detectable.
        for (var seq = 7; seq <= 16; seq++)
        {
            await h.Mock.SendLineAsync($"@A|JOURNAL|seq={seq}|t={100000 + (seq - 6) * 1000}|ev=WAKE|reason=cmd");
        }

        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|first_seq=6|last_seq=16");
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("JOURNAL incomplete first=6 last=16 got=10")), h.Log.All);

        // Incomplete: nothing is written to dongle.log and nothing is acknowledged, so the dongle keeps all 11 events
        // and re-sends the whole batch (after its 10 s ACK timeout) instead of dropping seq=6.
        await Task.Delay(300);
        Assert.DoesNotContain(h.DongleLog.Lines, l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        Assert.DoesNotContain("@A|JOURNAL|ACK", string.Join("\n", h.Mock.Received));
        Assert.DoesNotContain("JOURNAL rx", h.Log.All);

        // The dongle resends the full batch seq 6..16 with a new end (first_seq=6|last_seq=16): logged and ACKed now.
        for (var seq = 6; seq <= 16; seq++)
        {
            await h.Mock.SendLineAsync($"@A|JOURNAL|seq={seq}|t={100000 + (seq - 6) * 1000}|ev=WAKE|reason=cmd");
        }

        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|first_seq=6|last_seq=16");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=16"), 4000),
            string.Join("\n", h.Mock.Received));
        Assert.True(
            await h.WaitUntilAsync(() =>
                h.DongleLog.Lines.Count(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)) == 11
                && h.Log.Contains("JOURNAL rx count=11 last_seq=16")), h.DongleLog.All + "\n" + h.Log.All);

        var lines = h.DongleLog.Lines.Where(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)).ToList();
        Assert.Contains("seq=6 ev=WAKE reason=cmd", lines[0]);
        Assert.Contains("seq=16 ev=WAKE reason=cmd", lines[10]);
        Assert.True(lines.All(l => JournalLocalTime.IsMatch(l)), "every event must have a local-time stamp: " + string.Join("\n", lines));
        // No duplicates: every seq of the batch appears exactly once.
        for (var seq = 6; seq <= 16; seq++)
        {
            Assert.Equal(1, lines.Count(l => l.Contains($"seq={seq} ev=WAKE", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task Journal_OldEndMarkerWithoutFirstSeq_IsNotChecked_AndKeepsThePreviousBehaviour()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        // Firmware 0.7.7 ends a batch with last_seq only. The seq gap (no seq=1) cannot be detected without first_seq,
        // so the previous behaviour is kept: whatever arrived is logged and acknowledged by last_seq — no regression
        // for the old firmware and no invented incompleteness warning.
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=2|t=1000|ev=WAKE");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=3|t=2000|ev=HID|key=SPACE");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|last_seq=3");

        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=3"), 4000),
            string.Join("\n", h.Mock.Received));
        Assert.True(
            await h.WaitUntilAsync(() =>
                h.DongleLog.Lines.Count(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)) == 2
                && h.Log.Contains("JOURNAL rx count=2 last_seq=3")), h.DongleLog.All + "\n" + h.Log.All);
        Assert.DoesNotContain("JOURNAL incomplete", h.Log.All);
        var lines = h.DongleLog.Lines.Where(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)).ToList();
        Assert.Contains("seq=2 ev=WAKE", lines[0]);
        Assert.Contains("seq=3 ev=HID key=SPACE", lines[1]);
    }

    [Fact]
    public async Task Journal_DuplicateSeq_MakesTheBatchIncomplete_AndAnOutOfOrderCompleteBatchIsAccepted()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.SendBootNoiseOnConnect = false);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        // first=6, last=8 promises three events (6, 7, 8), but the batch has 6, 7, 7: 3 events, yet a duplicate and a
        // gap. Coverage — not only the count — is checked, so the batch is incomplete: no lines, no ACK.
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=6|t=100000|ev=WAKE|reason=cmd");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=7|t=105000|ev=WAKE|reason=cmd");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=7|t=106000|ev=WAKE|reason=cmd");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|first_seq=6|last_seq=8");

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("JOURNAL incomplete first=6 last=8 got=3")), h.Log.All);
        await Task.Delay(300);
        Assert.DoesNotContain(h.DongleLog.Lines, l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        Assert.DoesNotContain("@A|JOURNAL|ACK", string.Join("\n", h.Mock.Received));

        // A complete batch that arrives out of order covers every seq 6..8 exactly once: accepted, logged in wire order
        // (no reordering invented) and acknowledged.
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=8|t=108000|ev=HID|sent=1|mounted=1|key=SPACE");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=6|t=100000|ev=ALICE_CMD|cmd=ON");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=7|t=105000|ev=WOL|sent=12|failed=0|retry=0");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|first_seq=6|last_seq=8");

        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=8"), 4000),
            string.Join("\n", h.Mock.Received));
        Assert.True(
            await h.WaitUntilAsync(() =>
                h.DongleLog.Lines.Count(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)) == 3
                && h.Log.Contains("JOURNAL rx count=3 last_seq=8")), h.DongleLog.All + "\n" + h.Log.All);
        var lines = h.DongleLog.Lines.Where(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)).ToList();
        Assert.Contains("seq=8 ev=HID sent=1 mounted=1 key=SPACE", lines[0]);
        Assert.Contains("seq=6 ev=ALICE_CMD cmd=ON", lines[1]);
        Assert.Contains("seq=7 ev=WOL sent=12 failed=0 retry=0", lines[2]);
    }

    [Fact]
    public async Task Journal_IncompleteBatchInTheHandshake_IsDroppedWithoutAck_ThenTheFullBatchAfterAcceptIsAcked()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m =>
        {
            m.SendBootNoiseOnConnect = false;
            m.JournalOnHello = new[]
            {
                "I (100000) alicepc: HEAP_FREE_NOW 1 reset=POWERON raw=1",
                "@A|JOURNAL|seq=7|t=105000|ev=WOL|sent=12|failed=0|retry=0",
                "@A|JOURNAL|seq=8|t=106000|ev=HID|sent=1|mounted=1|key=SPACE",
                "@A|JOURNAL|end=1|first_seq=6|last_seq=8",
            };
        });
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("JOURNAL incomplete first=6 last=8 got=2")), h.Log.All);

        // Incomplete in the handshake window: nothing logged, no pending ACK is left behind, so nothing is sent after
        // the channel is accepted; the dongle keeps the batch and will resend it.
        await Task.Delay(300);
        Assert.DoesNotContain(h.DongleLog.Lines, l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        Assert.DoesNotContain("@A|JOURNAL|ACK", string.Join("\n", h.Mock.Received));
        Assert.DoesNotContain("JOURNAL rx", h.Log.All);

        // The dongle resends the full batch on the open channel: logged with local time and ACKed as usual.
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=6|t=100000|ev=ALICE_CMD|cmd=ON");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=7|t=105000|ev=WOL|sent=12|failed=0|retry=0");
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=8|t=106000|ev=HID|sent=1|mounted=1|key=SPACE");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|first_seq=6|last_seq=8");

        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=8"), 4000),
            string.Join("\n", h.Mock.Received));
        Assert.True(
            await h.WaitUntilAsync(() =>
                h.DongleLog.Lines.Count(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)) == 3
                && h.Log.Contains("JOURNAL rx count=3 last_seq=8")), h.DongleLog.All + "\n" + h.Log.All);
        var lines = h.DongleLog.Lines.Where(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)).ToList();
        Assert.Contains("seq=6 ev=ALICE_CMD cmd=ON", lines[0]);
        Assert.Contains("seq=7 ev=WOL sent=12 failed=0 retry=0", lines[1]);
        Assert.Contains("seq=8 ev=HID sent=1 mounted=1 key=SPACE", lines[2]);
        Assert.True(lines.All(l => JournalLocalTime.IsMatch(l)), "every event must have a local-time stamp: " + string.Join("\n", lines));
    }

    [Fact]
    public async Task Journal_FullBatchWithFirstSeqInTheHandshake_IsLoggedAndAckedAfterAccept()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m =>
        {
            m.SendBootNoiseOnConnect = false;
            m.JournalOnHello = new[]
            {
                "I (100000) alicepc: HEAP_FREE_NOW 1 reset=POWERON raw=1",
                "@A|JOURNAL|seq=10|t=100000|ev=ALICE_CMD|cmd=ON",
                "@A|JOURNAL|seq=11|t=101000|ev=WAKE_START|reason=cmd|pending=1",
                "@A|JOURNAL|end=1|first_seq=10|last_seq=11",
            };
        });
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=11"), 4000),
            string.Join("\n", h.Mock.Received));
        Assert.True(
            await h.WaitUntilAsync(() =>
                h.DongleLog.Lines.Count(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)) == 2
                && h.Log.Contains("JOURNAL rx count=2 last_seq=11")), h.DongleLog.All + "\n" + h.Log.All);
        Assert.DoesNotContain("JOURNAL incomplete", h.Log.All);
        var lines = h.DongleLog.Lines.Where(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)).ToList();
        Assert.Contains("seq=10 ev=ALICE_CMD cmd=ON", lines[0]);
        Assert.Contains("seq=11 ev=WAKE_START reason=cmd pending=1", lines[1]);
        Assert.True(lines.All(l => JournalLocalTime.IsMatch(l)), "every event must have a local-time stamp: " + string.Join("\n", lines));
    }

    private sealed class StrictFailingLogger : ILogger, ITryLogger
    {
        public int TryInfoCalls { get; private set; }
        public int InfoCalls { get; private set; }

        public void Debug(string message)
        {
        }

        public void Info(string message)
        {
            InfoCalls++;
            throw new IOException("the legacy Info must not be used for a strict logger (test)");
        }

        public void Warn(string message)
        {
        }

        public void Error(string message)
        {
        }

        public bool TryInfo(string message)
        {
            TryInfoCalls++;
            return false;
        }
    }

    private sealed class ThrowingDongleLogger : ILogger
    {
        public int InfoCalls { get; private set; }

        public void Debug(string message)
        {
        }

        public void Info(string message)
        {
            InfoCalls++;
            throw new IOException("dongle.log is not writable (test)");
        }

        public void Warn(string message)
        {
        }

        public void Error(string message)
        {
        }
    }
}
