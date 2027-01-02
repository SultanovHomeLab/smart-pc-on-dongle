using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.15: after a resume from sleep/hibernate the agent process keeps its channel and used to send only
/// STATE|ON. Firmware 0.7.7 drops the USB journal capability when the USB link is unmounted during sleep
/// (journalPollUsb) and the dongle without the capability does not serve the journal, so the events of the sleep
/// stayed in its RAM until the next HELLO. NotifySystemResume now re-sends HELLO (agent=&lt;ver&gt;|journal=1) after a
/// successful STATE|ON; the dongle re-arms the capability and flushes the journal (AGENT_STATE ON is already recorded).
/// A reconnect (no channel / failed write) sends HELLO in its handshake as before. The journal frames here use the
/// firmware 0.7.8 end marker (end=1|first_seq=…|last_seq=…), which the agent verifies before logging and ACKing.
/// </summary>
public class ResumeJournalTests
{
    private const string Hello = "@A|HELLO|agent=0.7.15|journal=1";
    private const string StateOn = "@A|STATE|ON";

    private static readonly Regex JournalLocalTime = new(
        @"\[JOURNAL\] (\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) seq=", RegexOptions.CultureInvariant);

    private static DateTimeOffset ExtractJournalTime(string dongleLogLine)
    {
        var m = JournalLocalTime.Match(dongleLogLine);
        Assert.True(m.Success, "no [JOURNAL] local time in: " + dongleLogLine);
        return DateTimeOffset.ParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task Resume_WithAnExistingChannel_SendsStateOnThenHelloWithJournalCapability()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.SendBootNoiseOnConnect = false,
            configureOptions: o => o.AgentVersion = "0.7.15");
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        var hellosBefore = h.Mock.Received.Count(l => l == Hello);
        var onsBefore = h.Mock.Received.Count(l => l == StateOn);

        h.Engine.NotifySystemResume();

        // The process kept the channel (no reconnect): STATE ON and then a fresh HELLO with journal=1 on the same wire.
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Count(l => l == Hello) == hellosBefore + 1, 3000),
            string.Join("\n", h.Mock.Received));
        var received = h.Mock.Received.ToList();
        var helloIndex = received.LastIndexOf(Hello);
        Assert.True(helloIndex > 0, "the HELLO must be on the wire");
        Assert.Equal(StateOn, received[helloIndex - 1]); // STATE ON was written immediately before HELLO (one lock)
        Assert.True(received.Count(l => l == StateOn) >= onsBefore + 1, "the resume STATE ON must be on the wire");
        Assert.Contains("STATE_TX ON reason=system_resume", h.Log.All);
        Assert.Contains("HELLO_TX reason=system_resume", h.Log.All);

        // The dongle answers the HELLO with its own HELLO+STATE snapshot; the channel stays up (no reconnect).
        Assert.True(await h.WaitUntilAsync(() => h.Log.Count("RX @A|HELLO|") >= 2, 3000), h.Log.All);
        await Task.Delay(200);
        Assert.True(h.Engine.GetStatus().Connection.Connected);
        Assert.False(h.Log.Contains("DONGLE disconnected"));
    }

    [Fact]
    public async Task Resume_ThenTheJournalFlushedOnTheHello_IsLoggedWithLocalTimeAndAcked()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.SendBootNoiseOnConnect = false,
            configureOptions: o => o.AgentVersion = "0.7.15");
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);

        // A dongle ESP_LOG line gives the boot anchor: an uptime of 100 000 ms (= 100 s) at ~"now".
        await h.Mock.SendLineAsync("I (100000) alicepc: HEAP_FREE_NOW 108620 reset=POWERON raw=1");
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("I (100000) alicepc: HEAP_FREE_NOW")));
        var anchorAt = DateTimeOffset.Now;

        // The real dongle flushes the journal recorded during sleep when it sees the next HELLO with journal=1. Before
        // the resume there is no HELLO, so these frames reach the agent only because NotifySystemResume re-sends it.
        Assert.DoesNotContain(h.DongleLog.Lines, l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        h.Mock.JournalOnHello = new[]
        {
            "@A|JOURNAL|seq=6|t=100000|ev=ALICE_CMD|cmd=ON",
            "@A|JOURNAL|seq=7|t=105000|ev=WOL|sent=12|failed=0|retry=0",
            "@A|JOURNAL|end=1|first_seq=6|last_seq=7",
        };

        h.Engine.NotifySystemResume();

        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=7"), 4000),
            string.Join("\n", h.Mock.Received));
        Assert.True(
            await h.WaitUntilAsync(() => h.DongleLog.Contains("seq=7 ev=WOL sent=12 failed=0 retry=0")
                                        && h.Log.Contains("JOURNAL rx count=2 last_seq=7")),
            h.DongleLog.All + "\n" + h.Log.All);

        // On the wire: (resume) STATE ON → HELLO (journal=1) → the dongle's journal → ACK. The dongle records AGENT_STATE
        // ON before it sees the HELLO, so that event is part of the flushed batch.
        var received = h.Mock.Received.ToList();
        var helloIndex = received.LastIndexOf(Hello);
        Assert.True(helloIndex > 0, "the resume HELLO must be on the wire");
        Assert.Equal(StateOn, received[helloIndex - 1]);
        Assert.True(received.IndexOf("@A|JOURNAL|ACK|last_seq=7") > helloIndex, "the ACK must come after the resume HELLO");

        // Two [JOURNAL] lines with the LOCAL event time restored from the dongle uptime and the boot anchor.
        var journalLines = h.DongleLog.Lines.Where(l => l.Contains("[JOURNAL]", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, journalLines.Count);
        Assert.Contains("seq=6 ev=ALICE_CMD cmd=ON", journalLines[0]);
        Assert.Contains("seq=7 ev=WOL sent=12 failed=0 retry=0", journalLines[1]);
        var first = ExtractJournalTime(journalLines[0]);
        var second = ExtractJournalTime(journalLines[1]);
        Assert.True(first >= anchorAt.AddSeconds(-3) && first <= anchorAt.AddSeconds(3),
            $"event t=100000 should be about the anchor moment ({anchorAt:O}), got {first:O}");
        Assert.Equal(TimeSpan.FromSeconds(5), second - first);
        Assert.True(h.Engine.GetStatus().Connection.Connected);
    }

    [Fact]
    public async Task Resume_WithoutAChannel_TheReconnectHandshakeSendsHelloAndFlushesTheJournal()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.SendBootNoiseOnConnect = false,
            configureOptions: o => o.AgentVersion = "0.7.15");
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        var hellosBefore = h.Mock.Received.Count(l => l == Hello);

        // The dongle is away when the PC resumes: the old channel is gone and reconnect attempts fail.
        h.Mock.StopListening();
        h.Mock.CloseConnection();
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Connection.Connected, 3000), h.Log.All);

        // The journal of the sleep (anchor line + event + end) is flushed when the dongle sees the next HELLO
        // with journal=1 — the one the reconnect handshake sends.
        h.Mock.JournalOnHello = new[]
        {
            "I (100000) alicepc: HEAP_FREE_NOW 1 reset=POWERON raw=1",
            "@A|JOURNAL|seq=3|t=100000|ev=ALICE_CMD|cmd=ON",
            "@A|JOURNAL|end=1|first_seq=3|last_seq=3",
        };

        h.Engine.NotifySystemResume();

        // No channel: nothing can be sent now; the agent says so and relies on the reconnect handshake.
        Assert.Contains("SYSTEM resume: dongle not connected; STATE ON will be sent after reconnect", h.Log.All);
        Assert.False(h.Log.Contains("HELLO_TX reason=system_resume"));
        await Task.Delay(250); // a failed reconnect attempt or two while the dongle is away
        Assert.False(h.Engine.GetStatus().Connection.Connected);

        h.Mock.Start();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 6000), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=3"), 4000),
            string.Join("\n", h.Mock.Received));
        Assert.True(
            await h.WaitUntilAsync(() => h.DongleLog.Contains("seq=3 ev=ALICE_CMD cmd=ON")
                                        && h.Log.Contains("JOURNAL rx count=1 last_seq=3")),
            h.DongleLog.All + "\n" + h.Log.All);

        // HELLO with journal=1 went out in the handshake after the resume; the journal arrived on that HELLO.
        var received = h.Mock.Received.ToList();
        Assert.True(received.Count(l => l == Hello) >= hellosBefore + 1, "the reconnect handshake must send HELLO with journal=1");
        var line = h.DongleLog.Lines.Single(l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        Assert.True(JournalLocalTime.IsMatch(line), "the event must have a local-time stamp: " + line);
    }

    [Fact]
    public async Task DoubleResume_SendsHelloAgain_AndTheConnectionAndJournalKeepWorking()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.SendBootNoiseOnConnect = false,
            configureOptions: o => o.AgentVersion = "0.7.15");
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected), h.Log.All);
        var hellosBefore = h.Mock.Received.Count(l => l == Hello);

        // Windows may notify ResumeAutomatic and ResumeSuspend: NotifySystemResume can be called twice in a row.
        h.Engine.NotifySystemResume();
        h.Engine.NotifySystemResume();

        Assert.True(await h.Mock.WaitForAsync(lines => lines.Count(l => l == Hello) >= hellosBefore + 2, 3000),
            string.Join("\n", h.Mock.Received));
        Assert.Equal(2, h.Log.Count("STATE_TX ON reason=system_resume"));
        Assert.Equal(2, h.Log.Count("HELLO_TX reason=system_resume"));

        // Each resume HELLO is written right after its STATE ON; the repeated HELLO is idempotent (the dongle re-arms
        // the capability and skips a batch that is already waiting for our ACK).
        var received = h.Mock.Received.ToList();
        var helloIndexes = Enumerable.Range(0, received.Count).Where(i => received[i] == Hello).ToList();
        Assert.Equal(hellosBefore + 2, helloIndexes.Count);
        foreach (var index in helloIndexes.Skip(1))
        {
            Assert.Equal(StateOn, received[index - 1]);
        }

        await Task.Delay(250);
        Assert.True(h.Engine.GetStatus().Connection.Connected);
        Assert.False(h.Log.Contains("DONGLE disconnected"));

        // The journal path still works after the repeated resume.
        await h.Mock.SendLineAsync("I (300000) alicepc: HEAP_FREE_NOW 2 reset=POWERON raw=1");
        Assert.True(await h.WaitUntilAsync(() => h.DongleLog.Contains("I (300000) alicepc:")));
        await h.Mock.SendLineAsync("@A|JOURNAL|seq=8|t=300000|ev=ALICE_CMD|cmd=ON");
        await h.Mock.SendLineAsync("@A|JOURNAL|end=1|first_seq=8|last_seq=8");
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|JOURNAL|ACK|last_seq=8"), 4000),
            string.Join("\n", h.Mock.Received));
        var line = h.DongleLog.Lines.Single(l => l.Contains("[JOURNAL]", StringComparison.Ordinal));
        Assert.True(JournalLocalTime.IsMatch(line), "the event must have a local-time stamp: " + line);
    }
}
