# Архитектура

**Home Lab / Smart PC On Dongle** — DIY-комплект из USB-донгла (ESP32‑S3 Super Mini, Matter over Wi‑Fi) и Windows-агента **Smart PC** донгл будит ПК (Wake-on-LAN по Wi‑Fi/Ethernet и USB HID), выключает его (гибернация / сон / выключение по выбранному режиму) и передаёт в «Дом с Алисой» реальное состояние ПК.

Актуально для **агента 0.7.16** и **прошивки 0.7.8**. Протокол — [protocol.md](protocol.md); выпуск обновлений — [updates.md](updates.md); ограничения — [known-issues.md](known-issues.md); решения — [adr/](adr).

## Компоненты

```
«Дом с Алисой» / Станция
        │ Matter over Wi‑Fi (BLE — только при сопряжении)
        ▼
ESP32‑S3 Super Mini 4 МБ  ──USB CDC + HID──►  Windows-агент «Smart PC»
  прошивка ESP-IDF 5.5.5 + esp-matter 1.5.1     служба LocalSystem + трей (WPF) + установщик Inno Setup
        │                                              │
        └─ TCP/UDP 3232 (Wi‑Fi-резерв, AUTH HMAC) ─────┘  (донгл на зарядке, USB-данных нет)
```

### Донгл (`firmware/alice_idf`)

- **MCU:** ESP32‑S3 Super Mini, 4 МБ Flash, USB‑C; встроенный WS2812 на GPIO48; кнопка BOOT (GPIO0).
- **Matter-эндпоинты:**
  - **ep1 — основное устройство «Умное устройство»** (Casting Video Player `0x0023` rev 2: Descriptor, Identify, Groups, OnOff, KeypadInput, MediaPlayback, ContentLauncher). OnOff = логическое состояние ПК. «Включить» → пробуждение (WOL/HID), «Выключить» → выбранное действие.
  - **ep2 (Speaker/LevelControl)** — удалён из продукта.
  - **ep3 — Mode Select `0x0027` rev 1** (+ raw `0x0050`): хранит выбранный режим (`CurrentMode`, NONVOLATILE); Яндекс его не отображает; синхронизирован с ep4–6.
  - **ep4–6 — три On/Off Light `0x0100` rev 3** («лампочки»): Гибернация / Сон / Выключение. Взаимоисключающая группа: ровно одна включена; активную выключить нельзя (snap-back). Выбор — не действие питания.
- **USB:** TinyUSB composite — CDC ACM (протокол `@A|`) + HID-клавиатура/мышь (пробел/ESC/правый клик/выкл). VID/PID `303A:82A0`; iSerial `REMOTEPC-<MAC платы>`; USB Serial/JTAG как консоль отключён (консоль — UART).
- **Wi‑Fi-резерв:** TCP-сервер 3232 (один клиент) + UDP discovery 3232; AUTH по HMAC‑SHA256 с 32-байтным токеном (`HomeLab-AUTH-v1`, NVS `alice_agent/wifi_token`, `PROVISION` только по USB); при смонтированном USB TCP закрывается (`usb_priority`); rate-limit 5/60 с; keepalive; B1 — быстрое переподключение после сна.
- **Питание и пробуждение:** WOL (magic packet, порты 9/7, broadcast + subnet broadcast), HID с remote wakeup, таймеры `pending` (120 с), heartbeat-таймаут 20 с, `lastOn`. С 0.7.7: в `pending` WOL повторяется каждые ~10 с до подтверждения включения (только WOL; HID/`EV|WAKE` один раз; до 120 с).
- **Matter:** собственный `DeviceInstanceInfoProvider` (Home Lab / Smart PC On Dongle), собственный `CommissionableDataProvider` (disc 1443, passcode 59371482), Vendor ID `0xFFF1`, Product ID `0x8001` — **тестовые** (DIY, не CSA); `CONFIG_USE_BLE_ONLY_FOR_COMMISSIONING` — BLE только на время сопряжения; управление сопряжением `@A|PAIR`/`@A|RESET` (0.6.0+), авто-окно 15 мин после сброса/прошивки «как новая».
- **OTA:** два слота по 1,875 МБ (`ota_0` 0x20000, `ota_1` 0x200000), `otadata` 0x1A000; rollback + безусловная валидация через 15 с; приём по USB CDC (0.3.0+) и по AUTH-TCP/Wi‑Fi (0.7.0+); `@A|OTA|BEGIN/READY/DATA/ACK/END/OK/ABORT`; ошибки `@A|OTA|ERR|code=…`.
- **Pairing-контроль:** `@A|PAIR` (GET/OPEN/CLOSE), `@A|RESET|PAIRING` (настройки/токен сохраняются), `@A|RESET|FULL` (только USB; «как из коробки»); OPEN/CLOSE в CHIP-задаче (0.7.3+); на сопряжённом `PAIR|OPEN` → `ERR|cmd=PAIR|reason=commissioned` (BLE уже выключен), пересопряжение — через `RESET|PAIRING`.
- **0.7.8:** `end` журнала с `first_seq` (`@A|JOURNAL|end=1|first_seq=<n>|last_seq=<n>`) и выдача после `HELLO+STATE` (порядок `HELLO → STATE → JOURNAL`); агент 0.7.15 проверяет полноту батча по `first_seq` (неполный не пишется и не ACK-ится — донгл повторяет его по таймауту ACK 10 с) и после resume шлёт `HELLO|journal=1` (журнал после сна). Старый агент 0.7.14 игнорирует `first_seq`; с 0.7.7 — fallback без проверки.
- **0.7.7:** повтор WOL в `pending` и кольцевой журнал последних 64 событий в RAM донгла (`@A|JOURNAL`/ACK; выдаётся только агенту с `journal=1` в `HELLO`; `t` — `esp_timer` мс; агент 0.7.14 пишет `[JOURNAL] <местное время> …` в `dongle.log`).
- **0.7.6:** отключены тестовые опции Matter — `CONFIG_ENABLE_TEST_SETUP_PARAMS`, `CONFIG_TEST_EVENT_TRIGGER_ENABLED`, `CONFIG_USE_TEST_SERIAL_NUMBER=""` (гигиена/defense‑in‑depth); собственные параметры сопряжения/QR и функции ПК не менялись.
- **Версия для Яндекса:** `PROJECT_VER_NUMBER` = major*100+minor*10+patch (0.7.8 → 78; 0.7.7 → 77; 0.7.6 → 76; 0.7.5 → 75); `PROJECT_VER` — строка; `FW_REPORT` (0.7.4+) периодически сообщает `BasicInformation.SoftwareVersion` подписанному контроллеру; Яндекс кэширует карточку и обычно обновляет её после пересопряжения.
- **Flash (4 МБ):** `nvs` 0x9000/0x10000, `phy_init` 0x19000/0x1000, `otadata` 0x1A000/0x2000, `ota_0` 0x20000/0x1E0000, `ota_1` 0x200000/0x1E0000. Приложение ~1,5 МБ (app), полный образ ~1,68 МБ.

### Windows-агент (`agent/`)

- **Служба `SmartPC`** (LocalSystem, автостарт, восстановление при сбое): каналы USB (`SerialLinkProvider`, VID/PID `303A:82A0`) и Wi‑Fi (`WifiLinkProvider`: discovery → AUTH → TCP 3232), failover USB→Wi‑Fi, heartbeat `STATE|ON` каждые 5 с, `CONFIG`, `SELECT`, `PAIR`/`RESET`, OTA (USB/Wi‑Fi), ROM-флашер (нативный C#, без esptool: только ROM-порт `303A:1001`, 3 сегмента, NVS/phy/otadata не пишутся), системные настройки Windows (allowlist, read-back), действия питания с задержкой/отменой/watchdog, named pipe `SmartPC.Agent.v1`.
- **Трей** (пользовательская сессия, автозапуск; 0.7.6: сворачивается по клику в панели задач): иконка состояния, меню, окно с вкладками **Статус / Сопряжение / Настройки / Настройки системы / Обновление**. Окно — WPF, RU/EN (язык системы или вручную), 100 %/125 % DPI. Иконка трея (0.7.13): плитка крупнее, белая кнопка питания целиком, статус — цветная кайма по контуру (зелёная/оранжевая/красная) вместо точки; `alicepc.ico`/wizard/окно не менялись. **С 0.7.16** вкладка «Настройки» сохраняется автоматически: кнопок «Сохранить»/«Закрыть» и общего футера нет; строка статуса — только на вкладке «Настройки»; повтор после сбоя — backoff 1 → 2 → 5 с, при недоступной службе — проверка ~2 с и восстановление ~≤1 с; закрытие X/Alt+F4 и «Выход» из трея дожимают валидные правки (≤~2 с); служба/протокол не менялись.
- **Обновления:** «Обновление» — текущие версии, автообновление (фиды `updates/agent.json`, `updates/firmware.json` на GitHub → файлы Setup/образов с RAW SourceCraft по ссылкам из фидов), «Проверить обновления», «Обновить агент», «Обновить прошивку», «Обновить из файла…» (офлайн), переустановка текущей версии, OTA по USB/Wi‑Fi, мастер «Прошить новую плату…» / «Восстановить мою плату…». Подробно — [updates.md](updates.md).
- **Настройки системы (0.7.12):** блок «Пробуждение из полного выключения (S5)» (Wake on Magic Packet, **Enable PME**, адаптер разрешён будить, быстрый запуск; итог «Готово к S5: да/нет/неизвестно»; кнопки «Включить Wake on Magic Packet», «Включить Enable PME», **«Настроить пробуждение из S5»** — по подтверждению; рекомендации BIOS); действия кнопок/крышки с учётом наличия `PNP0C0C`/`PNP0C0E`/`PNP0C0D` (алиас `SBUTTONACTION`, действие 4 «Отключить дисплей», «Показать настройки кнопок» при скрытых `SUB_BUTTONS`); совместимость Windows 10/11 — primary → fallback: GUID → реестр → алиасы `powercfg`, keyword‑варианты NIC, PowerShell → реестр+netsh, WMI → CIM, честный статус «неизвестно».
- **Данные:** `C:\ProgramData\SmartPC\config.json` (v3: язык, задержка, WOL/HID/COM, `wifi` с токеном), `logs\agent.log`, `logs\dongle.log`; `tray.log` — `%LOCALAPPDATA%\SmartPC\logs\tray.log` (или `C:\ProgramData\SmartPC\logs\tray.log`, если трей запущен с повышенными правами). В `dongle.log` — строки `[JOURNAL]` журнала донгла (0.7.14+); после resume агент 0.7.15 шлёт `HELLO` заново (`HELLO_TX reason=system_resume`).
- **Установщик:** Inno Setup, self-contained .NET 8 win-x64 (single-file `SmartPC.exe`), офлайн; в `SmartPC.exe` встроены полный образ прошивки (0.7.8 для 0.7.15/0.7.16) и QR сопряжения; тихая установка `/VERYSILENT` запускает трей (0.7.6+); in-place upgrade 0.5.x→… сохраняет данные; миграция с `AlicePC` 0.4.x не поддерживается.

## Потоки данных

- **Включить (Яндекс):** команда On на ep1 → `pc:=1`, `pending:=1`, WOL + HID (только USB) → `EV|WAKE`; ПК просыпается → агент подключается, шлёт `STATE|ON` → `pending:=0`, `STATE`; LED зелёный, Яндекс «включено». Если `pending` не подтверждён за 120 с или нет `STATE|ON` 20 с — `pc:=0`.
- **Выключить (Яндекс):** Off на ep1 (при `pc=1`, `pending=0`) → `EV|MAIN_OFF sel=<ep>`; агент сразу шлёт `STATE|OFF`, ждёт `powerDelaySeconds` (10 с по умолчанию), затем `shutdown /h` (гибернация), `SetSuspendState` (сон) или `shutdown /s /f /t N` (выключение). Отмена — в трее/окне или «Включить» в Яндексе в течение отсчёта. Watchdog 35/40/75 с возвращает `STATE|ON`, если ОС не сообщила о засыпании/выключении.
- **Ручное выключение/сон ПК:** служба получает события питания Windows → `STATE|OFF`; после Resume — `STATE|ON` и ускоренное переподключение (B1).
- **Донгл на зарядке (Wi‑Fi-only):** USB-данных нет → агент находит донгл по discovery/ручному IP, AUTH, далее тот же протокол; WOL и управление работают, HID и полный сброс — только USB; OTA — по Wi‑Fi с 0.7.0+.
- **Сопряжение:** QR/код → добавление в «Дом с Алисой» → BLE-комиссионинг с Wi‑Fi-кредами → `FabricCommitted`; BLE выключается. Пересопряжение — «Сбросить сопряжение» (RESET|PAIRING → ребут → авто-окно 15 мин с BLE-рекламой) → удалить старое устройство в Яндексе → добавить по QR; «как из коробки» — RESET|FULL (USB) или BOOT 5 с / мастер «Прошить новую плату».
- **OTA:** агент проверяет версию/размер/SHA-256 → передаёт образ по активному каналу → донгл пишет неактивный слот, ребутается, валидирует 15 с (rollback при сбое) → агент ждёт новое подключение с `HELLO fw=новая`.
- **Автообновление:** агент периодически/по кнопке читает `updates/agent.json` и `updates/firmware.json` (HTTPS, GitHub raw), сравнивает версии, скачивает установщик агента / образ прошивки по абсолютным URL из фидов (HTTPS: Setup — ассет SourceCraft `sourcecraft.dev/api/attachments/<id>` → 302 → `storage.yandexcloud.net`, запасной GitHub raw — `setup_fallback_url`; образы — RAW SourceCraft `raw.sourcecraft.tech`); многопоточный Range‑загрузчик с докачкой, idle‑таймаутом 60 с и дедлайном 15 мин (0.7.9), проверяет размер и SHA-256. GitHub `releases/` и релиз SourceCraft — ручной запасной путь. См. [updates.md](updates.md).

## Модель доверия и безопасность

- **S1 — «доверенный интерактивный пользователь ПК»:** служба LocalSystem выполняет запросы трея (питание, настройки системы, OTA, прошивка платы) без UAC; любой интерактивный пользователь (включая RDP) может делать то же через named pipe. Подтверждение в UI — от случайного нажатия, не граница безопасности. Для многопользовательских ПК не подходит.
- **LAN-злоумышленник без секрета:** управление по Wi‑Fi только после AUTH (HMAC-SHA256, nonce, rate-limit); трафик **не шифруется** (TLS нет); discovery не аутентифицирован (только имя/IP/версия); при AP isolation discovery не работает. Секрет 32 байта хранится в NVS и в `config.json` (доступен локальным пользователям — согласуется с S1).
- **Образы и установщик:** установщик не подписан (SmartScreen); Secure Boot/шифрование Flash не включены; образы не подписаны — проверяется размер и SHA-256 из манифеста/фида; доверие — к HTTPS-источнику (GitHub-репозиторий) и его содержимому. Фиды и бинарники отдаются по HTTPS; SHA-256 в фиде — контроль целостности, не подпись.
- **Matter:** тестовые VID/PID/DAC/параметры — устройство не сертифицировано CSA; совместимость с «Домом с Алисой» не гарантируется.
- **Питание ПК:** только логическое управление (WOL/HID/команды ОС), без коммутации 220 В; HID из S5 обычно не будит; WOL из S5 зависит от BIOS/NIC — **подтверждён живьём 01.01.2027** (Intel I211: `Enable PME` = Enabled, «Быстрый запуск» выключен; донгл в S5 оставался на связи).

## Сборка и выпуск

- **Прошивка:** `scripts/env_idf.ps1` (ESP-IDF 5.5.5 в `tools/`, инструменты в `tools/espressif`), `idf.py -C firmware/alice_idf build`, `scripts/build_firmware_full.py` → `releases/firmware-<ver>/` (app/full/bootloader/partition_table/manifest/SHA256SUMS), `scripts/ota_release_selftest.py --release-dir …`. Компоненты esp-matter 1.5.1 / esp_tinyusb 2.4.0 — managed, по `main/idf_component.yml` и `dependencies.lock`; `managed_components/` не коммитится.
- **Агент:** .NET 8 SDK, `tools\dotnet8\dotnet.exe test agent\tests\AlicePC.Tests\AlicePC.Tests.csproj -c Release`, `agent/build.ps1` (self-contained publish + Inno Setup) → `output\agent_release_<ver>\`; лог сборки `output\agent_build.log`. Требуется Inno Setup 6.
- **Публикация:** бинарники — в `releases/agent-<ver>/` и `releases/firmware-<ver>/`; фиды — `updates/agent.json`, `updates/firmware.json`; git-коммит и тег `v<agent-ver>`; push — вручную (см. [PUBLISH_CHECKLIST.md](../PUBLISH_CHECKLIST.md)). `output/` — локальные артефакты сборки, в репозиторий не входит.
- **Версии:** агент и прошивка версионируются независимо; в репозитории — актуальная пара (сейчас агент 0.7.16 + прошивка 0.7.8), история — в [CHANGELOG.md](../CHANGELOG.md).

## Архитектурные решения

[ADR-0001](adr/ADR-0001-matter-first.md) (Matter over Wi‑Fi первым), [ADR-0002](adr/ADR-0002-usb-agent-updates.md) (обновления через ПК-агент; заменено OTA-over-USB/NV, см. примечание), [ADR-0003](adr/ADR-0003-idf-esp-matter.md) (ESP-IDF + esp-matter вместо Arduino), [ADR-0004](adr/ADR-0004-usb-hid-wol-agent.md) (USB HID + WOL + Windows-агент).
