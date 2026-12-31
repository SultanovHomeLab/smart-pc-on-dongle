using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Connectivity;
using AlicePC.Update;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.6.0: the agent side of <c>@A|PAIR</c> / <c>@A|RESET</c> (firmware's verbatim protocol).
/// PAIR: <c>@A|PAIR</c> → <c>@A|PAIR|state|commissioned=0|1|fabrics=n|window=0|1|remaining=s</c>; <c>@A|PAIR|OPEN</c> →
/// <c>@A|PAIR|ok|window=1|remaining=s</c>; errors <c>ERR|cmd=PAIR|reason=bad_arg|not_ready|internal|unknown_cmd</c>.
/// RESET: <c>@A|RESET|PAIRING</c> / <c>@A|RESET|FULL</c> → <c>@A|RESET|ok|kind=pairing|full|reboot=1</c> before the
/// reboot; errors <c>ERR|cmd=RESET|reason=bad_arg|usb_only|nvs|not_ready|internal|unknown_cmd</c>; FULL is USB-only
/// (over Wi-Fi the engine refuses with reset_failed/usb_only before sending anything); firmware 0.5.0 answers
/// unknown_cmd → pairStatus reports Supported=false ("firmware 0.6.0 required"). There are no EV events for
/// PAIR/RESET — only these direct answers; after RESET|ok the engine never retries the reset. Everything runs against
/// the in-memory MockDongle over the pipe; no real dongle/COM is touched.
/// </summary>
public class PairingTests
{
    private static async Task<EngineHarness> StartAsync(
        Action<MockDongle>? configureMock = null,
        Action<AgentOptions>? configureOptions = null,
        bool startMock = true)
    {
        return await EngineHarness.StartAsync(
            configureMock: configureMock,
            configureOptions: o =>
            {
                o.DevMode = false; // production-like: SELECT/PAIR/RESET are allowed (FastOptions defaults to dev mode)
                o.PairTimeout = TimeSpan.FromMilliseconds(500);
                o.ResetTimeout = TimeSpan.FromMilliseconds(1500);
                configureOptions?.Invoke(o);
            },
            withPipe: true,
            startMock: startMock);
    }

    private static async Task WaitConnectedAsync(EngineHarness h) =>
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 5000), h.Log.All);

    [Fact]
    public async Task PairStatus_Commissioned_ReportsState_AndLogsOnceWhenUnchanged()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Commissioned = true;
            m.Fabrics = 1;
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var r1 = await client.GetPairingAsync();
        Assert.NotNull(r1);
        Assert.True(r1!.Ok, r1.Error + " " + r1.Detail);
        Assert.NotNull(r1.Pairing);
        Assert.True(r1.Pairing!.Supported);
        Assert.True(r1.Pairing.Commissioned);
        Assert.Equal(1, r1.Pairing.Fabrics);
        Assert.False(r1.Pairing.WindowOpen);
        Assert.Equal(0, r1.Pairing.RemainingSeconds);
        Assert.Contains("@A|PAIR", h.Mock.Received);
        Assert.Contains(h.Log.Lines, l => l.Contains("PAIR TX", StringComparison.Ordinal));
        Assert.Contains(h.Log.Lines, l => l.Contains("PAIR state commissioned=1 fabrics=1 window=0 remaining=0", StringComparison.Ordinal));
        // Repeated polls with the same state do not spam the log: the state is logged once at Info; identical repeats
        // go to Debug as "(unchanged)" only.
        var r2 = await client.GetPairingAsync();
        var r3 = await client.GetPairingAsync();
        var pairLog = string.Join(" | ", h.Log.Lines.Where(l => l.Contains("PAIR", StringComparison.Ordinal)));
        Assert.True(r2!.Ok && r3!.Ok, $"r2: {r2.Error}/{r2.Detail}; r3: {r3?.Error}/{r3?.Detail}; log: {pairLog}");
        Assert.Equal(1, h.Log.Lines.Count(l => l.Contains("PAIR state commissioned=1", StringComparison.Ordinal) && !l.Contains("(unchanged)", StringComparison.Ordinal)));
        Assert.Equal(2, h.Log.Lines.Count(l => l.Contains("PAIR state commissioned=1", StringComparison.Ordinal) && l.Contains("(unchanged)", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PairStatus_WindowOpen_ReportsRemaining_AndUiRuleShowsQr()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Commissioned = false;
            m.Fabrics = 0;
            m.PairingWindow = true;
            m.PairingWindowRemaining = 600;
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var response = await client.GetPairingAsync();

        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        var info = response.Pairing!;
        Assert.True(info.WindowOpen);
        Assert.Equal(600, info.RemainingSeconds);
        Assert.False(info.Commissioned);
        Assert.Equal("pairing.state.windowOpen", PairingRules.StateKey(info, offline: false, afterResetOk: false, loaded: true));
        Assert.True(PairingRules.ShouldAutoShowQr(info, afterResetOk: false));
        Assert.Contains(h.Log.Lines, l => l.Contains("PAIR state commissioned=0 fabrics=0 window=1 remaining=600", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PairStatus_OldFirmware_UnknownCmd_IsReportedAsUnsupported_NotAsError()
    {
        // Firmware 0.5.0: ERR|cmd=PAIR|reason=unknown_cmd → pairStatus returns ok + Supported=false (the tab shows
        // "firmware 0.6.0 required"); the rest of the agent keeps working.
        await using var h = await StartAsync(configureMock: m => m.PairingSupported = false);
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var response = await client.GetPairingAsync();

        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.Equal("unsupported", response.Detail);
        Assert.NotNull(response.Pairing);
        Assert.False(response.Pairing!.Supported);
        Assert.Equal("unknown_cmd", response.Pairing.Reason);
        Assert.Equal("pairing.oldFirmware", PairingRules.StateKey(response.Pairing, offline: false, afterResetOk: false, loaded: true));
        Assert.Contains(h.Log.Lines, l => l.Contains("PAIR rejected by dongle reason=unknown_cmd", StringComparison.Ordinal));

        // The rest of the protocol is unaffected: HELLO/STATE still work and the link is connected.
        var status = h.Engine.GetStatus();
        Assert.True(status.Connection.Connected);
        Assert.True(status.Pc!.Pc);
    }

    [Fact]
    public async Task PairOpen_OpensTheWindow_AndReturnsRemaining()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Commissioned = true;
            m.Fabrics = 1;
            m.PairingWindow = false;
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var response = await client.PairOpenAsync();

        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.NotNull(response.Pairing);
        Assert.True(response.Pairing!.WindowOpen);
        Assert.Equal(900, response.Pairing.RemainingSeconds);
        Assert.True(h.Mock.PairingWindow);
        Assert.Equal(900, h.Mock.PairingWindowRemaining);
        Assert.Contains("@A|PAIR|OPEN", h.Mock.Received);
        Assert.Contains(h.Log.Lines, l => l.Contains("PAIR open ok window=1 remaining=900", StringComparison.Ordinal));
        Assert.True(PairingRules.ShouldAutoShowQr(response.Pairing, afterResetOk: false));

        // Idempotent: a second OPEN returns the actual remaining time and does not extend the window (the mock keeps it).
        h.Mock.PairingWindowRemaining = 450;
        var again = await client.PairOpenAsync();
        Assert.True(again!.Ok, again.Error + " " + again.Detail);
        Assert.True(again.Pairing!.WindowOpen);
        Assert.Equal(450, again.Pairing.RemainingSeconds);
    }

    [Fact]
    public async Task PairOpen_Error_AndOldFirmware_ReturnPairFailed_WithReason()
    {
        await using (var h = await StartAsync(configureMock: m =>
                     {
                         m.Pc = true;
                         m.RejectPairOpenReason = "internal";
                     }))
        {
            await WaitConnectedAsync(h);
            var client = h.CreatePipeClient();
            var response = await client.PairOpenAsync();
            Assert.NotNull(response);
            Assert.False(response!.Ok);
            Assert.Equal(PipeProtocol.ErrPairFailed, response.Error);
            Assert.Equal("internal", response.Detail);
            Assert.Equal("pairing.error.internal", PairingRules.ErrorKey(response.Error, response.Detail));
            Assert.Contains(h.Log.Lines, l => l.Contains("PAIR rejected by dongle reason=internal", StringComparison.Ordinal));
        }

        await using (var h = await StartAsync(configureMock: m =>
                     {
                         m.Pc = true;
                         m.PairingSupported = false;
                     }))
        {
            await WaitConnectedAsync(h);
            var client = h.CreatePipeClient();
            var response = await client.PairOpenAsync();
            Assert.NotNull(response);
            Assert.False(response!.Ok);
            Assert.Equal(PipeProtocol.ErrPairFailed, response.Error);
            Assert.Equal("unknown_cmd", response.Detail);
            Assert.Equal("pairing.error.unknown_cmd", PairingRules.ErrorKey(response.Error, response.Detail));
        }
    }

    [Fact]
    public async Task ResetPairing_Ok_UnpairsAndOpensWindow_KeepsWifiTokenAndSettings()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Commissioned = true;
            m.Fabrics = 1;
            m.PairingWindow = false;
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();
        var tokenBefore = (await client.GetConfigAsync())?.Config?.Wifi?.Token;

        var response = await client.ResetDeviceAsync("pairing");

        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.Equal("pairing", response.Detail);
        Assert.NotNull(response.Pairing);
        Assert.False(response.Pairing!.Commissioned);
        Assert.True(response.Pairing.WindowOpen);
        Assert.Equal(900, response.Pairing.RemainingSeconds);
        // The dongle: pairing erased, window open, settings/token kept; exactly one RESET frame (no retry after ok).
        Assert.Equal("pairing", h.Mock.LastResetKind);
        Assert.False(h.Mock.Commissioned);
        Assert.Equal(0, h.Mock.Fabrics);
        Assert.True(h.Mock.PairingWindow);
        Assert.Equal(1, h.Mock.ResetCount);
        Assert.Equal("@A|RESET|PAIRING", h.Mock.Received.Single(l => l.StartsWith("@A|RESET|", StringComparison.Ordinal)));
        // The agent's own config (Wi-Fi access token etc.) is not touched by the reset.
        var tokenAfter = (await client.GetConfigAsync())?.Config?.Wifi?.Token;
        Assert.Equal(tokenBefore, tokenAfter);
        Assert.NotNull(tokenAfter);
        Assert.Contains(h.Log.Lines, l => l.Contains("RESET PAIRING TX", StringComparison.Ordinal));
        Assert.Contains(h.Log.Lines, l => l.Contains("RESET ok kind=pairing reboot=1 (the dongle is rebooting; no retry)", StringComparison.Ordinal));
        Assert.True(PairingRules.ShouldAutoShowQr(response.Pairing, afterResetOk: true));
    }

    [Fact]
    public async Task ResetFull_OverUsbLikeLink_Ok_ResetsLikeNewBoard()
    {
        // The dev link "tcp(dev)" is the USB-equivalent mock channel (allowed for tests/demo); FULL is USB-only for Wi-Fi.
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Commissioned = true;
            m.Fabrics = 2;
            m.PairingWindow = false;
            m.Selected = 6;
            m.Mac = "02A1B2C3D4E5";
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var response = await client.ResetDeviceAsync("full");

        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.Equal("full", response.Detail);
        Assert.NotNull(response.Pairing);
        Assert.False(response.Pairing!.Commissioned);
        Assert.True(response.Pairing.WindowOpen);
        Assert.Equal("full", h.Mock.LastResetKind);
        Assert.Equal(1, h.Mock.ResetCount);
        Assert.Equal("@A|RESET|FULL", h.Mock.Received.Single(l => l.StartsWith("@A|RESET|", StringComparison.Ordinal)));
        // Like a new board: pairing, settings, MAC/HID/token settings are wiped (the mock clears them); the firmware stays.
        Assert.False(h.Mock.Commissioned);
        Assert.Equal(0, h.Mock.Fabrics);
        Assert.True(h.Mock.PairingWindow);
        Assert.Equal("-", h.Mock.Mac);
        Assert.Equal(4, h.Mock.Selected);
        Assert.Contains(h.Log.Lines, l => l.Contains("RESET ok kind=full reboot=1 (the dongle is rebooting; no retry)", StringComparison.Ordinal));
        Assert.True(PairingRules.ShouldAutoShowQr(response.Pairing, afterResetOk: true));
    }

    [Fact]
    public async Task ResetFull_OverWifi_IsRefusedUsbOnly_BeforeAnyFrameIsSent()
    {
        await using var h = await StartAsync(
            configureMock: m => m.Pc = true,
            configureOptions: o => o.LinkProvider = new TransportOverrideProvider(o.LinkProvider!, "wifi"));
        await WaitConnectedAsync(h);
        Assert.Equal("wifi", h.Engine.GetStatus().Connection.Transport);
        var client = h.CreatePipeClient();

        var response = await client.ResetDeviceAsync("full");

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrResetFailed, response.Error);
        Assert.Equal("usb_only", response.Detail);
        Assert.Equal("pairing.error.usb_only", PairingRules.ErrorKey(response.Error, response.Detail));
        Assert.Equal(0, h.Mock.ResetCount); // nothing was sent to the dongle
        Assert.True(h.Mock.Commissioned);    // and nothing changed
        Assert.Contains(h.Log.Lines, l => l.Contains("RESET FULL refused: full reset is USB-only", StringComparison.Ordinal));
        Assert.False(PairingRules.CanResetFull(h.Engine.GetStatus().Connection.Transport));
    }

    [Fact]
    public async Task ResetPairing_OverWifi_IsAllowed()
    {
        await using var h = await StartAsync(
            configureMock: m =>
            {
                m.Pc = true;
                m.Commissioned = true;
                m.Fabrics = 1;
            },
            configureOptions: o => o.LinkProvider = new TransportOverrideProvider(o.LinkProvider!, "wifi"));
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var response = await client.ResetDeviceAsync("pairing");

        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.Equal("pairing", response.Detail);
        Assert.Equal(1, h.Mock.ResetCount);
        Assert.Equal("@A|RESET|PAIRING", h.Mock.Received.Single(l => l.StartsWith("@A|RESET|", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Reset_NvsError_Aborts_NothingChanged_NoReboot()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Commissioned = true;
            m.Fabrics = 1;
            m.RejectResetReason = "nvs";
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var response = await client.ResetDeviceAsync("pairing");

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrResetFailed, response.Error);
        Assert.Equal("nvs", response.Detail);
        Assert.Equal("pairing.error.nvs", PairingRules.ErrorKey(response.Error, response.Detail));
        // NVS failure → abort: pairing untouched, no reboot/kind recorded.
        Assert.True(h.Mock.Commissioned);
        Assert.Equal(1, h.Mock.Fabrics);
        Assert.False(h.Mock.PairingWindow);
        Assert.Null(h.Mock.LastResetKind);
        Assert.Equal(1, h.Mock.ResetCount); // no retry
        Assert.Contains(h.Log.Lines, l => l.Contains("RESET rejected by dongle reason=nvs (nothing was reset)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reset_OldFirmware_UnknownCmd_AndUnknownKind_BadArg()
    {
        await using (var h = await StartAsync(configureMock: m =>
                     {
                         m.Pc = true;
                         m.PairingSupported = false;
                     }))
        {
            await WaitConnectedAsync(h);
            var client = h.CreatePipeClient();
            var response = await client.ResetDeviceAsync("pairing");
            Assert.NotNull(response);
            Assert.False(response!.Ok);
            Assert.Equal(PipeProtocol.ErrResetFailed, response.Error);
            Assert.Equal("unknown_cmd", response.Detail);
            Assert.Equal("pairing.error.unknown_cmd", PairingRules.ErrorKey(response.Error, response.Detail));
            Assert.True(h.Mock.Commissioned);
            Assert.Null(h.Mock.LastResetKind);
        }

        await using (var h = await StartAsync(configureMock: m => m.Pc = true))
        {
            await WaitConnectedAsync(h);
            var client = h.CreatePipeClient();
            var response = await client.ResetDeviceAsync("bogus");
            Assert.NotNull(response);
            Assert.False(response!.Ok);
            Assert.Equal(PipeProtocol.ErrResetFailed, response.Error);
            Assert.Equal("bad_arg", response.Detail);
            Assert.Equal(0, h.Mock.ResetCount); // rejected before sending
            Assert.True(h.Mock.Commissioned);
        }
    }

    [Fact]
    public async Task Reset_AckLostBeforeAnswer_ReturnsDisconnected_AndIsNotRetried()
    {
        // The link drops instead of RESET|ok (the dongle may have rebooted before the ack arrived). The engine must
        // NOT retry the reset: exactly one RESET frame; the result is reset_failed/disconnected (the UI reports the
        // lost connection; after the reconnect @A|PAIR decides whether the board is still paired).
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Commissioned = true;
            m.Fabrics = 1;
            m.ResetDropConnection = true;
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var response = await client.ResetDeviceAsync("pairing");

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrResetFailed, response.Error);
        Assert.Equal("disconnected", response.Detail);
        Assert.Equal("pairing.error.disconnected", PairingRules.ErrorKey(response.Error, response.Detail));
        Assert.Equal(1, h.Mock.ResetCount); // no retry
        Assert.Null(h.Mock.LastResetKind);
        Assert.True(h.Mock.Commissioned);
        var status = h.Engine.GetStatus();
        Assert.False(status.Connection.Connected);
        Assert.Contains(h.Log.Lines, l => l.Contains("RESET PAIRING failed reason=disconnected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PairStatus_NoAnswer_TimesOut_AsPairFailed()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.PairNoReply = true;
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var response = await client.GetPairingAsync();

        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal(PipeProtocol.ErrPairFailed, response.Error);
        Assert.Equal("timeout", response.Detail);
        Assert.Equal("pairing.error.timeout", PairingRules.ErrorKey(response.Error, response.Detail));
    }

    [Fact]
    public async Task PairOpen_IsRefusedWhileTheFlashLockIsHeld()
    {
        await using var h = await StartAsync(configureMock: m => m.Pc = true);
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();
        var lockResponse = await client.SetFlashBusyAsync(true);
        Assert.True(lockResponse?.Ok == true, lockResponse?.Error + " " + lockResponse?.Detail);
        try
        {
            var response = await client.PairOpenAsync();
            Assert.NotNull(response);
            Assert.False(response!.Ok);
            Assert.Equal(PipeProtocol.ErrBusy, response.Error);
            Assert.Equal("flash_in_progress", response.Detail);
            Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|PAIR|OPEN", StringComparison.Ordinal));
            Assert.Contains(h.Log.Lines, l => l.Contains("PAIR OPEN refused: board firmware is being flashed (flash lock)", StringComparison.Ordinal));

            var reset = await client.ResetDeviceAsync("pairing");
            Assert.False(reset!.Ok);
            Assert.Equal(PipeProtocol.ErrBusy, reset.Error);
            Assert.Equal("flash_in_progress", reset.Detail);
            Assert.Equal(0, h.Mock.ResetCount);
        }
        finally
        {
            await client.SetFlashBusyAsync(false);
        }
    }

    [Fact]
    public async Task PairAndReset_WithoutLink_ReturnNotConnected()
    {
        await using var h = await StartAsync(startMock: false);
        var client = h.CreatePipeClient();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected == false, 1000));

        var status = await client.GetPairingAsync();
        Assert.False(status!.Ok);
        Assert.Equal(PipeProtocol.ErrNotConnected, status.Error);
        Assert.Equal("pairing.error.not_connected", PairingRules.ErrorKey(status.Error, status.Detail));

        var open = await client.PairOpenAsync();
        Assert.False(open!.Ok);
        Assert.Equal(PipeProtocol.ErrNotConnected, open.Error);

        var reset = await client.ResetDeviceAsync("pairing");
        Assert.False(reset!.Ok);
        Assert.Equal(PipeProtocol.ErrNotConnected, reset.Error);
    }

    [Fact]
    public async Task SelectFailure_SetsLastError_AndASuccessfulSelectClearsIt()
    {
        // v0.6.0 (nit N1 of 0.5.0): lastError is cleared by the next successful operation.
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
            m.RejectSelectReason = "internal";
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var failed = await client.SelectModeAsync(5);
        Assert.False(failed!.Ok);
        var lastError = h.Engine.GetStatus().LastError ?? string.Empty;
        Assert.True(lastError.Contains("select failed: sel=5", StringComparison.Ordinal), $"LastError=[{lastError}] failed.Error=[{failed.Error}] failed.Detail=[{failed.Detail}] log: {string.Join(" | ", h.Log.Lines.Where(l => l.Contains("SELECT", StringComparison.Ordinal)))}");

        h.Mock.RejectSelectReason = null;
        var ok = await client.SelectModeAsync(6);
        Assert.True(ok!.Ok, ok.Error + " " + ok.Detail);
        Assert.Null(h.Engine.GetStatus().LastError);
        Assert.Equal(6, h.Mock.Selected);
    }

    [Fact]
    public async Task PairOpenSuccess_ClearsStaleLastError()
    {
        // v0.7.0 (0.6.0 review N1): a successful PAIR|OPEN clears the stale lastError shown in status (like SELECT/RESET).
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
            m.RejectSelectReason = "internal";
        });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var failed = await client.SelectModeAsync(5);
        Assert.False(failed!.Ok);
        Assert.Contains("select failed: sel=5", h.Engine.GetStatus().LastError ?? string.Empty);

        var open = await client.PairOpenAsync();
        Assert.NotNull(open);
        Assert.True(open!.Ok, open.Error + " " + open.Detail);
        Assert.True(h.Mock.PairingWindow);
        Assert.Null(h.Engine.GetStatus().LastError);

        // A failed open does NOT clear it (the error is real); the next successful open clears it again.
        h.Mock.RejectPairOpenReason = "internal";
        var rejected = await client.PairOpenAsync();
        Assert.False(rejected!.Ok);
        Assert.Equal("internal", rejected.Detail);
        h.Mock.RejectPairOpenReason = null;
        var ok = await client.PairOpenAsync();
        Assert.True(ok!.Ok, ok.Error + " " + ok.Detail);
        Assert.Null(h.Engine.GetStatus().LastError);
    }

    [Fact]
    public async Task PairOpenAndReset_AreRefused_WhileOtaIsInProgress()
    {
        // v0.7.0 (0.6.0 review N1): the OTA-busy gate for PAIR|OPEN and RESET|… — the firmware does not block
        // PAIR/RESET during an OTA (0.6.0 N8), so the engine must: a reset would reboot the dongle mid-update.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.7.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var h = await StartAsync(
            configureMock: m =>
            {
                m.Pc = true;
                m.FirmwareVersion = "0.7.0";
                m.Ota = true;
                m.OtaChunk = 128;
                m.OtaWindow = 0; // stop-and-wait: the first DATA is accepted silently and never ACKed → ack_timeout
                m.OtaStallData = true; // the update hangs waiting for ACKs → still in progress during the checks
            },
            configureOptions: o =>
            {
                o.OtaBeginTimeout = TimeSpan.FromMilliseconds(700);
                o.OtaAckTimeout = TimeSpan.FromMilliseconds(400);
                o.OtaMaxRetries = 1;
                o.OtaEndTimeout = TimeSpan.FromMilliseconds(1000);
                o.OtaReconnectTimeout = TimeSpan.FromSeconds(3);
            });
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var start = await client.OtaStartAsync(path, "0.7.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, start.Error + " " + start.Detail);
        Assert.True(h.Engine.GetOtaStatus().InProgress);

        var open = await client.PairOpenAsync();
        Assert.NotNull(open);
        Assert.False(open!.Ok);
        Assert.Equal(PipeProtocol.ErrBusy, open.Error);
        Assert.Equal("ota_in_progress", open.Detail);
        Assert.Contains("firmware update (OTA) is in progress", h.Log.All);
        Assert.False(h.Mock.PairingWindow);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|PAIR|OPEN", StringComparison.Ordinal));

        var reset = await client.ResetDeviceAsync("pairing");
        Assert.NotNull(reset);
        Assert.False(reset!.Ok);
        Assert.Equal(PipeProtocol.ErrBusy, reset.Error);
        Assert.Equal("ota_in_progress", reset.Detail);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|RESET|", StringComparison.Ordinal));

        // Let the stalled OTA finish (ack_timeout): the gate is released afterwards, nothing was reset.
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline && h.Engine.GetOtaStatus().InProgress)
        {
            await Task.Delay(40);
        }

        Assert.False(h.Engine.GetOtaStatus().InProgress);
        Assert.Equal("ack_timeout", h.Engine.GetOtaStatus().Error);
        Assert.Equal(1, h.Mock.Fabrics);
        var open2 = await client.PairOpenAsync();
        Assert.NotNull(open2);
        Assert.True(open2!.Ok, open2.Error + " " + open2.Detail);
        Assert.True(h.Mock.PairingWindow);
    }

    /// <summary>Wraps the TCP dev provider and reports another transport name (the engine's USB-only rule for
    /// @A|RESET|FULL is based on the active transport: "wifi" must be refused, "usb"/"tcp(dev)" allowed).</summary>
    private sealed class TransportOverrideProvider : IDongleLinkProvider
    {
        private readonly IDongleLinkProvider _inner;
        private readonly string _transport;

        public TransportOverrideProvider(IDongleLinkProvider inner, string transport)
        {
            _inner = inner;
            _transport = transport;
        }

        public string? LastAttemptDetail => _inner.LastAttemptDetail;
        public string TransportName => _transport;
        public IByteChannel? TryOpen(AgentConfig config, CancellationToken ct) => _inner.TryOpen(config, ct);
    }
}
