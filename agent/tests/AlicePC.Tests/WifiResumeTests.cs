using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Connectivity;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.6.0 (B1, agent part): after a system resume the agent must reconnect within a few seconds once the
/// network is ready. The Wi‑Fi provider's discovery cooldown is shortened (no_device → 1 s, busy → 2 s, usb_priority
/// → 1 s instead of 5/8 s) for ~30 s, any cooldown left from before the sleep is dropped, and the engine retries
/// every 1 s instead of 2 s during that window. The cooldown itself no longer overwrites the last real attempt
/// detail ("Wi‑Fi cooldown"), which used to make "DONGLE search: …" alternate and spam the log on every attempt.
/// </summary>
public class WifiResumeTests
{
    private static AgentConfig WifiConfig()
    {
        var cfg = AgentConfig.CreateDefault();
        cfg.Wifi.Enabled = true;
        cfg.Wifi.Host = string.Empty;
        cfg.Wifi.Token = new string('a', 64);
        return cfg;
    }

    /// <summary>A USB provider that never finds a dongle (so FailoverLinkProvider falls through to Wi‑Fi).</summary>
    private sealed class NullUsbProvider : IDongleLinkProvider
    {
        public string? LastAttemptDetail => "no USB dongle";
        public string TransportName => "none";
        public IByteChannel? TryOpen(AgentConfig config, CancellationToken ct) => null;
    }

    /// <summary>Counts TryOpen calls and records NoteResume windows (no dongle is ever opened).</summary>
    private sealed class CountingProvider : IDongleLinkProvider
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public List<TimeSpan> ResumeWindows { get; } = new();
        public string? LastAttemptDetail => "test: no dongle";
        public string TransportName => "none";

        public IByteChannel? TryOpen(AgentConfig config, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return null;
        }

        public void NoteResume(TimeSpan fastWindow)
        {
            lock (ResumeWindows)
            {
                ResumeWindows.Add(fastWindow);
            }
        }
    }

    [Fact]
    public void NoteResume_ShortensTheNoDeviceCooldown_DropsTheOldOne_KeepsTheDetailQuiet_AndForwardsThroughFailover()
    {
        var calls = 0;
        var wifi = new WifiLinkProvider(
            discoveryTimeoutMs: 100,
            discover: (port, timeout, ct) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>());
            });
        var cfg = WifiConfig();

        // 1. First attempt: no dongle on the network → no_device with the normal ~5 s cooldown.
        Assert.Null(wifi.TryOpen(cfg, default));
        Assert.Equal(1, calls);
        var first = wifi.WifiSnapshot;
        Assert.Equal("no_device", first.State);
        Assert.True(first.RetryAfterUtc > DateTime.UtcNow.AddSeconds(3), $"normal no_device cooldown should be ~5 s, got {first.RetryAfterUtc:O}");
        var realDetail = wifi.LastAttemptDetail;
        Assert.NotNull(realDetail);
        Assert.StartsWith("wifi no_device:", realDetail);

        // 2. An immediate retry inside the cooldown does not run discovery and does NOT overwrite the real attempt
        //    detail with "Wi‑Fi cooldown" (the old alternation made the engine log "DONGLE search …" on every attempt).
        Assert.Null(wifi.TryOpen(cfg, default));
        Assert.Equal(1, calls);
        Assert.Equal(realDetail, wifi.LastAttemptDetail);

        // 3. NoteResume drops the cooldown left from before the sleep and shortens the next one to ~1 s.
        wifi.NoteResume(TimeSpan.FromSeconds(30));
        Assert.Null(wifi.TryOpen(cfg, default));
        Assert.Equal(2, calls);
        var fast = wifi.WifiSnapshot;
        Assert.Equal("no_device", fast.State);
        Assert.True(fast.RetryAfterUtc <= DateTime.UtcNow.AddSeconds(2.4), $"resume fast no_device cooldown should be ~1 s, got {fast.RetryAfterUtc:O}");
        Assert.True(fast.RetryAfterUtc > DateTime.UtcNow, "a short (1 s) cooldown must still be set after a failed fast attempt");
        Assert.StartsWith("wifi no_device:", wifi.LastAttemptDetail);

        // 4. FailoverLinkProvider forwards the resume hint to the Wi‑Fi fallback (USB has no discovery cooldown).
        var failover = new FailoverLinkProvider(new NullUsbProvider(), wifi);
        failover.NoteResume(TimeSpan.FromSeconds(30));
        Assert.Null(failover.TryOpen(cfg, default));
        Assert.Equal(3, calls); // the previous cooldown was dropped again → discovery ran immediately
        Assert.Contains("Wi-Fi: wifi no_device", failover.LastAttemptDetail ?? string.Empty);

        // 5. The status snapshot carries the shortened cooldown, so the UI does not show the stale pre-sleep retry time.
        Assert.True(wifi.WifiSnapshot.RetryAfterUtc <= DateTime.UtcNow.AddSeconds(2.4));
    }

    [Fact]
    public async Task Engine_OnSystemResume_RetriesFastDuringTheWindow_ThenReturnsToTheNormalInterval()
    {
        var provider = new CountingProvider();
        await using var h = await EngineHarness.StartAsync(
            configureOptions: o =>
            {
                o.LinkProvider = provider;
                o.ReconnectInterval = TimeSpan.FromSeconds(10); // normal interval (slow; the test must not wait for it)
                o.FastReconnectInterval = TimeSpan.FromMilliseconds(40);
                o.ResumeFastReconnectWindow = TimeSpan.FromMilliseconds(500);
                o.TickInterval = TimeSpan.FromMilliseconds(10);
            },
            withPipe: false,
            startMock: false);
        Assert.True(await h.WaitUntilAsync(() => provider.Calls >= 1, 2000), h.Log.All);

        // Before resume: one immediate attempt, then the normal 10 s interval → no more attempts within 250 ms.
        await Task.Delay(250);
        var before = provider.Calls;
        Assert.Equal(1, before);
        Assert.Empty(provider.ResumeWindows);

        h.Engine.NotifySystemResume();

        // Within the fast window the engine retries every ~40 ms (plus the 40 ms loop delay) and the provider is told.
        Assert.True(await h.WaitUntilAsync(() => provider.Calls - before >= 4, 1500), $"fast retries expected after resume; calls={provider.Calls}\n{h.Log.All}");
        Assert.Single(provider.ResumeWindows);
        Assert.Equal(TimeSpan.FromMilliseconds(500), provider.ResumeWindows[0]);
        Assert.Contains(h.Log.Lines, l => l.Contains("SYSTEM resume", StringComparison.Ordinal));

        // After the window the normal 10 s interval is back: the attempts stop growing.
        await Task.Delay(800);
        var afterWindow = provider.Calls;
        await Task.Delay(450);
        Assert.Equal(afterWindow, provider.Calls);
    }
}
