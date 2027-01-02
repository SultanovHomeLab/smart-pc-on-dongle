using System.Globalization;

namespace AlicePC.Localization;

/// <summary>
/// Tiny RU/EN string catalog for tray, settings window, dialogs and notifications.
/// Keys are protocol/config identifiers; technical logs stay in English.
/// </summary>
public static class L10n
{
    public const string Russian = "ru";
    public const string English = "en";

    private static readonly Dictionary<string, string> Ru = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> En = new(StringComparer.Ordinal);

    static L10n()
    {
        void Add(string key, string ru, string en)
        {
            Ru[key] = ru;
            En[key] = en;
        }

        // v0.5.0: rebranding — brand/manufacturer "Home Lab", device "Smart PC On Dongle", program "Smart PC".
        Add("app.name", "Smart PC", "Smart PC");

        Add("tray.tooltip.connectedMode", "Smart PC: подключён · режим выключения: {0}", "Smart PC: connected · shutdown mode: {0}");
        // v0.4.0: the tooltip names the active transport (the long connectedMode line cannot fit "по Wi‑Fi" in 63 chars).
        Add("tray.tooltip.connectedUsb", "Smart PC: по USB · режим: {0}", "Smart PC: via USB · mode: {0}");
        Add("tray.tooltip.connectedWifi", "Smart PC: по Wi‑Fi · режим: {0}", "Smart PC: via Wi‑Fi · mode: {0}");
        Add("tray.tooltip.disconnected", "Smart PC: нет связи", "Smart PC: no connection");
        Add("tray.tooltip.serviceUnavailable", "Smart PC: служба недоступна", "Smart PC: service unavailable");
        Add("tray.tooltip.scheduled", "Smart PC — {0} через {1} с", "Smart PC — {0} in {1} s");
        Add("tray.tooltip.actionPending", "Smart PC — выполняется: {0}…", "Smart PC — performing: {0}…");
        Add("tray.menu.status", "Статус", "Status");
        Add("tray.menu.settings", "Настройки…", "Settings…");
        Add("tray.menu.update", "Обновление", "Update");
        Add("tray.menu.cancel", "Отменить: {0} (осталось {1} с)", "Cancel: {0} ({1} s left)");
        Add("tray.menu.exit", "Выход", "Exit");
        Add("tray.balloon.factoryReset.title", "Донгл Smart PC On Dongle сброшен", "Smart PC On Dongle reset");
        Add("tray.balloon.factoryReset.text", "Сопряжение сброшено кнопкой BOOT. Добавьте устройство в Яндекс заново по QR-коду.", "Pairing was reset with the BOOT button. Add the device to Yandex again using the QR code.");
        Add("tray.balloon.scheduled.title", "Smart PC — {0} через {1} с", "Smart PC — {0} in {1} s");
        Add("tray.balloon.scheduled.text", "Действие «{0}» начнётся через {1} с. Отменить можно в меню значка Smart PC (правой кнопкой мыши).", "The “{0}” action will start in {1} s. Cancel it from the Smart PC tray icon menu (right-click).");

        Add("dialog.title", "Smart PC", "Smart PC");
        Add("dialog.ok", "ОК", "OK");
        Add("dialog.close", "Закрыть", "Close");
        Add("dialog.unsaved", "Есть несохранённые изменения. Закрыть без сохранения?", "There are unsaved changes. Close without saving?");
        Add("dialog.closeWithoutSaving", "Закрыть без сохранения", "Close without saving");
        Add("dialog.stay", "Остаться", "Stay");
        Add("confirm.yes", "Да", "Yes");
        Add("confirm.cancel", "Отмена", "Cancel");

        Add("settings.title", "Smart PC — настройки", "Smart PC — settings");
        Add("settings.status.section", "Состояние", "Status");
        Add("settings.status.connection", "Связь с донглом:", "Dongle connection:");
        Add("settings.status.connected", "подключён", "connected");
        Add("settings.status.disconnected", "не найден", "not found");
        Add("settings.status.serviceUnavailable", "служба недоступна", "service unavailable");
        Add("settings.status.port", "COM-порт:", "COM port:");
        Add("settings.status.firmware", "Прошивка донгла:", "Dongle firmware:");
        Add("settings.status.pc", "Состояние ПК:", "PC state:");
        Add("settings.status.pcOn", "включён", "on");
        Add("settings.status.pcOff", "выключен", "off");
        Add("settings.status.pcUnknown", "неизвестно", "unknown");
        Add("settings.status.pcPending", "пробуждение…", "waking…");
        Add("settings.status.service", "Служба:", "Service:");
        Add("settings.status.serviceRunning", "работает, версия {0}", "running, version {0}");
        Add("settings.status.serviceStopped", "недоступна", "unavailable");
        Add("settings.status.serviceDev", "dev-консоль: симуляция, версия {0}", "dev console: simulated, version {0}");
        Add("settings.devBanner", "Режим разработки (dev-консоль): действия ПК симулируются — реальные выключение, сон и гибернация не выполняются. Это отдельный dev-процесс; служба Windows не используется.", "Development mode (dev console): PC actions are simulated — real shutdown, sleep and hibernate are NOT performed. This is a separate dev process; the Windows service is not used.");
        Add("settings.version", "Smart PC {0}", "Smart PC {0}");
        Add("settings.serviceUnavailableBanner", "Служба Smart PC недоступна. Установите/запустите службу (установщик Smart PC) — настройки сейчас только для просмотра.", "The Smart PC service is unavailable. Install/start the Smart PC service (Smart PC installer) — settings are read-only for now.");

        Add("tab.status", "Статус", "Status");
        Add("tab.settings", "Настройки", "Settings");
        Add("tab.system", "Настройки системы", "System settings");
        Add("tab.update", "Обновление", "Update");
        Add("tab.pairing", "Сопряжение", "Pairing");

        Add("status.modeLine", "Выбранный режим выключения: {0}", "Selected shutdown mode: {0}");
        Add("status.modeNone", "не выбран", "not selected");
        Add("status.modes.section", "Режимы выключения", "Shutdown modes");
        // v0.5.0: no renaming — three radio buttons; a click changes the mode on the dongle (@A|SELECT).
        Add("status.modes.hint", "Выберите, что должен делать ПК при выключении: гибернация, сон или выключение. Выбор сохраняется в донгле и сразу применяется к переключателям в Яндекс Доме; выбранный режим отмечен.", "Choose what the PC should do when turned off: hibernate, sleep or shut down. The choice is saved in the dongle and applies immediately to the switches in Yandex Home; the selected mode is marked.");
        Add("status.modes.applying", "Применяется…", "Applying…");
        Add("status.modes.selectOk", "Режим изменён.", "Mode changed.");
        Add("status.modes.selectFailed", "Не удалось изменить режим. Проверьте связь с донглом и повторите.", "Could not change the mode. Check the connection to the dongle and try again.");
        Add("status.modes.disabledHint", "Сменить режим можно, когда донгл подключён по USB или Wi‑Fi. В режиме разработки выбор недоступен.", "The mode can be changed when the dongle is connected over USB or Wi‑Fi. In development mode the selection is unavailable.");
        // v0.6.0: the user asked for a hint next to the three switches: in the Yandex Home app they may appear
        // as "bulbs" and can be renamed there. The agent itself never renames anything (0.5.0 removed renaming).
        Add("status.modes.renameHint", "В приложении «Дом с Алисой» эти три переключателя могут отображаться как «лампочки». Там их можно переименовать в «Гибернация», «Сон» и «Выключение» — чтобы названия совпадали.", "In the Yandex Home app these three switches may appear as “bulbs”. There you can rename them to “Hibernate”, “Sleep” and “Shut down” so the names match.");
        // v0.6.0 (nit N2 of 0.5.0): the mode radios work only on firmware 0.5.0+ (@A|SELECT).
        Add("status.modes.oldFirmwareHint", "Выбор режима из приложения работает на прошивке 0.5.0 и новее — обновите прошивку донгла на вкладке «Обновление».", "Choosing the mode from the app requires firmware 0.5.0 or newer — update the dongle firmware on the “Update” tab.");
        // v0.6.0: persistent pairing QR block on the Status tab (same QR/code as the wizard).
        Add("status.pairing.section", "Сопряжение", "Pairing");
        Add("status.pairing.code", "Код для добавления вручную: {0}", "Manual setup code: {0}");
        Add("status.pairing.hint", "Дом с Алисой → Добавить устройство → по QR-коду или коду", "Yandex Home → Add device → by QR code or code");
        Add("status.pairing.note", "QR-код и код постоянные для этого устройства: наведите камеру на экран или введите код вручную.", "The QR code and the code are permanent for this device: point the camera at the screen or enter the code manually.");

        // v0.6.0: "Pairing" tab — @A|PAIR / @A|RESET. Main UI texts are simple (no Matter/fabric/endpoint/NVS/
        // token jargon); technical details go to the log / the Details box.
        Add("pairing.section", "Сопряжение с «Домом с Алисой»", "Pairing with Yandex Home");
        Add("pairing.hint", "Здесь можно включить режим сопряжения и показать QR-код, а также сбросить сопряжение или полностью сбросить устройство. QR-код и код постоянные для этого устройства.", "Here you can start pairing mode and show the QR code, reset the pairing or reset the device completely. The QR code and the code are permanent for this device.");
        Add("pairing.state.loading", "Проверка состояния…", "Checking the state…");
        Add("pairing.state.commissioned", "Сопряжено с «Домом с Алисой».", "Paired with Yandex Home.");
        Add("pairing.state.notCommissioned", "Не сопряжено — добавьте устройство в «Дом с Алисой» по QR-коду.", "Not paired — add the device in Yandex Home by QR code.");
        Add("pairing.state.windowOpen", "Окно сопряжения открыто — осталось {0} мин. Добавьте устройство в «Дом с Алисой» по QR-коду.", "The pairing window is open — {0} min left. Add the device in Yandex Home by QR code.");
        Add("pairing.state.windowOpenNoRemaining", "Окно сопряжения открыто. Добавьте устройство в «Дом с Алисой» по QR-коду.", "The pairing window is open. Add the device in Yandex Home by QR code.");
        Add("pairing.state.unknown", "Состояние сопряжения неизвестно.", "The pairing state is unknown.");
        Add("pairing.state.unknownSub", "Нажмите «Обновить», чтобы прочитать состояние донгла.", "Click “Refresh” to read the dongle state.");
        Add("pairing.state.offline", "Донгл не подключён. Подключите его по USB или Wi‑Fi — состояние обновится автоматически.", "The dongle is not connected. Connect it over USB or Wi‑Fi — the state will refresh automatically.");
        Add("pairing.state.restarting", "Донгл перезагружается и открывает окно сопряжения на 15 минут. Добавьте устройство в «Дом с Алисой» по QR-коду.", "The dongle is restarting and opens a 15-minute pairing window. Add the device in Yandex Home by QR code.");
        Add("pairing.state.unpairedSub", "Нажмите «Включить режим сопряжения и показать QR» — окно откроется на 15 минут.", "Click “Start pairing mode and show the QR code” — the window opens for 15 minutes.");
        Add("pairing.commissionedSub", "Донгл уже сопряжён. Для повторного сопряжения нажмите «Сбросить сопряжение» — окно сопряжения откроется автоматически после перезагрузки.", "The dongle is already paired. To pair it again, click “Reset pairing” — the pairing window opens automatically after the reboot.");
        Add("pairing.btnOpen", "Включить режим сопряжения и показать QR", "Start pairing mode and show the QR code");
        Add("pairing.btnShowQr", "Показать QR", "Show QR");
        Add("pairing.btnRefresh", "Обновить", "Refresh");
        Add("pairing.btnResetPairing", "Сбросить сопряжение", "Reset pairing");
        Add("pairing.btnResetFull", "Сбросить устройство полностью", "Reset the device completely");
        Add("pairing.btnGoUpdate", "Открыть «Обновление»", "Open the Update tab");
        Add("pairing.qr.title", "Добавление устройства", "Adding the device");
        Add("pairing.qr.code", "Код для добавления вручную: {0}", "Manual setup code: {0}");
        Add("pairing.qr.hint", "Дом с Алисой → Добавить устройство → по QR-коду или коду", "Yandex Home → Add device → by QR code or code");
        Add("pairing.qr.note", "Окно добавления открыто 15 минут после перезагрузки донгла. Если оно закрылось — нажмите «Включить режим сопряжения и показать QR».", "The add-device window is open for 15 minutes after the dongle restarts. If it has closed, click “Start pairing mode and show the QR code”.");
        Add("pairing.openOk", "Режим сопряжения включён. Отсканируйте QR-код или введите код вручную.", "Pairing mode is on. Scan the QR code or enter the code manually.");
        Add("pairing.openFailed", "Не удалось включить режим сопряжения. Попробуйте ещё раз.", "Could not start pairing mode. Try again.");
        Add("pairing.resetPairingOk", "Сопряжение сброшено. Донгл перезагружается и открывает окно сопряжения на 15 минут: удалите старое устройство в «Доме с Алисой» и добавьте его заново по QR-коду.", "Pairing has been reset. The dongle is restarting and opens a 15-minute pairing window: remove the old device in Yandex Home and add it again by QR code.");
        Add("pairing.resetPairingFailed", "Не удалось сбросить сопряжение. Устройство не изменено.", "Could not reset pairing. The device was not changed.");
        Add("pairing.resetFullOk", "Устройство сброшено полностью: оно как из коробки. Донгл перезагружается и открывает окно сопряжения на 15 минут. Подключите донгл по USB и добавьте его заново по QR-коду — настройки и доступ по Wi‑Fi восстановятся автоматически.", "The device has been reset completely: it is like new. The dongle is restarting and opens a 15-minute pairing window. Connect the dongle over USB and add it again by QR code — settings and Wi‑Fi access will be restored automatically.");
        Add("pairing.resetFullFailed", "Не удалось сбросить устройство. Устройство не изменено.", "Could not reset the device. The device was not changed.");
        Add("pairing.fullUsbOnlyHint", "Полный сброс доступен только по USB. Подключите донгл к компьютеру по USB.", "A full reset is available over USB only. Connect the dongle to the computer over USB.");
        Add("pairing.oldFirmware", "Требуется прошивка 0.6.0 — обновите прошивку донгла на вкладке «Обновление».", "Firmware 0.6.0 is required — update the dongle firmware on the “Update” tab.");
        Add("pairing.oldFirmwareHint", "Сопряжение и сброс из приложения работают на прошивке 0.6.0 и новее.", "Pairing and reset from the app require firmware 0.6.0 or newer.");
        Add("pairing.busyHint", "Сейчас выполняется обновление прошивки, прошивка платы или действие ПК. Дождитесь завершения.", "A firmware update, board flashing or a PC action is in progress. Wait until it finishes.");
        Add("pairing.confirm.titlePairing", "Сбросить сопряжение?", "Reset pairing?");
        Add("pairing.confirm.textPairing", "Устройство будет отвязано от «Дома с Алисой». Настройки и доступ приложения к донглу по Wi‑Fi сохраняются. После сброса донгл перезагрузится и откроет окно сопряжения на 15 минут: удалите старое устройство в «Доме с Алисой» и добавьте его заново по QR-коду. Связь по Wi‑Fi появится после добавления.", "The device will be unlinked from Yandex Home. The app's settings and Wi‑Fi access to the dongle are kept. After the reset the dongle restarts and opens a 15-minute pairing window: remove the old device in Yandex Home and add it again by QR code. Wi‑Fi connectivity will appear after you add it.");
        Add("pairing.confirm.titleFull", "Сбросить устройство полностью?", "Reset the device completely?");
        Add("pairing.confirm.textFull", "Устройство станет как из коробки: будут стёрты сопряжение, настройки донгла и доступ по Wi‑Fi. Прошивка останется. Донгл перезагрузится и откроет окно сопряжения на 15 минут; понадобится подключить его по USB и снова добавить в «Дом с Алисой» по QR-коду. Настройки и доступ по Wi‑Fi восстановятся автоматически при подключении по USB.", "The device will be like new: pairing, the dongle settings and Wi‑Fi access will be erased. The firmware stays. The dongle restarts and opens a 15-minute pairing window; you will need to connect it over USB and add it to Yandex Home again by QR code. Settings and Wi‑Fi access are restored automatically when it is connected over USB.");
        Add("pairing.confirm.yes", "Сбросить", "Reset");
        Add("pairing.error.unknown_cmd", "Эта функция недоступна на текущей прошивке донгла. Требуется прошивка 0.6.0 — обновите её на вкладке «Обновление».", "This feature is not available on the current dongle firmware. Firmware 0.6.0 is required — update it on the “Update” tab.");
        Add("pairing.error.usb_only", "Полный сброс доступен только по USB — подключите донгл к компьютеру по USB.", "A full reset is available over USB only — connect the dongle to the computer over USB.");
        Add("pairing.error.nvs", "Не удалось стереть память донгла — устройство не изменено. Попробуйте ещё раз.", "Could not erase the dongle memory — the device was not changed. Try again.");
        Add("pairing.error.not_ready", "Донгл ещё не готов. Попробуйте через несколько секунд.", "The dongle is not ready yet. Try again in a few seconds.");
        Add("pairing.error.bad_arg", "Донгл не понял команду. Обновите прошивку и повторите.", "The dongle did not understand the command. Update the firmware and try again.");
        Add("pairing.error.internal", "Донгл не смог выполнить действие. Попробуйте ещё раз.", "The dongle could not perform the operation. Try again.");
        Add("pairing.error.not_connected", "Донгл не подключён. Подключите его по USB или Wi‑Fi и повторите.", "The dongle is not connected. Connect it over USB or Wi‑Fi and try again.");
        Add("pairing.error.disconnected", "Связь с донглом прервалась. Проверьте подключение и повторите.", "The connection to the dongle was lost. Check the connection and try again.");
        Add("pairing.error.busy", "Сейчас выполняется другое действие. Дождитесь его завершения и повторите.", "Another operation is in progress. Wait until it finishes and try again.");
        Add("pairing.error.commissioned", "Донгл уже сопряжён. Для повторного сопряжения нажмите «Сбросить сопряжение» — окно сопряжения откроется автоматически после перезагрузки.", "The dongle is already paired. To pair it again, click “Reset pairing” — the pairing window opens automatically after the reboot.");
        Add("pairing.error.timeout", "Донгл не ответил. Проверьте связь с донглом и повторите.", "The dongle did not answer. Check the connection to the dongle and try again.");
        Add("pairing.error.generic", "Не удалось выполнить действие. Попробуйте ещё раз.", "Could not perform the operation. Try again.");
        Add("settings.saved", "Сохранено", "Saved");
        // v0.7.16: the Settings tab saves automatically; the status line shows these instead of a Save button.
        Add("settings.saving", "Сохранение…", "Saving…");
        Add("settings.autosaveHint", "Изменения сохраняются автоматически", "Changes are saved automatically");

        Add("settings.action.hibernate", "Гибернация", "Hibernate");
        Add("settings.action.sleep", "Сон", "Sleep");
        Add("settings.action.shutdown", "Выключение", "Shut down");
        Add("settings.action.none", "Ничего", "Do nothing");

        Add("settings.wol.section", "Пробуждение по сети (Wake-on-LAN)", "Wake-on-LAN");
        Add("settings.wol.enabled", "Разрешить пробуждение по сети (WOL)", "Enable Wake-on-LAN");
        Add("settings.wol.adapter", "Ethernet-адаптер:", "Ethernet adapter:");
        Add("settings.wol.adapterNone", "—", "—");
        Add("settings.wol.adapterUp", "подключён", "up");
        Add("settings.wol.adapterDown", "не подключён", "down");
        Add("settings.wol.mac", "MAC-адрес:", "MAC address:");
        Add("settings.wol.macHint", "Формат: 02-A1-B2-C3-D4-E5 или 02A1B2C3D4E5. Пустое поле — автоопределение.", "Format: 02-A1-B2-C3-D4-E5 or 02A1B2C3D4E5. Empty field means auto-detect.");
        Add("settings.wol.auto", "Определить автоматически", "Detect automatically");
        Add("settings.wol.detected", "Найдено: {0}", "Detected: {0}");
        Add("settings.wol.notDetected", "Физический Ethernet-адаптер не найден — введите MAC вручную.", "No physical Ethernet adapter found — enter the MAC manually.");
        Add("settings.wol.test", "Проверить WOL", "Test WOL");
        Add("settings.wol.testing", "Отправка TEST WOL…", "Sending TEST WOL…");
        Add("settings.wol.testOk", "WOL-пакет отправлен на {0}", "WOL packet sent to {0}");
        Add("settings.wol.testFailed", "WOL не отправлен: {0}", "WOL was not sent: {0}");
        Add("settings.wol.testTimeout", "донгл не ответил на TEST WOL", "the dongle did not respond to TEST WOL");
        Add("settings.wol.testServiceTimeout", "служба не ответила на запрос", "the service did not respond");
        Add("settings.wol.testNoLink", "донгл не подключён", "dongle is not connected");
        Add("settings.wol.testNoMac", "не задан MAC-адрес", "MAC address is not set");
        Add("settings.wol.testWolDisabled", "WOL отключён в настройках", "WOL is disabled in settings");

        Add("settings.hid.section", "USB HID-пробуждение", "USB HID wake");
        Add("settings.hid.enabled", "Разрешить пробуждение клавишей/мышью (HID)", "Enable wake by key/mouse (HID)");
        Add("settings.hid.key", "Клавиша пробуждения:", "Wake key:");
        Add("settings.hid.key.space", "Space (пробел)", "Space");
        Add("settings.hid.key.esc", "Esc", "Esc");
        Add("settings.hid.key.rclick", "Правая кнопка мыши", "Right mouse click");
        Add("settings.hid.key.none", "Не использовать", "None");
        Add("settings.hid.note", "HID работает, только когда донгл подключён к этому ПК по USB. Для пробуждения из полного выключения используйте WOL.", "HID works only while the dongle is plugged into this PC. Use WOL to wake from a full shutdown.");

        Add("settings.connection.section", "Подключение донгла", "Dongle connection");
        Add("settings.connection.autoHint", "По умолчанию — автоматически: донгл ищется по VID 303A и PID 82A0. Ручной COM-порт нужен только для нестандартной прошивки.", "Automatic by default: the dongle is found by VID 303A and PID 82A0. A manual COM port is only needed for non-standard firmware.");
        Add("settings.wake.section", "Пробуждение ПК", "PC wake-up");
        Add("settings.behavior.section", "Поведение", "Behaviour");
        Add("settings.interface.section", "Интерфейс", "Interface");
        Add("settings.service.section", "Служебное", "Maintenance");
        Add("settings.general.language", "Язык:", "Language:");
        Add("settings.general.languageAuto", "Авто (язык системы)", "Auto (system language)");
        Add("settings.general.portMode", "COM-порт донгла:", "Dongle COM port:");
        Add("settings.general.portAuto", "Авто (поиск донгла)", "Auto (detect dongle)");
        Add("settings.general.portManual", "Вручную", "Manual");
        Add("settings.general.portName", "Имя порта:", "Port name:");
        Add("settings.general.portPlaceholder", "например, COM5", "e.g. COM5");
        Add("settings.general.portProbe", "Расширенный поиск: опрашивать USB COM-порты (только для нестандартной прошивки)", "Extended search: probe USB COM ports (non-standard firmware only)");
        Add("settings.general.delay", "Задержка действий ПК, с:", "Power action delay, s:");
        Add("settings.general.delayHint", "Действие начнётся через указанное число секунд; 0 — без задержки. Для выключения задержка передаётся shutdown.exe (/t), для гибернации и сна работает таймер агента. Пока идёт отсчёт, действие можно отменить в трее или здесь.", "The action starts after the configured number of seconds; 0 = no delay. For shutdown the delay is passed to shutdown.exe (/t); hibernate and sleep use the agent's timer. While counting down, the action can be cancelled in the tray or here.");

        Add("settings.power.countdown", "Запланировано: {0} через {1} с", "Scheduled: {0} in {1} s");
        Add("settings.power.cancel", "Отменить действие", "Cancel action");

        Add("settings.buttons.openLogs", "Открыть логи", "Open logs");
        Add("settings.buttons.openConfig", "Открыть конфиг", "Open config");

        Add("settings.action.sent", "Команда отправлена", "Command sent");
        Add("settings.action.failed", "Не удалось выполнить: {0}", "Failed: {0}");

        Add("system.refresh", "Обновить статус", "Refresh status");
        Add("system.loading", "Чтение настроек системы…", "Reading system settings…");
        Add("system.loadFailed", "Не удалось прочитать настройки системы: {0}", "Failed to read system settings: {0}");
        Add("system.adminNote", "Изменения применяет служба Smart PC (LocalSystem) по запросу трея. UAC не запрашивается: изменить эти настройки может любой интерактивный пользователь этого ПК, включая RDP. Подтверждение в окне — защита от случайного нажатия, а не граница безопасности.", "Changes are applied by the Smart PC service (LocalSystem) when the tray asks. UAC is not requested: any interactive user of this PC, including RDP, can change these settings. The confirmation in the window guards against accidental clicks; it is not a security boundary.");
        Add("system.readOnlyDev", "Режим разработки: вкладка доступна только для чтения (dev-консоль не меняет настройки Windows).", "Development mode: this tab is read-only (the dev console never changes Windows settings).");
        Add("system.applyOk", "Настройки применены и проверены чтением.", "Settings applied and verified by reading back.");
        Add("system.applyFailed", "Не удалось применить настройку: {0}", "Failed to apply the setting: {0}");
        Add("system.noChanges", "Нет изменений для применения.", "There are no changes to apply.");

        Add("system.section.power", "Кнопка питания, кнопка сна и крышка", "Power button, sleep button and lid");
        Add("system.hint.power", "Что делать при нажатии кнопок и закрытии крышки. Применяется к текущей схеме электропитания; от батареи и от сети — отдельно.", "What happens when the buttons are pressed or the lid is closed. Applied to the current power plan; plugged in and on battery are configured separately.");
        Add("system.buttonsUnsupportedExplain", "Windows не отдаёт настройки кнопки питания, кнопки сна и крышки: в схеме электропитания есть только UIBUTTON_ACTION (кнопка питания в меню «Пуск»). Обычно Windows скрывает их по умолчанию — нажмите «Показать настройки кнопок»: агент попросит службу открыть их (это обратимо), и после «Обновить статус» их можно будет менять. Если кнопки нет или она не помогла — это ограничение Windows/прошивки: попробуйте Панель управления → Электропитание → «Действия кнопок питания» или BIOS.", "Windows does not expose the power button, sleep button or lid settings: the power plan only has UIBUTTON_ACTION (the power button in the Start menu). Windows usually hides them by default — click “Show button settings”: the agent asks the service to reveal them (reversible), and after “Refresh status” they can be changed. If there is no button or it did not help, it is a Windows/firmware limitation: try Control Panel → Power Options → “Choose what the power buttons do” or the BIOS.");
        Add("system.powerButton", "Кнопка питания", "Power button");
        Add("system.sleepButton", "Кнопка сна", "Sleep button");
        Add("system.lid", "Закрытие крышки", "Closing the lid");
        Add("system.ac", "От сети", "Plugged in");
        Add("system.dc", "От батареи", "On battery");
        Add("system.action.0", "Ничего", "Do nothing");
        Add("system.action.1", "Сон", "Sleep");
        Add("system.action.2", "Гибернация", "Hibernate");
        Add("system.action.3", "Выключение", "Shut down");
        Add("system.action.4", "Отключить дисплей", "Turn off the display");
        Add("system.current", "Сейчас: {0}", "Now: {0}");
        Add("system.notSupported", "недоступно в Windows", "not exposed by Windows");
        Add("system.applyPower", "Применить действия кнопок", "Apply button actions");
        Add("system.confirmPower", "Изменить действия кнопок питания/крышки?\n\n{0}\n\nИзменения применяются к текущей схеме электропитания.", "Change the power button / lid actions?\n\n{0}\n\nChanges are applied to the current power plan.");
        Add("system.change", "{0}: {1} → {2}", "{0}: {1} → {2}");

        Add("system.section.hibernate", "Гибернация", "Hibernation");
        Add("system.hint.hibernate", "Гибернация сохраняет открытые программы на диск. Если выключить, Windows удалит файл hiberfil.sys; гибернация станет недоступна, а быстрый запуск тоже может отключиться.", "Hibernation saves open programs to disk. If disabled, Windows removes hiberfil.sys; hibernation becomes unavailable and Fast Startup may also be disabled.");
        Add("system.hibernateOn", "Включена", "Enabled");
        Add("system.hibernateOff", "Выключена", "Disabled");
        Add("system.confirmHibernateOn", "Включить гибернацию? Windows создаст файл hiberfil.sys.", "Enable hibernation? Windows will create hiberfil.sys.");
        Add("system.confirmHibernateOff", "Выключить гибернацию? Файл hiberfil.sys будет удалён, гибернация станет недоступна, быстрый запуск тоже может отключиться.", "Disable hibernation? hiberfil.sys will be removed, hibernation becomes unavailable and Fast Startup may be turned off too.");
        Add("system.enable", "Включить", "Enable");
        Add("system.disable", "Выключить", "Disable");

        Add("system.section.fastStartup", "Быстрый запуск (Fast Startup)", "Fast Startup");
        Add("system.hint.fastStartup", "Быстрый запуск ускоряет загрузку, но иногда мешает пробуждению по WOL из полного выключения. Если WOL не будит ПК из S5, попробуйте выключить.", "Fast Startup speeds up booting but can interfere with Wake-on-LAN from a full shutdown. If WOL does not wake the PC from S5, try disabling it.");
        Add("system.fastStartupOn", "Включён", "Enabled");
        Add("system.fastStartupOff", "Выключен", "Disabled");
        Add("system.fastStartupNeedsHibernate", "Быстрый запуск недоступен: сначала включите гибернацию — без неё Windows не создаёт hiberfil.sys и быстрый запуск не работает.", "Fast Startup is unavailable: enable hibernation first — without it Windows does not create hiberfil.sys and Fast Startup does not work.");
        Add("system.fastStartupOnNoHibernate", "Включён, но гибернация выключена — быстрый запуск не работает.", "Enabled, but hibernation is disabled — Fast Startup does not work.");
        Add("system.confirmFastStartupOn", "Включить быстрый запуск?", "Enable Fast Startup?");
        Add("system.confirmFastStartupOff", "Выключить быстрый запуск? Он перестанет ускорять загрузку, но WOL из полного выключения будет работать надёжнее.", "Disable Fast Startup? Boot will no longer be accelerated, but Wake-on-LAN from a full shutdown becomes more reliable.");

        Add("system.section.wake", "Пробуждение (Wake)", "Wake");
        Add("system.hint.wake", "WOL — основной способ разбудить ПК из полного выключения; HID обычно не будит из S5. WOL зависит от BIOS и настроек сетевого адаптера.", "WOL is the primary way to wake the PC from a full shutdown; HID usually cannot wake from S5. WOL depends on the BIOS and the network adapter settings.");
        Add("system.nic", "Сетевой адаптер: {0}", "Network adapter: {0}");
        Add("system.nicNone", "физический Ethernet-адаптер не найден", "no physical Ethernet adapter found");
        Add("system.nicWol", "Wake on Magic Packet: {0}", "Wake on Magic Packet: {0}");
        // v0.4.3: Wake on Pattern Match option (read-only status here; the user disables it explicitly).
        Add("system.nicPattern", "Пробуждение по шаблону пакета (Wake on Pattern Match): {0}", "Wake on Pattern Match: {0}");
        Add("system.patternOn", "Включено", "Enabled");
        Add("system.patternOff", "Отключено", "Disabled");
        Add("system.patternUnavailable", "Недоступно", "Not available");
        Add("system.patternHint", "Сетевая карта может просыпаться от отдельных сетевых пакетов (ARP-запросы, входящие подключения и т. п.) — это иногда вызывает случайные включения ПК. Для Smart PC это не нужно: донгл Smart PC On Dongle будит ПК магическим пакетом (Wake on Magic Packet). Если ПК включается сам — рекомендуем отключить.", "The network adapter can wake the PC on certain network packets (ARP requests, incoming connections, etc.), which sometimes causes random wake-ups. Smart PC does not need it: the Smart PC On Dongle wakes the PC with a magic packet (Wake on Magic Packet). If the PC wakes up by itself, we recommend disabling it.");
        Add("system.patternNotSupported", "Адаптер не сообщает эту настройку (или драйвер её не поддерживает).", "The adapter does not report this setting (or its driver does not support it).");
        Add("system.patternDisable", "Отключить Wake on Pattern Match", "Disable Wake on Pattern Match");
        Add("system.patternEnable", "Включить Wake on Pattern Match", "Enable Wake on Pattern Match");
        Add("system.confirmPatternOff", "Отключить Wake on Pattern Match?\n\nПробуждение от донгла (Wake on Magic Packet) продолжит работать: донгл будит ПК магическим пакетом. Случайные пробуждения от других сетевых пакетов (ARP-запросы, входящие подключения и т. п.) после этого станут невозможны. Включить обратно можно этой же кнопкой.", "Disable Wake on Pattern Match?\n\nWaking from the dongle (Wake on Magic Packet) will keep working: the dongle wakes the PC with a magic packet. Random wake-ups from other network packets (ARP requests, incoming connections, etc.) will no longer be possible. You can turn it back on with the same button.");
        Add("system.confirmPatternOn", "Включить Wake on Pattern Match?\n\nСетевые пакеты (ARP-запросы, входящие подключения и т. п.) снова смогут будить ПК — это может вызывать случайные включения.", "Enable Wake on Pattern Match?\n\nNetwork packets (ARP requests, incoming connections, etc.) will be able to wake the PC again — this may cause random wake-ups.");
        Add("system.nicArmed", "Разрешено будить (wake_armed): {0}", "Allowed to wake (wake_armed): {0}");
        Add("system.nicProgrammable", "Поддерживает пробуждение (wake_programmable): {0}", "Supports wake (wake_programmable): {0}");
        Add("system.yes", "да", "yes");
        Add("system.no", "нет", "no");
        Add("system.on", "включено", "enabled");
        Add("system.off", "выключено", "disabled");
        Add("system.unknown", "неизвестно", "unknown");
        Add("system.nicEnableWake", "Разрешить пробуждение", "Allow wake-up");
        Add("system.nicAlready", "Пробуждение для адаптера уже разрешено.", "Wake-up is already allowed for the adapter.");
        Add("system.nicNotProgrammable", "Адаптер не поддерживает пробуждение (нет в wake_programmable) — проверьте драйвер и BIOS.", "The adapter does not support wake (not in wake_programmable) — check the driver and BIOS.");
        Add("system.nicNoneHint", "Физический Ethernet-адаптер не найден — WOL недоступен.", "No physical Ethernet adapter found — WOL is unavailable.");
        Add("system.confirmNicWake", "Разрешить пробуждение для адаптера «{0}»?\n\nWindows добавит его в список устройств, пробуждающих ПК (wake_armed).", "Allow wake-up for the adapter “{0}”?\n\nWindows will add it to the wake-capable devices list (wake_armed).");
        Add("system.hidTitle", "HID-устройства донгла", "Dongle HID devices");
        Add("system.hidNone", "HID-устройства донгла (VID 303A/PID 82A0) не найдены — подключите донгл по USB.", "Dongle HID devices (VID 303A/PID 82A0) not found — connect the dongle via USB.");
        Add("system.hidRow", "{0}: {1}", "{0}: {1}");
        Add("system.hidArmed", "разрешено будить", "wake allowed");
        Add("system.hidNotArmed", "не разрешено", "not allowed");
        Add("system.hidEntries", "одноимённые устройства в списках пробуждения: {0}", "same-name wake entries: {0}");
        Add("system.hidAlready", "Пробуждение HID-устройств донгла уже разрешено.", "Dongle HID wake-up is already allowed.");
        Add("system.hidEnableWake", "Разрешить пробуждение HID донгла", "Allow dongle HID wake-up");
        Add("system.hidAmbiguous", "Windows показывает несколько одноимённых HID-устройств, поэтому нельзя точно определить, какие из них принадлежат донглу. Автоматически включать пробуждение для всех не будем. Включите нужные устройства вручную: Диспетчер устройств → Свойства → Управление электропитанием → «Разрешить этому устройству выводить компьютер из ждущего режима».", "Windows lists several same-name HID devices, so the dongle's ones cannot be identified reliably. We will not blindly enable wake for all of them. Enable them manually: Device Manager → Properties → Power Management → “Allow this device to wake the computer”.");
        Add("system.hidNotProgrammable", "HID-устройства донгла не поддерживают пробуждение (нет в wake_programmable).", "The dongle HID devices do not support wake (not in wake_programmable).");
        Add("system.hidNote", "Windows не различает одноимённые HID-устройства: статус показан по имени. Для точной настройки — Диспетчер устройств → Свойства → Управление электропитанием.", "Windows does not distinguish same-name HID devices: the status is shown by name. For precise control use Device Manager → Properties → Power Management.");
        Add("system.confirmHidWake", "Разрешить пробуждение для HID-устройств донгла: {0}?", "Allow wake-up for dongle HID devices: {0}?");
        Add("system.hidUnsaved", "HID-устройства донгла найдены, но не разрешены для пробуждения; автоматически включить нельзя (см. подсказку).", "Dongle HID devices found but not allowed to wake; cannot enable automatically (see hint).");

        // v0.7.12: wake from a full shutdown (S5) — Enable PME, Wake on Magic Packet, readiness rules,
        // the "Set up wake from S5" button and its recommendations; plus the hidden power-button settings.
        Add("system.section.s5", "Пробуждение из полного выключения (S5)", "Wake from a full shutdown (S5)");
        Add("system.hint.s5", "Из полного выключения (S5) ПК будит только Wake on Magic Packet — магический пакет, который донгл отправляет по команде «Включить» (USB HID донгла в S5 не работает; из сна и гибернации ПК будят и WOL, и HID). Нужны: Wake on Magic Packet = Вкл, Enable PME = Вкл (у Intel I211 без PME карта не будит из S5) и разрешение адаптеру будить; быстрый запуск может мешать.", "From a full shutdown (S5) the PC is woken only by Wake on Magic Packet — the magic packet the dongle sends when you click “Turn on” (the dongle's USB HID does not work in S5; from sleep and hibernation both WOL and HID wake the PC). Needed: Wake on Magic Packet = On, Enable PME = On (on Intel I211 the NIC does not wake from S5 without PME) and the adapter allowed to wake; Fast Startup may interfere.");
        Add("system.s5.womp", "Wake on Magic Packet: {0}", "Wake on Magic Packet: {0}");
        Add("system.s5.pme", "Enable PME: {0}", "Enable PME: {0}");
        Add("system.s5.pmeHint", "Без Enable PME карта Intel не будит ПК из полного выключения — в свойствах адаптера Windows должно быть Enable PME = Enabled (у Intel I211 — именно так).", "Without Enable PME an Intel NIC does not wake the PC from a full shutdown — the adapter's Windows properties must have Enable PME = Enabled (that is how it is on Intel I211).");
        Add("system.s5.armed", "Адаптер разрешён будить: {0}", "Adapter allowed to wake the PC: {0}");
        Add("system.s5.fastStartup", "Быстрый запуск: {0}", "Fast Startup: {0}");
        Add("system.s5.on", "Вкл", "On");
        Add("system.s5.off", "Выкл", "Off");
        Add("system.s5.unavailable", "Недоступно", "Not available");
        Add("system.s5.enableWomp", "Включить Wake on Magic Packet", "Turn on Wake on Magic Packet");
        Add("system.s5.enablePme", "Включить Enable PME", "Turn on Enable PME");
        Add("system.s5.confirmWomp", "Включить Wake on Magic Packet для адаптера «{0}»?\n\nАдаптер будет просыпаться по магическому пакету — его отправляет донгл при команде «Включить».", "Turn on Wake on Magic Packet for the adapter “{0}”?\n\nThe adapter will wake on a magic packet — the dongle sends it when you click “Turn on”.");
        Add("system.s5.confirmPme", "Включить Enable PME для адаптера «{0}»?\n\nБез Enable PME карта Intel не будит ПК из полного выключения (S5).", "Turn on Enable PME for the adapter “{0}”?\n\nWithout Enable PME an Intel NIC does not wake the PC from a full shutdown (S5).");
        Add("system.s5.configure", "Настроить пробуждение из S5", "Set up wake from S5");
        Add("system.s5.confirm", "Настроить пробуждение из полного выключения (S5) для адаптера «{0}»?\n\nБудет изменено:\n{1}\n\nWindows применит настройки, после чего агент проверит их чтением.", "Set up wake from a full shutdown (S5) for the adapter “{0}”?\n\nWill be changed:\n{1}\n\nWindows applies the settings and the agent verifies them by reading back.");
        Add("system.s5.already", "Пробуждение из полного выключения (S5) уже настроено: Wake on Magic Packet включён, Enable PME включён, адаптер разрешён будить, быстрый запуск выключен.", "Wake from a full shutdown (S5) is already configured: Wake on Magic Packet is on, Enable PME is on, the adapter is allowed to wake and Fast Startup is off.");
        Add("system.s5.changeWomp", "• Wake on Magic Packet — включить", "• Wake on Magic Packet — turn on");
        Add("system.s5.changePme", "• Enable PME — включить", "• Enable PME — turn on");
        Add("system.s5.changePattern", "• Wake on Pattern Match — отключить", "• Wake on Pattern Match — turn off");
        Add("system.s5.changeFastStartup", "• Быстрый запуск — отключить", "• Fast Startup — turn off");
        Add("system.s5.changeDeviceWake", "• Разрешить адаптеру будить ПК", "• Allow the adapter to wake the PC");
        Add("system.s5.changeUnavailable", "• {0} — недоступно, будет пропущено", "• {0} — not available, will be skipped");
        Add("system.s5.itemWomp", "Wake on Magic Packet", "Wake on Magic Packet");
        Add("system.s5.itemPme", "Enable PME", "Enable PME");
        Add("system.s5.itemPattern", "Wake on Pattern Match", "Wake on Pattern Match");
        Add("system.s5.itemFastStartup", "Быстрый запуск", "Fast Startup");
        Add("system.s5.itemDeviceWake", "Разрешение адаптеру будить ПК", "Adapter wake permission");
        Add("system.s5.nothingToChange", "Настроить нечего: всё, что удалось определить, уже настроено.", "Nothing to change: everything that could be determined is already set up.");
        Add("system.s5.unknownItems", "Не удалось определить: {0} — эти пункты не изменялись.", "Could not determine: {0} — these items were not changed.");
        Add("system.s5.summary", "Готово к пробуждению из полного выключения (S5): {0}", "Ready to wake from a full shutdown (S5): {0}");
        Add("system.s5.readyYes", "да", "yes");
        Add("system.s5.readyNo", "нет", "no");
        Add("system.s5.readyUnknown", "неизвестно", "unknown");
        Add("system.s5.result", "Настройка пробуждения из S5 завершена.\n\nПрименено: {0}\nУже было: {1}\nОшибки и недоступное: {2}\n\n{3}", "Setting up wake from S5 is finished.\n\nApplied: {0}\nAlready set: {1}\nErrors and unavailable: {2}\n\n{3}");
        Add("system.s5.none", "—", "—");
        Add("system.s5.recommendations", "Рекомендации:\n• Из полного выключения (S5) ПК будит только WOL; USB HID донгла в S5 не работает. Из сна и гибернации ПК будят и WOL, и HID донгла.\n• BIOS: Power On By PCI-E = Enabled; ErP Ready = Disabled. Иначе сетевая карта и USB-порт донгла могут не получать дежурное питание в S5 — и донгл пропадёт из сети.\n• В полном выключении донгл должен оставаться на связи в «Доме с Алисой».\n• Проверка: выключите ПК полностью, подождите ~30–60 секунд и нажмите «Включить» в «Доме с Алисой».\n• Быстрый запуск можно не включать: гибернация от него не зависит, он лишь ускоряет загрузку после «Завершения работы».", "Recommendations:\n• In a full shutdown (S5) the PC is woken only by WOL; the dongle's USB HID does not work in S5. From sleep and hibernation both WOL and the dongle HID wake the PC.\n• BIOS: Power On By PCI-E = Enabled; ErP Ready = Disabled. Otherwise the NIC and the dongle's USB port may not get standby power in S5 — and the dongle disappears from the network.\n• In a full shutdown the dongle must stay online in Yandex Home.\n• Check: shut the PC down completely, wait ~30–60 seconds and click “Turn on” in Yandex Home.\n• Fast Startup can stay off: hibernation does not depend on it; it only speeds up booting after “Shut down”.");
        Add("system.buttonsUnhide", "Показать настройки кнопок", "Show button settings");
        Add("system.buttonsHiddenNote", "Windows скрывает настройки кнопок по умолчанию. Нажмите «Показать настройки кнопок» — агент попросит службу открыть их (это обратимо), и после «Обновить статус» их можно будет менять.", "Windows hides the button settings by default. Click “Show button settings” — the agent asks the service to reveal them (reversible), and after “Refresh status” they can be changed.");
        Add("system.confirmUnhide", "Показать настройки кнопок питания, сна и крышки?\n\nWindows скрывает их по умолчанию. Агент попросит службу снять скрытие (это обратимо); после обновления настройки появятся в списках и их можно будет менять.", "Show the power button, sleep button and lid settings?\n\nWindows hides them by default. The agent asks the service to remove the hide (reversible); after a refresh the settings will appear in the lists and can be changed.");

        // v0.7.12 (addendum 2): the ACPI device (power button PNP0C0C / sleep button PNP0C0E / lid
        // PNP0C0D) may be absent while Windows keeps the action in the scheme — the row is disabled with a hint.
        Add("system.device.powerButton", "кнопка питания", "power button");
        Add("system.device.sleepButton", "кнопка сна", "sleep button");
        Add("system.device.lid", "крышка", "lid");
        Add("system.noButtonDevice", "На этом ПК нет устройства «{0}» — настройка ни на что не влияет.", "There is no {0} device on this PC — the setting has no effect.");
        Add("system.deviceUnknown", "Не удалось определить, есть ли устройство «{0}» — настройка оставлена доступной; если устройства нет, она ни на что не влияет.", "Could not determine whether this PC has a {0} device — the setting is left available; if the device is absent, it has no effect.");

        Add("system.section.bios", "BIOS и питание USB", "BIOS and USB power");
        Add("system.hint.bios", "Windows не может прочитать эти настройки — проверьте их в BIOS вручную. Пункты ниже — подсказка, а не результат проверки.", "Windows cannot read these settings — check them manually in the BIOS. The items below are hints, not a verification result.");
        Add("system.bios.pcie", "Power On By PCI-E / Wake on LAN — должен быть Enabled", "Power On By PCI-E / Wake on LAN — must be Enabled");
        Add("system.bios.erp", "ErP Ready / Deep Sleep — должен быть Disabled (иначе USB-донгл может не получать питание при выключенном ПК)", "ErP Ready / Deep Sleep — must be Disabled (otherwise the USB dongle may lose power while the PC is off)");
        Add("system.bios.usb", "Питание USB при выключенном ПК (S5) — должно сохраняться", "USB power while the PC is off (S5) — must be preserved");
        Add("system.bios.checkManual", "проверить вручную в BIOS", "check manually in BIOS");

        Add("update.section.versions", "Текущие версии", "Current versions");
        Add("update.agentVersion", "Агент Smart PC: {0}", "Smart PC agent: {0}");
        Add("update.firmwareVersion", "Прошивка донгла: {0}", "Dongle firmware: {0}");
        Add("update.firmwareUnknown", "донгл не подключён", "dongle not connected");
        Add("update.connection", "Подключение донгла: {0}", "Dongle connection: {0}");
        Add("update.connected", "подключён ({0})", "connected ({0})");
        Add("update.disconnected", "нет связи", "no connection");
        Add("update.section.firmware", "Обновление прошивки", "Firmware update");
        Add("update.hint", "Нажмите «Проверить обновления»: агент проверит новые версии агента и прошивки донгла в официальном репозитории Smart PC. Прошивка обновляется по USB или по Wi‑Fi (по Wi‑Fi — на прошивке 0.7.0 и новее). Не выключайте ПК и не отключайте донгл во время обновления.", "Click “Check for updates”: the agent checks the official Smart PC repository for new versions of the agent and the dongle firmware. Firmware is updated over USB or over Wi‑Fi (over Wi‑Fi on firmware 0.7.0 and newer). Do not power off the PC or unplug the dongle during the update.");
        Add("update.otaAvailable", "Обновление прошивки по USB доступно.", "Firmware update over USB is available.");
        Add("update.otaAvailableWifi", "Обновление прошивки по Wi‑Fi доступно.", "Firmware update over Wi‑Fi is available.");
        Add("update.otaWifiOldFirmware", "Обновление по Wi‑Fi: нужна прошивка 0.7.0 и новее (сейчас — только по USB).", "Wi‑Fi update requires firmware 0.7.0 or newer (currently USB only).");
        Add("update.otaUnavailableOld", "Обновление прошивки пока недоступно: установлена старая прошивка, нужен разовый переход (подробности — в README).", "Firmware update is not available yet: the installed firmware is old and needs a one-time switch (see README).");
        Add("update.otaUnavailableNoDongle", "Обновление прошивки: донгл не подключён.", "Firmware update: the dongle is not connected.");
        Add("update.idle", "Нажмите «Проверить обновления» — агент проверит новые версии агента и прошивки в официальном репозитории Smart PC. Прошивку также можно выбрать файлом кнопкой «Обновить из файла…».", "Click “Check for updates” — the agent will check the official Smart PC repository for new agent and firmware versions. You can also pick a firmware file with “Update from file…”.");
        Add("update.check", "Проверить обновления", "Check for updates");
        // v0.7.7: GitHub is the update source; the availability line and the agent self-update.
        Add("update.checking", "Проверка обновлений…", "Checking for updates…");
        Add("update.available", "Доступно: {0}", "Available: {0}");
        Add("update.availableAgent", "агент {0}", "agent {0}");
        Add("update.availableFirmware", "прошивка донгла {0}", "dongle firmware {0}");
        Add("update.allUpToDate", "Агент и прошивка донгла: установлены последние версии.", "Agent and dongle firmware: the latest versions are installed.");
        Add("update.agentApply", "Обновить агент", "Update agent");
        Add("update.agentAvailable", "Агент: доступно обновление {0} (установлена {1}). Нажмите «Обновить агент».", "Agent: update {0} is available (installed: {1}). Click “Update agent”.");
        Add("update.agentUpToDate", "Агент: установлена последняя версия ({0}).", "Agent: the latest version is installed ({0}).");
        Add("update.agentCheckFailed", "Агент: не удалось проверить обновление. Проверьте подключение к интернету и повторите.", "Agent: could not check for an update. Check the internet connection and retry.");
        Add("update.agentBusy", "Сейчас выполняется действие ПК или обновление прошивки. Дождитесь завершения и повторите.", "A PC action or firmware update is running. Wait until it finishes and retry.");
        Add("update.agentConfirm", "Обновить агент Smart PC до {0}?\n\nБудет скачан установщик ({1} байт), проверен и запущен. Windows запросит подтверждение (права администратора). Служба и значок в трее будут перезапущены, окно настроек закроется. Если обновление не запустится, останется текущая версия.", "Update the Smart PC agent to {0}?\n\nThe installer ({1} bytes) will be downloaded, verified and started. Windows will ask for confirmation (administrator rights). The service and the tray icon will be restarted and the settings window will close. If the update does not start, the current version stays.");
        Add("update.agentDownloading", "Скачивание установщика агента {0}…", "Downloading the agent installer {0}…");
        Add("update.agentLaunched", "Установщик запущен. Служба и трей обновятся автоматически; окно настроек закроется.", "The installer has started. The service and tray will be updated automatically; the settings window will close.");
        Add("update.agentErr.download", "Не удалось скачать установщик агента. Проверьте подключение к интернету и повторите.", "Could not download the agent installer. Check the internet connection and retry.");
        Add("update.agentErr.timeout", "Не удалось скачать установщик агента: превышено время ожидания. Проверьте подключение к интернету и повторите.", "Could not download the agent installer: timed out. Check the internet connection and retry.");
        Add("update.agentErr.sha_mismatch", "Скачанный установщик не прошёл проверку и не будет запущен. Повторите обновление позже.", "The downloaded installer failed verification and will not be started. Retry the update later.");
        Add("update.agentErr.size_mismatch", "Скачанный установщик не прошёл проверку и не будет запущен. Повторите обновление позже.", "The downloaded installer failed verification and will not be started. Retry the update later.");
        Add("update.agentErr.io", "Не удалось сохранить установщик. Проверьте свободное место на диске и повторите.", "Could not save the installer. Check free disk space and retry.");
        Add("update.agentErr.insecure", "Установщик агента недоступен по защищённому соединению. Обновление не запускается.", "The agent installer is not available over a secure connection. The update is not started.");
        Add("update.agentErr.bad_info", "Сведения об обновлении агента некорректны. Обновление не запускается; подробности — в журнале.", "The agent update details are invalid. The update is not started; see the log for details.");
        Add("update.agentErr.cancelled", "Скачивание установщика отменено. Текущая версия сохранена.", "The installer download was cancelled. The current version is kept.");
        Add("update.agentErr.uac_cancelled", "Запрос прав администратора отменён. Текущая версия сохранена.", "The administrator prompt was cancelled. The current version is kept.");
        Add("update.agentErr.launch_failed", "Не удалось запустить установщик. Текущая версия сохранена; подробности — в журнале.", "Could not start the installer. The current version is kept; see the log for details.");
        Add("update.agentErr.missing_setup", "Файл установщика не найден. Повторите обновление.", "The installer file was not found. Retry the update.");
        Add("update.agentErr.generic", "Не удалось обновить агент. Текущая версия сохранена; подробности — в журнале.", "Could not update the agent. The current version is kept; see the log for details.");
        // v0.7.9: "Update agent from file..." and the Setup download progress line.
        Add("update.agentFile", "Обновить агент из файла…", "Update agent from file…");
        Add("update.agentFileDialogTitle", "Выберите установщик агента Smart PC", "Select the Smart PC agent installer");
        Add("update.agentFileDialogFilter", "Установщик Smart PC (SmartPC-Setup-*.exe)|SmartPC-Setup-*.exe|Программы (*.exe)|*.exe", "Smart PC installer (SmartPC-Setup-*.exe)|SmartPC-Setup-*.exe|Programs (*.exe)|*.exe");
        Add("update.agentFileChecking", "Проверка выбранного файла…", "Checking the selected file…");
        Add("update.agentFileConfirm", "Запустить установщик агента Smart PC {0} из выбранного файла?\n\nРазмер: {1} байт. Файл совпадает с информацией об обновлении (версия, размер и контрольная сумма). Windows запросит подтверждение (права администратора); служба и трей будут перезапущены, окно настроек закроется. Если обновление не запустится, останется текущая версия.", "Start the Smart PC agent installer {0} from the selected file?\n\nSize: {1} bytes. The file matches the update information (version, size and checksum). Windows will ask for confirmation (administrator rights); the service and tray will be restarted and the settings window will close. If the update does not start, the current version stays.");
        Add("update.agentFileMismatch", "Файл не совпадает с информацией об обновлении (ожидается версия {0}, размер {1} байт). Запуск отменён; скачайте установщик заново или выберите другой файл.", "The file does not match the update information (expected version {0}, size {1} bytes). The launch is cancelled; download the installer again or choose another file.");
        Add("update.agentFileUnverified", "Информация об обновлении не получена (нет связи с репозиторием). Файл {0} (версия {2}, {1} байт) не проверен по обновлению — целостность не подтверждена.\n\nВсё равно запустить установщик? Windows запросит подтверждение (права администратора); служба и трей будут перезапущены, окно настроек закроется.", "The update information could not be obtained (no connection to the repository). The file {0} (version {2}, {1} bytes) was not checked against the update — its integrity is not confirmed.\n\nStart the installer anyway? Windows will ask for confirmation (administrator rights); the service and tray will be restarted and the settings window will close.");
        Add("update.agentDownloadProgress", "Скачивание: {0}% ({1} / {2})", "Downloading: {0}% ({1} / {2})");
        Add("update.fromFile", "Обновить из файла…", "Update from file…");
        Add("update.apply", "Обновить прошивку", "Update firmware");
        Add("update.abort", "Отменить обновление", "Cancel update");
        Add("update.otaNote", "Прошивка обновляется по USB, а на прошивке 0.7.0 и новее — и по Wi‑Fi через донгл. Если донгл подключён по USB, обновление идёт по USB.", "Firmware is updated over USB, and on firmware 0.7.0 or newer also over Wi‑Fi through the dongle. When the dongle is connected over USB, the update goes over USB.");
        Add("update.reinstall", "Переустановить текущую версию (если в источнике та же версия)", "Reinstall the current version (if the source has the same version)");
        Add("update.reinstallNote", "Текущая версия прошивки донгла {0} будет установлена заново.", "The current dongle firmware version {0} will be reinstalled.");
        Add("update.reinstallFound", "Прошивка донгла: в источнике та же версия {0} — она будет установлена заново.", "Dongle firmware: the source has the same version {0} — it will be reinstalled.");
        Add("update.readyReinstall", "Прошивка донгла готова к переустановке: {0}. Нажмите «Обновить прошивку».", "Dongle firmware is ready to reinstall: {0}. Click “Update firmware”.");
        Add("update.reinstallConfirm", "Текущая версия прошивки донгла {0} будет установлена заново.", "The current dongle firmware version {0} will be reinstalled.");
        Add("update.manifestNotFound", "Файл обновления не найден: {0}", "Update file not found: {0}");
        Add("update.manifestInvalid", "Файл обновления повреждён или не подходит. Подробности — в журнале.", "The update file is damaged or not suitable. See the log for details.");
        Add("update.checkFailed", "Не удалось проверить обновления. Проверьте подключение к интернету и повторите.", "Could not check for updates. Check the internet connection and retry.");
        Add("update.downloadFailed", "Не удалось скачать обновление. Проверьте подключение к интернету и повторите.", "Could not download the update. Check the internet connection and retry.");
        Add("update.imageMismatch", "Файл обновления не подходит: повреждён или не та версия.", "The update file is not suitable: damaged or wrong version.");
        Add("update.needDongle", "Прошивка донгла: донгл не подключён — проверьте подключение и повторите.", "Dongle firmware: the dongle is not connected — check the connection and retry.");
        Add("update.needOta", "Прошивка донгла: обновление пока недоступно — установлена старая прошивка, нужен разовый переход (подробности — в README).", "Dongle firmware: the update is not available yet — the installed firmware is old and needs a one-time switch (see README).");
        Add("update.upToDate", "Прошивка донгла: установлена актуальная версия ({0}).", "Dongle firmware: the installed version is up to date ({0}).");
        Add("update.downgradeNotOffered", "Прошивка донгла: в источнике версия {0} старше установленной ({1}); обновление не предлагается.", "Dongle firmware: the source has version {0}, older than the installed {1}; no update is offered.");
        Add("update.minVersion", "Прошивка донгла: для обновления нужна версия не ниже {0} (установлена {1}).", "Dongle firmware: updating requires version {0} or newer (installed: {1}).");
        Add("update.found", "Прошивка донгла: доступно обновление {0}\nРазмер: {1} байт", "Dongle firmware: update {0} is available\nSize: {1} bytes");
        Add("update.notes", "Что нового: {0}", "What's new: {0}");
        Add("update.ready", "Прошивка донгла готова к обновлению: {0}. Нажмите «Обновить прошивку».", "Dongle firmware is ready to update: {0}. Click “Update firmware”.");
        Add("update.fileDialogTitle", "Выберите файл прошивки", "Select the firmware file");
        Add("update.fileDialogFilter", "Прошивка Smart PC On Dongle (*.bin)|*.bin|Все файлы (*.*)|*.*", "Smart PC On Dongle firmware (*.bin)|*.bin|All files (*.*)|*.*");
        Add("update.fileInfo", "Файл: {0}\nВерсия: {1}\nРазмер: {2} байт", "File: {0}\nVersion: {1}\nSize: {2} bytes");
        Add("update.fileWarning", "Файл выбран вручную. Убедитесь, что он получен из надёжного источника.", "The file was picked manually. Make sure it comes from a trusted source.");
        Add("update.fileSameVersion", "Прошивка донгла: эта версия уже установлена ({0}). Выберите другой файл.", "Dongle firmware: this version is already installed ({0}). Pick another file.");
        Add("update.invalidFile", "Не удалось использовать файл: {0}", "Could not use the file: {0}");
        Add("update.confirm", "Обновить прошивку донгла до {0}?\n\nРазмер: {1} байт.\n\nВо время обновления не выключайте ПК и не отключайте донгл. После записи донгл перезагрузится; если новая прошивка не запустится, он вернётся к текущей.", "Update the dongle firmware to {0}?\n\nSize: {1} bytes.\n\nDo not power off the PC or unplug the dongle during the update. After writing, the dongle will reboot; if the new firmware does not start, it will return to the current one.");
        Add("update.confirmWifi", "Обновить прошивку донгла до {0}?\n\nРазмер: {1} байт.\n\nОбновление пойдёт по Wi‑Fi. Во время обновления не выключайте ПК и не отключайте донгл от питания. После записи донгл перезагрузится: связь по Wi‑Fi на несколько секунд прервётся и восстановится автоматически. Если новая прошивка не запустится, донгл вернётся к текущей.", "Update the dongle firmware to {0}?\n\nSize: {1} bytes.\n\nThe update will go over Wi‑Fi. Do not power off the PC or unplug the dongle from power during the update. After writing, the dongle will reboot: the Wi‑Fi link will drop for a few seconds and recover automatically. If the new firmware does not start, the dongle will return to the current one.");
        Add("update.progress", "Обновление прошивки: {2}% · {3}", "Firmware update: {2}% · {3}");
        Add("update.progressDone", "Готово: прошивка обновлена до {0}.", "Done: firmware updated to {0}.");
        Add("update.progressFailed", "Не удалось обновить прошивку: {0}", "Could not update the firmware: {0}");
        Add("update.progressAborted", "Обновление отменено; текущая прошивка сохранена.", "Update cancelled; the current firmware is kept.");
        Add("update.phase.idle", "ожидание", "waiting");
        Add("update.phase.starting", "подготовка…", "preparing…");
        Add("update.phase.begin", "подготовка…", "preparing…");
        Add("update.phase.transfer", "запись…", "writing…");
        Add("update.phase.end", "завершение…", "finishing…");
        Add("update.phase.rebooting", "перезагрузка…", "rebooting…");
        Add("update.phase.done", "готово", "done");
        Add("update.phase.failed", "ошибка", "error");
        Add("update.phase.aborted", "отменено", "cancelled");
        Add("update.done", "Прошивка донгла обновлена до {0} (было {1}).", "Dongle firmware updated to {0} (was {1}).");
        Add("update.failed", "Не удалось обновить прошивку: {0}", "Could not update the firmware: {0}");
        Add("update.aborted", "Обновление прошивки отменено; текущая прошивка сохранена.", "Firmware update cancelled; the current firmware is kept.");
        Add("update.err.sha_mismatch", "файл прошивки повреждён или не подходит", "the firmware file is damaged or not suitable");
        Add("update.err.image_invalid", "донгл отклонил прошивку", "the dongle rejected the firmware");
        Add("update.err.version_mismatch", "после перезагрузки донгл вернулся к старой версии", "after reboot the dongle came back with the old version");
        Add("update.err.no_slot", "обновление сейчас недоступно", "the update is not available right now");
        Add("update.err.ack_timeout", "донгл не отвечает", "the dongle is not responding");
        Add("update.err.begin_timeout", "донгл не отвечает", "the dongle is not responding");
        Add("update.err.end_timeout", "донгл не отвечает", "the dongle is not responding");
        Add("update.err.reconnect_timeout", "донгл не вышел на связь после перезагрузки — проверьте подключение", "the dongle did not come back after reboot — check the connection");
        Add("update.err.disconnected", "связь с донглом потеряна", "dongle connection lost");
        Add("update.err.busy", "обновление уже выполняется", "an update is already running");
        Add("update.err.rollback_pending", "донгл ещё проверяет предыдущую прошивку — повторите через несколько секунд", "the dongle is still checking the previous firmware — retry in a few seconds");
        Add("update.err.timeout", "донгл не отвечает", "the dongle is not responding");
        Add("update.err.internal", "внутренняя ошибка (подробности в журнале)", "internal error (see the log for details)");
        Add("update.err.generic", "не удалось обновить прошивку (подробности в журнале)", "the update failed (see the log for details)");
        Add("update.err.ota_unavailable", "обновление сейчас недоступно", "the update is not available right now");
        Add("update.err.ota_busy", "обновление или действие ПК уже выполняется", "an update or power action is already running");
        Add("update.err.ota_invalid", "файл прошивки не подходит", "the firmware file is not suitable");
        Add("update.err.ota_not_running", "обновление не выполняется", "no update is running");
        Add("update.err.power_action", "сейчас запланировано действие ПК — отмените его и повторите", "a PC action is scheduled — cancel it and retry");
        Add("update.err.pc_off", "ПК выключен или выключается", "the PC is off or shutting down");
        Add("update.err.no_ota", "установлена старая прошивка донгла", "the dongle firmware is old");
        Add("update.err.not_connected", "донгл не подключён", "the dongle is not connected");
        Add("update.err.in_progress", "обновление уже выполняется", "an update is already in progress");
        Add("update.invalid.path", "файл не найден", "file not found");
        Add("update.invalid.file_size", "размер файла не подходит", "wrong file size");
        Add("update.invalid.sha_mismatch", "файл повреждён или не подходит", "the file is damaged or not suitable");
        Add("update.invalid.image", "файл не является прошивкой Smart PC On Dongle", "not a Smart PC On Dongle firmware file");
        Add("update.invalid.project", "файл не является прошивкой Smart PC On Dongle", "not a Smart PC On Dongle firmware file");
        Add("update.invalid.version_mismatch", "версия файла не совпадает", "the file version does not match");
        Add("update.invalid.version", "файл не подходит", "the file is not suitable");
        Add("update.invalid.size", "файл не подходит", "the file is not suitable");
        Add("update.invalid.sha", "файл не подходит", "the file is not suitable");
        // v0.3.1 (review 0.3.0 M1/m1/m2/N2/N4/N6): plain user-facing texts for the new checks.
        Add("update.insecureSource", "Ссылка должна начинаться с https:// — незащищённое соединение не используется.", "The link must start with https:// — an insecure connection is not used.");
        Add("update.tooLarge", "Файл обновления слишком большой.", "The update file is too large.");
        Add("update.downloadTimeout", "Не удалось скачать обновление: превышено время ожидания. Проверьте подключение к интернету и повторите.", "Could not download the update: timed out. Check the internet connection and retry.");
        Add("update.fileOlderVersion", "В файле версия {0} старше установленной ({1}). Выберите файл с новой версией.", "The file has version {0}, older than the installed {1}. Pick a file with a newer version.");
        Add("update.err.not_newer", "версия в файле не новее установленной", "the file version is not newer than the installed one");
        Add("update.err.min_version", "установленная прошивка слишком старая для этого обновления", "the installed firmware is too old for this update");
        Add("update.err.not_abortable", "обновление уже завершается — отмена невозможна", "the update is already finishing — it cannot be cancelled");
        Add("update.err.ok_sha_mismatch", "донгл сообщил о несовпадении прошивки — повторите обновление", "the dongle reported a firmware mismatch — retry the update");
        Add("update.err.ok_size_mismatch", "донгл сообщил о неверном размере прошивки — повторите обновление", "the dongle reported a wrong firmware size — retry the update");
        Add("update.err.usb_required", "обновление по Wi‑Fi поддерживается прошивкой 0.7.0 и новее — подключите донгл по USB", "Wi‑Fi updates are supported by firmware 0.7.0 and newer — connect the dongle over USB");
        Add("update.err.usb_only", "обновление по Wi‑Fi поддерживается прошивкой 0.7.0 и новее — подключите донгл по USB", "Wi‑Fi updates are supported by firmware 0.7.0 and newer — connect the dongle over USB");

        // v0.3.3 ("Flash a new board"): simple user-facing texts for the board-flashing wizard.
        // Technical details (ROM/VID/PID/MD5/SHA/segments/NVS) are NOT in these strings — they go to the
        // "Details" box / logs / README.
        // v0.7.9 (UX): ONE button for both modes — "Flash or restore the board…"; the mode ("New board" /
        // "Restore my board") is chosen inside the wizard (flash.modeNew/flash.modeRecovery). The old pair of buttons
        // opened the same wizard with the same image/segments and the same preserved NVS/otadata; its keys are gone.
        Add("flash.section", "Прошить или восстановить плату", "Flash or restore the board");
        Add("flash.sectionHint", "Подключите плату по USB и нажмите «Прошить или восстановить плату…». В мастере выберите режим: «Новая плата (только что из коробки)» — определяется сама, кнопки на ней нажимать не нужно; «Восстановить мою плату» — для уже прошивавшейся платы. Если плата не найдена или прошивка не началась — зажмите BOOT, нажмите RESET, отпустите BOOT и нажмите «Прошить» ещё раз.", "Connect the board over USB and click “Flash or restore the board…”. In the wizard choose the mode: “New board (brand new)” — detected automatically, no buttons on it need to be pressed; “Restore my board” — for a board that was flashed before. If the board is not found or flashing does not start — hold BOOT, press RESET, release BOOT and click “Flash” again.");
        Add("flash.btn", "Прошить или восстановить плату…", "Flash or restore the board…");
        Add("flash.windowTitle", "Smart PC — прошивка платы", "Smart PC — board firmware");
        Add("flash.title", "Прошивка платы", "Board firmware");
        Add("flash.intro", "Подключите плату по USB. Новая плата определяется сама: выберите «Новая плата (только что из коробки)» и нажмите «Прошить». Если плата не найдена или прошивка не началась — зажмите BOOT, нажмите RESET, отпустите BOOT и нажмите «Прошить» ещё раз. Если плата уже прошивалась — зажмите BOOT, коротко нажмите RESET и отпустите BOOT (или обновите прошивку на вкладке «Обновление»). Номер порта на разных компьютерах может отличаться — искать его вручную не нужно.", "Connect the board over USB. A new board is detected automatically: choose “New board (brand new)” and click “Flash”. If the board is not found or flashing does not start — hold BOOT, press RESET, release BOOT and click “Flash” again. If the board was flashed before, hold BOOT, press RESET briefly and release BOOT (or update it on the “Update” tab). The port number may differ between computers — you do not need to pick it manually.");
        Add("flash.mode", "Режим:", "Mode:");
        Add("flash.modeNew", "Новая плата (только что из коробки)", "New board (brand new)");
        // v0.4.0 (review 0.3.4 N1): recovery wording is conditional — pairing is preserved only if the board was paired.
        Add("flash.modeRecovery", "Восстановить мою плату (если сопряжена — сопряжение сохранится)", "Restore my board (if paired, pairing is preserved)");
        Add("flash.modeNewNote", "После прошивки откроется окно добавления устройства в «Дом с Алисой» — покажем QR-код и код.", "After flashing, the add-device window opens in Yandex Home — we will show the QR code and the setup code.");
        Add("flash.modeRecoveryNote", "Если плата уже сопряжена, сопряжение и настройки сохранятся; если нет — после прошивки добавьте её в «Дом с Алисой».", "If the board is already paired, pairing and settings are preserved; if not, add it in Yandex Home after flashing.");
        Add("flash.port", "Плата:", "Board:");
        Add("flash.refresh", "Обновить", "Refresh");
        Add("flash.portNoBoard", "Плата не найдена. Подключите её по USB. Если плата не найдена или прошивка не началась — зажмите BOOT, нажмите RESET, отпустите BOOT и нажмите «Прошить» ещё раз.", "No board found. Connect it over USB. If the board is not found or flashing does not start — hold BOOT, press RESET, release BOOT and click “Flash” again.");
        Add("flash.portOnlyDongle", "Найден только уже прошитый донгл ({0}) — его прошивать не нужно. Для новой платы подключите её по USB; для восстановления этого донгла зажмите BOOT и нажмите RESET.", "Only an already flashed dongle was found ({0}) — it does not need flashing. Connect the new board over USB; to restore this dongle, hold BOOT and press RESET.");
        Add("flash.portOne", "Плата найдена: {0}. Можно прошивать.", "Board found: {0}. Ready to flash.");
        Add("flash.portMultiple", "Найдено несколько плат — выберите нужную в списке.", "Several boards found — choose the one to flash.");
        Add("flash.portRomWithDongle", "Плата найдена: {0}. Текущий донгл ({1}) останется без изменений.", "Board found: {0}. The current dongle ({1}) will stay untouched.");
        Add("flash.image", "Прошивка:", "Firmware:");
        Add("flash.imageBuiltIn", "Встроенная (0.7.8)", "Built-in (0.7.8)");
        Add("flash.imageManifest", "Скачать по ссылке из «Обновления»", "Download from the “Update” link");
        Add("flash.imageFile", "Выбрать файл…", "Choose file…");
        Add("flash.imageFileDialogTitle", "Выберите файл прошивки платы", "Select the board firmware file");
        Add("flash.imageFileDialogFilter", "Полная прошивка (*.bin)|*.bin|Все файлы (*.*)|*.*", "Full firmware (*.bin)|*.bin|All files (*.*)|*.*");
        Add("flash.imageLoading", "Проверка прошивки…", "Checking the firmware…");
        Add("flash.imageInfo", "Прошивка {0}, {1} байт. Сопряжение и настройки платы не затрагиваются.", "Firmware {0}, {1} bytes. Pairing and the board settings are not touched.");
        Add("flash.imageError", "Не удалось проверить прошивку. Подробности — в журнале.", "Could not verify the firmware. See the log for details.");
        Add("flash.imageSourceMissing", "Источник обновления не задан — выберите встроенную прошивку или файл.", "No update source is set — choose the built-in firmware or a file.");
        Add("flash.warning", "Не отключайте питание и USB-кабель во время прошивки и не запускайте другие программы на этом порту.", "Do not power off the board or unplug the USB cable during flashing, and do not run other programs on this port.");
        Add("flash.btnStart", "Прошить", "Flash");
        Add("flash.btnCancel", "Отмена", "Cancel");
        Add("flash.btnRetry", "Повторить", "Retry");
        Add("flash.btnClose", "Закрыть", "Close");
        Add("flash.btnShowQr", "Показать QR для пересопряжения", "Show pairing QR");
        Add("flash.stage.preparing", "Подготовка…", "Preparing…");
        Add("flash.stage.erasing", "Подготовка платы…", "Preparing the board…");
        Add("flash.stage.writing", "Запись: {0}% ({1} / {2} байт)", "Writing: {0}% ({1} / {2} bytes)");
        Add("flash.stage.verifying", "Проверка записанного…", "Verifying…");
        Add("flash.stage.resetting", "Перезагрузка платы…", "Rebooting the board…");
        Add("flash.stage.waiting", "Ожидание платы…", "Waiting for the board…");
        Add("flash.stage.checking", "Проверка версии…", "Checking the version…");
        Add("flash.stage.done", "Готово", "Done");
        Add("flash.stage.failed", "Не удалось", "Failed");
        Add("flash.stage.cancelled", "Отменено", "Cancelled");
        Add("flash.resultNew", "Прошивка {0} установлена. Добавьте устройство в «Дом с Алисой»: «Добавить устройство» → «Поиск Matter» или QR-код. Окно добавления открыто 15 минут после включения. Если плата уже была добавлена раньше, повторно добавлять её не нужно.", "Firmware {0} is installed. Add the device in Yandex Home: “Add device” → “Matter search” or the QR code. The add-device window is open for 15 minutes after power-on. If the board was already added before, you do not need to add it again.");
        // v0.3.4 (review 0.3.3 N4): HELLO has no "paired" field, so recovery cannot claim pairing is preserved
        // unconditionally: a blank board flashed in recovery mode has clean NVS and needs adding in Yandex Home.
        Add("flash.resultRecovery", "Прошивка {0} восстановлена. Если плата была сопряжена, сопряжение и настройки сохраняются; если нет — добавьте её в «Дом с Алисой» (кнопка «Показать QR для пересопряжения» ниже).", "Firmware {0} is restored. If the board was paired, pairing and settings are preserved; if it was not, add it in Yandex Home (the “Show pairing QR” button below).");
        Add("flash.pairingCode", "Код для добавления вручную: {0}", "Manual setup code: {0}");
        Add("flash.pairingHint", "Дом с Алисой → Добавить устройство → Поиск Matter / QR-код", "Yandex Home → Add device → Matter search / QR code");
        Add("flash.pairingRePair", "Чтобы добавить устройство заново: зажмите BOOT примерно на 5 секунд, затем отсканируйте QR-код.", "To add the device again: hold BOOT for about 5 seconds, then scan the QR code.");
        Add("flash.details", "Подробности", "Details");
        Add("flash.detailsEmpty", "Здесь появятся технические подробности.", "Technical details will appear here.");
        Add("flash.err.cancelled", "Прошивка отменена. Плата может не запуститься, пока вы не прошьёте её снова — нажмите «Повторить».", "Flashing was cancelled. The board may not start until you flash it again — click Retry.");
        Add("flash.err.port_busy", "Плата занята другой программой. Закройте её и нажмите «Повторить».", "The board is busy with another program. Close it and click Retry.");
        Add("flash.err.no_board", "Плата не найдена или не отвечает. Подключите её по USB. Если плата не найдена или прошивка не началась — зажмите BOOT, нажмите RESET, отпустите BOOT и нажмите «Прошить» ещё раз.", "The board was not found or does not respond. Connect it over USB. If the board is not found or flashing does not start — hold BOOT, press RESET, release BOOT and click “Flash” again.");
        Add("flash.err.wrong_device", "Эта плата не подходит для прошивки Smart PC On Dongle (нужна ESP32-S3 Super Mini без защиты). Используйте подходящую плату.", "This board is not suitable for Smart PC On Dongle firmware (an unprotected ESP32-S3 Super Mini is required). Use a suitable board.");
        Add("flash.err.write", "Связь с платой прервалась или запись не удалась. Не отключайте кабель; нажмите «Повторить». Если не помогает — зажмите BOOT, нажмите RESET и повторите.", "The connection was lost or writing failed. Keep the cable connected; click Retry. If it keeps failing, hold BOOT, press RESET and retry.");
        Add("flash.err.verify", "Проверка после записи не прошла. Нажмите «Повторить»; если повторяется — проверьте кабель и питание.", "Verification after writing failed. Click Retry; if it repeats, check the cable and power.");
        Add("flash.err.image", "Файл прошивки не подходит или повреждён. Выберите встроенную прошивку или другой файл.", "The firmware file is not suitable or is damaged. Choose the built-in firmware or another file.");
        Add("flash.err.no_dongle", "Плата прошита, но донгл пока не найден. Нажмите RESET на плате; если не появился — повторите прошивку.", "The board is flashed, but the dongle is not detected yet. Press RESET on the board; if it does not appear, flash again.");
        Add("flash.err.version_mismatch", "Плата запустилась, но версия прошивки не совпала. Повторите прошивку.", "The board started, but the firmware version does not match. Flash again.");
        Add("flash.err.generic", "Не удалось прошить плату. Подробности — в журнале.", "Could not flash the board. See the log for details.");
        // v0.3.3 flash lock: the wizard does not start while the PC is being shut down/put to sleep
        // or while an update is running (the service refuses power actions/OTA while the wizard holds its lock).
        Add("flash.err.pc_busy", "Сейчас выполняется действие ПК или ПК выключен. Дождитесь завершения или отмените действие и повторите.", "A PC action is running or the PC is off. Wait until it finishes or cancel it, then try again.");
        Add("flash.err.ota_busy", "Сейчас идёт обновление прошивки. Дождитесь его окончания и повторите.", "A firmware update is in progress. Wait until it finishes and try again.");

        Add("error.invalid_mac", "Некорректный MAC-адрес", "Invalid MAC address");
        Add("error.invalid_action", "Некорректное действие", "Invalid action");
        Add("error.invalid_hid_key", "Некорректная HID-клавиша", "Invalid HID key");
        Add("error.invalid_language", "Некорректный язык", "Invalid language");
        Add("error.invalid_port_mode", "Некорректный режим COM-порта", "Invalid COM port mode");
        Add("error.invalid_port", "Некорректный COM-порт", "Invalid COM port");
        Add("error.name_too_long", "Имя режима слишком длинное (максимум 64 символа)", "Mode name is too long (maximum 64 characters)");
        Add("error.invalid_endpoint", "Некорректный номер режима", "Invalid mode endpoint");
        Add("error.unsupported_version", "Неподдерживаемая версия конфигурации", "Unsupported configuration version");
        Add("error.invalid_config", "Некорректная конфигурация", "Invalid configuration");
        Add("error.not_connected", "Донгл не подключён", "Dongle is not connected");
        Add("error.no_mac", "Не задан MAC-адрес", "MAC address is not set");
        Add("error.busy", "Служба уже выполняет действие", "The service is already performing an action");
        Add("error.no_response", "Донгл не ответил", "The dongle did not respond");
        Add("error.unknown_cmd", "Неизвестная команда", "Unknown command");
        Add("error.service_unavailable", "Служба недоступна", "Service unavailable");
        Add("error.save_failed", "Не удалось сохранить настройки", "Failed to save settings");
        Add("error.wol_not_sent", "WOL-пакет не отправлен (нет MAC или ошибка донгла)", "WOL packet was not sent (no MAC or dongle error)");
        Add("error.internal", "Внутренняя ошибка службы", "Internal service error");
        Add("error.service_install", "Не удалось установить или запустить службу", "Failed to install or start the service");
        Add("error.admin_required", "Требуются права администратора", "Administrator privileges are required");
        Add("error.config_missing", "Файл конфигурации ещё не создан службой.", "The configuration file has not been created by the service yet.");
        Add("error.logs_missing", "Каталог журналов ещё не создан.", "The logs folder has not been created yet.");
        Add("error.read_failed", "Не удалось открыть файл.", "Failed to open the file.");
        Add("error.invalid_power_delay", "Некорректная задержка действия (допустимо 0–60 с)", "Invalid action delay (allowed: 0–60 s)");
        Add("error.not_scheduled", "Нет запланированного действия", "No scheduled action");
        Add("error.cancel_failed", "Не удалось отменить действие", "Failed to cancel the action");
        Add("error.invalid_setting", "Некорректная настройка системы", "Invalid system setting");
        Add("error.read_only", "Только чтение: в dev-консоли системные настройки не меняются", "Read-only: the dev console never changes system settings");
        Add("error.system_setting_failed", "Не удалось применить настройку системы", "Failed to apply the system setting");
        Add("error.select_failed", "Не удалось изменить режим выключения. Проверьте связь с донглом и повторите.", "Could not change the shutdown mode. Check the connection to the dongle and try again.");
        // v0.4.3: specific Wake on Pattern Match apply failures (LocalizeError looks up error.<detail>).
        Add("error.not_supported", "Эта настройка недоступна на этом ПК (адаптер или Windows её не предоставляют).", "This setting is not available on this PC (the adapter or Windows does not expose it).");
        Add("error.no_nic", "Сетевой адаптер не найден.", "Network adapter not found.");
        Add("error.set_failed", "Не удалось изменить настройку сетевого адаптера. Подробности — в журнале.", "Could not change the network adapter setting. See the log for details.");
        Add("error.readback_failed", "Windows не применил настройку: значение осталось прежним.", "Windows did not apply the setting: the value is unchanged.");
        Add("error.device_not_present", "Это устройство (кнопка питания, кнопка сна или крышка) отсутствует на этом ПК — настройка не применена.", "This device (power button, sleep button or lid) is not present on this PC — the setting was not applied.");
        Add("error.invalid_update_source", "Некорректный источник обновлений", "Invalid update location");

        // v0.4.0: Wi‑Fi fallback (main UI speaks about "access over Wi‑Fi" — never token/hex/slot/image).
        Add("status.connectionUsb", "USB ({0})", "USB ({0})");
        Add("status.connectionWifi", "Wi‑Fi ({0})", "Wi‑Fi ({0})");
        Add("status.connectionDev", "тестовый канал ({0})", "test link ({0})");
        Add("status.connectionNone", "нет связи", "no link");
        Add("settings.status.address", "Адрес:", "Address:");
        Add("update.connectedUsb", "подключён по USB ({0})", "connected over USB ({0})");
        Add("update.connectedWifi", "подключён по Wi‑Fi ({0})", "connected over Wi‑Fi ({0})");
        Add("update.otaUsbOnly", "Обновление прошивки — только по USB. Подключите донгл к компьютеру по USB.", "Firmware update is available only over USB. Connect the dongle to the computer over USB.");
        Add("wifi.section", "Wi‑Fi (резерв)", "Wi‑Fi (fallback)");
        Add("wifi.hint", "Если USB недоступен, агент подключится к донглу по Wi‑Fi в вашей домашней сети. Доступ по Wi‑Fi привязывается автоматически при подключении донгла по USB.", "When USB is unavailable, the agent connects to the dongle over Wi‑Fi on your home network. Wi‑Fi access is bound automatically when the dongle is connected over USB.");
        Add("wifi.enabled", "Использовать Wi‑Fi, если USB недоступен", "Use Wi‑Fi when USB is unavailable");
        Add("wifi.host", "Адрес донгла (необязательно)", "Dongle address (optional)");
        Add("wifi.hostPlaceholder", "например, 192.168.1.50", "e.g. 192.168.1.50");
        Add("wifi.hostHint", "Оставьте пустым — донгл найдётся сам в домашней сети. Если автоматический поиск не работает, укажите IP-адрес донгла.", "Leave empty to find the dongle automatically on the home network. If automatic discovery does not work, enter the dongle's IP address.");
        Add("wifi.port", "Порт", "Port");
        Add("wifi.findNow", "Найти сейчас", "Find now");
        Add("wifi.finding", "Ищем донгл в сети…", "Looking for the dongle on the network…");
        Add("wifi.found", "Найден: {0}", "Found: {0}");
        Add("wifi.foundMany", "Найдено устройств: {0} ({1})", "Devices found: {0} ({1})");
        Add("wifi.notFound", "Донгл не найден в сети. Проверьте, что он в той же Wi‑Fi сети, или укажите его адрес вручную.", "Dongle not found on the network. Check that it is on the same Wi‑Fi network or enter its address manually.");
        Add("wifi.scanDisabled", "Wi‑Fi отключён в настройках.", "Wi‑Fi is turned off in settings.");
        Add("wifi.access", "Доступ по Wi‑Fi: {0}", "Wi‑Fi access: {0}");
        Add("wifi.accessConfigured", "настроен", "configured");
        Add("wifi.accessNotConfigured", "не настроен", "not configured");
        Add("wifi.state.disabled", "Wi‑Fi отключён", "Wi‑Fi is off");
        Add("wifi.state.token_missing", "Доступ по Wi‑Fi не настроен — подключите донгл по USB, чтобы привязать его автоматически.", "Wi‑Fi access is not set up — connect the dongle over USB to bind it automatically.");
        Add("wifi.state.searching", "Ищем донгл в домашней сети…", "Looking for the dongle on the home network…");
        Add("wifi.state.no_device", "Донгл не найден в сети. Убедитесь, что он включён и в той же Wi‑Fi сети, что и ПК; можно указать адрес вручную.", "Dongle not found on the network. Make sure it is powered and on the same Wi‑Fi network as the PC; you can also enter its address manually.");
        Add("wifi.state.auth_failed", "Донгл не принял доступ по Wi‑Fi. Подключите донгл по USB — доступ привяжется заново.", "The dongle did not accept Wi‑Fi access. Connect the dongle over USB to re-bind access.");
        Add("wifi.state.usb_priority", "USB имеет приоритет: Wi‑Fi используется, только когда USB недоступен.", "USB has priority: Wi‑Fi is used only when USB is unavailable.");
        Add("wifi.state.busy", "Донгл занят другим подключением. Повторим попытку чуть позже.", "The dongle is busy with another connection. Will retry shortly.");
        Add("wifi.state.connected", "Подключено по Wi‑Fi.", "Connected over Wi‑Fi.");
        Add("wifi.state.error", "Не удалось подключиться по Wi‑Fi. Повторим попытку.", "Could not connect over Wi‑Fi. Will retry.");
        Add("wifi.onBattery", "Донгл на зарядке (USB не найден): пробуждение по сети и управление работают, эмуляция клавиатуры — только по USB.", "Dongle is on charger power (USB not found): network wake and control work; keyboard emulation is USB-only.");
        Add("wifi.notFoundBoth", "Нет связи: донгл не найден ни по USB, ни по Wi‑Fi.", "No connection: the dongle was not found over USB or Wi‑Fi.");
        Add("wifi.needUsbBind", "Чтобы настроить доступ по Wi‑Fi, подключите донгл к компьютеру по USB.", "To set up Wi‑Fi access, connect the dongle to the computer over USB.");
        Add("wifi.dongleNoNet", "Wi‑Fi на донгле недоступен — управление идёт по USB.", "Wi‑Fi is unavailable on the dongle — control goes over USB.");
        Add("wifi.rebind", "Перепривязать доступ по Wi‑Fi (нужен USB)", "Re-bind Wi‑Fi access (USB required)");
        Add("wifi.rebindNeedUsb", "Подключите донгл к компьютеру по USB и повторите.", "Connect the dongle to the computer over USB and try again.");
        Add("wifi.rebindNetNotReady", "Wi‑Fi на донгле ещё не готов. Подождите несколько секунд и повторите.", "Wi‑Fi on the dongle is not ready yet. Wait a few seconds and try again.");
        Add("wifi.rebindOk", "Доступ по Wi‑Fi обновлён. Донгл переподключится по Wi‑Fi автоматически.", "Wi‑Fi access has been updated. The dongle will reconnect over Wi‑Fi automatically.");
        Add("wifi.rebindFailed", "Не удалось обновить доступ по Wi‑Fi. Подключите донгл к компьютеру по USB и повторите.", "Could not update Wi‑Fi access. Connect the dongle to the computer over USB and try again.");
        Add("wifi.rebindNeedDongle", "Для этого подключите донгл к компьютеру по USB.", "Connect the dongle to the computer over USB to do this.");
        Add("wifi.invalidHost", "Адрес донгла указан неверно. Укажите IP-адрес, например 192.168.1.50, или оставьте поле пустым.", "The dongle address is invalid. Enter an IP address such as 192.168.1.50, or leave the field empty.");
        Add("wifi.invalidPort", "Укажите порт от 1 до 65535 (обычно 3232).", "Enter a port from 1 to 65535 (usually 3232).");
    }

    /// <summary>Resolves the effective UI language: manual ru/en wins, "auto" follows the UI culture.</summary>
    public static string ResolveLanguage(string? configured, CultureInfo? uiCulture = null)
    {
        var candidate = (configured ?? "auto").Trim().ToLowerInvariant();
        if (candidate is Russian or English)
        {
            return candidate;
        }

        var culture = uiCulture ?? CultureInfo.CurrentUICulture;
        if (string.Equals(culture.TwoLetterISOLanguageName, "ru", StringComparison.OrdinalIgnoreCase))
        {
            return Russian;
        }

        // Invariant/unknown UI culture: fall back to the installed system UI language.
        if (string.Equals(culture.TwoLetterISOLanguageName, "iv", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(culture.Name))
        {
            var installed = CultureInfo.InstalledUICulture;
            if (string.Equals(installed.TwoLetterISOLanguageName, "ru", StringComparison.OrdinalIgnoreCase))
            {
                return Russian;
            }
        }

        return English;
    }

    public static string Get(string language, string key, params object?[] args)
    {
        var catalog = string.Equals(language, Russian, StringComparison.OrdinalIgnoreCase) ? Ru : En;
        if (!catalog.TryGetValue(key, out var value))
        {
            catalog = En;
            if (!catalog.TryGetValue(key, out value))
            {
                value = key;
            }
        }

        if (args.Length == 0)
        {
            return value;
        }

        try
        {
            return string.Format(CultureInfo.InvariantCulture, value, args);
        }
        catch (FormatException)
        {
            return value;
        }
    }

    public static IReadOnlyCollection<string> Keys => Ru.Keys;

    public static bool HasKey(string language, string key)
    {
        var catalog = string.Equals(language, Russian, StringComparison.OrdinalIgnoreCase) ? Ru : En;
        return catalog.ContainsKey(key);
    }

    public static IReadOnlyDictionary<string, string> Catalog(string language) =>
        string.Equals(language, Russian, StringComparison.OrdinalIgnoreCase) ? Ru : En;

    /// <summary>Localized default lamp name for an action (used when lamp.name is empty).</summary>
    public static string DefaultLampName(string language, string action) => Get(language, "settings.action." + action);
}
