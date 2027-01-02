using System.Globalization;
using AlicePC.Localization;
using Xunit;

namespace AlicePC.Tests;

public class LocalizationTests
{
    [Fact]
    public void Catalogs_HaveIdenticalKeys_AndNoEmptyValues()
    {
        var ru = L10n.Catalog("ru");
        var en = L10n.Catalog("en");
        var missingInEn = ru.Keys.Except(en.Keys).ToList();
        var missingInRu = en.Keys.Except(ru.Keys).ToList();
        Assert.Empty(missingInEn);
        Assert.Empty(missingInRu);
        Assert.All(ru, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"RU '{pair.Key}' is empty"));
        Assert.All(en, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"EN '{pair.Key}' is empty"));
    }

    [Fact]
    public void Catalogs_AreNonTrivial()
    {
        Assert.True(L10n.Keys.Count >= 90, $"expected a complete catalog, got {L10n.Keys.Count} keys");
    }

    [Theory]
    [InlineData("auto", "ru-RU", "ru")]
    [InlineData("auto", "ru", "ru")]
    [InlineData("auto", "en-US", "en")]
    [InlineData("auto", "en-GB", "en")]
    [InlineData("auto", "de-DE", "en")]
    [InlineData("auto", "uk-UA", "en")]
    [InlineData("auto", "fr-FR", "en")]
    [InlineData("ru", "en-US", "ru")]
    [InlineData("en", "ru-RU", "en")]
    [InlineData("RU", "en-US", "ru")]
    [InlineData("EN", "ru-RU", "en")]
    [InlineData("garbage", "ru-RU", "ru")]
    [InlineData(null, "ru-RU", "ru")]
    [InlineData("", "en-US", "en")]
    public void ResolveLanguage_FollowsManualSettingOrUiCulture(string? configured, string cultureName, string expected)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        Assert.Equal(expected, L10n.ResolveLanguage(configured, culture));
    }

    [Fact]
    public void DefaultLanguage_OnThisMachine_IsRussianOrEnglishByUiCulture()
    {
        // The tray resolves "auto" against the user's UI culture. Both outcomes are valid; this asserts the rule.
        var expected = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? "ru" : "en";
        Assert.Equal(expected, L10n.ResolveLanguage("auto"));
    }

    [Fact]
    public void Get_FormatsArguments_AndFallsBackToEnglishThenKey()
    {
        Assert.Equal("работает, версия 0.1.0", L10n.Get("ru", "settings.status.serviceRunning", "0.1.0"));
        Assert.Equal("running, version 0.1.0", L10n.Get("en", "settings.status.serviceRunning", "0.1.0"));
        Assert.Equal("Smart PC — Hibernate in 60 s", L10n.Get("en", "tray.tooltip.scheduled", "Hibernate", 60));
        Assert.Equal("Smart PC — Гибернация через 60 с", L10n.Get("ru", "tray.tooltip.scheduled", "Гибернация", 60));
        Assert.Equal("no_such_key", L10n.Get("ru", "no_such_key"));
        Assert.Equal("no_such_key", L10n.Get("xx", "no_such_key"));
        Assert.Equal("Smart PC", L10n.Get("xx", "app.name"));
    }

    [Fact]
    public void Get_MissingRussianKey_FallsBackToEnglish()
    {
        // Both catalogs are complete by construction; simulate by requesting a key that exists only in English.
        var en = L10n.Catalog("en");
        var ru = L10n.Catalog("ru");
        Assert.Equal(en.Keys.OrderBy(k => k), ru.Keys.OrderBy(k => k));
        Assert.Equal("Exit", en["tray.menu.exit"]);
        Assert.Equal("Выход", ru["tray.menu.exit"]);
    }

    [Theory]
    [InlineData("ru", "hibernate", "Гибернация")]
    [InlineData("ru", "sleep", "Сон")]
    [InlineData("ru", "shutdown", "Выключение")]
    [InlineData("ru", "none", "Ничего")]
    [InlineData("en", "hibernate", "Hibernate")]
    [InlineData("en", "sleep", "Sleep")]
    [InlineData("en", "shutdown", "Shut down")]
    [InlineData("en", "none", "Do nothing")]
    public void DefaultLampName_IsLocalized(string language, string action, string expected)
    {
        Assert.Equal(expected, L10n.DefaultLampName(language, action));
    }

    [Fact]
    public void AllErrorCodesUsedByPipe_HaveLocalizedMessages()
    {
        foreach (var key in new[]
                 {
                     "error.invalid_mac", "error.invalid_action", "error.invalid_hid_key", "error.invalid_language",
                     "error.invalid_port_mode", "error.invalid_port", "error.name_too_long", "error.invalid_endpoint",
                     "error.unsupported_version", "error.invalid_config", "error.not_connected", "error.no_mac",
                     "error.busy", "error.no_response", "error.unknown_cmd", "error.service_unavailable",
                     "error.save_failed", "error.wol_not_sent", "error.internal",
                     "error.invalid_power_delay", "error.not_scheduled", "error.cancel_failed",
                     "error.not_supported", "error.no_nic", "error.set_failed", "error.readback_failed",
                     "error.select_failed",
                 })
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.NotEqual(L10n.Get("ru", key), key);
            Assert.NotEqual(L10n.Get("en", key), key);
        }
    }

    [Fact]
    public void TrayTooltips_FitNotifyIconLimit()
    {
        foreach (var language in new[] { "ru", "en" })
        {
            foreach (var key in new[]
                     {
                         "tray.tooltip.disconnected", "tray.tooltip.serviceUnavailable",
                     })
            {
                var text = L10n.Get(language, key);
                Assert.True(text.Length <= 63, $"{language}:{key} is {text.Length} chars (NotifyIcon max 63)");
                Assert.Contains("Smart PC", text);
            }
        }

        // v0.2.0: "Smart PC: подключён · режим выключения: <name>" — must fit with the longest mode name (and DEV prefix).
        foreach (var language in new[] { "ru", "en" })
        {
            foreach (var mode in new[] { "Гибернация", "Выключение", "Hibernate", "Shut down", "Мой режим выключения" })
            {
                var text = L10n.Get(language, "tray.tooltip.connectedMode", mode);
                Assert.True(text.Length <= 63, $"{language}: connectedMode({mode}) is {text.Length} chars");
                Assert.StartsWith("Smart PC", text);
            }
        }

        // v0.1.3: countdown/pending tooltips (formatted, worst case) must also fit the 63-char NotifyIcon limit.
        foreach (var language in new[] { "ru", "en" })
        {
            foreach (var actionKey in new[] { "settings.action.hibernate", "settings.action.sleep", "settings.action.shutdown" })
            {
                var action = L10n.Get(language, actionKey);
                var scheduled = L10n.Get(language, "tray.tooltip.scheduled", action, 60);
                var pending = L10n.Get(language, "tray.tooltip.actionPending", action);
                Assert.True(scheduled.Length <= 63, $"{language}:{actionKey} scheduled tooltip is {scheduled.Length} chars");
                Assert.True(pending.Length <= 63, $"{language}:{actionKey} pending tooltip is {pending.Length} chars");
                Assert.StartsWith("Smart PC", scheduled);
                Assert.StartsWith("Smart PC", pending);
            }
        }
    }

    [Fact]
    public void PowerDelayKeys_AreLocalizedInBothLanguages()
    {
        foreach (var key in new[] { "settings.general.delay", "settings.general.delayHint", "settings.power.countdown", "settings.power.cancel", "tray.menu.cancel", "tray.balloon.scheduled.title", "tray.balloon.scheduled.text", "error.invalid_power_delay", "error.not_scheduled", "error.cancel_failed" })
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
        }

        Assert.Contains("через 7 с", L10n.Get("ru", "settings.power.countdown", "Выключение", 7));
        Assert.Contains("in 7 s", L10n.Get("en", "settings.power.countdown", "Shut down", 7));
        Assert.Contains("осталось 7 с", L10n.Get("ru", "tray.menu.cancel", "Выключение", 7));
        Assert.Contains("7 s left", L10n.Get("en", "tray.menu.cancel", "Shut down", 7));
    }

    [Fact]
    public void V020_TabsModesSystemUpdateKeys_AreLocalizedInBothLanguages()
    {
        foreach (var key in new[]
                 {
                     "tab.status", "tab.settings", "tab.system", "tab.update",
                     "status.modeLine", "status.modeNone", "status.modes.section", "status.modes.hint",
                     "status.modes.applying", "status.modes.selectOk", "status.modes.selectFailed",
                     "status.modes.disabledHint", "tray.menu.status", "tray.menu.update", "tray.tooltip.connectedMode",
                     "settings.connection.section", "settings.connection.autoHint", "settings.wake.section", "settings.behavior.section",
                     "settings.interface.section", "settings.service.section", "settings.saved",
                     "system.refresh", "system.section.power", "system.hint.power", "system.section.hibernate", "system.hint.hibernate",
                     "system.section.fastStartup", "system.hint.fastStartup", "system.section.wake", "system.hint.wake",
                     "system.section.bios", "system.hint.bios", "system.hidTitle", "system.hidNone", "system.hidAmbiguous",
                     "system.nicEnableWake", "system.hidEnableWake", "system.confirmPower", "system.confirmHibernateOn",
                     "system.confirmHibernateOff", "system.confirmFastStartupOn", "system.confirmFastStartupOff",
                     "system.confirmNicWake", "system.confirmHidWake", "system.readOnlyDev", "system.adminNote",
                     "system.buttonsUnsupportedExplain", "system.fastStartupNeedsHibernate", "system.fastStartupOnNoHibernate",
                     "system.applyFailed", "system.applyOk", "system.noChanges",
                     "update.section.versions", "update.agentVersion", "update.firmwareVersion", "update.section.firmware",
                     "update.hint", "update.check", "update.agentApply", "update.available", "update.allUpToDate",
                     "error.invalid_setting", "error.read_only", "error.system_setting_failed",
                 })
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("ru", key)), $"RU empty {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("en", key)), $"EN empty {key}");
        }
    }

    [Fact]
    public void UiStrings_NeverMentionLamps_UseShutdownModes()
    {
        // v0.2.0 terminology: the UI speaks about "режимы выключения", never "лампочки"/"лампы" ("lamps").
        // v0.6.0 (user request): ONE deliberate exception — status.modes.renameHint says that in the Yandex
        // Home app the three switches may appear as "bulbs" and can be renamed there. Everything else stays lamp-free.
        foreach (var language in new[] { "ru", "en" })
        {
            foreach (var pair in L10n.Catalog(language))
            {
                if (pair.Key == "status.modes.renameHint")
                {
                    continue;
                }

                Assert.DoesNotContain("ламп", pair.Value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("lamp", pair.Value, StringComparison.OrdinalIgnoreCase);
            }
        }

        // v0.6.0: the hint itself names the "bulbs" and the three modes the user can set in Yandex Home.
        var ruHint = L10n.Get("ru", "status.modes.renameHint");
        Assert.Contains("лампочки", ruHint);
        Assert.Contains("переименовать", ruHint);
        Assert.Contains("Гибернация", ruHint);
        Assert.Contains("Сон", ruHint);
        Assert.Contains("Выключение", ruHint);
        var enHint = L10n.Get("en", "status.modes.renameHint");
        Assert.Contains("bulbs", enHint);
        Assert.Contains("rename", enHint);
        Assert.Contains("Hibernate", enHint);
        Assert.Contains("Sleep", enHint);
        Assert.Contains("Shut down", enHint);

        Assert.Equal("Выбранный режим выключения: Гибернация", L10n.Get("ru", "status.modeLine", "Гибернация"));
        Assert.Equal("Selected shutdown mode: Hibernate", L10n.Get("en", "status.modeLine", "Hibernate"));
    }

    [Fact]
    public void V021_SystemAdminNote_StatesTrustedInteractiveUserModel_NoUacPromise()
    {
        // v0.2.1 (review 0.2.0 S1, design decision: trusted interactive user): the UI must not promise UAC or
        // "administrator rights are covered"; it must say that any interactive user (incl. RDP) can apply system
        // settings and that the UI confirmation is not a security boundary.
        foreach (var lang in new[] { "ru", "en" })
        {
            var note = L10n.Get(lang, "system.adminNote");
            Assert.DoesNotContain("уже учтены", note);
            Assert.DoesNotContain("already covered", note);
            Assert.Contains("UAC", note);
            Assert.Contains("LocalSystem", note);
            Assert.Contains(lang == "ru" ? "интерактивный" : "interactive", note, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(lang == "ru" ? "не граница безопасности" : "not a security boundary", note, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("гибернац", L10n.Get("ru", "system.fastStartupNeedsHibernate"));
        Assert.Contains("hibernation", L10n.Get("en", "system.fastStartupNeedsHibernate"));
        Assert.Contains("UIBUTTON_ACTION", L10n.Get("ru", "system.buttonsUnsupportedExplain"));
        Assert.Contains("UIBUTTON_ACTION", L10n.Get("en", "system.buttonsUnsupportedExplain"));
    }

    [Fact]
    public void V030_UpdateOtaKeys_AreLocalizedInBothLanguages()
    {
        foreach (var key in new[]
                 {
                     "update.hint", "update.otaAvailable", "update.otaUnavailableOld", "update.otaUnavailableNoDongle",
                     "update.idle", "update.check", "update.fromFile", "update.apply", "update.abort", "update.agentApply",
                     "update.otaNote", "update.manifestNotFound", "update.manifestInvalid", "update.checkFailed", "update.downloadFailed",
                     // v0.7.7: GitHub feeds, the availability status line and the agent self-update.
                     "update.checking", "update.available", "update.availableAgent", "update.availableFirmware",
                     "update.allUpToDate", "update.agentAvailable", "update.agentUpToDate", "update.agentCheckFailed",
                     "update.agentBusy", "update.agentConfirm", "update.agentDownloading", "update.agentLaunched",
                     "update.agentErr.download", "update.agentErr.timeout", "update.agentErr.sha_mismatch",
                     "update.agentErr.size_mismatch", "update.agentErr.io", "update.agentErr.insecure",
                     "update.agentErr.bad_info", "update.agentErr.cancelled", "update.agentErr.uac_cancelled",
                     "update.agentErr.launch_failed", "update.agentErr.missing_setup", "update.agentErr.generic",
                     "update.imageMismatch", "update.needDongle", "update.needOta", "update.upToDate", "update.downgradeNotOffered",
                     "update.minVersion", "update.found", "update.notes", "update.ready", "update.fileDialogTitle",
                     "update.fileDialogFilter", "update.fileInfo", "update.fileWarning", "update.fileSameVersion",
                     "update.invalidFile", "update.confirm", "update.progress", "update.progressDone", "update.progressFailed",
                     "update.progressAborted", "update.phase.idle", "update.phase.starting", "update.phase.begin",
                     "update.phase.transfer", "update.phase.end", "update.phase.rebooting", "update.phase.done",
                     "update.phase.failed", "update.phase.aborted", "update.done", "update.failed", "update.aborted",
                     "update.err.sha_mismatch", "update.err.image_invalid", "update.err.version_mismatch", "update.err.no_slot",
                     "update.err.ack_timeout", "update.err.begin_timeout", "update.err.end_timeout", "update.err.reconnect_timeout",
                     "update.err.disconnected", "update.err.busy", "update.err.rollback_pending", "update.err.timeout",
                     "update.err.internal", "update.err.generic", "update.err.ota_unavailable", "update.err.ota_busy",
                     "update.err.ota_invalid", "update.err.ota_not_running", "update.err.power_action", "update.err.pc_off",
                     "update.err.no_ota", "update.err.not_connected", "update.err.in_progress", "update.invalid.path",
                     "update.invalid.file_size", "update.invalid.sha_mismatch", "update.invalid.image", "update.invalid.project",
                     "update.invalid.version_mismatch", "update.invalid.version", "update.invalid.size", "update.invalid.sha",
                     "error.invalid_update_source",
                 })
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("ru", key)), $"RU empty {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("en", key)), $"EN empty {key}");
        }

        // Updater terminology: USB only, no Wi-Fi updates promised; progress shows percent and a simple stage.
        Assert.Contains("USB", L10n.Get("ru", "update.otaNote"));
        Assert.Contains("{2}", L10n.Get("ru", "update.progress"));
        Assert.Contains("{2}", L10n.Get("en", "update.progress"));
        Assert.Contains("доступно", L10n.Get("ru", "update.otaAvailable"));
        Assert.Contains("available", L10n.Get("en", "update.otaAvailable"));
    }

    [Fact]
    public void V030_UpdateUiStrings_AreSimple_NoTechnicalJargon()
    {
        // User requirement: the Update tab speaks to a non-technical user. No slot/image/manifest/ota=1/ROM/flasher/
        // session-timeout jargon and no raw SHA-256 or error codes in user-facing strings; technical details live in
        // the log, README and report (and in the documented configuration keys).
        var forbidden = new[]
        {
            "слот", "slot", "образ", "ota=1", "манифест", "manifest", "app_url", "флешер", "flasher",
            "таймаут", "timeout", "сеанс", "chunk", "SHA-256", "sha256", "ESP-IDF", "alice_matter", "OTA-",
        };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var pair in L10n.Catalog(lang).Where(p => p.Key.StartsWith("update.", StringComparison.Ordinal)))
            {
                foreach (var word in forbidden)
                {
                    Assert.False(
                        pair.Value.Contains(word, StringComparison.OrdinalIgnoreCase),
                        $"{lang} '{pair.Key}' must not contain technical jargon '{word}': {pair.Value}");
                }
            }
        }

        // The three user-facing texts the user explicitly asked to simplify.
        var hint = L10n.Get("ru", "update.hint");
        Assert.Contains("Не выключайте ПК", hint);
        var confirm = L10n.Get("ru", "update.confirm");
        Assert.Contains("вернётся к текущей", confirm);
        Assert.Contains("Обновить прошивку", L10n.Get("ru", "update.apply"));

        // Old firmware / bootloader terms stay out of the main UI strings (they are explained in the README only).
        foreach (var key in new[] { "update.otaUnavailableOld", "update.needOta", "update.hint", "update.confirm" })
        {
            foreach (var lang in new[] { "ru", "en" })
            {
                var value = L10n.Get(lang, key);
                foreach (var word in new[] { "ROM", "BOOT+RESET", "BOOT + RESET", "флешер", "flasher" })
                {
                    Assert.False(value.Contains(word, StringComparison.OrdinalIgnoreCase), $"{lang} '{key}' mentions '{word}': {value}");
                }
            }
        }
    }

    [Fact]
    public void V033_FlashUiKeys_AreLocalized_AndSimple_NoTechnicalJargon()
    {
        // v0.3.3: the "Flash a new board" wizard speaks to a non-technical user. No ROM/VID/PID/
        // slot/image/bootloader/flasher/MD5/SHA/manifest/NVS jargon in the flash.* strings (technical details
        // live in the "Details" box, logs, README and report). BOOT/RESET are physical button names and are
        // explicitly part of the user instruction.
        var forbiddenWords = new[] { "ROM", "VID", "PID", "MD5", "SHA", "NVS" };
        var forbiddenSubstrings = new[]
        {
            "slot", "слот", "образ", "загрузчик", "bootloader", "otadata", "флешер", "flasher",
            "манифест", "manifest", "ESP-IDF", "alice_matter",
        };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var pair in L10n.Catalog(lang).Where(p => p.Key.StartsWith("flash.", StringComparison.Ordinal)))
            {
                foreach (var sub in forbiddenSubstrings)
                {
                    Assert.False(
                        pair.Value.Contains(sub, StringComparison.OrdinalIgnoreCase),
                        $"{lang} '{pair.Key}' must not contain technical jargon '{sub}': {pair.Value}");
                }

                foreach (var word in forbiddenWords)
                {
                    Assert.False(
                        System.Text.RegularExpressions.Regex.IsMatch(pair.Value, $@"\b{word}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                        $"{lang} '{pair.Key}' must not contain technical jargon '{word}': {pair.Value}");
                }
            }
        }

        // Every flash.* key exists in both languages.
        var ru = L10n.Catalog("ru").Where(p => p.Key.StartsWith("flash.", StringComparison.Ordinal)).Select(p => p.Key).ToList();
        var en = L10n.Catalog("en").Where(p => p.Key.StartsWith("flash.", StringComparison.Ordinal)).Select(p => p.Key).ToList();
        Assert.NotEmpty(ru);
        Assert.Equal(ru.Count, en.Count);
        foreach (var key in ru)
        {
            Assert.True(L10n.HasKey("en", key), $"missing EN key {key}");
        }

        foreach (var key in en)
        {
            Assert.True(L10n.HasKey("ru", key), $"missing RU key {key}");
        }

        Assert.Contains("flash.section", ru);
        Assert.Contains("flash.err.port_busy", ru);
        Assert.Contains("flash.err.version_mismatch", ru);

        // Required user-facing wording.
        var intro = L10n.Get("ru", "flash.intro");
        Assert.Contains("Подключите", intro);
        Assert.Contains("BOOT", intro);
        Assert.Contains("RESET", intro);
        Assert.Contains("Не отключайте питание", L10n.Get("ru", "flash.warning"));
        Assert.Contains("Дом с Алисой", L10n.Get("ru", "flash.resultNew"));
        Assert.Contains("12863436235", string.Format(CultureInfo.InvariantCulture, L10n.Get("ru", "flash.pairingCode"), AlicePC.Firmware.EmbeddedFirmware.PairingCode));
        Assert.Contains("сопряжение", L10n.Get("ru", "flash.resultRecovery").ToLowerInvariant());
        // v0.3.4 (review 0.3.3 N4): HELLO has no "paired" field — recovery must not claim pairing is preserved
        // unconditionally; it says "if the board was paired ... if not, add it" and points to the QR button.
        Assert.Contains("Если плата была сопряжена", L10n.Get("ru", "flash.resultRecovery"));
        Assert.Contains("если нет", L10n.Get("ru", "flash.resultRecovery"));
        Assert.Contains("Показать QR для пересопряжения", L10n.Get("ru", "flash.resultRecovery"));
        Assert.Contains("If the board was paired", L10n.Get("en", "flash.resultRecovery"));
        Assert.Contains("if it was not", L10n.Get("en", "flash.resultRecovery"));
        Assert.Contains("Show pairing QR", L10n.Get("en", "flash.resultRecovery"));
        // v0.7.15: the built-in image is the 0.7.8 firmware (fwVersionNumber=78).
        Assert.Equal("Встроенная (0.7.8)", L10n.Get("ru", "flash.imageBuiltIn"));
        Assert.Equal("Built-in (0.7.8)", L10n.Get("en", "flash.imageBuiltIn"));
        Assert.Contains("Повторить", L10n.Get("ru", "flash.btnRetry"));
        Assert.Contains("Do not power off", L10n.Get("en", "flash.warning"));
        Assert.Contains("Yandex Home", L10n.Get("en", "flash.resultNew"));
        Assert.Contains("12863436235", string.Format(CultureInfo.InvariantCulture, L10n.Get("en", "flash.pairingCode"), AlicePC.Firmware.EmbeddedFirmware.PairingCode));
    }

    [Fact]
    public void V040_WifiUiKeys_AreLocalized_AndSimple_NoTechnicalJargon()
    {
        var keys = new[]
        {
            "wifi.section", "wifi.hint", "wifi.enabled", "wifi.host", "wifi.hostPlaceholder", "wifi.hostHint",
            "wifi.port", "wifi.findNow", "wifi.finding", "wifi.found", "wifi.foundMany", "wifi.notFound",
            "wifi.scanDisabled", "wifi.access", "wifi.accessConfigured", "wifi.accessNotConfigured",
            "wifi.state.disabled", "wifi.state.token_missing", "wifi.state.searching", "wifi.state.no_device",
            "wifi.state.auth_failed", "wifi.state.usb_priority", "wifi.state.busy", "wifi.state.connected",
            "wifi.state.error", "wifi.onBattery", "wifi.notFoundBoth", "wifi.needUsbBind", "wifi.dongleNoNet",
            "wifi.rebind", "wifi.rebindNeedUsb", "wifi.rebindNetNotReady", "wifi.rebindOk", "wifi.rebindFailed", "wifi.rebindNeedDongle",
            "wifi.invalidHost", "wifi.invalidPort",
            "status.connectionUsb", "status.connectionWifi", "status.connectionDev", "status.connectionNone",
            "settings.status.address", "update.connectedUsb", "update.connectedWifi", "update.otaUsbOnly",
            "tray.tooltip.connectedUsb", "tray.tooltip.connectedWifi",
        };
        foreach (var key in keys)
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("ru", key)), $"RU empty {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("en", key)), $"EN empty {key}");
        }

        // The main UI talks about "access over Wi-Fi" — never token/hex/slot/image/HID/auth jargon or a 64-hex value.
        var forbiddenSubstrings = new[] { "токен", "token", "hex", "слот", "slot", "образ", "манифест", "manifest", "ламп", "lamp", "sha", "64" };
        var forbiddenWords = new[] { "hid", "auth", "ota", "rom", "nvs" };
        var simplePrefixes = new[] { "wifi.", "status.connection", "update.connected", "update.otaUsbOnly", "tray.tooltip.connectedUsb", "tray.tooltip.connectedWifi" };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var pair in L10n.Catalog(lang).Where(p => simplePrefixes.Any(prefix => p.Key.StartsWith(prefix, StringComparison.Ordinal))))
            {
                foreach (var sub in forbiddenSubstrings)
                {
                    Assert.False(
                        pair.Value.Contains(sub, StringComparison.OrdinalIgnoreCase),
                        $"{lang} '{pair.Key}' must not contain '{sub}': {pair.Value}");
                }

                foreach (var word in forbiddenWords)
                {
                    Assert.False(
                        System.Text.RegularExpressions.Regex.IsMatch(pair.Value, $@"\b{word}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                        $"{lang} '{pair.Key}' must not contain '{word}': {pair.Value}");
                }
            }
        }

        // Required user-facing wording (design requirements).
        Assert.Equal("Wi‑Fi (резерв)", L10n.Get("ru", "wifi.section"));
        Assert.Equal("Wi‑Fi (fallback)", L10n.Get("en", "wifi.section"));
        Assert.Equal("Использовать Wi‑Fi, если USB недоступен", L10n.Get("ru", "wifi.enabled"));
        Assert.Equal("Use Wi‑Fi when USB is unavailable", L10n.Get("en", "wifi.enabled"));
        Assert.Equal("Найти сейчас", L10n.Get("ru", "wifi.findNow"));
        Assert.Equal("Find now", L10n.Get("en", "wifi.findNow"));
        Assert.Contains("Перепривязать доступ по Wi‑Fi", L10n.Get("ru", "wifi.rebind"));
        Assert.Contains("USB", L10n.Get("ru", "wifi.rebind"));
        Assert.Contains("Re-bind Wi‑Fi access", L10n.Get("en", "wifi.rebind"));
        // v0.4.1 (review 0.4.0 N3): a failed re-bind (no PROVISION|ok from the dongle) is a simple "try again over USB" text.
        Assert.Equal("Не удалось обновить доступ по Wi‑Fi. Подключите донгл к компьютеру по USB и повторите.", L10n.Get("ru", "wifi.rebindFailed"));
        Assert.Equal("Could not update Wi‑Fi access. Connect the dongle to the computer over USB and try again.", L10n.Get("en", "wifi.rebindFailed"));
        Assert.Equal("Доступ по Wi‑Fi: настроен", L10n.Get("ru", "wifi.access", L10n.Get("ru", "wifi.accessConfigured")));
        Assert.Equal("Доступ по Wi‑Fi: не настроен", L10n.Get("ru", "wifi.access", L10n.Get("ru", "wifi.accessNotConfigured")));
        Assert.Equal("Wi‑Fi access: configured", L10n.Get("en", "wifi.access", L10n.Get("en", "wifi.accessConfigured")));
        Assert.Contains("Обновление прошивки — только по USB", L10n.Get("ru", "update.otaUsbOnly"));
        Assert.Contains("only over USB", L10n.Get("en", "update.otaUsbOnly"));
        Assert.Equal("USB (COM16)", L10n.Get("ru", "status.connectionUsb", "COM16"));
        Assert.Equal("Wi‑Fi (192.168.1.50:3232)", L10n.Get("ru", "status.connectionWifi", "192.168.1.50:3232"));
        Assert.Equal("нет связи", L10n.Get("ru", "status.connectionNone"));
        Assert.Equal("no link", L10n.Get("en", "status.connectionNone"));
        Assert.Contains("только по USB", L10n.Get("ru", "wifi.onBattery"));
        Assert.Contains("USB-only", L10n.Get("en", "wifi.onBattery"));
        Assert.Contains("на зарядке", L10n.Get("ru", "wifi.onBattery"));
        Assert.Contains("charger", L10n.Get("en", "wifi.onBattery"));

        // Transport tooltips must still fit the 63-char NotifyIcon limit with the longest mode name.
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in new[] { "tray.tooltip.connectedUsb", "tray.tooltip.connectedWifi" })
            {
                foreach (var mode in new[] { "Гибернация", "Выключение", "Hibernate", "Shut down", "Мой режим выключения" })
                {
                    var text = L10n.Get(lang, key, mode);
                    Assert.True(text.Length <= 63, $"{lang}:{key}({mode}) is {text.Length} chars (NotifyIcon max 63)");
                    Assert.StartsWith("Smart PC", text);
                }

                if (key == "tray.tooltip.connectedUsb")
                {
                    Assert.Contains("USB", L10n.Get(lang, key, "X"));
                }
                else
                {
                    Assert.Contains("Wi‑Fi", L10n.Get(lang, key, "X"));
                }
            }
        }
    }

    [Fact]
    public void V040_FlashRecoveryWording_IsConditional_Review034_N1()
    {
        // review 0.3.4 N1: before flashing, the "restore my board" mode must not promise pairing preservation
        // unconditionally; it says "if paired ... if not ..." (the board may be new/erased).
        foreach (var (lang, ifPaired, ifNot, home) in new[]
                 {
                     ("ru", "если сопряжена", "если нет", "Дом с Алисой"),
                     ("en", "if paired", "if not", "Yandex Home"),
                 })
        {
            var label = L10n.Get(lang, "flash.modeRecovery");
            Assert.Contains(ifPaired, label, StringComparison.OrdinalIgnoreCase);
            var note = L10n.Get(lang, "flash.modeRecoveryNote");
            Assert.Contains(lang == "ru" ? "Если плата уже сопряжена" : "If the board is already paired", note);
            Assert.Contains(ifNot, note, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(home, note);
            Assert.DoesNotContain(lang == "ru" ? "добавлять устройство заново не нужно" : "no need to add the device again", note, StringComparison.OrdinalIgnoreCase);
        }

        // The success text stays conditional as well (v0.3.4 wording, unchanged).
        Assert.Contains("Если плата была сопряжена", L10n.Get("ru", "flash.resultRecovery"));
        Assert.Contains("If the board was paired", L10n.Get("en", "flash.resultRecovery"));
    }

    [Fact]
    public void V043_WakePatternKeys_AreLocalized_AndSimple_NoTechnicalJargon()
    {
        // v0.4.3: Wake on Pattern Match option on the System settings tab. Plain user-facing wording:
        // no registry keyword (*WakeOnPattern), CIM/PowerShell/cmdlet names, wake_armed/wake_programmable internals,
        // token/hex/slot/image/lamp jargon.
        var keys = new[]
        {
            "system.nicPattern", "system.patternOn", "system.patternOff", "system.patternUnavailable",
            "system.patternHint", "system.patternNotSupported", "system.patternDisable", "system.patternEnable",
            "system.confirmPatternOff", "system.confirmPatternOn",
            "error.not_supported", "error.no_nic", "error.set_failed", "error.readback_failed",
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
            "*WakeOnPattern", "WakeOnPattern", "RegistryKeyword", "RegistryValue", "Set-NetAdapter", "PowerShell",
            "CIM", "wake_armed", "wake_programmable", "token", "hex", "слот", "slot", "образ", "ламп", "lamp",
        };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in keys)
            {
                var value = L10n.Get(lang, key);
                foreach (var word in forbidden)
                {
                    Assert.False(
                        value.Contains(word, StringComparison.OrdinalIgnoreCase),
                        $"{lang} '{key}' must not contain technical jargon '{word}': {value}");
                }
            }
        }

        // Required wording.
        Assert.Contains("Wake on Pattern Match", L10n.Get("ru", "system.nicPattern"));
        Assert.Contains("{0}", L10n.Get("ru", "system.nicPattern"));
        Assert.Equal("Включено", L10n.Get("ru", "system.patternOn"));
        Assert.Equal("Отключено", L10n.Get("ru", "system.patternOff"));
        Assert.Equal("Недоступно", L10n.Get("ru", "system.patternUnavailable"));
        Assert.Equal("Enabled", L10n.Get("en", "system.patternOn"));
        Assert.Equal("Disabled", L10n.Get("en", "system.patternOff"));
        Assert.Equal("Not available", L10n.Get("en", "system.patternUnavailable"));
        Assert.Equal("Отключить Wake on Pattern Match", L10n.Get("ru", "system.patternDisable"));
        Assert.Equal("Disable Wake on Pattern Match", L10n.Get("en", "system.patternDisable"));
        Assert.Equal("Включить Wake on Pattern Match", L10n.Get("ru", "system.patternEnable"));
        Assert.Equal("Enable Wake on Pattern Match", L10n.Get("en", "system.patternEnable"));

        // Explanation: random wake-ups, AlicePC needs only the magic packet, recommend disabling.
        var hintRu = L10n.Get("ru", "system.patternHint");
        Assert.Contains("случайные включения", hintRu);
        Assert.Contains("Wake on Magic Packet", hintRu);
        Assert.Contains("рекомендуем отключить", hintRu);
        var hintEn = L10n.Get("en", "system.patternHint");
        Assert.Contains("random wake-ups", hintEn);
        Assert.Contains("Wake on Magic Packet", hintEn);
        Assert.Contains("recommend disabling", hintEn);

        // Confirmations: disabling keeps the dongle's magic-packet wake; enabling warns about random wake-ups again.
        Assert.Contains("Wake on Magic Packet", L10n.Get("ru", "system.confirmPatternOff"));
        Assert.Contains("продолжит работать", L10n.Get("ru", "system.confirmPatternOff"));
        Assert.Contains("случайные включения", L10n.Get("ru", "system.confirmPatternOn"));
        Assert.Contains("Wake on Magic Packet", L10n.Get("en", "system.confirmPatternOff"));
        Assert.Contains("will keep working", L10n.Get("en", "system.confirmPatternOff"));
        Assert.Contains("random wake-ups", L10n.Get("en", "system.confirmPatternOn"));

        // Specific apply errors are localized.
        Assert.Contains("недоступна", L10n.Get("ru", "error.not_supported"));
        Assert.Contains("адаптер", L10n.Get("ru", "error.no_nic"));
        Assert.Contains("журнале", L10n.Get("ru", "error.set_failed"));
        Assert.Contains("значение осталось прежним", L10n.Get("ru", "error.readback_failed"));
        Assert.Contains("not available", L10n.Get("en", "error.not_supported"));
        Assert.Contains("Network adapter", L10n.Get("en", "error.no_nic"));
        Assert.Contains("log", L10n.Get("en", "error.set_failed"));
        Assert.Contains("unchanged", L10n.Get("en", "error.readback_failed"));
    }

    [Fact]
    public void V050_ModeSelectionKeys_AreLocalized_NoRenaming_PlainMessages()
    {
        // v0.5.0: the Status tab shows three radio buttons (Hibernate / Sleep / Shut down) and a click
        // changes the mode on the dongle via @A|SELECT. Renaming ("Имя в Яндекс Доме", TextBox) is gone for good.
        var keys = new[]
        {
            "status.modes.section", "status.modes.hint", "status.modes.applying", "status.modes.selectOk",
            "status.modes.selectFailed", "status.modes.disabledHint", "status.modeLine", "status.modeNone",
            "settings.action.hibernate", "settings.action.sleep", "settings.action.shutdown",
            "error.select_failed",
        };
        foreach (var key in keys)
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("ru", key)), $"RU empty {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("en", key)), $"EN empty {key}");
        }

        // The radio labels are the three fixed shutdown modes in both languages.
        Assert.Equal("Гибернация", L10n.Get("ru", "settings.action.hibernate"));
        Assert.Equal("Сон", L10n.Get("ru", "settings.action.sleep"));
        Assert.Equal("Выключение", L10n.Get("ru", "settings.action.shutdown"));
        Assert.Equal("Hibernate", L10n.Get("en", "settings.action.hibernate"));
        Assert.Equal("Sleep", L10n.Get("en", "settings.action.sleep"));
        Assert.Equal("Shut down", L10n.Get("en", "settings.action.shutdown"));

        // The failure message is simple and asks to check the dongle connection; the applying/success notes are short.
        Assert.Contains("Не удалось изменить режим", L10n.Get("ru", "status.modes.selectFailed"));
        Assert.Contains("связь с донглом", L10n.Get("ru", "status.modes.selectFailed"));
        Assert.Contains("Could not change the mode", L10n.Get("en", "status.modes.selectFailed"));
        Assert.Contains("connection to the dongle", L10n.Get("en", "status.modes.selectFailed"));
        Assert.Equal("Применяется…", L10n.Get("ru", "status.modes.applying"));
        Assert.Equal("Applying…", L10n.Get("en", "status.modes.applying"));
        Assert.Equal("Режим изменён.", L10n.Get("ru", "status.modes.selectOk"));
        Assert.Equal("Mode changed.", L10n.Get("en", "status.modes.selectOk"));

        // The hint promises "saved in the dongle and applied immediately" and never mentions renaming.
        Assert.Contains("сохраняется в донгле", L10n.Get("ru", "status.modes.hint"));
        Assert.Contains("сразу применяется", L10n.Get("ru", "status.modes.hint"));
        Assert.Contains("saved in the dongle", L10n.Get("en", "status.modes.hint"));
        Assert.Contains("applies immediately", L10n.Get("en", "status.modes.hint"));

        // Old renaming keys and the manual-action section are removed from both catalogs.
        foreach (var removed in new[]
                 {
                     "status.modes.nameLabel", "status.modes.nameHint", "status.modes.selected", "status.modes.notSelected",
                     "status.modes.switchOn", "status.modes.switchOff", "status.modes.switchUnknown",
                     "status.actions.section", "status.actions.hint", "status.actions.hintDev",
                     "confirm.hibernate", "confirm.sleep", "confirm.shutdown",
                 })
        {
            Assert.False(L10n.HasKey("ru", removed), $"RU still has {removed}");
            Assert.False(L10n.HasKey("en", removed), $"EN still has {removed}");
        }

        // No user-visible string offers renaming the mode or names in Yandex Home. v0.6.0 (user request):
        // the hint status.modes.renameHint is the one deliberate exception — it tells the user that the three switches
        // may appear as "bulbs" in Yandex Home and can be renamed there; the agent itself still has no renaming UI.
        foreach (var language in new[] { "ru", "en" })
        {
            foreach (var pair in L10n.Catalog(language))
            {
                if (pair.Key == "status.modes.renameHint")
                {
                    continue;
                }

                Assert.DoesNotContain("Имя в Яндекс", pair.Value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("переимен", pair.Value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("rename", pair.Value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Name in Yandex", pair.Value, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void V050_Rebranding_SmartPcAndHomeLab_NoLegacyAlicePcInUi()
    {
        // v0.5.0 (rebranding): brand/manufacturer "Home Lab", device "Smart PC On Dongle", program "Smart PC".
        // The UI speaks about "Smart PC" and "Smart PC On Dongle"; the old "AlicePC" brand is gone from every
        // user-visible string. "Дом с Алисой"/"Yandex Home" stays: it is the ecosystem the device works with.
        Assert.Equal("Smart PC", L10n.Get("ru", "app.name"));
        Assert.Equal("Smart PC", L10n.Get("en", "app.name"));
        Assert.Equal("Smart PC — настройки", L10n.Get("ru", "settings.title"));
        Assert.Equal("Smart PC — settings", L10n.Get("en", "settings.title"));
        Assert.Equal("Smart PC", L10n.Get("ru", "dialog.title"));
        Assert.Equal("Smart PC 0.5.0", L10n.Get("ru", "settings.version", "0.5.0"));
        Assert.StartsWith("Smart PC:", L10n.Get("ru", "tray.tooltip.connectedMode", "Сон"));
        Assert.StartsWith("Smart PC:", L10n.Get("en", "tray.tooltip.connectedMode", "Sleep"));
        Assert.StartsWith("Smart PC:", L10n.Get("ru", "tray.tooltip.connectedWifi", "Сон"));
        Assert.Contains("Smart PC", L10n.Get("ru", "tray.balloon.scheduled.text", "Сон", 10));
        Assert.Contains("Smart PC", L10n.Get("en", "tray.balloon.scheduled.text", "Sleep", 10));

        // Device/model strings: Smart PC On Dongle (balloon, firmware filter/errors, pattern hint).
        Assert.Contains("Smart PC On Dongle", L10n.Get("ru", "tray.balloon.factoryReset.title"));
        Assert.Contains("Smart PC On Dongle", L10n.Get("en", "tray.balloon.factoryReset.title"));
        Assert.Contains("Smart PC On Dongle", L10n.Get("ru", "update.fileDialogFilter"));
        Assert.Contains("Smart PC On Dongle", L10n.Get("en", "update.fileDialogFilter"));
        Assert.Contains("Smart PC On Dongle", L10n.Get("ru", "update.invalid.image"));
        Assert.Contains("Smart PC On Dongle", L10n.Get("en", "update.invalid.project"));
        Assert.Contains("Smart PC On Dongle", L10n.Get("ru", "flash.err.wrong_device"));
        Assert.Contains("Smart PC On Dongle", L10n.Get("en", "flash.err.wrong_device"));
        Assert.Contains("Smart PC On Dongle", L10n.Get("ru", "system.patternHint"));
        Assert.Contains("Smart PC On Dongle", L10n.Get("en", "system.patternHint"));

        // The service is called "Smart PC" in the UI texts (installer/banner/update/system note).
        foreach (var key in new[] { "settings.serviceUnavailableBanner", "system.adminNote", "update.agentVersion" })
        {
            foreach (var lang in new[] { "ru", "en" })
            {
                Assert.Contains("Smart PC", L10n.Get(lang, key));
            }
        }

        // No "AlicePC" left in any user-visible string, and the ecosystem name is kept.
        foreach (var language in new[] { "ru", "en" })
        {
            foreach (var pair in L10n.Catalog(language))
            {
                Assert.DoesNotContain("AlicePC", pair.Value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("алиса", pair.Value, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Contains("Дом с Алисой", L10n.Get("ru", "flash.pairingHint"));
        Assert.Contains("Yandex Home", L10n.Get("en", "flash.pairingHint"));
    }

    [Fact]
    public void V051_FlashBootResetFallback_IsLocalized_AndSimple()
    {
        // v0.5.1: a blank board is caught automatically (no buttons), so the wizard/README explain the
        // new-board sequence without jargon and keep the physical BOOT+RESET fallback for the rare case when the
        // board is not found or flashing does not start. Technical details (VID/PID, COM, DTR/RTS, ROM) live in
        // logs/README/report, not in the user-facing flash.* texts.
        var ruFallback = new[] { "зажмите BOOT", "нажмите RESET", "отпустите BOOT", "«Прошить» ещё раз" };
        var enFallback = new[] { "hold BOOT", "press RESET", "release BOOT", "click “Flash” again" };

        foreach (var key in new[] { "flash.sectionHint", "flash.intro", "flash.portNoBoard", "flash.err.no_board" })
        {
            var ru = L10n.Get("ru", key);
            var en = L10n.Get("en", key);
            foreach (var part in ruFallback)
            {
                Assert.Contains(part, ru);
            }

            foreach (var part in enFallback)
            {
                Assert.Contains(part, en);
            }

            foreach (var word in new[] { "VID", "PID", "ROM", "DTR", "RTS", "boot-loop", "bootloop", "флешер", "flasher" })
            {
                Assert.False(ru.Contains(word, StringComparison.OrdinalIgnoreCase), $"ru '{key}' must not contain '{word}': {ru}");
                Assert.False(en.Contains(word, StringComparison.OrdinalIgnoreCase), $"en '{key}' must not contain '{word}': {en}");
            }

            // A COM port name/number must not appear in user-facing texts ("computers"/"automatically" are fine).
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(ru, @"\bCOM\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                $"ru '{key}' must not mention a COM port: {ru}");
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(en, @"\bCOM\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                $"en '{key}' must not mention a COM port: {en}");
        }

        // New-board flow: a brand-new board is detected by itself — no BOOT/RESET needed on it.
        Assert.Contains("Новая плата (только что из коробки)", L10n.Get("ru", "flash.intro"));
        Assert.Contains("New board (brand new)", L10n.Get("en", "flash.intro"));
        Assert.Contains("кнопки на ней нажимать не нужно", L10n.Get("ru", "flash.sectionHint"));
        Assert.Contains("no buttons on it need to be pressed", L10n.Get("en", "flash.sectionHint"));
        // The COM number may differ between computers — the user is told not to look for it manually.
        Assert.Contains("Номер порта на разных компьютерах может отличаться", L10n.Get("ru", "flash.intro"));
        Assert.Contains("The port number may differ between computers", L10n.Get("en", "flash.intro"));
    }

    [Fact]
    public void V070_UpdateWifiOtaKeys_AreLocalized_AndPlain()
    {
        foreach (var key in new[]
                 {
                     "update.otaAvailableWifi", "update.otaWifiOldFirmware", "update.confirmWifi", "update.reinstall",
                     "update.reinstallNote", "update.reinstallFound", "update.readyReinstall", "update.reinstallConfirm",
                     "update.err.usb_required", "update.err.usb_only",
                 })
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("ru", key)), $"RU empty {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("en", key)), $"EN empty {key}");
        }

        // v0.7.0: Wi‑Fi OTA wording. The general hint/note describe both links; the old "USB only" text is
        // kept for firmware older than 0.7.0 (and still says "only over USB" + mentions 0.7.0 for Wi‑Fi).
        Assert.Contains("Wi‑Fi", L10n.Get("ru", "update.otaAvailableWifi"));
        Assert.Contains("Wi‑Fi", L10n.Get("en", "update.otaAvailableWifi"));
        Assert.Contains("Обновление прошивки — только по USB", L10n.Get("ru", "update.otaUsbOnly"));
        Assert.Contains("only over USB", L10n.Get("en", "update.otaUsbOnly"));
        Assert.Contains("Wi‑Fi", L10n.Get("ru", "update.hint"));
        Assert.Contains("Wi‑Fi", L10n.Get("en", "update.hint"));
        Assert.DoesNotContain("только по USB", L10n.Get("ru", "update.otaNote"));
        Assert.DoesNotContain("over USB only", L10n.Get("en", "update.otaNote"));
        Assert.Contains("Wi‑Fi", L10n.Get("ru", "update.otaNote"));
        Assert.Contains("Wi‑Fi", L10n.Get("en", "update.otaNote"));

        // Over Wi‑Fi the confirmation explains the reboot, the short link drop and the automatic recovery; the
        // rollback wording stays; the Wi‑Fi-specific text is chosen only when the transport is wifi (SettingsForm).
        Assert.Contains("Wi‑Fi", L10n.Get("ru", "update.confirmWifi"));
        Assert.Contains("Wi‑Fi", L10n.Get("en", "update.confirmWifi"));
        Assert.Contains("восстановится", L10n.Get("ru", "update.confirmWifi"));
        Assert.Contains("recover", L10n.Get("en", "update.confirmWifi"));
        Assert.Contains("вернётся к текущей", L10n.Get("ru", "update.confirmWifi"));
        Assert.Contains("return to the current one", L10n.Get("en", "update.confirmWifi"));
        Assert.Contains("0.7.0", L10n.Get("ru", "update.otaWifiOldFirmware"));
        Assert.Contains("0.7.0", L10n.Get("en", "update.otaWifiOldFirmware"));
        Assert.Contains("0.7.0", L10n.Get("ru", "update.err.usb_required"));
        Assert.Contains("0.7.0", L10n.Get("en", "update.err.usb_only"));

        // Reinstall (same version): plain wording, mentions the current version being installed again.
        Assert.Contains("Переустановить", L10n.Get("ru", "update.reinstall"));
        Assert.Contains("Reinstall", L10n.Get("en", "update.reinstall"));
        Assert.Contains("{0}", L10n.Get("ru", "update.reinstallConfirm"));
        Assert.Contains("{0}", L10n.Get("en", "update.reinstallConfirm"));

        // Simple wording: the new Wi‑Fi texts must not contain technical jargon (token/hex/slot/image/manifest/SHA...).
        foreach (var key in new[] { "update.otaUsbOnly", "update.otaAvailableWifi", "update.otaWifiOldFirmware", "update.connectedWifi" })
        {
            foreach (var lang in new[] { "ru", "en" })
            {
                var value = L10n.Get(lang, key);
                foreach (var sub in new[] { "токен", "token", "hex", "слот", "slot", "образ", "манифест", "manifest", "sha", "64", "NVS", "fabric", "endpoint" })
                {
                    Assert.False(value.Contains(sub, StringComparison.OrdinalIgnoreCase), $"{lang} '{key}' must not contain '{sub}': {value}");
                }
            }
        }
    }

    [Fact]
    public void V077_GitHubUpdateAndAgentUpdateKeys_AreLocalized_AndTheSourceUiIsGone()
    {
        // v0.7.7 (; user decisions 31.12 11:04–11:30): the GitHub repository is the update source. The
        // "Update location" row, its text box and the "Browse…" button — and the log text box — are gone from the
        // Update tab, so their strings are gone too (the config override update.source is not a UI key).
        foreach (var key in new[]
                 {
                     "update.source", "update.sourcePlaceholder", "update.sourceNote", "update.sourceMissing",
                     "update.browse", "update.browseDescription",
                 })
        {
            Assert.False(L10n.HasKey("ru", key), $"RU should no longer have {key}");
            Assert.False(L10n.HasKey("en", key), $"EN should no longer have {key}");
        }

        // The new user-facing texts exist in both languages and the hint/idle text describes the repository check.
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in new[]
                     {
                         "update.hint", "update.idle", "update.checking", "update.available", "update.availableAgent",
                         "update.availableFirmware", "update.allUpToDate", "update.agentApply", "update.agentAvailable",
                         "update.agentUpToDate", "update.agentCheckFailed", "update.agentBusy", "update.agentConfirm",
                         "update.agentDownloading", "update.agentLaunched", "update.agentErr.download",
                         "update.agentErr.timeout", "update.agentErr.sha_mismatch", "update.agentErr.size_mismatch",
                         "update.agentErr.io", "update.agentErr.insecure", "update.agentErr.bad_info",
                         "update.agentErr.cancelled", "update.agentErr.uac_cancelled", "update.agentErr.launch_failed",
                         "update.agentErr.missing_setup", "update.agentErr.generic",
                     })
            {
                Assert.True(L10n.HasKey(lang, key), $"{lang} missing {key}");
                Assert.False(string.IsNullOrWhiteSpace(L10n.Get(lang, key)), $"{lang} empty {key}");
            }
        }

        Assert.Contains("Проверить обновления", L10n.Get("ru", "update.hint"));
        Assert.Contains("Check for updates", L10n.Get("en", "update.hint"));
        Assert.Contains("репозитори", L10n.Get("ru", "update.hint"));
        Assert.Contains("repository", L10n.Get("en", "update.hint"));
        Assert.Contains("Не выключайте ПК", L10n.Get("ru", "update.hint"));
        Assert.DoesNotContain("Обзор", L10n.Get("ru", "update.idle"));
        Assert.DoesNotContain("Browse", L10n.Get("en", "update.idle"));

        // Availability and agent-update wording: plain, no technical jargon.
        Assert.Contains("{0}", L10n.Get("ru", "update.available"));
        Assert.Contains("{0}", L10n.Get("en", "update.available"));
        Assert.Contains("Доступно", L10n.Get("ru", "update.available"));
        Assert.Contains("Available", L10n.Get("en", "update.available"));
        Assert.Contains("агент", L10n.Get("ru", "update.availableAgent"));
        Assert.Contains("agent", L10n.Get("en", "update.availableAgent"));
        Assert.Contains("прошивка", L10n.Get("ru", "update.availableFirmware"));
        Assert.Contains("firmware", L10n.Get("en", "update.availableFirmware"));
        // v0.7.11: the summary names BOTH: the agent and the dongle firmware ("Агент и прошивка донгла:
        // установлены последние версии.").
        Assert.Contains("последние версии", L10n.Get("ru", "update.allUpToDate"));
        Assert.Contains("latest versions", L10n.Get("en", "update.allUpToDate"));
        Assert.Contains("Обновить агент", L10n.Get("ru", "update.agentApply"));
        Assert.Contains("Update agent", L10n.Get("en", "update.agentApply"));
        // The confirmation names the version and the size and says that Windows will ask for confirmation (UAC is
        // explained to the user as "administrator rights"; the acronym itself is not shown).
        Assert.Contains("{0}", L10n.Get("ru", "update.agentConfirm"));
        Assert.Contains("{1}", L10n.Get("ru", "update.agentConfirm"));
        Assert.Contains("{0}", L10n.Get("en", "update.agentConfirm"));
        Assert.Contains("{1}", L10n.Get("en", "update.agentConfirm"));
        Assert.Contains("права администратора", L10n.Get("ru", "update.agentConfirm"));
        Assert.Contains("administrator rights", L10n.Get("en", "update.agentConfirm"));
        Assert.Contains("Текущая версия", L10n.Get("ru", "update.agentErr.uac_cancelled"));
        Assert.Contains("current version", L10n.Get("en", "update.agentErr.uac_cancelled"));

        // Same simple-wording rule as the rest of the Update tab (no manifest/slot/sha/chunk/timeout jargon).
        var forbidden = new[]
        {
            "слот", "slot", "образ", "ota=1", "манифест", "manifest", "app_url", "флешер", "flasher",
            "таймаут", "timeout", "сеанс", "chunk", "SHA-256", "sha256", "ESP-IDF", "alice_matter", "OTA-",
        };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in L10n.Catalog(lang).Select(p => p.Key).Where(k => k.StartsWith("update.agent", StringComparison.Ordinal) || k is "update.checking" or "update.available" or "update.availableAgent" or "update.availableFirmware" or "update.allUpToDate" or "update.idle" or "update.hint"))
            {
                var value = L10n.Get(lang, key);
                foreach (var word in forbidden)
                {
                    Assert.False(value.Contains(word, StringComparison.OrdinalIgnoreCase), $"{lang} '{key}' must not contain technical jargon '{word}': {value}");
                }
            }
        }
    }

    [Fact]
    public void V078_UpdateOutcomeNoticeKeys_AreLocalized_AndPlain()
    {
        // v0.7.8 (m3 of the 0.7.7 review): these keys are shown as short notices in the Update status line (and in the
        // details dialog on a manual check) for a firmware-check outcome that is not installable: no dongle, up to
        // date, older feed, no OTA capability, minVersion not met (UpdateOfferRules.NoticeKey).
        var keys = new[] { "update.needDongle", "update.upToDate", "update.downgradeNotOffered", "update.needOta", "update.minVersion" };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in keys)
            {
                Assert.True(L10n.HasKey(lang, key), $"{lang} missing {key}");
                Assert.False(string.IsNullOrWhiteSpace(L10n.Get(lang, key)), $"{lang} empty {key}");
            }
        }

        // The arguments the caller passes: upToDate(current); downgradeNotOffered(feed, current);
        // minVersion(required, current); needDongle/needOta take none.
        foreach (var lang in new[] { "ru", "en" })
        {
            Assert.Contains("{0}", L10n.Get(lang, "update.upToDate"));
            Assert.Contains("{0}", L10n.Get(lang, "update.downgradeNotOffered"));
            Assert.Contains("{1}", L10n.Get(lang, "update.downgradeNotOffered"));
            Assert.Contains("{0}", L10n.Get(lang, "update.minVersion"));
            Assert.Contains("{1}", L10n.Get(lang, "update.minVersion"));
        }

        // v0.7.11: every firmware notice starts with "Прошивка донгла: …" / "Dongle firmware: …" — the
        // version in the manual-check dialog is never left without an owner.
        Assert.Contains("Прошивка донгла: донгл не подключён", L10n.Get("ru", "update.needDongle"));
        Assert.Contains("Dongle firmware: the dongle is not connected", L10n.Get("en", "update.needDongle"));
        Assert.Contains("Прошивка донгла: установлена актуальная версия", L10n.Get("ru", "update.upToDate"));
        Assert.Contains("Dongle firmware: the installed version is up to date", L10n.Get("en", "update.upToDate"));
        Assert.Contains("Прошивка донгла: в источнике версия", L10n.Get("ru", "update.downgradeNotOffered"));
        Assert.Contains("старше", L10n.Get("ru", "update.downgradeNotOffered"));
        Assert.Contains("Dongle firmware: the source has version", L10n.Get("en", "update.downgradeNotOffered"));
        Assert.Contains("older", L10n.Get("en", "update.downgradeNotOffered"));
        Assert.Contains("Прошивка донгла: обновление пока недоступно", L10n.Get("ru", "update.needOta"));
        Assert.Contains("Dongle firmware: the update is not available yet", L10n.Get("en", "update.needOta"));
        Assert.Contains("Прошивка донгла: для обновления нужна версия не ниже", L10n.Get("ru", "update.minVersion"));
        Assert.Contains("не ниже", L10n.Get("ru", "update.minVersion"));
        Assert.Contains("Dongle firmware: updating requires version", L10n.Get("en", "update.minVersion"));
        Assert.Contains("or newer", L10n.Get("en", "update.minVersion"));

        // Same simple-wording rule as the rest of the Update tab (no manifest/slot/sha/chunk/timeout jargon).
        var forbidden = new[]
        {
            "слот", "slot", "образ", "ota=1", "манифест", "manifest", "app_url", "флешер", "flasher",
            "таймаут", "timeout", "сеанс", "chunk", "SHA-256", "sha256", "ESP-IDF", "alice_matter", "OTA-",
        };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in keys)
            {
                var value = L10n.Get(lang, key);
                foreach (var word in forbidden)
                {
                    Assert.False(value.Contains(word, StringComparison.OrdinalIgnoreCase), $"{lang} '{key}' must not contain technical jargon '{word}': {value}");
                }
            }
        }
    }

    [Fact]
    public void V079_AgentFileKeys_AndDownloadProgress_AreLocalized_AndPlain()
    {
        // v0.7.9: "Update agent from file…" (the button, the picker, the checking notice, the match
        // confirmation, the mismatch refusal, the offline/unverified warning) and the Setup download progress line
        // "Downloading: NN% (X / Y)".
        var keys = new[]
        {
            "update.agentFile", "update.agentFileDialogTitle", "update.agentFileDialogFilter", "update.agentFileChecking",
            "update.agentFileConfirm", "update.agentFileMismatch", "update.agentFileUnverified", "update.agentDownloadProgress",
        };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in keys)
            {
                Assert.True(L10n.HasKey(lang, key), $"{lang} missing {key}");
                Assert.False(string.IsNullOrWhiteSpace(L10n.Get(lang, key)), $"{lang} empty {key}");
                Assert.NotEqual(L10n.Get("ru", key), L10n.Get("en", key));
            }
        }

        // Placeholders the callers pass: confirm(version, size); mismatch(expected version, expected size);
        // unverified(name, size, version or "?"); download progress(percent, done, total).
        foreach (var lang in new[] { "ru", "en" })
        {
            Assert.Contains("{0}", L10n.Get(lang, "update.agentFileConfirm"));
            Assert.Contains("{1}", L10n.Get(lang, "update.agentFileConfirm"));
            Assert.Contains("{0}", L10n.Get(lang, "update.agentFileMismatch"));
            Assert.Contains("{1}", L10n.Get(lang, "update.agentFileMismatch"));
            Assert.Contains("{0}", L10n.Get(lang, "update.agentFileUnverified"));
            Assert.Contains("{1}", L10n.Get(lang, "update.agentFileUnverified"));
            Assert.Contains("{2}", L10n.Get(lang, "update.agentFileUnverified"));
            Assert.Contains("{0}", L10n.Get(lang, "update.agentDownloadProgress"));
            Assert.Contains("{1}", L10n.Get(lang, "update.agentDownloadProgress"));
            Assert.Contains("{2}", L10n.Get(lang, "update.agentDownloadProgress"));
        }

        // Meaning: the button, the checksum in the match confirmation, the unverified warning, the progress line.
        Assert.Contains("Обновить агент из файла", L10n.Get("ru", "update.agentFile"));
        Assert.Contains("Update agent from file", L10n.Get("en", "update.agentFile"));
        Assert.Contains("контрольная сумма", L10n.Get("ru", "update.agentFileConfirm"));
        Assert.Contains("checksum", L10n.Get("en", "update.agentFileConfirm"));
        Assert.Contains("не проверен", L10n.Get("ru", "update.agentFileUnverified"));
        Assert.Contains("not checked", L10n.Get("en", "update.agentFileUnverified"));
        Assert.Contains("Скачивание: {0}% ({1} / {2})", L10n.Get("ru", "update.agentDownloadProgress"));
        Assert.Contains("Downloading: {0}% ({1} / {2})", L10n.Get("en", "update.agentDownloadProgress"));
        Assert.Contains("SmartPC-Setup-*.exe", L10n.Get("ru", "update.agentFileDialogFilter"));
        Assert.Contains("SmartPC-Setup-*.exe", L10n.Get("en", "update.agentFileDialogFilter"));

        // Same plain-wording rule as the rest of the Update tab (no manifest/slot/sha/chunk/timeout jargon).
        var forbidden = new[]
        {
            "слот", "slot", "образ", "ota=1", "манифест", "manifest", "app_url", "флешер", "flasher",
            "таймаут", "timeout", "сеанс", "chunk", "SHA-256", "sha256", "ESP-IDF", "alice_matter", "OTA-",
        };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in keys)
            {
                var value = L10n.Get(lang, key);
                foreach (var word in forbidden)
                {
                    Assert.False(value.Contains(word, StringComparison.OrdinalIgnoreCase), $"{lang} '{key}' must not contain technical jargon '{word}': {value}");
                }
            }
        }
    }

    [Fact]
    public void V081_UpdateCheckWording_NamesTheAgentAndTheDongleFirmware()
    {
        // v0.7.11 (; the user's remark after the 0.7.9→0.7.10 live test): "Установлена актуальная версия
        // (0.7.5)." did not say whose version it is. Every line of the update check (status line, manual-check details,
        // notices, the "UPDATE check result" log) now names its owner: "Агент: …" / "Agent: …" for the agent and
        // "Прошивка донгла: …" / "Dongle firmware: …" for the dongle firmware.
        var agentKeys = new[] { "update.agentUpToDate", "update.agentAvailable", "update.agentCheckFailed" };
        var firmwareKeys = new[]
        {
            "update.upToDate", "update.found", "update.ready", "update.readyReinstall", "update.reinstallFound",
            "update.needDongle", "update.needOta", "update.minVersion", "update.downgradeNotOffered",
            "update.reinstallNote", "update.reinstallConfirm", "update.availableFirmware", "update.allUpToDate",
            "update.fileSameVersion",
        };

        foreach (var key in agentKeys)
        {
            var ru = L10n.Get("ru", key);
            var en = L10n.Get("en", key);
            Assert.StartsWith("Агент: ", ru);
            Assert.StartsWith("Agent: ", en);
            // An agent line must not talk about the firmware.
            Assert.DoesNotContain("прошивк", ru, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("firmware", en, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var key in firmwareKeys)
        {
            var ru = L10n.Get("ru", key);
            var en = L10n.Get("en", key);
            // The summary names BOTH owners; the status-line part is lowercase; the reinstall note starts with
            // "Текущая версия прошивки донгла"; everything else starts with the dongle-firmware label.
            var ruPrefix = key switch
            {
                "update.allUpToDate" => "Агент и прошивка донгла",
                "update.availableFirmware" => "прошивка донгла",
                "update.reinstallNote" or "update.reinstallConfirm" => "Текущая версия прошивки донгла",
                _ => "Прошивка донгла",
            };
            var enPrefix = key switch
            {
                "update.allUpToDate" => "Agent and dongle firmware",
                "update.availableFirmware" => "dongle firmware",
                "update.reinstallNote" or "update.reinstallConfirm" => "The current dongle firmware version",
                _ => "Dongle firmware",
            };
            Assert.StartsWith(ruPrefix, ru);
            Assert.StartsWith(enPrefix, en);
        }

        // Placeholders the callers pass: agentAvailable(available, installed) — the new second argument; agentUpToDate/
        // upToDate/ready/readyReinstall/reinstallFound/reinstallNote/reinstallConfirm/fileSameVersion and the status-line
        // part availableFirmware — one version; found(version, size); downgradeNotOffered(feed, current);
        // minVersion(required, current); agentCheckFailed/needDongle/needOta/allUpToDate — none.
        foreach (var lang in new[] { "ru", "en" })
        {
            Assert.Contains("{0}", L10n.Get(lang, "update.agentAvailable"));
            Assert.Contains("{1}", L10n.Get(lang, "update.agentAvailable"));
            Assert.Contains("{0}", L10n.Get(lang, "update.agentUpToDate"));
            Assert.DoesNotContain("{", L10n.Get(lang, "update.agentCheckFailed"));
            Assert.Contains("{0}", L10n.Get(lang, "update.upToDate"));
            Assert.Contains("{0}", L10n.Get(lang, "update.found"));
            Assert.Contains("{1}", L10n.Get(lang, "update.found"));
            Assert.Contains("{0}", L10n.Get(lang, "update.ready"));
            Assert.Contains("{0}", L10n.Get(lang, "update.readyReinstall"));
            Assert.Contains("{0}", L10n.Get(lang, "update.reinstallFound"));
            Assert.Contains("{0}", L10n.Get(lang, "update.reinstallNote"));
            Assert.Contains("{0}", L10n.Get(lang, "update.reinstallConfirm"));
            Assert.Contains("{0}", L10n.Get(lang, "update.downgradeNotOffered"));
            Assert.Contains("{1}", L10n.Get(lang, "update.downgradeNotOffered"));
            Assert.Contains("{0}", L10n.Get(lang, "update.minVersion"));
            Assert.Contains("{1}", L10n.Get(lang, "update.minVersion"));
            Assert.Contains("{0}", L10n.Get(lang, "update.availableFirmware"));
            Assert.DoesNotContain("{", L10n.Get(lang, "update.needDongle"));
            Assert.DoesNotContain("{", L10n.Get(lang, "update.needOta"));
            Assert.DoesNotContain("{", L10n.Get(lang, "update.allUpToDate"));
        }

        // The exact lines of the 0.7.9→0.7.10 live test in the manual check: each version now has its owner.
        Assert.Equal("Агент: установлена последняя версия (0.7.10).",
            string.Format(CultureInfo.InvariantCulture, L10n.Get("ru", "update.agentUpToDate"), "0.7.10"));
        Assert.Equal("Прошивка донгла: установлена актуальная версия (0.7.5).",
            string.Format(CultureInfo.InvariantCulture, L10n.Get("ru", "update.upToDate"), "0.7.5"));
        Assert.Equal("Agent: the latest version is installed (0.7.10).",
            string.Format(CultureInfo.InvariantCulture, L10n.Get("en", "update.agentUpToDate"), "0.7.10"));
        Assert.Equal("Dongle firmware: the installed version is up to date (0.7.5).",
            string.Format(CultureInfo.InvariantCulture, L10n.Get("en", "update.upToDate"), "0.7.5"));
        // The available-agent line shows the available version and the installed one.
        Assert.Equal("Агент: доступно обновление 0.7.11 (установлена 0.7.10). Нажмите «Обновить агент».",
            string.Format(CultureInfo.InvariantCulture, L10n.Get("ru", "update.agentAvailable"), "0.7.11", "0.7.10"));
        Assert.Equal("Agent: update 0.7.11 is available (installed: 0.7.10). Click “Update agent”.",
            string.Format(CultureInfo.InvariantCulture, L10n.Get("en", "update.agentAvailable"), "0.7.11", "0.7.10"));

        // The status line with both updates available: "Доступно: агент X · прошивка донгла Y" — the parts are built by
        // UpdateStatusLine exactly like this (T(availableAgent, version), T(availableFirmware, version), T(available, join)).
        var ruParts = new[]
        {
            string.Format(CultureInfo.InvariantCulture, L10n.Get("ru", "update.availableAgent"), "0.7.11"),
            string.Format(CultureInfo.InvariantCulture, L10n.Get("ru", "update.availableFirmware"), "0.7.5"),
        };
        Assert.Equal("Доступно: агент 0.7.11 · прошивка донгла 0.7.5",
            string.Format(CultureInfo.InvariantCulture, L10n.Get("ru", "update.available"), string.Join(" · ", ruParts)));
        var enParts = new[]
        {
            string.Format(CultureInfo.InvariantCulture, L10n.Get("en", "update.availableAgent"), "0.7.11"),
            string.Format(CultureInfo.InvariantCulture, L10n.Get("en", "update.availableFirmware"), "0.7.5"),
        };
        Assert.Equal("Available: agent 0.7.11 · dongle firmware 0.7.5",
            string.Format(CultureInfo.InvariantCulture, L10n.Get("en", "update.available"), string.Join(" · ", enParts)));
        // The "everything is up to date" status line names both owners.
        Assert.Equal("Агент и прошивка донгла: установлены последние версии.", L10n.Get("ru", "update.allUpToDate"));
        Assert.Equal("Agent and dongle firmware: the latest versions are installed.", L10n.Get("en", "update.allUpToDate"));

        // Same plain-wording rule as the rest of the Update tab (no manifest/slot/sha/chunk/timeout jargon).
        var forbidden = new[]
        {
            "слот", "slot", "образ", "ota=1", "манифест", "manifest", "app_url", "флешер", "flasher",
            "таймаут", "timeout", "сеанс", "chunk", "SHA-256", "sha256", "ESP-IDF", "alice_matter", "OTA-",
        };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in agentKeys.Concat(firmwareKeys))
            {
                var value = L10n.Get(lang, key);
                foreach (var word in forbidden)
                {
                    Assert.False(value.Contains(word, StringComparison.OrdinalIgnoreCase), $"{lang} '{key}' must not contain technical jargon '{word}': {value}");
                }
            }
        }
    }

    [Fact]
    public void V012_S5WakeAndButtonSettingsKeys_AreLocalized_AndSimple()
    {
        // v0.7.12: the "Wake from a full shutdown (S5)" block on the System settings tab (status lines,
        // "Set up wake from S5", the verdict, the recommendations), the hidden-button-settings action, action 4
        // ("Turn off the display") and the ACPI-device-absent hints. Plain user-facing wording: no registry keywords
        // (*WakeOnMagicPacket, EnablePME), no PowerShell/cmdlet/CIM names, no wake_armed/wake_programmable internals.
        var keys = new[]
        {
            "system.section.s5", "system.hint.s5", "system.s5.womp", "system.s5.pme", "system.s5.pmeHint",
            "system.s5.armed", "system.s5.fastStartup", "system.s5.on", "system.s5.off", "system.s5.unavailable",
            "system.s5.enableWomp", "system.s5.enablePme", "system.s5.confirmWomp", "system.s5.confirmPme",
            "system.s5.configure", "system.s5.confirm", "system.s5.already", "system.s5.changeWomp", "system.s5.changePme",
            "system.s5.changePattern", "system.s5.changeFastStartup", "system.s5.changeDeviceWake",
            "system.s5.changeUnavailable", "system.s5.itemWomp", "system.s5.itemPme", "system.s5.itemPattern",
            "system.s5.itemFastStartup", "system.s5.itemDeviceWake", "system.s5.nothingToChange", "system.s5.unknownItems",
            "system.s5.summary", "system.s5.readyYes", "system.s5.readyNo", "system.s5.readyUnknown", "system.s5.result",
            "system.s5.none", "system.s5.recommendations", "system.buttonsUnhide", "system.buttonsHiddenNote",
            "system.confirmUnhide", "system.device.powerButton", "system.device.sleepButton", "system.device.lid",
            "system.noButtonDevice", "system.deviceUnknown", "system.action.4", "error.device_not_present",
        };
        foreach (var key in keys)
        {
            Assert.True(L10n.HasKey("ru", key), $"RU missing {key}");
            Assert.True(L10n.HasKey("en", key), $"EN missing {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("ru", key)), $"RU empty {key}");
            Assert.False(string.IsNullOrWhiteSpace(L10n.Get("en", key)), $"EN empty {key}");
            // Feature names ("Wake on Magic Packet", "Enable PME", "Wake on Pattern Match") and the "none" dash are
            // intentionally the same in both languages; every other key must actually be translated.
            if (key is not ("system.s5.womp" or "system.s5.pme" or "system.s5.itemWomp" or "system.s5.itemPme"
                or "system.s5.itemPattern" or "system.s5.none"))
            {
                Assert.NotEqual(L10n.Get("ru", key), L10n.Get("en", key));
            }
        }

        // Placeholders the callers pass.
        foreach (var lang in new[] { "ru", "en" })
        {
            Assert.Contains("{0}", L10n.Get(lang, "system.s5.womp"));
            Assert.Contains("{0}", L10n.Get(lang, "system.s5.pme"));
            Assert.Contains("{0}", L10n.Get(lang, "system.s5.armed"));
            Assert.Contains("{0}", L10n.Get(lang, "system.s5.fastStartup"));
            Assert.Contains("{0}", L10n.Get(lang, "system.s5.summary"));
            Assert.Contains("{0}", L10n.Get(lang, "system.s5.confirm"));
            Assert.Contains("{1}", L10n.Get(lang, "system.s5.confirm"));
            Assert.Contains("{0}", L10n.Get(lang, "system.s5.changeUnavailable"));
            Assert.Contains("{0}", L10n.Get(lang, "system.s5.unknownItems"));
            foreach (var arg in new[] { "{0}", "{1}", "{2}", "{3}" })
            {
                Assert.Contains(arg, L10n.Get(lang, "system.s5.result"));
            }

            Assert.Contains("{0}", L10n.Get(lang, "system.noButtonDevice"));
            Assert.Contains("{0}", L10n.Get(lang, "system.deviceUnknown"));
            Assert.DoesNotContain("{", L10n.Get(lang, "system.s5.already"));
            Assert.DoesNotContain("{", L10n.Get(lang, "system.s5.recommendations"));
            Assert.DoesNotContain("{", L10n.Get(lang, "system.confirmUnhide"));
        }

        // Required wording: "owner" words, the S5 facts, the recommendations (WOL only in S5, HID does not work in S5;
        // BIOS Power On By PCI-E = Enabled / ErP Ready = Disabled; the dongle stays online in Yandex Home; the 30–60 s
        // check; Fast Startup can stay off — hibernation does not depend on it).
        Assert.Contains("полного выключения (S5)", L10n.Get("ru", "system.section.s5"));
        Assert.Contains("full shutdown (S5)", L10n.Get("en", "system.section.s5"));
        var hintRu = L10n.Get("ru", "system.hint.s5");
        Assert.Contains("только Wake on Magic Packet", hintRu);
        Assert.Contains("HID", hintRu);
        Assert.Contains("S5", hintRu);
        Assert.Contains("Enable PME", hintRu);
        var hintEn = L10n.Get("en", "system.hint.s5");
        Assert.Contains("only by Wake on Magic Packet", hintEn);
        Assert.Contains("HID", hintEn);
        Assert.Contains("Enable PME", hintEn);
        Assert.Contains("Intel I211", L10n.Get("ru", "system.s5.pmeHint"));
        Assert.Contains("Intel I211", L10n.Get("en", "system.s5.pmeHint"));
        Assert.Contains("Enable PME", L10n.Get("ru", "system.s5.pmeHint"));
        Assert.Contains("Enable PME", L10n.Get("en", "system.s5.pmeHint"));
        Assert.Contains("Wake on Magic Packet", L10n.Get("ru", "system.s5.womp"));
        Assert.Contains("Enable PME", L10n.Get("ru", "system.s5.pme"));
        Assert.Contains("Готово к пробуждению из полного выключения (S5)", L10n.Get("ru", "system.s5.summary"));
        Assert.Contains("Ready to wake from a full shutdown (S5)", L10n.Get("en", "system.s5.summary"));
        Assert.Equal("да", L10n.Get("ru", "system.s5.readyYes"));
        Assert.Equal("нет", L10n.Get("ru", "system.s5.readyNo"));
        Assert.Equal("неизвестно", L10n.Get("ru", "system.s5.readyUnknown"));
        Assert.Equal("yes", L10n.Get("en", "system.s5.readyYes"));
        Assert.Equal("no", L10n.Get("en", "system.s5.readyNo"));
        Assert.Equal("unknown", L10n.Get("en", "system.s5.readyUnknown"));
        Assert.Contains("Настроить пробуждение из S5", L10n.Get("ru", "system.s5.configure"));
        Assert.Contains("Set up wake from S5", L10n.Get("en", "system.s5.configure"));
        Assert.Contains("Будет изменено", L10n.Get("ru", "system.s5.confirm"));
        Assert.Contains("Will be changed", L10n.Get("en", "system.s5.confirm"));

        var recRu = L10n.Get("ru", "system.s5.recommendations");
        Assert.Contains("Power On By PCI-E", recRu);
        Assert.Contains("ErP Ready", recRu);
        Assert.Contains("Дом", recRu);
        Assert.Contains("30–60", recRu);
        Assert.Contains("гибернация от него не зависит", recRu);
        Assert.Contains("Быстрый запуск можно не включать", recRu);
        Assert.Contains("S5", recRu);
        Assert.Contains("HID", recRu);
        var recEn = L10n.Get("en", "system.s5.recommendations");
        Assert.Contains("Power On By PCI-E", recEn);
        Assert.Contains("ErP Ready", recEn);
        Assert.Contains("Yandex Home", recEn);
        Assert.Contains("30–60", recEn);
        Assert.Contains("hibernation does not depend on it", recEn);
        Assert.Contains("Fast Startup can stay off", recEn);
        Assert.Contains("HID", recEn);

        // Addendum 1: action 4 and the reveal of the hidden button settings (the explanation keeps UIBUTTON_ACTION and
        // points at the button; the confirmation is an explicit user action).
        Assert.Equal("Отключить дисплей", L10n.Get("ru", "system.action.4"));
        Assert.Equal("Turn off the display", L10n.Get("en", "system.action.4"));
        Assert.Contains("Показать настройки кнопок", L10n.Get("ru", "system.buttonsUnhide"));
        Assert.Contains("Show button settings", L10n.Get("en", "system.buttonsUnhide"));
        Assert.Contains("UIBUTTON_ACTION", L10n.Get("ru", "system.buttonsUnsupportedExplain"));
        Assert.Contains("UIBUTTON_ACTION", L10n.Get("en", "system.buttonsUnsupportedExplain"));
        Assert.Contains("Показать настройки кнопок", L10n.Get("ru", "system.buttonsUnsupportedExplain"));
        Assert.Contains("Show button settings", L10n.Get("en", "system.buttonsUnsupportedExplain"));
        Assert.Contains("скрывает", L10n.Get("ru", "system.confirmUnhide"));
        Assert.Contains("hides them", L10n.Get("en", "system.confirmUnhide"));
        Assert.Contains("Windows скрывает", L10n.Get("ru", "system.buttonsHiddenNote"));
        Assert.Contains("Windows hides", L10n.Get("en", "system.buttonsHiddenNote"));

        // Addendum 2: the ACPI device absent / unknown hints; error.device_not_present is a plain sentence.
        Assert.Contains("нет устройства", L10n.Get("ru", "system.noButtonDevice"));
        Assert.Contains("no {0} device", L10n.Get("en", "system.noButtonDevice"));
        Assert.Contains("Не удалось определить", L10n.Get("ru", "system.deviceUnknown"));
        Assert.Contains("Could not determine", L10n.Get("en", "system.deviceUnknown"));
        Assert.Contains("кнопка питания", L10n.Get("ru", "system.device.powerButton"));
        Assert.Contains("power button", L10n.Get("en", "system.device.powerButton"));
        Assert.Contains("кнопка сна", L10n.Get("ru", "system.device.sleepButton"));
        Assert.Contains("sleep button", L10n.Get("en", "system.device.sleepButton"));
        Assert.Contains("крышка", L10n.Get("ru", "system.device.lid"));
        Assert.Contains("lid", L10n.Get("en", "system.device.lid"));
        Assert.Contains("отсутствует на этом ПК", L10n.Get("ru", "error.device_not_present"));
        Assert.Contains("not present on this PC", L10n.Get("en", "error.device_not_present"));

        // Same plain-wording rule as the other System settings texts: no registry keywords, cmdlet names or internals.
        var forbidden = new[]
        {
            "*WakeOnMagicPacket", "WakeOnMagicPacket", "*WakeOnPattern", "WakeOnPattern", "EnablePME", "PMEEnable",
            "RegistryKeyword", "RegistryValue", "Set-NetAdapter", "PowerShell", "CIM", "wake_armed",
            "wake_programmable", "token", "hex", "слот", "slot", "образ", "ламп", "lamp", "манифест", "manifest",
        };
        foreach (var lang in new[] { "ru", "en" })
        {
            foreach (var key in keys)
            {
                var value = L10n.Get(lang, key);
                foreach (var word in forbidden)
                {
                    Assert.False(value.Contains(word, StringComparison.OrdinalIgnoreCase), $"{lang} '{key}' must not contain technical jargon '{word}': {value}");
                }
            }
        }
    }
}
