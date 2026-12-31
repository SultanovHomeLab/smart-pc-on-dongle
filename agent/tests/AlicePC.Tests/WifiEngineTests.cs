using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Connectivity;
using AlicePC.Power;
using AlicePC.Protocol;
using AlicePC.SystemIntegration;
using AlicePC.Update;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.4.0: engine-level Wi‑Fi fallback tests. The USB side is a fake provider returning a channel to a
/// plain mock dongle ("USB session"); the Wi‑Fi side is the real WifiLinkProvider (manual host / injected discovery)
/// talking AUTH to an AUTH-capable mock dongle. No COM ports, no real UDP broadcasts, no real power actions.
/// </summary>
public class WifiEngineTests
{
    private const string TokenA = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string TokenB = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

    private static int FreeTcpPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private sealed class FakeUsbProvider : IDongleLinkProvider
    {
        public Func<CancellationToken, IByteChannel?>? Open { get; set; }
        public string? LastAttemptDetail { get; set; } = "no USB dongle";
        public string TransportName => "usb";
        public int Calls;

        public IByteChannel? TryOpen(AgentConfig config, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Open?.Invoke(ct);
        }
    }

    private sealed class Env : IAsyncDisposable
    {
        public readonly TempDir Dir = new();
        public readonly RecordingLogger Log = new();
        public readonly RecordingLogger DongleLog = new();
        public readonly RecordingPowerActions Power = new();
        public readonly FakeSystemPowerSettings System = new();
        public readonly string PipeName = "AlicePC.WifiTest." + Guid.NewGuid().ToString("N");
        public readonly List<DiscoveredDongle> DiscoverResult = new();
        public readonly List<int> DiscoverCalls = new();
        public readonly FakeUsbProvider Usb = new();
        public MockDongle? UsbMock;
        public MockDongle? WifiMock;
        public AgentEngine? Engine;
        public WifiLinkProvider? Wifi;
        public FailoverLinkProvider? Failover;
        public string Token = TokenA;
        public bool WifiEnabled = true;
        public string WifiHost = string.Empty;
        public int WifiPort = 3232;
        public bool WithPipe;
        public int RecheckWindowMs = 500;
        public int RecheckIntervalMs = 100;
        public string? InitialConfigJson;
        public Action<AgentOptions>? ConfigureOptions;

        public AgentStatus Status => Engine!.GetStatus();

        public async Task<Env> StartAsync()
        {
            if (InitialConfigJson != null)
            {
                File.WriteAllText(Path.Combine(Dir.Path, "config.json"), InitialConfigJson, new UTF8Encoding(false));
            }
            else
            {
                var cfg = AgentConfig.CreateDefault("02A1B2C3D4E5");
                cfg.Version = 3;
                cfg.Wifi = new WifiConfig { Enabled = WifiEnabled, Host = WifiHost, Port = WifiPort, Token = Token };
                new ConfigStore(Dir.Path).Save(cfg);
            }

            if (WifiHost.Length == 0 && WifiMock != null && DiscoverResult.Count == 0)
            {
                DiscoverResult.Add(new DiscoveredDongle("AlicePC-WIFI", "127.0.0.1", WifiMock.Port, "0.4.2", 2, false, true));
            }

            Wifi = new WifiLinkProvider(
                discoveryTimeoutMs: 80,
                connectTimeoutMs: 250,
                authStepTimeoutMs: 700,
                discover: (port, _, _) =>
                {
                    lock (DiscoverCalls)
                    {
                        DiscoverCalls.Add(port);
                    }

                    lock (DiscoverResult)
                    {
                        return Task.FromResult<IReadOnlyList<DiscoveredDongle>>(DiscoverResult.ToList());
                    }
                });
            Failover = new FailoverLinkProvider(Usb, Wifi);
            var options = BuildOptions();
            ConfigureOptions?.Invoke(options);
            Engine = new AgentEngine(options);
            await Engine.StartAsync().ConfigureAwait(false);
            return this;
        }

        private AgentOptions BuildOptions() => new()
        {
            DataDirectory = Dir.Path,
            AgentVersion = "0.4.0-test",
            PipeName = PipeName,
            EnablePipe = WithPipe,
            TransportName = "auto",
            DevMode = true,
            LinkProvider = Failover,
            PowerActions = Power,
            HeartbeatInterval = TimeSpan.FromMilliseconds(150),
            ReconnectInterval = TimeSpan.FromMilliseconds(120),
            HandshakeTimeout = TimeSpan.FromMilliseconds(2500),
            WatchdogGetAfter = TimeSpan.FromMilliseconds(600),
            WatchdogDeadAfter = TimeSpan.FromMilliseconds(1600),
            GetMinInterval = TimeSpan.FromMilliseconds(300),
            TickInterval = TimeSpan.FromMilliseconds(10),
            ActionStateOffSettle = TimeSpan.FromMilliseconds(10),
            ConfigRetryDelay = TimeSpan.FromMilliseconds(400),
            TestWolTimeout = TimeSpan.FromMilliseconds(900),
            ActionWatchdogHibernate = TimeSpan.FromMilliseconds(3000),
            ActionWatchdogSleep = TimeSpan.FromMilliseconds(3000),
            ActionWatchdogShutdown = TimeSpan.FromMilliseconds(3000),
            ActionDelayOverride = TimeSpan.Zero,
            LinkStaleAfter = TimeSpan.FromSeconds(3),
            WifiNetRecheckWindow = TimeSpan.FromMilliseconds(RecheckWindowMs),
            WifiNetRecheckInterval = TimeSpan.FromMilliseconds(RecheckIntervalMs),
            WifiRebindTimeout = TimeSpan.FromMilliseconds(1200),
            SystemSettings = System,
            Logger = Log,
            DongleLogger = DongleLog,
            DetectMac = () => "02A1B2C3D4E5",
            DetectAdapters = () => new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") },
            DiscoverWifi = (_, _, _) =>
            {
                lock (DiscoverResult)
                {
                    return Task.FromResult<IReadOnlyList<DiscoveredDongle>>(DiscoverResult.ToList());
                }
            },
        };

        public PipeClient CreatePipeClient() => new(PipeName, connectTimeoutMs: 3000, ioTimeoutMs: 8000, verifyServerProcess: false);

        public async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return true;
                }

                await Task.Delay(15).ConfigureAwait(false);
            }

            return condition();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Engine != null)
                {
                    await Engine.StopAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                // ignore
            }

            if (UsbMock != null)
            {
                await UsbMock.DisposeAsync().ConfigureAwait(false);
            }

            if (WifiMock != null)
            {
                await WifiMock.DisposeAsync().ConfigureAwait(false);
            }

            Dir.Dispose();
        }
    }

    private static MockDongle NewUsbMock(bool? net = true, bool allowProvision = true)
    {
        var mock = new MockDongle
        {
            FirmwareVersion = "0.4.2",
            Ota = true,
            Net = net,
            AllowProvision = allowProvision,
            HidAvailable = true,
            Pc = false,
        };
        mock.Start();
        return mock;
    }

    private static MockDongle NewWifiMock(string token = TokenA, bool net = true, bool hidAvailable = false, string fw = "0.4.2", bool otaOverWifi = false)
    {
        var mock = new MockDongle
        {
            FirmwareVersion = fw,
            Ota = true,
            OtaOverWifi = otaOverWifi,
            WifiToken = token,
            Net = net,
            AllowProvision = false,
            HidAvailable = hidAvailable,
            Pc = false,
            UsbMounted = false,
        };
        mock.Start();
        return mock;
    }

    /// <summary>Env wired to a USB mock (channel opens to it) and, optionally, a Wi‑Fi mock (manual host).</summary>
    private static Env UsbEnv(MockDongle usbMock, MockDongle? wifiMock = null, bool withPipe = false)
    {
        var env = new Env
        {
            UsbMock = usbMock,
            WifiMock = wifiMock,
            WithPipe = withPipe,
            WifiHost = "127.0.0.1",
            WifiPort = wifiMock?.Port ?? FreeTcpPort(),
        };
        env.Usb.Open = ct => TcpChannel.TryOpen("127.0.0.1", usbMock.Port, 300, ct);
        return env;
    }

    /// <summary>Env with no USB: the Wi‑Fi mock is reached through the manual host (127.0.0.1:port) + AUTH.</summary>
    private static Env WifiEnv(MockDongle wifiMock, bool withPipe = false)
    {
        return new Env
        {
            WifiMock = wifiMock,
            WithPipe = withPipe,
            WifiHost = "127.0.0.1",
            WifiPort = wifiMock.Port,
        };
    }

    private static bool LogHasNoToken(Env env, string token) =>
        !env.Log.All.Contains(token, StringComparison.Ordinal) && !env.DongleLog.All.Contains(token, StringComparison.Ordinal);

    // ------------------------------------------------------------------ USB: token provisioning

    [Fact]
    public async Task Usb_Net1_ProvisionsTokenOnce_StatusAndLogsRedacted()
    {
        await using var usbMock = NewUsbMock(net: true);
        await using var env = UsbEnv(usbMock);
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA, 4000), "PROVISION should deliver the agent token over USB");
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionCount >= 1 && env.Status.Connection.Connected, 2000));

        var status = env.Status;
        Assert.True(status.Connection.Connected);
        Assert.Equal("usb", status.Connection.Transport);
        Assert.Equal("usb_priority", status.Wifi.State);
        Assert.True(status.Wifi.Enabled);
        Assert.True(status.Wifi.TokenConfigured);
        Assert.Equal("manual", status.Wifi.Mode);
        Assert.True(status.Dongle!.NetAvailable);
        Assert.Equal(1, status.Dongle.NetVersion);
        Assert.Contains("@A|PROVISION|TOKEN=" + TokenA, usbMock.Received);

        // Exactly one PROVISION per USB connection (idempotent on the dongle, not re-sent in a loop).
        await Task.Delay(500);
        Assert.Equal(1, usbMock.ProvisionCount);
        Assert.True(usbMock.ConnectionCount >= 1);

        // Security: the token value never appears in logs; the TX line is redacted.
        Assert.Contains("TX @A|PROVISION|TOKEN=***", env.Log.All);
        Assert.Contains("WIFI_PROVISION requested", env.Log.All);
        Assert.Contains("WIFI_PROVISION ok", env.Log.All);
        Assert.True(LogHasNoToken(env, TokenA), "the token value must never be logged");
        Assert.DoesNotContain("TOKEN=" + TokenA, env.Log.All);
    }

    [Fact]
    public async Task Usb_OldDongleWithoutNet_NoProvision_NoWifiSpam()
    {
        await using var usbMock = NewUsbMock(net: null);
        await using var env = UsbEnv(usbMock);
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 3000));
        await Task.Delay(900);

        Assert.Equal(0, usbMock.ProvisionCount);
        Assert.Null(env.Status.Dongle!.NetAvailable);
        Assert.Equal("usb_priority", env.Status.Wifi.State);
        Assert.DoesNotContain("WIFI_PROVISION", env.Log.All);
        Assert.DoesNotContain("WIFI_NET", env.Log.All);
        Assert.DoesNotContain("PROVISION", env.Log.All);
        Assert.Null(env.Status.LastError);
        Assert.Empty(env.DiscoverCalls); // Wi‑Fi is not even tried while USB works
        Assert.True(env.Usb.Calls >= 1);
        Assert.Equal("usb", env.Status.Connection.Transport);
    }

    [Fact]
    public async Task Usb_Net0_TransientAtBoot_RechecksHelloGet_ThenProvisions()
    {
        await using var usbMock = NewUsbMock(net: false);
        var gets = 0;
        usbMock.OnCommand = line =>
        {
            if (line.StartsWith("@A|GET", StringComparison.Ordinal) && Interlocked.Increment(ref gets) >= 2)
            {
                usbMock.Net = true; // sockets become ready later (N17)
            }
        };
        await using var env = UsbEnv(usbMock);
        env.RecheckWindowMs = 900;
        env.RecheckIntervalMs = 80;
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA, 5000), "after net=0 → net=1 the engine must PROVISION over USB");
        Assert.True(gets >= 2, $"expected at least 2 GET/HELLO re-checks, got {gets}");
        Assert.Contains("WIFI_NET net=0", env.Log.All);
        Assert.Equal(1, usbMock.ProvisionCount);
        Assert.True(await env.WaitUntilAsync(() => env.Status.Dongle?.NetAvailable == true, 1500));
        Assert.Equal("usb_priority", env.Status.Wifi.State);
        Assert.True(LogHasNoToken(env, TokenA));
    }

    [Fact]
    public async Task Usb_Net0_Persistent_WarnsOnce_NoProvision_UsbStillWorks()
    {
        await using var usbMock = NewUsbMock(net: false);
        var gets = 0;
        usbMock.OnCommand = line =>
        {
            if (line.StartsWith("@A|GET", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref gets);
            }
        };
        await using var env = UsbEnv(usbMock);
        env.RecheckWindowMs = 300;
        env.RecheckIntervalMs = 70;
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 3000));
        Assert.True(await env.WaitUntilAsync(() => env.Log.Count("WIFI_NET unavailable") >= 1, 2500), "a persistent net=0 must be reported once");
        await Task.Delay(500);

        Assert.Equal(0, usbMock.ProvisionCount);
        Assert.True(gets >= 2, $"expected re-check GETs, got {gets}");
        Assert.Equal(1, env.Log.Count("WIFI_NET unavailable"));
        Assert.False(env.Status.Dongle!.NetAvailable);
        Assert.Equal("usb_priority", env.Status.Wifi.State);
        // USB control still works while net=0.
        Assert.Contains("@A|STATE|ON", usbMock.Received);
        Assert.Equal("usb", env.Status.Connection.Transport);
        Assert.True(LogHasNoToken(env, TokenA));
    }

    [Fact]
    public async Task Usb_ProvisionError_IsNonFatal_AndRetriedOnNextUsbConnection()
    {
        await using var usbMock = NewUsbMock(net: true);
        usbMock.ProvisionFailReason = "nvs";
        await using var env = UsbEnv(usbMock);
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 3000));
        Assert.True(await env.WaitUntilAsync(() => env.Log.Contains("WIFI_PROVISION error") && env.Log.Contains("reason=nvs"), 2500), "the PROVISION error should be logged");
        // Handshake/STATE/CONFIG are not blocked by a PROVISION failure.
        Assert.Contains("@A|STATE|ON", usbMock.Received);
        Assert.True(env.Status.Connection.Connected);
        Assert.Equal(1, usbMock.ProvisionCount);

        // Next USB connection: PROVISION is attempted again.
        usbMock.ProvisionFailReason = null;
        usbMock.CloseConnection();
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA, 4000), "PROVISION must be retried on the next USB connection");
        Assert.True(usbMock.ProvisionCount >= 2);
    }

    // ------------------------------------------------------------------ Wi‑Fi fallback

    [Fact]
    public async Task Failover_NoUsb_ConnectsOverWifi_TransportAndStatus()
    {
        await using var wifiMock = NewWifiMock();
        await using var env = WifiEnv(wifiMock);
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000), "engine should connect over Wi-Fi when USB is absent");
        var status = env.Status;
        Assert.Equal("wifi", status.Connection.Transport);
        Assert.Equal($"127.0.0.1:{wifiMock.Port}", status.Connection.Port);
        Assert.True(status.Dongle!.NetAvailable);
        Assert.Equal("connected", status.Wifi.State);
        Assert.Equal($"127.0.0.1:{wifiMock.Port}", status.Wifi.Address);
        Assert.True(status.Wifi.TokenConfigured);
        Assert.Equal("manual", status.Wifi.Mode);
        Assert.True(wifiMock.AuthOkCount >= 1);
        Assert.True(wifiMock.ConnectionCount >= 1);
        Assert.Equal(0, wifiMock.ProvisionCount); // PROVISION is USB-only; never sent over TCP
        Assert.True(env.Usb.Calls >= 1);           // USB was tried first
        Assert.Contains("transport=wifi", env.Log.All);
        Assert.True(LogHasNoToken(env, TokenA));
        // STATE ON is sent over the Wi-Fi link (the PC is on).
        Assert.True(await env.WaitUntilAsync(() => wifiMock.Received.Any(l => l.StartsWith("@A|STATE|ON", StringComparison.Ordinal)), 2000));
        Assert.True(LogHasNoToken(env, TokenA));
    }

    [Fact]
    public async Task Failover_AutoDiscovery_FindsDongle_ThenAuthAndStateOn()
    {
        // "Dongle on charger" scenario: no USB; the agent starts and finds the dongle by UDP discovery (injected
        // responder returns the mock endpoint), authenticates and reports STATE ON.
        await using var wifiMock = NewWifiMock();
        wifiMock.Pc = true; // the dongle woke the PC; the PC is on by the time the agent starts
        await using var env = new Env { WifiMock = wifiMock, WithPipe = false };
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000));
        Assert.Equal("wifi", env.Status.Connection.Transport);
        Assert.Equal("connected", env.Status.Wifi.State);
        Assert.Equal("auto", env.Status.Wifi.Mode);
        Assert.NotEmpty(env.DiscoverCalls);
        Assert.All(env.DiscoverCalls, p => Assert.Equal(3232, p));
        Assert.True(wifiMock.AuthOkCount >= 1);
        Assert.True(await env.WaitUntilAsync(() => wifiMock.Received.Any(l => l.StartsWith("@A|STATE|ON", StringComparison.Ordinal)), 2000), "agent must report STATE ON after reconnecting over Wi-Fi");
        Assert.True(env.Status.Agent.PcOn);
        Assert.True(env.Status.Pc!.Pc);
        Assert.DoesNotContain("PROVISION", env.Log.All);
    }

    [Fact]
    public async Task WifiOnly_TestWol_ReportsWolWithoutHid()
    {
        await using var wifiMock = NewWifiMock(hidAvailable: false);
        await using var env = WifiEnv(wifiMock, withPipe: true);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000));

        var client = env.CreatePipeClient();
        var response = await client.TestWolAsync();

        Assert.NotNull(response);
        Assert.True(response!.Ok, $"TEST WOL should succeed over Wi-Fi: {response.Error}");
        Assert.NotNull(response.Test);
        Assert.True(response.Test!.WolSent);
        Assert.False(response.Test.HidSent);
        Assert.Equal(false, response.Test.HidMounted);
        Assert.Equal("test", response.Test.Detail);
        Assert.Contains("@A|TEST|WOL", wifiMock.Received);
        // The agent never tries to use HID over Wi‑Fi (no HID test / no hid=1 frames are ever sent by the agent).
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|TEST|HID", StringComparison.OrdinalIgnoreCase) || l.Contains("|hid=1", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("wifi", env.Status.Connection.Transport);
    }

    [Fact]
    public async Task WifiOnly_SelectMode_WorksOverWifi_NoPowerAction()
    {
        // v0.5.0: @A|SELECT works over the Wi‑Fi link too (the dongle on charger, no USB). The selection
        // is confirmed by SELECT|ok and moves the selected mode; pc stays on and no power action is started.
        await using var wifiMock = NewWifiMock();
        wifiMock.Pc = true;
        wifiMock.Selected = 4;
        await using var env = WifiEnv(wifiMock, withPipe: true);
        env.ConfigureOptions = o =>
        {
            o.DevMode = false;
            o.SelectTimeout = TimeSpan.FromMilliseconds(500);
        };
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000));
        Assert.Equal("wifi", env.Status.Connection.Transport);

        var client = env.CreatePipeClient();
        var response = await client.SelectModeAsync(5);

        Assert.NotNull(response);
        Assert.True(response!.Ok, $"SELECT over Wi‑Fi should succeed: {response.Error} {response.Detail}");
        Assert.Contains("@A|SELECT|sel=5", wifiMock.Received);
        Assert.True(await env.WaitUntilAsync(() => env.Status.Pc?.Selected == 5, 3000), "SELECT|ok/STATE sel=5 must update the selected mode");
        Assert.Equal(5, wifiMock.Selected);
        Assert.True(env.Status.Pc!.Pc);
        Assert.True(env.Status.Agent.PcOn);
        Assert.Empty(env.Power.Actions);
        Assert.Null(env.Status.Agent.ScheduledAction);
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|STATE|OFF", StringComparison.Ordinal));

        // Firmware-side failure over Wi‑Fi: ERR|cmd=SELECT|reason=not_ready → select_failed, selection unchanged.
        wifiMock.RejectSelectReason = "not_ready";
        var rejected = await client.SelectModeAsync(6);
        Assert.NotNull(rejected);
        Assert.False(rejected!.Ok);
        Assert.Equal("select_failed", rejected.Error);
        Assert.Equal("not_ready", rejected.Detail);
        Assert.Equal(5, env.Status.Pc!.Selected);
        Assert.Equal(5, wifiMock.Selected);
        Assert.Empty(env.Power.Actions);
    }

    [Fact]
    public async Task WifiOnly_WakeEventWithoutHid_IsAcceptedAndRecorded()
    {
        await using var wifiMock = NewWifiMock(hidAvailable: false);
        await using var env = WifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000));

        // Wi‑Fi-only TEST|HID on the dongle: EV|WAKE|wol=0|hid=0|hid_mounted=0|reason=test (the agent must accept it
        // as-is: no HID, no waiting for HID, no hid=1 attempt).
        await wifiMock.SendWakeAsync(wol: false, hid: false, hidMounted: false, reason: "test");
        await wifiMock.SendStateAsync();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Agent.LastWake != null, 3000), "the WAKE event must be recorded");
        var wake = env.Status.Agent.LastWake!;
        Assert.False(wake.WolSent);
        Assert.False(wake.HidSent);
        Assert.Equal(false, wake.HidMounted);
        Assert.Equal("test", wake.Reason);
        Assert.True(env.Status.Connection.Connected);
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|TEST|HID", StringComparison.OrdinalIgnoreCase) || l.Contains("|hid=1", StringComparison.OrdinalIgnoreCase));
        Assert.True(LogHasNoToken(env, TokenA));
    }

    [Fact]
    public async Task WifiOnly_MainOff_StartsSelectedAction_ThenWakeAndResumeRestoreOn()
    {
        // Review 0.4.0 N2: EV|MAIN_OFF over the Wi-Fi transport goes through the same transport-agnostic branch as
        // USB: the selected mode's action starts (ep4 -> hibernate), STATE OFF is sent over TCP, an EV|WAKE without
        // HID is recorded as-is, and a system resume restores STATE ON over the same Wi-Fi link.
        await using var wifiMock = NewWifiMock(hidAvailable: false);
        await using var env = WifiEnv(wifiMock);
        env.ConfigureOptions = o => o.ActionDelayOverride = TimeSpan.Zero;
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000));

        // "Turn off" in Yandex over Wi-Fi: the dongle reports EV|MAIN_OFF|sel=4 + STATE(pc=0).
        await wifiMock.SendMainOffAsync(4);

        Assert.True(await env.WaitUntilAsync(() => env.Power.Actions.Count == 1 && env.Power.Actions[0] == "hibernate", 4000), env.Log.All);
        Assert.True(await env.WaitUntilAsync(() => env.Log.Contains("ACTION hibernate initiated ok"), 4000), env.Log.All);
        Assert.True(await env.WaitUntilAsync(() => wifiMock.Received.Contains("@A|STATE|OFF"), 2000), "STATE OFF must be sent over the Wi-Fi link");
        Assert.Contains("EVENT MAIN_OFF sel=4 action=hibernate", env.Log.All);
        Assert.Contains("STATE_TX OFF reason=power_action:hibernate", env.Log.All);
        Assert.True(await env.WaitUntilAsync(() => env.Status.Agent.PendingAction == "hibernate", 3000), env.Log.All);
        Assert.False(env.Status.Agent.PcOn);
        Assert.Equal("wifi", env.Status.Connection.Transport);
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|TEST|HID", StringComparison.OrdinalIgnoreCase) || l.Contains("|hid=1", StringComparison.OrdinalIgnoreCase));

        // The dongle reports the wake (Wi-Fi only: WOL sent, HID not mounted) and pc=1.
        wifiMock.Pc = true;
        await wifiMock.SendWakeAsync(wol: true, hid: false, hidMounted: false, reason: "cmd");
        await wifiMock.SendStateAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Agent.LastWake != null, 3000));
        var wake = env.Status.Agent.LastWake!;
        Assert.True(wake.WolSent);
        Assert.False(wake.HidSent);
        Assert.Equal(false, wake.HidMounted);
        Assert.Equal("cmd", wake.Reason);

        // The OS resume restores STATE ON over the same Wi-Fi link; heartbeats continue.
        env.Engine!.NotifySystemResume();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Agent.PcOn, 3000));
        Assert.True(await env.WaitUntilAsync(() => wifiMock.Received.Count(l => l == "@A|STATE|ON") >= 2, 3000), "STATE ON after resume must be sent over Wi-Fi");
        Assert.True(await env.WaitUntilAsync(() => wifiMock.Received.Count(l => l == "@A|STATE|ON") >= 3, 3000), "heartbeats over Wi-Fi must resume after resume");
        Assert.Equal("wifi", env.Status.Connection.Transport);
        Assert.True(LogHasNoToken(env, TokenA));
    }

    [Fact]
    public async Task Wifi_TcpHeartbeat_SendsStateOnPeriodically()
    {
        await using var wifiMock = NewWifiMock();
        await using var env = WifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000));

        // Heartbeat interval in tests is 150 ms; within ~700 ms at least 4 STATE ON frames (connect + heartbeats).
        Assert.True(await env.WaitUntilAsync(() => wifiMock.Received.Count(l => l.StartsWith("@A|STATE|ON", StringComparison.Ordinal)) >= 4, 3000), "TCP link must keep the 5 s-style STATE ON heartbeat");
        Assert.True(env.Status.Connection.LastRxUtc != null);
    }

    [Fact]
    public async Task Wifi_LinkStale_NoRx_ReconnectsOverTcp()
    {
        await using var wifiMock = NewWifiMock();
        await using var env = WifiEnv(wifiMock);
        env.ConfigureOptions = o => o.LinkStaleAfter = TimeSpan.FromMilliseconds(450);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000));

        // The mock now goes silent (no replies to GET/HELLO; heartbeats do not change its state) → stale → reconnect.
        wifiMock.RespondToGet = false;
        Assert.True(await env.WaitUntilAsync(() => wifiMock.ConnectionCount >= 2, 5000), "a silent TCP link must be closed and reconnected (link-stale)");
        Assert.Contains("DONGLE stale", env.Log.All);
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 3000));
        Assert.True(wifiMock.AuthOkCount >= 2);
    }

    // ------------------------------------------------------------------ one active transport / switching

    [Fact]
    public async Task BothAvailable_UsbWins_WifiNeverContacted()
    {
        await using var usbMock = NewUsbMock();
        await using var wifiMock = NewWifiMock();
        await using var env = UsbEnv(usbMock, wifiMock);
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 3000));
        Assert.Equal("usb", env.Status.Connection.Transport);
        await Task.Delay(500);
        Assert.Equal(0, wifiMock.AuthConnectCount);
        Assert.Equal(0, wifiMock.ConnectionCount);
        Assert.Empty(env.DiscoverCalls);
        Assert.Equal(1, env.Status.Connection.Connected ? 1 : 0); // one active link
        Assert.Equal("usb", env.Status.Connection.Transport);
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA, 3000));
    }

    [Fact]
    public async Task UsbDisappears_FallsBackToWifi()
    {
        await using var usbMock = NewUsbMock();
        await using var wifiMock = NewWifiMock();
        await using var env = UsbEnv(usbMock, wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "usb", 3000));

        // Unplug USB: the USB provider now finds nothing, the open USB channel goes away.
        env.Usb.Open = _ => null;
        usbMock.CloseConnection();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 5000), "when USB disappears the engine must reconnect over Wi-Fi");
        Assert.True(wifiMock.AuthOkCount >= 1);
        Assert.True(wifiMock.ConnectionCount >= 1);
        Assert.Equal($"127.0.0.1:{wifiMock.Port}", env.Status.Connection.Port);
        Assert.Equal("connected", env.Status.Wifi.State);
    }

    [Fact]
    public async Task UsbAppears_DongleClosesTcp_ReconnectsUsb_AndWifiIsNotReused()
    {
        await using var usbMock = NewUsbMock();
        await using var wifiMock = NewWifiMock();
        await using var env = WifiEnv(wifiMock);
        env.UsbMock = usbMock;
        env.WifiHost = "127.0.0.1";
        env.WifiPort = wifiMock.Port;
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000));

        // USB appears: the firmware closes the active TCP link (usb_priority) ≤250 ms; the engine reconnects and
        // FailoverLinkProvider picks USB first, so Wi‑Fi stays unused while USB is mounted.
        env.Usb.Open = ct => TcpChannel.TryOpen("127.0.0.1", usbMock.Port, 300, ct);
        var wifiConnectionsBefore = wifiMock.ConnectionCount;
        wifiMock.CloseConnection();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "usb", 5000), "USB must take over after the Wi-Fi link drops");
        Assert.Equal("usb_priority", env.Status.Wifi.State);
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA, 3000), "the USB session must provision the token");
        await Task.Delay(500);
        Assert.Equal(wifiConnectionsBefore, wifiMock.ConnectionCount); // Wi-Fi was not brought back up while USB is active
        Assert.Equal("usb", env.Status.Connection.Transport);
    }

    [Fact]
    public async Task WifiDrops_InWifiOnlyMode_ReconnectsOverWifi()
    {
        await using var wifiMock = NewWifiMock();
        await using var env = WifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000));

        wifiMock.CloseConnection();

        Assert.True(await env.WaitUntilAsync(() => wifiMock.ConnectionCount >= 2, 5000), "a dropped Wi-Fi link must reconnect (discovery/manual + AUTH)");
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 3000));
        Assert.True(wifiMock.AuthOkCount >= 2);
    }

    [Fact]
    public async Task WifiDisabled_OnlyUsb_NoWifiAttempts_StateDisabled()
    {
        await using var wifiMock = NewWifiMock();
        await using var env = new Env { WifiMock = wifiMock, WifiEnabled = false };
        await env.StartAsync();

        await Task.Delay(700);
        Assert.False(env.Status.Connection.Connected);
        Assert.Equal("disabled", env.Status.Wifi.State);
        Assert.False(env.Status.Wifi.Enabled);
        Assert.Equal(0, wifiMock.AuthConnectCount);
        Assert.Equal(0, wifiMock.ConnectionCount);
        Assert.Empty(env.DiscoverCalls);
        Assert.True(env.Usb.Calls >= 2);
    }

    [Fact]
    public async Task WifiWrongToken_AuthFailed_NoProofSent_CooldownNoAuthStorm()
    {
        await using var wifiMock = NewWifiMock(token: TokenB);
        await using var env = WifiEnv(wifiMock);
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => env.Status.Wifi.State == "auth_failed", 4000), "a wrong token must surface as auth_failed");
        Assert.False(env.Status.Connection.Connected);
        Assert.Null(env.Status.Connection.Transport);
        Assert.NotNull(env.Status.Wifi.RetryAfterUtc);
        Assert.Equal(1, wifiMock.AuthConnectCount);
        Assert.Equal(0, wifiMock.ProofReceivedCount); // no proof is ever sent to a dongle that failed server_proof
        Assert.Equal(0, wifiMock.AuthFailCount);       // the dongle does not count a failed AUTH → no 5/60 s block
        Assert.Equal(0, wifiMock.AuthOkCount);
        Assert.True(LogHasNoToken(env, TokenA));

        await Task.Delay(600);
        Assert.Equal(1, wifiMock.AuthConnectCount); // 15 s cooldown: retries do not hammer the dongle
        Assert.Contains("auth_failed", env.Log.All);
    }

    [Fact]
    public async Task NoLink_BothUnavailable_ReportsNoDeviceState_WithHintsData()
    {
        await using var env = new Env { WifiHost = "127.0.0.1", WifiPort = FreeTcpPort(), WifiEnabled = true };
        await env.StartAsync();

        Assert.True(await env.WaitUntilAsync(() => env.Log.Contains("DONGLE search:"), 3000));
        await Task.Delay(300);
        Assert.False(env.Status.Connection.Connected);
        Assert.Null(env.Status.Connection.Transport);
        Assert.Equal("no_device", env.Status.Wifi.State);
        Assert.True(env.Status.Wifi.TokenConfigured);
        Assert.False(string.IsNullOrEmpty(env.Status.Connection.LastError));
        Assert.Contains("Wi-Fi", env.Status.Connection.LastError!, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ OTA gate, rebind, scan, redaction

    // ------------------------------------------------------------------ v0.7.0: OTA over Wi‑Fi (AUTH-TCP)

    /// <summary>Wi‑Fi OTA env: the in-process AUTH mock as firmware 0.7.0 (OTA over TCP accepted), pipe enabled, short
    /// OTA timeouts, a slow NORMAL reconnect interval (1.5 s) and a fast 40 ms retry in the post-OK window (the
    /// production values are 2 s / 1 s / 30 s / 35 s; the test keeps them proportional).</summary>
    private static Env OtaWifiEnv(MockDongle wifiMock, Action<AgentOptions>? configure = null)
    {
        var env = WifiEnv(wifiMock, withPipe: true);
        env.ConfigureOptions = o =>
        {
            o.TickInterval = TimeSpan.Zero; // zero keeps the transfer loop fast (Task.Delay(1) is ~15 ms on Windows)
            o.OtaBeginTimeout = TimeSpan.FromMilliseconds(700);
            o.OtaAckTimeout = TimeSpan.FromMilliseconds(300);
            o.OtaMaxRetries = 2;
            o.OtaEndTimeout = TimeSpan.FromMilliseconds(1000);
            o.OtaReconnectTimeout = TimeSpan.FromSeconds(6);
            o.OtaWifiReconnectTimeout = TimeSpan.FromSeconds(4);
            o.OtaRebootFastWindow = TimeSpan.FromMilliseconds(1500);
            // The production fast interval is 1 s (normal 2 s): keep the fast retry at 1 s and make the normal one 1.5 s
            // so the DONGLE search line can be checked for the EFFECTIVE interval ("1 s", N4) and the fast window can
            // be proven by the timing (see Ota_OverWifi_RebootReconnect_…).
            o.FastReconnectInterval = TimeSpan.FromSeconds(1);
            o.ReconnectInterval = TimeSpan.FromMilliseconds(1500);
            o.OtaRollbackRetryDelay = TimeSpan.FromMilliseconds(60);
            o.OtaRollbackRetryWindow = TimeSpan.FromMilliseconds(900);
            configure?.Invoke(o);
        };
        return env;
    }

    private static async Task<OtaStatus> WaitOtaFinishedAsync(Env env, PipeClient client, int timeoutMs = 20000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        OtaStatus? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var response = await client.GetOtaStatusAsync();
            if (response?.Ota != null)
            {
                last = response.Ota;
                if (!last.InProgress)
                {
                    return last;
                }
            }

            await Task.Delay(40);
        }

        Assert.True(false, $"OTA did not finish within {timeoutMs} ms; last phase={last?.Phase} error={last?.Error} bytes={last?.BytesSent}/{last?.Size}\n{env.Log.All}");
        return last!;
    }

    [Fact]
    public async Task OtaStart_OverWifi_OldFirmware060_IsRefused_UsbRequired_NoFrames()
    {
        // Firmware 0.5.0–0.6.0 rejects OTA over TCP (usb_only): the agent must not even send @A|OTA|… over Wi‑Fi and
        // keeps the previous ota_unavailable/usb_required answer + the "connect over USB" hint.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.6.0", otaOverWifi: false);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);
        Assert.Equal("0.6.0", env.Status.Dongle?.Firmware);

        var client = env.CreatePipeClient();
        var response = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrOtaUnavailable, response.Error);
        Assert.Equal("usb_required", response.Detail);
        Assert.Contains("OTA start refused: Wi‑Fi update requires firmware 0.7.0+ (current=0.6.0)", env.Log.All);
        await Task.Delay(250);
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|OTA|", StringComparison.Ordinal));
        Assert.Equal("wifi", env.Status.Connection.Transport);
        Assert.True(env.Status.Connection.Connected);
        Assert.DoesNotContain("OTA over Wi‑Fi: target", env.Log.All);
    }

    [Fact]
    public async Task OtaStart_OverWifi_NoOtaCapability_Refused_NoOta()
    {
        // The general capability gate (HELLO ota=1, firmware ≥0.5.0) stays in force over Wi‑Fi as well.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.Ota = false;
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var response = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrOtaUnavailable, response.Error);
        Assert.Equal("no_ota", response.Detail);
        await Task.Delay(200);
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|OTA|", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ota_OverWifi_On070_StreamsImage_Reboots_ReconnectsWithNewVersion()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaRebootDelayMs = 80;
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);
        Assert.Equal("0.7.0", env.Status.Dongle?.Firmware);

        var client = env.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        Assert.True(start.Ota!.InProgress);

        var final = await WaitOtaFinishedAsync(env, client);
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{env.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Null(final.Error);
        Assert.Equal(100, final.Percent);
        Assert.Equal(image.LongLength, final.BytesSent);
        Assert.Equal("0.7.1", final.TargetVersion);
        Assert.Equal("0.7.0", final.CurrentVersion);

        // The mock reboots after OK: the version changes, the Wi‑Fi link drops and the agent reconnects + AUTHs again;
        // HELLO reports the new firmware, which is what makes the OTA "done" (OTA_VALIDATED itself is a dongle log line).
        Assert.Equal("0.7.1", wifiMock.FirmwareVersion);
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi" && env.Status.Dongle?.Firmware == "0.7.1", 6000), env.Log.All);
        Assert.Equal("0.7.1", env.Status.Dongle!.Firmware);
        Assert.True(wifiMock.AuthOkCount >= 2, $"the agent must AUTH again after the OTA reboot (AuthOkCount={wifiMock.AuthOkCount})");
        Assert.True(env.Status.Agent.PcOn);

        // The frames over AUTH-TCP are exactly the USB OTA frames; no ABORT; the last DATA fits the 192-byte limit.
        Assert.Contains(wifiMock.Received, l => l == $"@A|OTA|BEGIN|size={image.LongLength}|sha256={sha}|version=0.7.1");
        Assert.Contains(wifiMock.Received, l => l.StartsWith("@A|OTA|DATA|0|", StringComparison.Ordinal));
        Assert.Contains(wifiMock.Received, l => l == "@A|OTA|END");
        var chunks = wifiMock.Received.Count(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal));
        Assert.Equal(final.ChunksSent, chunks);
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|OTA|ABORT", StringComparison.Ordinal));
        var lastData = wifiMock.Received.Last(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal));
        Assert.True(lastData.Length <= 192, $"OTA DATA frame must fit the 192-byte protocol limit: {lastData.Length}");

        // No heartbeat/GET inside the transfer window (v0.7.0: OTA pauses them on both transports).
        var received = wifiMock.Received.ToList();
        var beginIdx = received.FindIndex(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal));
        var endIdx = received.FindIndex(l => l == "@A|OTA|END");
        Assert.True(beginIdx >= 0 && endIdx > beginIdx);
        var duringTransfer = received.Skip(beginIdx).Take(endIdx - beginIdx).ToList();
        Assert.DoesNotContain(duringTransfer, l => l.StartsWith("@A|STATE|", StringComparison.Ordinal));
        Assert.DoesNotContain(duringTransfer, l => l.StartsWith("@A|GET", StringComparison.Ordinal));

        // Logs: explicit "OTA over Wi‑Fi …" lines + progress/done; no usb_required refusal, no failure.
        Assert.Contains("OTA over Wi‑Fi: target=0.7.1", env.Log.All);
        Assert.Contains("OTA over Wi‑Fi: begin target=0.7.1", env.Log.All);
        Assert.Contains("OTA over Wi‑Fi: dongle is rebooting after OK", env.Log.All);
        Assert.Contains("OTA over Wi‑Fi: dongle reconnected with fw=0.7.1", env.Log.All);
        Assert.Contains("OTA done: dongle reconnected with fw=0.7.1", env.Log.All);
        Assert.Contains("OTA progress ", env.Log.All);
        Assert.DoesNotContain("OTA start refused", env.Log.All);
        Assert.DoesNotContain("OTA failed", env.Log.All);
        Assert.DoesNotContain("usb_required", env.Log.All);
    }

    [Fact]
    public async Task Ota_OverWifi_LinkDropMidTransfer_Fails_AndManualRetryStartsFromBegin()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaRebootDelayMs = 60;
        wifiMock.OtaDropAtDataSeq = 3; // the "dongle" loses the link in the middle of the transfer
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");

        var failed = await WaitOtaFinishedAsync(env, client);
        Assert.False(failed.Ok);
        Assert.Equal("failed", failed.Phase);
        Assert.Equal("disconnected", failed.Error);
        // The dongle did NOT switch slots and did not reboot: still 0.7.0; the agent reconnected over Wi‑Fi to the old
        // firmware and did NOT retry the update automatically (no second BEGIN yet).
        Assert.Equal("0.7.0", wifiMock.FirmwareVersion);
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi" && env.Status.Dongle?.Firmware == "0.7.0", 5000), env.Log.All);
        Assert.Contains("OTA failed code=disconnected", env.Log.All);
        Assert.Equal(1, wifiMock.Received.Count(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal)));
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|OTA|END", StringComparison.Ordinal));

        // Manual retry: the agent starts from BEGIN again (seq 0, not resumed), the mock accepts and the update succeeds.
        wifiMock.OtaDropAtDataSeq = null;
        var retry = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.NotNull(retry);
        Assert.True(retry!.Ok, $"{retry.Error} {retry.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{env.Log.All}");
        Assert.Equal("0.7.1", wifiMock.FirmwareVersion);
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Dongle?.Firmware == "0.7.1", 5000), env.Log.All);
        Assert.Equal(2, wifiMock.Received.Count(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal)));
        var received = wifiMock.Received.ToList();
        var secondBegin = received.FindLastIndex(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal));
        var afterSecond = received.Skip(secondBegin + 1).ToList();
        Assert.StartsWith("@A|OTA|DATA|0|", afterSecond.First(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)));
        Assert.Contains("OTA failed code=disconnected", env.Log.All);
        Assert.Contains("OTA over Wi‑Fi: dongle is rebooting after OK", env.Log.All);
    }

    [Fact]
    public async Task Ota_OverWifi_BeginTimeout_Fails_LinkStaysUsable_ThenRetrySucceeds()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaNoReplyToBegin = true; // the dongle never answers BEGIN → begin_timeout (OtaBeginTimeout 700 ms)
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var failed = await WaitOtaFinishedAsync(env, client);
        Assert.False(failed.Ok);
        Assert.Equal("failed", failed.Phase);
        Assert.Equal("begin_timeout", failed.Error);
        Assert.Contains("OTA failed code=begin_timeout", env.Log.All);
        Assert.Contains(wifiMock.Received, l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal));
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)); // v0.7.0: no reset retry
        // The link stays usable after the failure; the old firmware is still running.
        Assert.Equal("0.7.0", wifiMock.FirmwareVersion);
        Assert.True(env.Status.Connection.Connected);
        Assert.Equal("wifi", env.Status.Connection.Transport);
        Assert.Equal("0.7.0", env.Status.Dongle?.Firmware);

        wifiMock.OtaNoReplyToBegin = false;
        var retry = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(retry!.Ok, $"{retry.Error} {retry.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{env.Log.All}");
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Dongle?.Firmware == "0.7.1", 5000), env.Log.All);
        Assert.Equal(2, wifiMock.Received.Count(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Ota_OverWifi_BadShaOrSize_RefusedBeforeAnyFrame()
    {
        // The manifest/image gates are unchanged over Wi‑Fi: a wrong SHA or size is rejected by otaStart locally and
        // nothing is sent to the dongle.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var goodSha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var badSha = await client.OtaStartAsync(path, "0.7.1", image.LongLength, new string('0', 64));
        Assert.NotNull(badSha);
        Assert.False(badSha!.Ok);
        Assert.Equal(PipeProtocol.ErrOtaInvalid, badSha.Error);
        Assert.Equal("sha_mismatch", badSha.Detail);

        var badSize = await client.OtaStartAsync(path, "0.7.1", image.LongLength + 1, goodSha);
        Assert.NotNull(badSize);
        Assert.False(badSize!.Ok);
        Assert.Equal(PipeProtocol.ErrOtaInvalid, badSize.Error);
        Assert.Equal("file_size", badSize.Detail);

        await Task.Delay(250);
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|OTA|", StringComparison.Ordinal));
        Assert.Equal("0.7.0", wifiMock.FirmwareVersion);
        Assert.Equal("wifi", env.Status.Connection.Transport);
    }

    [Fact]
    public async Task Ota_OverWifi_EndRejectedByDongle_ShaMismatch_ReportsError_KeepsOldFirmware_RetrySucceeds()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaEndError = "sha_mismatch"; // the dongle rejects the image at END: slot is not activated, no OK
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var failed = await WaitOtaFinishedAsync(env, client);
        Assert.False(failed.Ok);
        Assert.Equal("failed", failed.Phase);
        Assert.Equal("sha_mismatch", failed.Error);
        Assert.Equal("0.7.0", wifiMock.FirmwareVersion);
        Assert.True(env.Status.Connection.Connected);
        Assert.Equal("0.7.0", env.Status.Dongle?.Firmware);
        Assert.Contains("OTA failed code=sha_mismatch", env.Log.All);
        Assert.Contains(wifiMock.Received, l => l == "@A|OTA|END");
        Assert.Contains(wifiMock.Received, l => l.StartsWith("@A|OTA|DATA|0|", StringComparison.Ordinal));

        // Fix the "dongle" (a retry is a fresh BEGIN from seq 0) → success.
        wifiMock.OtaEndError = null;
        var retry = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(retry!.Ok, $"{retry.Error} {retry.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{env.Log.All}");
        Assert.Equal("0.7.1", wifiMock.FirmwareVersion);
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Dongle?.Firmware == "0.7.1", 5000), env.Log.All);
        Assert.Equal(2, wifiMock.Received.Count(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ota_OverWifi_OkSummaryMismatch_Rejected(bool badSha)
    {
        // Defense in depth kept over Wi‑Fi: an OK whose sha256/size does not match what was sent is not trusted.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaRebootDelayMs = 60;
        if (badSha)
        {
            wifiMock.OtaOkShaOverride = new string('1', 64);
        }
        else
        {
            wifiMock.OtaOkSizeOverride = image.LongLength + 7;
        }

        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var failed = await WaitOtaFinishedAsync(env, client);
        Assert.False(failed.Ok);
        Assert.Equal("failed", failed.Phase);
        Assert.Equal(badSha ? "ok_sha_mismatch" : "ok_size_mismatch", failed.Error);
        Assert.Contains(badSha ? "OTA failed code=ok_sha_mismatch" : "OTA failed code=ok_size_mismatch", env.Log.All);
    }

    [Fact]
    public async Task Ota_OverWifi_Busy_SecondStartRefused_AndDongleBusy_IsReported()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 0; // stop-and-wait for the stall: seq 0 is accepted silently and never ACKed → ack_timeout
        wifiMock.OtaStallData = true; // the first OTA hangs waiting for ACKs (data accepted silently)
        await using var env = OtaWifiEnv(wifiMock, o => o.OtaAckTimeout = TimeSpan.FromMilliseconds(250));
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var first = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(first!.Ok, $"{first.Error} {first.Detail}\n{env.Log.All}");
        // One OTA at a time: a second request while the first is running is refused by the engine (ota_busy/in_progress).
        var second = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.NotNull(second);
        Assert.False(second!.Ok);
        Assert.Equal(PipeProtocol.ErrOtaBusy, second.Error);
        Assert.Equal("in_progress", second.Detail);
        Assert.Contains("OTA start refused: another update is already running (in_progress)", env.Log.All);
        var stalled = await WaitOtaFinishedAsync(env, client);
        Assert.False(stalled.Ok);
        Assert.Equal("ack_timeout", stalled.Error);
        Assert.Equal("0.7.0", wifiMock.FirmwareVersion);

        // The dongle itself answers @A|OTA|ERR|code=busy for BEGIN (e.g. another client is updating) → error "busy".
        wifiMock.OtaStallData = false;
        wifiMock.OtaBeginError = "busy";
        var busyStart = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(busyStart!.Ok, $"{busyStart.Error} {busyStart.Detail}\n{env.Log.All}");
        var busy = await WaitOtaFinishedAsync(env, client);
        Assert.False(busy.Ok);
        Assert.Equal("busy", busy.Error);
        Assert.Contains("OTA failed code=busy", env.Log.All);

        // Everything cleared: a fresh BEGIN from seq 0 succeeds.
        wifiMock.OtaBeginError = null;
        var ok = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(ok!.Ok, $"{ok.Error} {ok.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{env.Log.All}");
        Assert.Equal("0.7.1", wifiMock.FirmwareVersion);
    }

    [Fact]
    public async Task Ota_OverWifi_LegacyUsbOnlyErrorFrame_IsMappedToUsbOnly_NotBeginTimeout()
    {
        // A firmware that advertises 0.7.0 but still rejects OTA over TCP with the old non-OTA frame
        // @A|ERR|cmd=OTA|reason=usb_only: the engine must fail at once with usb_only (not wait for BEGIN to time out).
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaBeginLegacyUsbOnly = true;
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var started = DateTime.UtcNow;
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var failed = await WaitOtaFinishedAsync(env, client);
        var elapsed = DateTime.UtcNow - started;
        Assert.False(failed.Ok);
        Assert.Equal("failed", failed.Phase);
        Assert.Equal("usb_only", failed.Error);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"the usb_only answer must fail promptly, took {elapsed.TotalSeconds:0.0} s (OtaBeginTimeout is 700 ms)");
        Assert.Contains("OTA rejected by dongle: cmd=OTA reason=usb_only (non-OTA error frame)", env.Log.All);
        Assert.Contains("OTA failed code=usb_only", env.Log.All);
        Assert.Contains(wifiMock.Received, l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal));
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal));
        Assert.Equal("0.7.0", wifiMock.FirmwareVersion);
        Assert.True(env.Status.Connection.Connected);
    }

    [Fact]
    public async Task Ota_OverWifi_UsbPriority_UpdateGoesOverUsb_NoOtaFramesOnWifi()
    {
        // USB has priority (failover): with the dongle also reachable over Wi‑Fi the update goes over USB; the Wi‑Fi
        // mock must receive no @A|OTA|… frames at all.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.4.3");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var usbMock = NewUsbMock();
        usbMock.OtaChunk = 128;
        usbMock.OtaWindow = 8;
        usbMock.OtaRebootDelayMs = 80;
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        var env = UsbEnv(usbMock, wifiMock, withPipe: true);
        env.ConfigureOptions = o =>
        {
            o.TickInterval = TimeSpan.Zero;
            o.OtaBeginTimeout = TimeSpan.FromMilliseconds(700);
            o.OtaAckTimeout = TimeSpan.FromMilliseconds(300);
            o.OtaMaxRetries = 2;
            o.OtaEndTimeout = TimeSpan.FromMilliseconds(1000);
            o.OtaReconnectTimeout = TimeSpan.FromSeconds(6);
        };
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "usb", 4000), env.Log.All);
        Assert.Equal("0.4.2", env.Status.Dongle?.Firmware);

        var client = env.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.4.3", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{env.Log.All}");
        Assert.Equal("0.4.3", usbMock.FirmwareVersion);
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "usb" && env.Status.Dongle?.Firmware == "0.4.3", 5000), env.Log.All);

        Assert.Contains(usbMock.Received, l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal));
        Assert.Contains(usbMock.Received, l => l == "@A|OTA|END");
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|OTA|", StringComparison.Ordinal));
        Assert.DoesNotContain(wifiMock.Received, l => l.StartsWith("@A|HELLO", StringComparison.Ordinal));
        Assert.DoesNotContain("OTA over Wi‑Fi", env.Log.All);
        Assert.Contains("OTA start requested: target=0.4.3", env.Log.All);
        Assert.Contains("transport=usb", env.Log.All);
        Assert.Equal(0, wifiMock.AuthConnectCount);
    }

    [Fact]
    public async Task Ota_OverWifi_RebootReconnect_UsesFastWindow_AndLogsEffectiveInterval()
    {
        // After OK the dongle is unreachable for a while (OtaRefuseConnectMs = 1.1 s): with the normal 1.5 s retry
        // interval and the 5 s discovery cooldown the 4 s Wi‑Fi reconnect window would expire (first attempt at 1.5 s
        // fails, next at ~6.5 s); the fast window (1 s retries, 1 s discovery cooldown) reconnects at ~2 s. The DONGLE
        // search line must print the EFFECTIVE interval (N4) — "1 s", not the normal "1.5 s".
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaRebootDelayMs = 60;
        wifiMock.OtaRefuseConnectMs = 1100; // the dongle is not on the network yet for ~1.1 s after the reboot
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var started = DateTime.UtcNow;
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);
        var elapsed = DateTime.UtcNow - started;
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{env.Log.All}");
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"OTA + fast reconnect should finish quickly, took {elapsed.TotalSeconds:0.0} s");

        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Dongle?.Firmware == "0.7.1", 5000), env.Log.All);
        Assert.Contains("OTA over Wi‑Fi: dongle is rebooting after OK; waiting up to 4 s", env.Log.All);
        // N4: the search line printed the fast interval actually used (1 s), not the normal 1.5 s.
        Assert.Contains("(retrying every 1 s)", env.Log.All);
        Assert.DoesNotContain("(retrying every 1.5 s)", env.Log.All);
        // The failed attempts were the refused/reconnecting ones; a later AUTH succeeded (>= 2 AUTH OK: initial + after reboot).
        Assert.True(wifiMock.AuthOkCount >= 2, $"AuthOkCount={wifiMock.AuthOkCount}");
        // ConnectionCount counts accepted connections: the initial one + the post-reboot one (the refused attempts are
        // dropped before AUTH and are not counted; the "(retrying every 1 s)" line above proves they happened).
        Assert.True(wifiMock.ConnectionCount >= 2, $"ConnectionCount={wifiMock.ConnectionCount}");
    }

    [Fact]
    public async Task Ota_OverWifi_Rollback_VersionMismatch_FailsNoRetry()
    {
        // v0.7.1 (; 0.7.0 review N1): the dongle reboots but comes back with the OLD firmware (the new image did
        // not validate / rolled back): a new connection with fw != target → version_mismatch; the update is not retried.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaRebootDelayMs = 60;
        wifiMock.OtaChangeVersion = false; // OK is sent, but the "reboot" keeps fw=0.7.0 (rollback)
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);
        Assert.False(final.Ok);
        Assert.Equal("failed", final.Phase);
        Assert.Equal("version_mismatch", final.Error);
        Assert.Equal("0.7.0", wifiMock.FirmwareVersion);
        Assert.Contains("OTA over Wi‑Fi: dongle is rebooting after OK", env.Log.All);
        Assert.Contains("OTA failed code=version_mismatch", env.Log.All);
        await Task.Delay(300);
        Assert.Equal(1, wifiMock.Received.Count(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal))); // no automatic retry
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Dongle?.Firmware == "0.7.0", 5000), env.Log.All);
    }

    [Fact]
    public async Task Ota_OverWifi_DongleDoesNotComeBack_ReportsReconnectTimeout()
    {
        // v0.7.1 (; 0.7.0 review N1): the dongle never returns to the network within the Wi‑Fi reconnect wait
        // (35 s in production, shortened here): reconnect_timeout; the update is not retried.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.0", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaRebootDelayMs = 60;
        wifiMock.OtaRefuseConnectMs = 8000; // the "dongle" stays unreachable after the reboot
        await using var env = OtaWifiEnv(wifiMock, o =>
        {
            o.OtaWifiReconnectTimeout = TimeSpan.FromMilliseconds(900);
            o.OtaRebootFastWindow = TimeSpan.FromMilliseconds(400);
        });
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var started = DateTime.UtcNow;
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);
        var elapsed = DateTime.UtcNow - started;
        Assert.False(final.Ok);
        Assert.Equal("failed", final.Phase);
        Assert.Equal("reconnect_timeout", final.Error);
        Assert.Contains("OTA failed code=reconnect_timeout", env.Log.All);
        // The wait text uses the current culture for the decimal ("0.9"/"0,9"), so assert the stable part + the timing.
        Assert.Contains("OTA over Wi‑Fi: dongle is rebooting after OK; waiting up to ", env.Log.All);
        Assert.Contains("for it to come back on the network", env.Log.All);
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"reconnect_timeout should fire after the shortened Wi-Fi wait, took {elapsed.TotalSeconds:0.0} s");
        Assert.Equal(1, wifiMock.Received.Count(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal))); // no automatic retry
    }

    [Fact]
    public async Task Ota_OverWifi_SameVersionReinstall_DoesNotFinishOnTheOldConnection_FinishesAfterReconnect()
    {
        // v0.7.3 (; live window 0.7.1→0.7.1 at 00:36:44): the same-version reinstall logged "reconnected" and
        // "OTA done" right on OK because the pre-reboot connection already reported fw == target. The result must only
        // be confirmed by a NEW connection (the dongle really rebooted); until then the run is still "rebooting".
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.1", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaRebootDelayMs = 1100; // the dongle keeps the old connection for a while after OK (real: ~5 s)
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha, force: true); // reinstall the same version
        Assert.NotNull(start);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");

        Assert.True(await env.WaitUntilAsync(() => env.Engine!.GetOtaStatus().Phase == "rebooting", 5000), env.Log.All);
        // While the pre-reboot connection is still alive (its fw is already 0.7.1 == target) the OTA must NOT be done.
        await Task.Delay(350);
        var mid = env.Engine!.GetOtaStatus();
        Assert.True(mid.InProgress, $"same-version reinstall must wait for the real reconnect; phase={mid.Phase}\n{env.Log.All}");
        Assert.Equal("rebooting", mid.Phase);
        Assert.DoesNotContain("OTA done: dongle reconnected", env.Log.All);
        Assert.DoesNotContain("OTA over Wi‑Fi: dongle reconnected", env.Log.All);
        Assert.Equal(1, wifiMock.ConnectionCount); // still the old connection

        var final = await WaitOtaFinishedAsync(env, client);
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{env.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Null(final.Error);
        Assert.Equal("0.7.1", final.TargetVersion);
        Assert.Equal("0.7.1", final.CurrentVersion);
        Assert.Equal("0.7.1", wifiMock.FirmwareVersion);
        Assert.True(wifiMock.ConnectionCount >= 2, $"the result must be confirmed by a new connection (ConnectionCount={wifiMock.ConnectionCount})");
        Assert.True(wifiMock.AuthOkCount >= 2, $"the agent must AUTH again after the OTA reboot (AuthOkCount={wifiMock.AuthOkCount})");
        Assert.Contains("OTA over Wi‑Fi: dongle is rebooting after OK", env.Log.All);
        Assert.Contains("OTA over Wi‑Fi: dongle reconnected with fw=0.7.1", env.Log.All);
        Assert.Contains("OTA done: dongle reconnected with fw=0.7.1", env.Log.All);
        Assert.DoesNotContain("OTA failed", env.Log.All);

        // Order: the old link drops first, and only then the new connection confirms the firmware.
        var all = env.Log.All;
        var disconnected = all.LastIndexOf("DONGLE disconnected", StringComparison.Ordinal);
        Assert.True(disconnected >= 0, all);
        Assert.True(all.IndexOf("OTA over Wi‑Fi: dongle reconnected with fw=0.7.1", StringComparison.Ordinal) > disconnected,
            $"reconnected must be logged after the old link dropped\n{all}");
        Assert.True(all.IndexOf("OTA done: dongle reconnected with fw=0.7.1", StringComparison.Ordinal) > disconnected, all);
    }

    [Fact]
    public async Task Ota_OverWifi_SameVersionReinstall_RollbackNewConnectionOldFirmware_FailsVersionMismatch()
    {
        // A same-version reinstall that does not validate: the dongle reboots and the NEW connection reports another
        // firmware (e.g. the previous slot) → version_mismatch. Failing on the new connection is the only way to tell
        // a rollback from success when target == current.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.1", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaRebootDelayMs = 60;
        wifiMock.OtaChangeVersion = true;
        wifiMock.OtaRebootVersion = "0.7.0"; // the new connection comes back with the old firmware
        await using var env = OtaWifiEnv(wifiMock);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha, force: true);
        Assert.NotNull(start);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);
        Assert.False(final.Ok);
        Assert.Equal("failed", final.Phase);
        Assert.Equal("version_mismatch", final.Error);
        Assert.Contains("expected 0.7.1", final.Detail);
        Assert.Contains("OTA failed code=version_mismatch", env.Log.All);
        Assert.DoesNotContain("OTA done", env.Log.All);
        Assert.True(wifiMock.ConnectionCount >= 2, $"a new connection must have been established (ConnectionCount={wifiMock.ConnectionCount})");
        Assert.Equal("0.7.0", wifiMock.FirmwareVersion);
        Assert.True(env.Status.Connection.Connected);
    }

    [Fact]
    public async Task Ota_OverWifi_SameVersionReinstall_DongleDoesNotComeBack_ReportsReconnectTimeout()
    {
        // Same-version reinstall where the dongle never returns after OK: the old connection already reported the
        // target firmware (0.7.1 == 0.7.1), so the old code finished "done" right on OK. Now the wait is for a NEW
        // connection → reconnect_timeout, no automatic retry.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var wifiMock = NewWifiMock(fw: "0.7.1", otaOverWifi: true);
        wifiMock.OtaChunk = 128;
        wifiMock.OtaWindow = 8;
        wifiMock.OtaRebootDelayMs = 60;
        wifiMock.OtaRefuseConnectMs = 8000; // stays unreachable after the reboot
        await using var env = OtaWifiEnv(wifiMock, o =>
        {
            o.OtaWifiReconnectTimeout = TimeSpan.FromMilliseconds(900);
            o.OtaRebootFastWindow = TimeSpan.FromMilliseconds(400);
        });
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected && env.Status.Connection.Transport == "wifi", 4000), env.Log.All);

        var client = env.CreatePipeClient();
        var started = DateTime.UtcNow;
        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha, force: true);
        Assert.NotNull(start);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{env.Log.All}");
        var final = await WaitOtaFinishedAsync(env, client);

        Assert.False(final.Ok);
        Assert.Equal("failed", final.Phase);
        Assert.Equal("reconnect_timeout", final.Error);
        var elapsed = DateTime.UtcNow - started;
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"same-version reconnect_timeout should fire soon after the shortened wait, took {elapsed.TotalSeconds:0.0} s");
        Assert.Contains("OTA over Wi‑Fi: dongle is rebooting after OK; waiting up to ", env.Log.All);
        Assert.Contains("for it to come back on the network", env.Log.All);
        Assert.DoesNotContain("OTA done", env.Log.All);
        Assert.DoesNotContain("OTA over Wi‑Fi: dongle reconnected", env.Log.All);
        Assert.Equal(1, wifiMock.Received.Count(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal))); // no automatic retry
    }

    [Fact]
    public async Task OtaStart_OverUsb_IsNotBlockedByWifiGate()
    {
        // The gate is Wi-Fi-only: over USB the request reaches the normal validation (bogus path → ota_invalid/path).
        await using var usbMock = NewUsbMock();
        await using var env = UsbEnv(usbMock, withPipe: true);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 3000));

        var client = env.CreatePipeClient();
        var response = await client.OtaStartAsync(@"C:\does-not-exist\alicepc-app.bin", "0.4.3", 1000, new string('0', 64));

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrOtaInvalid, response.Error);
        Assert.NotEqual("usb_required", response.Detail);
        Assert.DoesNotContain("OTA start refused", env.Log.All);
    }

    [Fact]
    public async Task WifiRebind_WithoutUsb_IsRefused_UsbRequired()
    {
        await using var wifiMock = NewWifiMock();
        await using var env = WifiEnv(wifiMock, withPipe: true);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 4000));

        var client = env.CreatePipeClient();
        var response = await client.WifiRebindAsync();

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrUsbRequired, response.Error);
        Assert.Equal("usb_required", response.Detail);
        Assert.Contains("WIFI_REBIND refused", env.Log.All);
    }

    [Fact]
    public async Task WifiRebind_OverUsb_WithNet0_ReportsNetNotReady()
    {
        await using var usbMock = NewUsbMock(net: false);
        await using var env = UsbEnv(usbMock, withPipe: true);
        env.RecheckWindowMs = 5000;
        env.RecheckIntervalMs = 400;
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 3000));

        var client = env.CreatePipeClient();
        var response = await client.WifiRebindAsync();

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrUsbRequired, response.Error);
        Assert.Equal("net_not_ready", response.Detail);
        Assert.Equal(0, usbMock.ProvisionCount);
    }

    [Fact]
    public async Task WifiRebind_OverUsb_RotatesToken_ProvisionsAgain_LogsRedacted()
    {
        await using var usbMock = NewUsbMock();
        await using var env = UsbEnv(usbMock, withPipe: true);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA, 4000), "initial provision");

        var client = env.CreatePipeClient();
        var response = await client.WifiRebindAsync();

        Assert.NotNull(response);
        Assert.True(response!.Ok, $"rebind failed: {response.Error}/{response.Detail}");
        Assert.Equal("provisioned", response.Detail); // v0.4.1 (N3): ok only after PROVISION|ok from the dongle
        // At the moment ok is returned the dongle has already confirmed (and stored) the new token.
        Assert.Equal(usbMock.ProvisionedToken, env.Engine!.GetConfig().Wifi.Token);
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionCount >= 2 && usbMock.ProvisionedToken != TokenA, 4000), "a new token must be provisioned over USB");
        var newToken = usbMock.ProvisionedToken!;
        Assert.Equal(64, newToken.Length);
        Assert.NotEqual(TokenA, newToken);
        Assert.Equal(newToken, env.Engine!.GetConfig().Wifi.Token);
        Assert.Equal(newToken, JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(Path.Combine(env.Dir.Path, "config.json")), ConfigJson.Options)!.Wifi.Token);

        // Token value never appears in logs; the old and the new token are both absent.
        Assert.True(LogHasNoToken(env, TokenA));
        Assert.True(LogHasNoToken(env, newToken));
        Assert.Contains("WIFI_TOKEN rotated", env.Log.All);
        Assert.Contains("WIFI_REBIND ok (new token saved; value redacted)", env.Log.All);
        Assert.Contains("TX @A|PROVISION|TOKEN=***", env.Log.All);
        Assert.True(env.Status.Wifi.TokenConfigured);
    }

    // ------------------------------------------------------------------ v0.4.1 (review 0.4.0 N3): rebind waits for PROVISION|ok, rolls back on failure

    private static List<string> ProvisionTokensSent(MockDongle mock) =>
        mock.Received
            .Where(l => l.StartsWith("@A|PROVISION|TOKEN=", StringComparison.Ordinal))
            .Select(l => l["@A|PROVISION|TOKEN=".Length..])
            .ToList();

    private static string TokenOnDisk(Env env) =>
        JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(Path.Combine(env.Dir.Path, "config.json")), ConfigJson.Options)!.Wifi.Token;

    [Fact]
    public async Task WifiRebind_OverUsb_ProvisionErr_RollsBackOldToken()
    {
        await using var usbMock = NewUsbMock();
        await using var env = UsbEnv(usbMock, withPipe: true);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA, 4000), "initial provision");
        var client = env.CreatePipeClient();

        // The dongle rejects the next PROVISION (e.g. ERR|cmd=PROVISION|reason=nvs) and keeps the old token in NVS.
        usbMock.ProvisionFailReason = "nvs";
        var response = await client.WifiRebindAsync();

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrProvisionFailed, response.Error);
        Assert.Equal("provision_failed", response.Detail);
        // Rolled back: memory, file and the dongle still hold the previous token.
        Assert.Equal(TokenA, env.Engine!.GetConfig().Wifi.Token);
        Assert.Equal(TokenA, TokenOnDisk(env));
        Assert.Equal(TokenA, usbMock.ProvisionedToken);
        // The rollback re-sends the OLD token on the still-open USB link (after the failed attempt with the new one).
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionCount >= 3, 3000), $"expected initial + new + rollback PROVISION, got {usbMock.ProvisionCount}");
        var tokens = ProvisionTokensSent(usbMock);
        Assert.Equal(3, tokens.Count);
        Assert.Equal(TokenA, tokens[0]);
        var newToken = tokens[1];
        Assert.NotEqual(TokenA, newToken);
        Assert.Equal(TokenA, tokens[2]); // rollback attempt uses the old token again

        Assert.Contains("WIFI_PROVISION error reason=nvs", env.Log.All);
        Assert.Contains("WIFI_REBIND failed (old token restored)", env.Log.All);
        Assert.DoesNotContain("WIFI_REBIND ok", env.Log.All);
        Assert.True(LogHasNoToken(env, TokenA));
        Assert.True(LogHasNoToken(env, newToken), "the discarded new token must never be logged");
        Assert.DoesNotContain("TOKEN=" + newToken, env.Log.All);
        // Password/secret never returned by the pipe.
        var cfg = await client.GetConfigAsync();
        Assert.Equal(string.Empty, cfg!.Config!.Wifi.Token);
    }

    [Fact]
    public async Task WifiRebind_OverUsb_ProvisionTimeout_RollsBackOldToken()
    {
        await using var usbMock = NewUsbMock();
        await using var env = UsbEnv(usbMock, withPipe: true);
        env.ConfigureOptions = o => o.WifiRebindTimeout = TimeSpan.FromMilliseconds(650);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA, 4000), "initial provision");
        var client = env.CreatePipeClient();

        // The dongle swallows the PROVISION frame (no ok, no ERR): the service must wait ~timeout, roll back, fail.
        usbMock.ProvisionNoReply = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var response = await client.WifiRebindAsync();
        sw.Stop();

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrProvisionFailed, response.Error);
        Assert.Equal("provision_failed", response.Detail);
        Assert.True(sw.ElapsedMilliseconds >= 550, $"rebind returned before the timeout ({sw.ElapsedMilliseconds} ms)");
        Assert.True(sw.ElapsedMilliseconds < 5000, $"rebind waited too long ({sw.ElapsedMilliseconds} ms)");
        Assert.Equal(TokenA, env.Engine!.GetConfig().Wifi.Token);
        Assert.Equal(TokenA, TokenOnDisk(env));
        Assert.Equal(TokenA, usbMock.ProvisionedToken); // the dongle never confirmed/applied the new token
        Assert.Contains("WIFI_REBIND failed (old token restored); reason=timeout", env.Log.All);
        Assert.DoesNotContain("WIFI_REBIND ok", env.Log.All);
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionCount >= 3, 3000), "the old token is re-sent after the rollback");
        var tokens = ProvisionTokensSent(usbMock);
        Assert.Equal(TokenA, tokens[0]);
        Assert.NotEqual(TokenA, tokens[1]);
        Assert.Equal(TokenA, tokens[2]);
        Assert.True(LogHasNoToken(env, TokenA));
        Assert.True(LogHasNoToken(env, tokens[1]));

        // The dongle answers again: the next USB connection provisions the old token and confirms it.
        usbMock.ProvisionNoReply = false;
        usbMock.CloseConnection();
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA && usbMock.ProvisionCount >= 4, 5000), $"old token must be confirmed on the next USB connection; count={usbMock.ProvisionCount} token={usbMock.ProvisionedToken ?? "null"} conn={usbMock.ConnectionCount} log={env.Log.All}");
        Assert.Equal(TokenA, TokenOnDisk(env));
        Assert.Equal(TokenA, env.Engine!.GetConfig().Wifi.Token);
    }

    [Fact]
    public async Task WifiRebind_OverUsb_UsbClosesBeforeAck_RollsBackOldToken()
    {
        await using var usbMock = NewUsbMock();
        await using var env = UsbEnv(usbMock, withPipe: true);
        env.ConfigureOptions = o => o.WifiRebindTimeout = TimeSpan.FromMilliseconds(4000);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA, 4000), "initial provision");
        var client = env.CreatePipeClient();

        // The dongle drops the USB link after receiving the new token: the rebind must fail promptly (no timeout wait).
        usbMock.ProvisionDropConnection = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var response = await client.WifiRebindAsync();
        sw.Stop();

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrProvisionFailed, response.Error);
        Assert.Equal("provision_failed", response.Detail);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"a closed USB link must fail the rebind before the timeout ({sw.ElapsedMilliseconds} ms)");
        Assert.Equal(TokenA, env.Engine!.GetConfig().Wifi.Token);
        Assert.Equal(TokenA, TokenOnDisk(env));
        Assert.Contains("WIFI_REBIND failed (old token restored); reason=disconnected", env.Log.All);
        Assert.DoesNotContain("WIFI_REBIND ok", env.Log.All);
        Assert.True(LogHasNoToken(env, TokenA));

        // Reconnect: the engine connects over USB again and provisions the restored old token; the dongle confirms it.
        usbMock.ProvisionDropConnection = false;
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken == TokenA && usbMock.ProvisionCount >= 3, 6000), $"old token must be provisioned after the USB link returns; count={usbMock.ProvisionCount} token={usbMock.ProvisionedToken ?? "null"} conn={usbMock.ConnectionCount} log={env.Log.All}");
        var tokens = ProvisionTokensSent(usbMock);
        Assert.Equal(TokenA, tokens[0]);
        Assert.NotEqual(TokenA, tokens[1]); // the discarded new token (link dropped before ok)
        Assert.Equal(TokenA, tokens[^1]);
        Assert.True(LogHasNoToken(env, TokenA));
        Assert.True(LogHasNoToken(env, tokens[1]));
        Assert.Equal("provisioned", (await client.WifiRebindAsync())!.Detail); // and a retry over USB now succeeds
        Assert.True(await env.WaitUntilAsync(() => usbMock.ProvisionedToken != TokenA, 3000));
        Assert.Equal(usbMock.ProvisionedToken, env.Engine!.GetConfig().Wifi.Token);
        Assert.Equal(usbMock.ProvisionedToken, TokenOnDisk(env));
    }

    [Fact]
    public async Task WifiScan_ReturnsFoundDongles_AndReportsWifiDisabled()
    {
        await using var env = new Env { WifiHost = "127.0.0.1", WifiPort = FreeTcpPort(), WithPipe = true };
        var discoveredPort = FreeTcpPort();
        env.DiscoverResult.Add(new DiscoveredDongle("AlicePC-C70C", "127.0.0.1", discoveredPort, "0.4.2", 2, false, true));
        await env.StartAsync();
        var client = env.CreatePipeClient();

        var response = await client.WifiScanAsync(timeoutMs: 300, ct: CancellationToken.None);

        Assert.NotNull(response);
        Assert.True(response!.Ok, $"scan failed: {response.Error}/{response.Detail}");
        Assert.NotNull(response.WifiFound);
        var found = Assert.Single(response.WifiFound!);
        Assert.Equal("AlicePC-C70C", found.Name);
        Assert.Equal("127.0.0.1", found.Ip);
        Assert.Equal(discoveredPort, found.Port);
        Assert.Equal("0.4.2", found.Firmware);
        Assert.True(found.AuthRequired);
        Assert.DoesNotContain(TokenA, JsonSerializer.Serialize(response, ConfigJson.Compact));

        // Disabled Wi‑Fi → wifi_disabled.
        var cfgResponse = await client.GetConfigAsync();
        var cfg = cfgResponse!.Config!;
        cfg.Wifi.Enabled = false;
        var saved = await client.SetConfigAsync(cfg);
        Assert.True(saved!.Ok);
        var disabledScan = await client.WifiScanAsync(300, CancellationToken.None);
        Assert.NotNull(disabledScan);
        Assert.False(disabledScan!.Ok);
        Assert.Equal(PipeProtocol.ErrWifiDisabled, disabledScan.Error);
    }

    [Fact]
    public async Task Pipe_GetConfig_SetConfig_Status_NeverReturnTheToken_AndSetConfigPreservesIt()
    {
        await using var usbMock = NewUsbMock();
        await using var env = UsbEnv(usbMock, withPipe: true);
        await env.StartAsync();
        Assert.True(await env.WaitUntilAsync(() => env.Status.Connection.Connected, 3000));
        var client = env.CreatePipeClient();

        // getconfig: no token, only the other Wi‑Fi settings.
        var configResponse = await client.GetConfigAsync();
        Assert.True(configResponse!.Ok);
        Assert.Equal(string.Empty, configResponse.Config!.Wifi.Token);
        Assert.True(configResponse.Config.Wifi.Enabled);
        Assert.Equal($"127.0.0.1:{env.WifiPort}", $"{configResponse.Config.Wifi.Host}:{configResponse.Config.Wifi.Port}");
        Assert.DoesNotContain(TokenA, JsonSerializer.Serialize(configResponse, ConfigJson.Compact));

        // status: TokenConfigured only; no 64-hex token anywhere in the JSON.
        var statusResponse = await client.GetStatusAsync();
        Assert.True(statusResponse!.Ok);
        var statusJson = JsonSerializer.Serialize(statusResponse, ConfigJson.Compact);
        Assert.DoesNotContain(TokenA, statusJson);
        Assert.True(statusResponse.Status!.Wifi.TokenConfigured);
        Assert.DoesNotContain("\"token\"", statusJson);

        // setconfig: the token field is ignored (a caller cannot set or read it), other Wi‑Fi settings apply.
        var cfg = configResponse.Config;
        cfg.Wifi.Enabled = false;
        cfg.Wifi.Host = "192.168.1.50";
        cfg.Wifi.Port = 3233;
        cfg.Wifi.Token = TokenB;
        var saved = await client.SetConfigAsync(cfg);
        Assert.True(saved!.Ok, $"setconfig failed: {saved.Error}/{saved.Detail}");
        Assert.Equal(string.Empty, saved.Config!.Wifi.Token);
        Assert.False(saved.Config.Wifi.Enabled);
        Assert.Equal("192.168.1.50", saved.Config.Wifi.Host);
        Assert.Equal(3233, saved.Config.Wifi.Port);
        Assert.DoesNotContain(TokenB, JsonSerializer.Serialize(saved, ConfigJson.Compact));
        Assert.DoesNotContain(TokenA, JsonSerializer.Serialize(saved, ConfigJson.Compact));

        var onDisk = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(Path.Combine(env.Dir.Path, "config.json")), ConfigJson.Options)!;
        Assert.Equal(TokenA, onDisk.Wifi.Token); // preserved, not replaced by the submitted value
        Assert.False(onDisk.Wifi.Enabled);
        Assert.Equal("192.168.1.50", onDisk.Wifi.Host);
        Assert.Equal(3233, onDisk.Wifi.Port);
        Assert.Contains("wifi=false:192.168.1.50:3233", env.Log.All);
        Assert.True(LogHasNoToken(env, TokenA));
        Assert.True(LogHasNoToken(env, TokenB));

        // Live status reflects the new Wi‑Fi settings (disabled takes precedence over usb_priority).
        Assert.True(await env.WaitUntilAsync(() => env.Status.Wifi.State == "disabled", 2000));
        Assert.Equal("manual", env.Status.Wifi.Mode);
        Assert.Equal("usb", env.Status.Connection.Transport); // the USB link itself is unaffected
    }

    // ------------------------------------------------------------------ config migration + token generation

    [Fact]
    public async Task ConfigV2_OnEngineStart_MigratesToV3_GeneratesToken_StoredNotExposed()
    {
        const string v2 = """
            {
              "version": 2,
              "language": "ru",
              "powerDelaySeconds": 10,
              "wol": { "enabled": true, "mac": "02A1B2C3D4E5" },
              "hid": { "enabled": true, "key": "SPACE" },
              "port": { "mode": "auto", "name": "", "probe": false }
            }
            """;
        await using var env = new Env { InitialConfigJson = v2, WithPipe = true };
        await env.StartAsync();

        var token = env.Engine!.GetConfig().Wifi.Token;
        Assert.Equal(64, token.Length);
        Assert.True(ConfigNormalizer.IsValidWifiToken(token));
        Assert.Contains("WIFI_TOKEN generated", env.Log.All);
        Assert.True(LogHasNoToken(env, token));
        var onDisk = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(Path.Combine(env.Dir.Path, "config.json")), ConfigJson.Options)!;
        Assert.Equal(3, onDisk.Version);
        Assert.True(onDisk.Wifi.Enabled);
        Assert.Equal(3232, onDisk.Wifi.Port);
        Assert.Equal(token, onDisk.Wifi.Token);
        Assert.Contains("migrated to 3", env.Log.All);

        var client = env.CreatePipeClient();
        var cfgResponse = await client.GetConfigAsync();
        Assert.True(cfgResponse!.Ok);
        Assert.Equal(3, cfgResponse.Config!.Version);
        Assert.Equal(string.Empty, cfgResponse.Config.Wifi.Token);
        Assert.Equal("ru", cfgResponse.Config.Language);
        Assert.Equal("02A1B2C3D4E5", cfgResponse.Config.Wol.Mac);
    }
}
