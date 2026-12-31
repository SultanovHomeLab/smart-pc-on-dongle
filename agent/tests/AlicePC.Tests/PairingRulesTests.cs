using AlicePC.Agent;
using AlicePC.Localization;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.6.0: pure UI rules of the "Pairing" tab / Status pairing block — tolerant parsing, firmware/transport
/// gates, state and error text keys, the auto-QR rule — plus the L10n catalogue checks for the new pairing texts
/// (RU/EN, simple wording: no Matter/fabric/endpoint/NVS/token jargon in the main UI). No WinForms, no dongle.
/// </summary>
public class PairingRulesTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("yes", true)]
    [InlineData("on", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("no", false)]
    [InlineData("off", false)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("maybe", null)]
    public void ParseBool_IsTolerant(string? raw, bool? expected) => Assert.Equal(expected, PairingRules.ParseBool(raw));

    [Fact]
    public void FirmwareGates()
    {
        // Pairing/reset from the app: firmware 0.6.0+. Unknown/empty is "try it" (the dongle answers unknown_cmd if old).
        foreach (var fw in new[] { "0.6.0", "0.6.1", "0.7.0", "1.0.0", "0.6.0-rc.1", "0.6.0+abc" })
        {
            Assert.True(PairingRules.IsPairingFirmwareSupported(fw), fw);
        }

        foreach (var fw in new[] { "0.5.0", "0.5.2", "0.4.2", "0.4.0", "0.3.4" })
        {
            Assert.False(PairingRules.IsPairingFirmwareSupported(fw), fw);
        }

        Assert.True(PairingRules.IsPairingFirmwareSupported(null));
        Assert.True(PairingRules.IsPairingFirmwareSupported(""));
        Assert.True(PairingRules.IsPairingFirmwareSupported("unknown"));

        // Status mode radios: firmware 0.5.0+ (nit N2 of 0.5.0).
        foreach (var fw in new[] { "0.5.0", "0.5.1", "0.5.2", "0.6.0", "0.5.0-test" })
        {
            Assert.True(PairingRules.IsModeSelectionFirmwareSupported(fw), fw);
        }

        foreach (var fw in new[] { "0.4.2", "0.4.0", "0.3.4", "0.1.0" })
        {
            Assert.False(PairingRules.IsModeSelectionFirmwareSupported(fw), fw);
        }

        Assert.True(PairingRules.IsModeSelectionFirmwareSupported(null));
    }

    [Fact]
    public void CanResetFull_IsUsbOnly_DevLinkAllowed_WifiRefused()
    {
        Assert.True(PairingRules.CanResetFull("usb"));
        Assert.True(PairingRules.CanResetFull("USB"));
        Assert.True(PairingRules.CanResetFull("tcp(dev)")); // dev console / demo mock = USB-equivalent
        Assert.False(PairingRules.CanResetFull("wifi"));
        Assert.False(PairingRules.CanResetFull("WiFi"));
        Assert.False(PairingRules.CanResetFull(null));
        Assert.False(PairingRules.CanResetFull(""));
    }

    [Fact]
    public void StateKey_CoversAllStates()
    {
        var paired = new PairingInfo { Supported = true, Commissioned = true, Fabrics = 1, WindowOpen = false, RemainingSeconds = 0 };
        Assert.Equal("pairing.state.commissioned", PairingRules.StateKey(paired, false, false, true));

        var notPaired = new PairingInfo { Supported = true, Commissioned = false, Fabrics = 0, WindowOpen = false, RemainingSeconds = 0 };
        Assert.Equal("pairing.state.notCommissioned", PairingRules.StateKey(notPaired, false, false, true));

        var open = new PairingInfo { Supported = true, Commissioned = false, WindowOpen = true, RemainingSeconds = 600 };
        Assert.Equal("pairing.state.windowOpen", PairingRules.StateKey(open, false, false, true));
        open.RemainingSeconds = 0;
        Assert.Equal("pairing.state.windowOpenNoRemaining", PairingRules.StateKey(open, false, false, true));

        var old = new PairingInfo { Supported = false, Reason = "unknown_cmd" };
        Assert.Equal("pairing.oldFirmware", PairingRules.StateKey(old, false, false, true));

        var unknown = new PairingInfo { Supported = true };
        Assert.Equal("pairing.state.unknown", PairingRules.StateKey(unknown, false, false, true));

        // Offline: "restarting" while the dongle reboots after a successful reset, otherwise "offline".
        Assert.Equal("pairing.state.restarting", PairingRules.StateKey(null, offline: true, afterResetOk: true, loaded: true));
        Assert.Equal("pairing.state.offline", PairingRules.StateKey(null, offline: true, afterResetOk: false, loaded: true));
        Assert.Equal("pairing.state.loading", PairingRules.StateKey(null, offline: false, afterResetOk: false, loaded: false));
        Assert.Equal("pairing.state.unknown", PairingRules.StateKey(null, offline: false, afterResetOk: false, loaded: true));
    }

    [Fact]
    public void ErrorKey_MapsPipeErrors_AndDongleReasonsToSimpleMessages()
    {
        Assert.Equal("pairing.error.unknown_cmd", PairingRules.ErrorKey(PipeProtocol.ErrPairFailed, "unknown_cmd"));
        Assert.Equal("pairing.error.unknown_cmd", PairingRules.ErrorKey(PipeProtocol.ErrResetFailed, "unknown_cmd"));
        Assert.Equal("pairing.error.usb_only", PairingRules.ErrorKey(PipeProtocol.ErrResetFailed, "usb_only"));
        Assert.Equal("pairing.error.nvs", PairingRules.ErrorKey(PipeProtocol.ErrResetFailed, "nvs"));
        Assert.Equal("pairing.error.not_ready", PairingRules.ErrorKey(PipeProtocol.ErrPairFailed, "not_ready"));
        Assert.Equal("pairing.error.bad_arg", PairingRules.ErrorKey(PipeProtocol.ErrResetFailed, "bad_arg"));
        Assert.Equal("pairing.error.internal", PairingRules.ErrorKey(PipeProtocol.ErrPairFailed, "internal"));
        Assert.Equal("pairing.error.timeout", PairingRules.ErrorKey(PipeProtocol.ErrPairFailed, "timeout"));
        Assert.Equal("pairing.error.timeout", PairingRules.ErrorKey(PipeProtocol.ErrNoResponse, null));
        Assert.Equal("pairing.error.disconnected", PairingRules.ErrorKey(PipeProtocol.ErrResetFailed, "disconnected"));
        Assert.Equal("pairing.error.disconnected", PairingRules.ErrorKey(PipeProtocol.ErrResetFailed, "reconnected"));
        Assert.Equal("pairing.error.disconnected", PairingRules.ErrorKey(PipeProtocol.ErrPairFailed, "write_failed"));
        Assert.Equal("pairing.error.not_connected", PairingRules.ErrorKey(PipeProtocol.ErrNotConnected, "not_connected"));
        Assert.Equal("pairing.error.busy", PairingRules.ErrorKey(PipeProtocol.ErrBusy, "flash_in_progress"));
        Assert.Equal("pairing.error.busy", PairingRules.ErrorKey(PipeProtocol.ErrBusy, "ota_in_progress"));
        Assert.Equal("pairing.error.busy", PairingRules.ErrorKey(PipeProtocol.ErrResetFailed, "pair_in_progress"));
        Assert.Equal("pairing.error.generic", PairingRules.ErrorKey(PipeProtocol.ErrInternal, null));
        Assert.Equal("pairing.error.generic", PairingRules.ErrorKey(null, null));
    }

    [Fact]
    public void ShouldAutoShowQr_Rules()
    {
        // A successful open/reset always shows the QR.
        Assert.True(PairingRules.ShouldAutoShowQr(null, afterResetOk: true));
        // No state yet / old firmware → no QR.
        Assert.False(PairingRules.ShouldAutoShowQr(null, afterResetOk: false));
        Assert.False(PairingRules.ShouldAutoShowQr(new PairingInfo { Supported = false, Reason = "unknown_cmd" }, afterResetOk: false));
        // Window open → QR.
        Assert.True(PairingRules.ShouldAutoShowQr(new PairingInfo { Supported = true, Commissioned = true, WindowOpen = true, RemainingSeconds = 900 }, afterResetOk: false));
        // Not paired (fresh board or after a reset) → QR.
        Assert.True(PairingRules.ShouldAutoShowQr(new PairingInfo { Supported = true, Commissioned = false, WindowOpen = false }, afterResetOk: false));
        // Paired, window closed → no QR.
        Assert.False(PairingRules.ShouldAutoShowQr(new PairingInfo { Supported = true, Commissioned = true, WindowOpen = false }, afterResetOk: false));
    }

    [Fact]
    public void V060_PairingUiKeys_AreLocalized_AndSimple_NoTechnicalJargon()
    {
        // v0.6.0 (65): every new key exists in RU and EN; the main pairing UI texts are simple: no Matter /
        // fabric / endpoint / NVS / token / OTA / manifest / flasher jargon (technical details stay in the log and the
        // Details box). Keys that intentionally mention the required firmware "0.6.0" or USB/Wi-Fi/QR are included.
        var keys = new[]
        {
            "tab.pairing", "pairing.section", "pairing.hint",
            "pairing.state.loading", "pairing.state.commissioned", "pairing.state.notCommissioned",
            "pairing.state.windowOpen", "pairing.state.windowOpenNoRemaining", "pairing.state.unknown",
            "pairing.state.offline", "pairing.state.restarting", "pairing.state.unknownSub", "pairing.state.unpairedSub",
            "pairing.commissionedSub",
            "pairing.btnOpen", "pairing.btnShowQr", "pairing.btnRefresh", "pairing.btnResetPairing", "pairing.btnResetFull", "pairing.btnGoUpdate",
            "pairing.qr.title", "pairing.qr.code", "pairing.qr.hint", "pairing.qr.note",
            "pairing.openOk", "pairing.openFailed", "pairing.resetPairingOk", "pairing.resetPairingFailed",
            "pairing.resetFullOk", "pairing.resetFullFailed", "pairing.fullUsbOnlyHint",
            "pairing.oldFirmware", "pairing.oldFirmwareHint", "pairing.busyHint",
            "pairing.confirm.titlePairing", "pairing.confirm.textPairing", "pairing.confirm.titleFull",
            "pairing.confirm.textFull", "pairing.confirm.yes",
            "pairing.error.commissioned", "pairing.error.unknown_cmd", "pairing.error.usb_only", "pairing.error.nvs", "pairing.error.not_ready",
            "pairing.error.bad_arg", "pairing.error.internal", "pairing.error.not_connected",
            "pairing.error.disconnected", "pairing.error.busy", "pairing.error.timeout", "pairing.error.generic",
            "status.pairing.section", "status.pairing.code", "status.pairing.hint", "status.pairing.note",
            "status.modes.oldFirmwareHint",
        };

        foreach (var key in keys)
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("ru", key)), $"RU empty {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("en", key)), $"EN empty {key}");
        }

        var forbidden = new[]
        {
            "matter", "fabric", "endpoint", "nvs", "токен", "token", "ota=", "sha-256", "sha256",
            "манифест", "manifest", "флешер", "flasher", "bootloader", "загрузчик", "alicepc",
        };
        foreach (var key in keys)
        {
            foreach (var lang in new[] { "ru", "en" })
            {
                var text = L10n.Get(lang, key);
                foreach (var word in forbidden)
                {
                    Assert.False(text.Contains(word, StringComparison.OrdinalIgnoreCase), $"{lang} '{key}' must not contain '{word}': {text}");
                }
            }
        }

        // The "bulbs" hint is the only key that mentions lamps/renaming; pairing texts never do.
        foreach (var key in keys)
        {
            if (key == "status.modes.renameHint")
            {
                continue;
            }

            Assert.False(L10n.Get("ru", key).Contains("ламп", StringComparison.OrdinalIgnoreCase), $"ru '{key}' must not mention lamps");
            Assert.False(L10n.Get("en", key).Contains("lamp", StringComparison.OrdinalIgnoreCase), $"en '{key}' must not mention lamps");
        }

        // Simple, meaningful wording on the key user-facing texts.
        Assert.Contains("15", L10n.Get("ru", "pairing.confirm.textPairing"));
        Assert.Contains("сохраняются", L10n.Get("ru", "pairing.confirm.textPairing"));
        Assert.Contains("QR", L10n.Get("ru", "pairing.confirm.textPairing"));
        Assert.Contains("Wi‑Fi", L10n.Get("ru", "pairing.confirm.textPairing"));
        Assert.Contains("kept", L10n.Get("en", "pairing.confirm.textPairing"));
        Assert.Contains("QR", L10n.Get("en", "pairing.confirm.textPairing"));
        Assert.Contains("Wi‑Fi", L10n.Get("en", "pairing.confirm.textPairing"));

        Assert.Contains("как из коробки", L10n.Get("ru", "pairing.confirm.textFull"));
        Assert.Contains("USB", L10n.Get("ru", "pairing.confirm.textFull"));
        Assert.Contains("QR", L10n.Get("ru", "pairing.confirm.textFull"));
        Assert.Contains("like new", L10n.Get("en", "pairing.confirm.textFull"));
        Assert.Contains("USB", L10n.Get("en", "pairing.confirm.textFull"));
        Assert.Contains("QR", L10n.Get("en", "pairing.confirm.textFull"));

        Assert.Contains("USB", L10n.Get("ru", "pairing.fullUsbOnlyHint"));
        Assert.Contains("USB", L10n.Get("en", "pairing.fullUsbOnlyHint"));
        Assert.Contains("0.6.0", L10n.Get("ru", "pairing.oldFirmware"));
        Assert.Contains("0.6.0", L10n.Get("en", "pairing.oldFirmware"));
        Assert.Contains("0.6.0", L10n.Get("ru", "pairing.oldFirmwareHint"));
        Assert.Contains("0.6.0", L10n.Get("en", "pairing.oldFirmwareHint"));
        Assert.Contains("USB", L10n.Get("ru", "pairing.error.usb_only"));
        Assert.Contains("0.6.0", L10n.Get("ru", "pairing.error.unknown_cmd"));
        Assert.Contains("{0}", L10n.Get("ru", "pairing.state.windowOpen"));
        Assert.Contains("{0}", L10n.Get("en", "pairing.state.windowOpen"));
        Assert.Contains("{0}", L10n.Get("ru", "status.pairing.code"));
        Assert.Contains("{0}", L10n.Get("en", "status.pairing.code"));
        Assert.Contains("QR", L10n.Get("ru", "status.pairing.hint"));
        Assert.Contains("QR", L10n.Get("en", "status.pairing.hint"));
        Assert.Contains("QR", L10n.Get("ru", "status.pairing.note"));
        Assert.Contains("QR", L10n.Get("en", "status.pairing.note"));

        // Status pairing block: the permanent code/QR are the embedded constants; the texts must not contradict that.
        Assert.Contains("постоянные", L10n.Get("ru", "status.pairing.note"));
        Assert.Contains("permanent", L10n.Get("en", "status.pairing.note"));
    }

    [Fact]
    public void V071_StatusCardAndCollapsibleDetailsKeys_AreLocalized_AndPlain()
    {
        // v0.7.1: the Pairing tab got a status card ("Checking the state…"), unpaired/unknown sub-lines, a
        // "Show QR" label for the open window and an "Open the Update tab" button for old firmware. RU/EN, plain words.
        foreach (var key in new[] { "pairing.btnShowQr", "pairing.btnGoUpdate", "pairing.state.unpairedSub", "pairing.state.unknownSub" })
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("ru", key)), $"RU empty {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("en", key)), $"EN empty {key}");
        }

        Assert.Contains("QR", L10n.Get("ru", "pairing.btnShowQr"));
        Assert.Contains("QR", L10n.Get("en", "pairing.btnShowQr"));
        Assert.Contains("Обновление", L10n.Get("ru", "pairing.btnGoUpdate"));
        Assert.Contains("Update", L10n.Get("en", "pairing.btnGoUpdate"));
        Assert.Contains("15", L10n.Get("ru", "pairing.state.unpairedSub"));
        Assert.Contains("15", L10n.Get("en", "pairing.state.unpairedSub"));
        Assert.Contains("QR", L10n.Get("ru", "pairing.state.unpairedSub"));
        Assert.Contains("QR", L10n.Get("en", "pairing.state.unpairedSub"));

        // "Checking the state…" (never an empty card) while the first @A|PAIR answer has not arrived.
        Assert.Contains("Проверка состояния", L10n.Get("ru", "pairing.state.loading"));
        Assert.Contains("Checking the state", L10n.Get("en", "pairing.state.loading"));

        // Status scheduled-action banner: the countdown line ("Scheduled: Hibernate in 7 s") and the cancel button are
        // the existing texts; the banner lives in the top Status block (see SettingsForm).
        Assert.Contains("Запланировано", L10n.Get("ru", "settings.power.countdown"));
        Assert.Contains("Scheduled", L10n.Get("en", "settings.power.countdown"));
        Assert.Contains("Отменить", L10n.Get("ru", "settings.power.cancel"));
        Assert.Contains("Cancel", L10n.Get("en", "settings.power.cancel"));
    }

    [Fact]
    public void V072_PairingDetailsRemoved_AndUpdateSourceUiRetiredIn077()
    {
        // v0.7.2: the "Details" block of the Pairing tab was removed from the UI (user decision) — its keys
        // are gone; the technical log of the pairing actions goes to tray.log (LogPairDetail).
        Assert.False(L10n.HasKey("ru", "pairing.details"));
        Assert.False(L10n.HasKey("en", "pairing.details"));
        Assert.False(L10n.HasKey("ru", "pairing.detailsEmpty"));
        Assert.False(L10n.HasKey("en", "pairing.detailsEmpty"));

        // v0.7.7 (; user decisions 31.12 11:04–11:30): the GitHub repository is the update source — the
        // "Update location" row, its field and the "Browse…" button are gone from the Update tab, so their keys are
        // gone too. The idle hint and the new availability line / "Update agent" strings replace them; "Update from
        // file…" stays. The log text box is gone as well (results go to the status line, progress, dialogs and log).
        foreach (var key in new[] { "update.source", "update.sourcePlaceholder", "update.sourceNote", "update.sourceMissing", "update.browse", "update.browseDescription" })
        {
            Assert.False(L10n.HasKey("ru", key), $"RU should no longer have {key}");
            Assert.False(L10n.HasKey("en", key), $"EN should no longer have {key}");
        }

        foreach (var key in new[] { "update.idle", "update.hint", "update.checking", "update.available", "update.allUpToDate", "update.agentApply", "update.agentConfirm", "update.fromFile", "update.check" })
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("ru", key)), $"RU empty {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("en", key)), $"EN empty {key}");
        }

        // The Update hint/idle text now describes the repository check and no longer points at "Browse…".
        Assert.Contains("Проверить обновления", L10n.Get("ru", "update.idle"));
        Assert.Contains("Check for updates", L10n.Get("en", "update.idle"));
        Assert.Contains("репозитори", L10n.Get("ru", "update.idle"));
        Assert.Contains("repository", L10n.Get("en", "update.idle"));
        Assert.DoesNotContain("Обзор", L10n.Get("ru", "update.idle"));
        Assert.DoesNotContain("Browse", L10n.Get("en", "update.idle"));
        Assert.DoesNotContain("Обзор", L10n.Get("ru", "update.hint"));
        Assert.DoesNotContain("Browse", L10n.Get("en", "update.hint"));
        // The built-in image is for the board wizard, not for OTA — the board wizard strings stay.
        // v0.7.9 (UX): ONE wizard button for both modes ("Flash or restore the board…") instead of the old
        // "Flash a new board" + "Restore my board" pair; the mode is chosen inside the wizard (flash.modeNew/modeRecovery).
        Assert.Contains("Прошить или восстановить плату", L10n.Get("ru", "flash.btn"));
        Assert.Contains("Flash or restore the board", L10n.Get("en", "flash.btn"));
        Assert.False(L10n.HasKey("ru", "flash.btnNew"));
        Assert.False(L10n.HasKey("en", "flash.btnNew"));
        Assert.False(L10n.HasKey("ru", "flash.btnRecovery"));
        Assert.False(L10n.HasKey("en", "flash.btnRecovery"));
        // "Update from file…" stays as the manual firmware path.
        Assert.Contains("Обновить из файла", L10n.Get("ru", "update.fromFile"));
        Assert.Contains("Update from file", L10n.Get("en", "update.fromFile"));
    }

    [Fact]
    public void V073_CommissionedOpenBlocked_ErrorMapped_AndTerminologySopryazhenie()
    {
        // v0.7.3: @A|PAIR|OPEN is only for an unpaired dongle or an already open window ("Show QR", idempotent).
        // On an already paired dongle with a closed window the button is disabled and no frame is sent: firmware
        // 0.6.0–0.7.1 rebooted without opening a usable window (live 0.7.1, USB: PAIR OPEN failed reason=disconnected) and
        // BLE advertising is off after commissioning; firmware 0.7.2+ answers ERR|cmd=PAIR|reason=commissioned, which is
        // mapped to the same "already paired — use Reset pairing" hint (not an error). Re-pairing goes through Reset.
        Assert.False(PairingRules.CanOpenPairingWindow(commissioned: true, windowOpen: false));
        Assert.True(PairingRules.CanOpenPairingWindow(commissioned: true, windowOpen: true));   // "Show QR" — safe, already=1
        Assert.True(PairingRules.CanOpenPairingWindow(commissioned: false, windowOpen: false)); // unpaired — as before
        Assert.True(PairingRules.CanOpenPairingWindow(commissioned: false, windowOpen: true));
        Assert.True(PairingRules.CanOpenPairingWindow(commissioned: null, windowOpen: false));  // unknown → try as before
        Assert.True(PairingRules.CanOpenPairingWindow(commissioned: null, windowOpen: null));
        Assert.False(PairingRules.CanOpenPairingWindow(commissioned: true, windowOpen: null));  // paired, window not known to be open → do not send OPEN

        Assert.Equal("pairing.error.commissioned", PairingRules.ErrorKey(null, "commissioned"));
        Assert.Equal("pairing.error.commissioned", PairingRules.ErrorKey("pair_failed", "commissioned"));
        Assert.Equal("pairing.error.commissioned", PairingRules.ErrorKey(null, " Commissioned "));

        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in new[] { "pairing.commissionedSub", "pairing.error.commissioned" })
            {
                Assert.True(L10n.HasKey(lang, key), $"{lang} missing {key}");
                Assert.False(string.IsNullOrWhiteSpace(L10n.Get(lang, key)), $"{lang} empty {key}");
            }
        }

        // The hint: already paired → use "Reset pairing"; the window opens automatically after the reboot. The error
        // mapping uses the very same text (the user sees the hint, not an "error").
        var ruHint = L10n.Get("ru", "pairing.commissionedSub");
        Assert.Contains("уже сопряжён", ruHint);
        Assert.Contains("Сбросить сопряжение", ruHint);
        Assert.Contains("после перезагрузки", ruHint);
        Assert.Equal(ruHint, L10n.Get("ru", "pairing.error.commissioned"));
        Assert.Contains("already paired", L10n.Get("en", "pairing.commissionedSub"));
        Assert.Contains("Reset pairing", L10n.Get("en", "pairing.commissionedSub"));
        Assert.Equal(L10n.Get("en", "pairing.commissionedSub"), L10n.Get("en", "pairing.error.commissioned"));

        // Terminology (user decision): Russian UI says "сопряжение" everywhere, never "спаривание".
        Assert.Equal("Включить режим сопряжения и показать QR", L10n.Get("ru", "pairing.btnOpen"));
        Assert.Contains("Режим сопряжения", L10n.Get("ru", "pairing.openOk"));
        foreach (var pair in L10n.Catalog("ru").Where(p => p.Key.StartsWith("pairing.", StringComparison.Ordinal)))
        {
            Assert.False(pair.Value.Contains("спарив", StringComparison.OrdinalIgnoreCase), $"ru '{pair.Key}' still says 'спарив…': {pair.Value}");
        }
    }

    [Fact]
    public void V075_ShowQrWhenWindowAlreadyOpen_DoesNotSendOpen()
    {
        // v0.7.5 (; N1 of the 0.7.4 review): when the pairing window is already open the primary button says
        // "Show QR" and must NOT send @A|PAIR|OPEN: the dongle is already advertising. Firmware 0.7.2+ answers
        // ERR|cmd=PAIR|reason=commissioned on a paired dongle, and 0.7.1 could not be trusted to keep the link alive
        // in the commissioned=1 && window=1 state. OPEN is still sent only for an unpaired/unknown dongle whose window
        // is not known to be open.
        Assert.False(PairingRules.ShouldSendOpenOnClick(commissioned: true, windowOpen: true));  // paired + window → Show QR only
        Assert.False(PairingRules.ShouldSendOpenOnClick(commissioned: false, windowOpen: true)); // unpaired + window → Show QR only
        Assert.False(PairingRules.ShouldSendOpenOnClick(commissioned: null, windowOpen: true));  // unknown + window → Show QR only
        Assert.False(PairingRules.ShouldSendOpenOnClick(commissioned: true, windowOpen: false)); // blocked (button disabled)
        Assert.False(PairingRules.ShouldSendOpenOnClick(commissioned: true, windowOpen: null));  // blocked (paired, window unknown)

        Assert.True(PairingRules.ShouldSendOpenOnClick(commissioned: false, windowOpen: false));  // unpaired, closed → OPEN
        Assert.True(PairingRules.ShouldSendOpenOnClick(commissioned: false, windowOpen: null));   // unpaired, window unknown → OPEN
        Assert.True(PairingRules.ShouldSendOpenOnClick(commissioned: null, windowOpen: false));   // unknown → try as before
        Assert.True(PairingRules.ShouldSendOpenOnClick(commissioned: null, windowOpen: null));

        // The button itself stays available while the window is open (it shows the QR); only the click action differs.
        Assert.True(PairingRules.CanOpenPairingWindow(commissioned: false, windowOpen: true));
        Assert.True(PairingRules.CanOpenPairingWindow(commissioned: true, windowOpen: true));
        Assert.False(PairingRules.CanOpenPairingWindow(commissioned: true, windowOpen: false));

        // The "Show QR" caption is unchanged; the window=1 path is driven by the state, not by an OPEN frame.
        Assert.Equal("Показать QR", L10n.Get("ru", "pairing.btnShowQr"));
        Assert.Equal("Show QR", L10n.Get("en", "pairing.btnShowQr"));
    }
}
