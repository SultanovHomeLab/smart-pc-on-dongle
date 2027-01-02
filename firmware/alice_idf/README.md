# Прошивка донгла Smart PC On Dongle (ESP32‑S3, ESP-IDF + esp-matter)

Версия: **0.7.8** (версия для Яндекса — число **78**). Каталог `alice_idf` — историческое имя проекта (ранее AlicePC); прошивка собирается как проект `alice_matter`.
Общее описание продукта — [главный README](../../README.md); протокол — [docs/protocol.md](../../docs/protocol.md); архитектура — [docs/architecture.md](../../docs/architecture.md); ADR — [ADR-0003](../../docs/adr/ADR-0003-idf-esp-matter.md), [ADR-0004](../../docs/adr/ADR-0004-usb-hid-wol-agent.md); ограничения — [docs/known-issues.md](../../docs/known-issues.md).

## Железо

- **ESP32‑S3 Super Mini**, 4 МБ Flash, USB‑C; встроенный WS2812 (GRB) на **GPIO48**; кнопка **BOOT** — GPIO0 (active low); **RESET** — EN.
- Питание/связь — USB‑C; для режима «на зарядке» — любой USB‑блок питания (Wi‑Fi/Matter работают, USB-данных нет).
- Ничего паять не нужно. Внешняя антенна не требуется.

## Что умеет

- **Matter over Wi‑Fi** (ESP-IDF 5.5.5 + esp-matter 1.5.1, Matter 1.5.1): собственный `DeviceInstanceInfoProvider` (Home Lab / Smart PC On Dongle / версия), собственный `CommissionableDataProvider` (disc 1443, passcode 59371482), Vendor ID `0xFFF1`, Product ID `0x8001` — **тестовые (DIY, не CSA)**; BLE — только на время сопряжения (`CONFIG_USE_BLE_ONLY_FOR_COMMISSIONING`).
- **Эндпоинты:** ep1 — основное «Умное устройство» (Casting Video Player `0x0023` rev 2; OnOff = состояние ПК); ep2 (Speaker/LevelControl) удалён; ep3 — Mode Select `0x0027` rev 1 (raw `0x0050`; Яндекс не отображает; `CurrentMode` NONVOLATILE); ep4–6 — три On/Off Light `0x0100` rev 3 (Гибернация / Сон / Выключение), взаимоисключающая группа с snap-back. Всего 6 эндпоинтов (1, 3, 4, 5, 6; ep2 отсутствует).
- **USB composite (TinyUSB, esp_tinyusb 2.4.0):** CDC ACM (протокол `@A|` v2, строки ≤192 Б) + HID-клавиатура/мышь (SPACE/ESC/RCLICK/NONE) с remote wakeup; VID/PID **`303A:82A0`**, iSerial `REMOTEPC-<MAC>`; USB Serial/JTAG как консоль отключён (консоль UART0, GPIO43, 115200).
- **Пробуждение:** Wake-on-LAN (magic packet, порты 9/7, broadcast + subnet broadcast, 3 отправки) и USB HID (только при USB); `EV|WAKE`. **0.7.7+:** пока идёт `pending`, WOL повторяется каждые ~10 с до подтверждения включения (первый пакет — WOL + HID/пробел + `EV|WAKE`; повторы — только WOL, `retry=1 try=N`, без HID/`EV|WAKE`, до 120 с); в 0.7.8 без изменений.
- **Wi‑Fi-резерв:** TCP-сервер 3232 (один клиент), UDP discovery 3232, AUTH HMAC‑SHA256 (`HomeLab-AUTH-v1`; токен 32 Б в NVS `alice_agent/wifi_token`, `PROVISION` только по USB), rate-limit 5/60 с, keepalive; USB-приоритет (`usb_priority`); B1 — быстрый reconnect (idle 30 с, вытеснение устаревшего клиента ≥20 с).
- **Управление сопряжением:** `@A|PAIR` (GET/OPEN/CLOSE), `@A|RESET|PAIRING`, `@A|RESET|FULL` (только USB); `OPEN`/`CLOSE` — в CHIP-задаче (0.7.3+); на сопряжённом `PAIR|OPEN` → `ERR|cmd=PAIR|reason=commissioned` (0.7.2+); после `RESET`/BOOT 5 с/прошивки «как новая» — авто-окно 15 мин с BLE-рекламой; BOOT 5 с — аварийный сброс; BOOT+RESET — загрузчик.
- **OTA:** два слота (`ota_0` 0x20000, `ota_1` 0x200000, по 1,875 МБ), rollback (`CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE=y`), валидация через 15 с; приём по USB CDC (0.3.0+) и по AUTH‑TCP/Wi‑Fi (0.7.0+); кадры `@A|OTA|BEGIN/READY/DATA/ACK/END/OK/ABORT`, ошибки `@A|OTA|ERR|code=…`; same-version образ допускается; при обрыве TCP/USB — быстрый abort, слот не активируется.
- **Версия:** `PROJECT_VER`/`PROJECT_VER_NUMBER` в `CMakeLists.txt` (0.7.8/78; формула major*100+minor*10+patch, minor/patch ≤ 9). `FW_REPORT` (0.7.4+) периодически сообщает `BasicInformation.SoftwareVersion` подписанному контроллеру; карточку Яндекса надёжно обновляет пересопряжение.
- **LED:** WS2812 GPIO48; boot белый → синее мигание (не сопряжено) / жёлтое (нет IP) / синий (ПК выкл) / зелёный (ПК вкл) / голубое мигание (пробуждение); BOOT hold — жёлто-красное, factory reset — красно-белое; OTA — цикл жёлтый→голубой→пурпурный, ошибка — 3 красные вспышки, OK — зелёная, валидация — бело-зелёная; wake — белая вспышка.
- **0.7.8 (`end` с `first_seq`, выдача после `HELLO+STATE`):** в `journalDeliver` строка `end` — `@A|JOURNAL|end=1|first_seq=<n>|last_seq=<n>` (`firstSeq = gJournalRing[gJournalStart].seq`; `endLine[96]`, фактическая строка ≤57 Б); в `agentHandleProtocolLineEx` для `HELLO` сначала `agentSendHello(); agentSendState();`, затем `journalHandleHello(...)` — порядок `HELLO → STATE → JOURNAL`, гонка первой строки устранена (в 0.7.7 выдача могла начаться до готовности канала; живой тест 02.01.2027 14:15:06: 11 записей `seq 6..16`, агент 0.7.14 записал 10 (`seq 7..16`) и ACK-нул `last_seq=16` — `seq=6` `ALICE_CMD cmd=ON` потерян). Агент 0.7.15 проверяет полноту по `first_seq` (неполный батч не пишется/не ACK-ится — донгл повторит по таймауту ACK 10 с); старый агент 0.7.14 поле игнорирует. Не менялись: WOL-повтор в `pending`, кольцо 64, `t`, capability/ACK/m1, `sdkconfig`/`sdkconfig.defaults`/`partitions.csv`/`usb_link`/`alice_net`/`wifi_stack_patch`; сопряжение, QR, `HomeLab-AUTH-v1`, OTA. Артефакты: `smartpc-0.7.8.bin` 1 552 912 Б `D58C4FB2…`, `smartpc-full-0.7.8.bin` 1 683 984 Б `CAA0D20B…`, bootloader `38A0833A…` 20 912 Б и PT `4E68A9BF…` 3 072 Б — как в 0.7.7, manifest `0AC2668A…` 2 003 Б (0.7.8/78); версия в Яндексе — **78** (по логам OTA 0.7.7→0.7.8 прошла, на плате 0.7.8 с 02.01.2027; число в карточке обновляется на стороне Яндекса — после пересопряжения или со временем). **На плате 0.7.8 проверена живьём** — OTA 0.7.7→0.7.8 из агента 0.7.15 (02.01.2027, 15:00:27–15:01:31): `OTA ok slot=ota_1 version=0.7.8`, `OTA_VALIDATED fw=0.7.8 slot=ota_1`, `FW_REPORT attrs=SoftwareVersion err=0`; живой сценарий сна и журнал seq 9..21 пройдены; неполный батч на реальном USB не воспроизводился (mock/юнит-тесты); рантайм-heap/стеки на железе не измерялись. Проверено: release selftest 12/12, `wifi_net_selftest` 442/0 (438/0 + 4 новых), сборка 444 шага/0 ошибок/4 прежних Kconfig-warning, ELF `movi.n a8, 78`; ревью ПРИНЯТЬ 0.7.8 (0/0/0, Nit 2).
- **0.7.7 (повтор WOL + кольцевой журнал; история, встроена в агент 0.7.14):** в `pending` донгл повторяет WOL каждые ~10 с до подтверждения (первый пакет — WOL + HID/пробел один раз + `EV|WAKE`; повторы — только WOL, `retry=1 try=N`, без HID/`EV|WAKE`, до 120 с, до 11 повторов; `wol_enabled=0` — без повторов); кольцевой журнал последних **64** событий в RAM (`JournalEntry[64]`, `t` = `esp_timer` мс, `seq` с 1, 14 типов: `ALICE_CMD`, `WAKE_START`, `WOL`, `HID`, `WAKE`, `WAKE_TIMEOUT`, `AGENT_STATE`, `MAIN_OFF`, `MAIN_OFF_CANCELLED`, `WIFI_UP`/`WIFI_DOWN`, `USB_MOUNTED`/`USB_UNMOUNTED`, `HEARTBEAT_TIMEOUT`); выдача только агенту с `journal=1` в `HELLO` этой сессии (`HELLO` донгла содержит `|journal=1`): `@A|JOURNAL|seq=<n>|t=<uptime_ms>|ev=<TYPE>|<k>=<v>…` (≤136 Б), `@A|JOURNAL|end=1|last_seq=<n>`; ACK `@A|JOURNAL|ACK|last_seq=<n>` очищает `seq ≤ last_seq` (только с соединения батча и при `last_seq ≤ batchLast`); таймаут ACK 10 с, повтор по следующему `HELLO`/`GET`; при смене транспорта/снятии capability — `JOURNAL_TX_ABORT`, записи целы, полный батч переотдаётся; `usb_link_mount_epoch()` — эпоха USB. Сопряжение, QR (`MT:-24J0S0.038Y617P910` / `12863436235`), `HomeLab-AUTH-v1`, OTA, `sdkconfig`/`sdkconfig.defaults`/`partitions.csv` не менялись. Артефакты: `smartpc-0.7.7.bin` 1 552 880 Б `F7ABBED3…`, `smartpc-full-0.7.7.bin` 1 683 952 Б `7C32F2B7…`, bootloader `38A0833A…` 20 912 Б и PT `4E68A9BF…` 3 072 Б — как в 0.7.6, manifest `A5B0B618…` 2 134 Б (0.7.7/77); версия в Яндексе — **77**. **На плате 0.7.7 прожита 02.01.2027 (14:08–14:15):** WOL-повтор подтверждён; выявлены баги журнала (после сна не сбрасывался; потерян `seq=6` `ALICE_CMD cmd=ON`) — исправлены в 0.7.15 + 0.7.8; рантайм-heap/стеки на железе не измерялись. Проверено: release selftest 12/12, `wifi_net_selftest` 438/0, сборка 0 ошибок/2 известных warning, ELF `movi.n a8, 77`; ревью ПРИНЯТЬ 0.7.7 (0/0/0, Nit 5).
- **0.7.6 (гигиена/defense‑in‑depth, история; встроена в агент 0.7.13):** отключены тестовые опции Matter — `CONFIG_ENABLE_TEST_SETUP_PARAMS`, `CONFIG_TEST_EVENT_TRIGGER_ENABLED`, `CONFIG_USE_TEST_SERIAL_NUMBER=""`; тестовые setup‑параметры, Test Event Trigger с dummy‑ключом и тестовый серийный номер больше не доступны. Сопряжение, QR (`MT:-24J0S0.038Y617P910` / `12863436235`), протокол и функции ПК не менялись. Bootloader `38A0833A…` и таблица разделов `4E68A9BF…` — как в 0.7.5. **На плате 0.7.6 проверена живьём** — OTA 0.7.5→0.7.6 из агента 0.7.13 (02.01.2027, 00:06:14–00:06:50): `OTA|OK|size=1547040|sha256=b1d2e6c0…|slot=ota_1|version=0.7.6|reboot=1` → `HELLO fw=0.7.6` → `dongle.firmware 0.7.6`; `config.json` и сопряжение сохранены; `FW_REPORT … err=0`; release selftest 12/12, `wifi_net_selftest` 385/0, ревью ПРИНЯТЬ 0.7.6 (0/0/0, Nit 3).
- **0.7.5 (F2, история):** устранён ребут донгла после первого Wi‑Fi join при добавлении в «Дом с Алисой» (см. [CHANGELOG](../../CHANGELOG.md), [known-issues](../../docs/known-issues.md)).

## Разделы Flash (`partitions.csv`)

| Раздел | Тип | Смещение | Размер | Примечание |
|---|---|---|---|---|
| `nvs` | data/nvs | 0x9000 | 0x10000 | `alice_agent` (WOL/HID/настройки), `wifi_token`, `esp_matter_kvs` (сопряжение) |
| `phy_init` | data/phy | 0x19000 | 0x1000 | не трогается OTA/прошивателем |
| `otadata` | data/ota | 0x1A000 | 0x2000 | выбор слота; не трогается прошивателем |
| `ota_0` | app/ota_0 | 0x20000 | 0x1E0000 | слот приложения |
| `ota_1` | app/ota_1 | 0x200000 | 0x1E0000 | второй слот |

Приложение ~1,55 МБ (app), полный образ ~1,68 МБ. **Прошивка «Прошить новую плату»/esptool** пишет 3 сегмента (bootloader 0x0, partition table 0x8000, app 0x20000); NVS/phy/otadata не пишутся. Полный образ (`smartpc-full-*.bin`) включает всё и стирает NVS/сопряжение — только для «как новая». **Не меняйте `partitions.csv` без пересборки/проверки OTA-таблицы** (flash 4 МБ).

## Сборка

Требования: **ESP-IDF 5.5.5** и инструменты; `scripts/env_idf.ps1` ожидает их в `tools/esp/esp-idf-v5.5.5` и `tools/espressif` (поправьте пути или задайте `IDF_PATH`/`IDF_TOOLS_PATH`). Компоненты `espressif/esp_matter` 1.5.1 и `espressif/esp_tinyusb` ^2.4.0 подтягиваются Component Manager по `main/idf_component.yml` и `dependencies.lock` в `managed_components/` (не коммитится; не патчить).

```powershell
. .\scripts\env_idf.ps1
idf.py -C firmware\alice_idf build          # app-only ~1–2 мин; смена sdkconfig -> полная пересборка connectedhomeip ~15–20 мин
```

- `sdkconfig.defaults` — исходные настройки; `sdkconfig` в репозитории — текущая конфигурация сборки (4 МБ, `ota_0/ota_1`, rollback, `CONFIG_ESP_MATTER_MAX_DYNAMIC_ENDPOINT_COUNT=8`, `CONFIG_USE_BLE_ONLY_FOR_COMMISSIONING=y`, USB Serial/JTAG выключен как консоль, TinyUSB CDC+HID, Wi‑Fi softAP выключен; секретов/SSID нет). После изменения `sdkconfig.defaults` удалите/пересоздайте `sdkconfig` (или `idf.py reconfigure`).
- **Релиз:** `python scripts/build_firmware_full.py --version 0.7.8 --fw-number 78 --out-dir output/release/0.7.8` → `smartpc-0.7.8.bin`, `smartpc-full-0.7.8.bin`, `smartpc-0.7.8_bootloader.bin`, `smartpc-0.7.8_partition_table.bin`, `smartpc-manifest.json`, `SHA256SUMS`. Проверка: `python scripts/ota_release_selftest.py --release-dir output/release/0.7.8`. Готовые файлы — [`releases/firmware-0.7.8/`](../../releases/firmware-0.7.8/); фид — [`updates/firmware.json`](../../updates/firmware.json).
- **Прошивка платы:** из агента («Обновление» → «Прошить новую плату…» → «Новая плата…»/«Восстановить мою плату…», встроенный full 0.7.8, авто-ловля ROM, фолбэк BOOT+RESET) или вручную esptool (см. главный README; `esptool` — внешний GPL‑2.0 инструмент). Прошиватель/агент проверяют SHA‑256, 3 сегмента, `app_desc` (project `alice_matter`, версия, chip_id=9), OTA-таблицу до открытия порта.
- **OTA:** по USB (все версии 0.3.0+) или по Wi‑Fi (прошивка 0.7.0+; первый переход с 0.5.0–0.6.0 — только по USB); из агента 0.7.15/0.7.16 — автообновление по фидам GitHub (Setup — ассет SourceCraft + запасной GitHub raw, образы — SourceCraft RAW).

## Отладка

- **USB-консоль** (после старта): `tools\venv\Scripts\python.exe scripts\serial_monitor.py COM<N> 115200` (без сброса, DTR/RTS не поднимаются); команды — `scripts\serial_send.py COM<N> "@A|HELLO"` / `"@A|GET"` / `"@A|PAIR"` / `"@A|TEST|WOL"`. Номер COM ищите по VID/PID (`303A:82A0` — донгл, `303A:1001` — ROM).
- **UART0** (TX GPIO43, 115200) — ранние boot/panic-логи и полный вывод ESP_LOG; полезно при разборе ребутов (F2-класс). Для чтения нужен USB-UART адаптер.
- **Ключевые логи:** `HELLO`, `STATE`, `MAIN_ENDPOINT`/`ACTION_ENDPOINT`/`MODE_SELECT_ENDPOINT`, `ACTION_SELECT`, `WAKE`, `EV|WAKE`, `PAIR_STATE`/`PAIR_OPEN`/`PAIR_CLOSE`/`PAIR_OPEN_REJECTED`, `RESET_*`, `OTA_RUNNING`/`OTA_PROGRESS`/`OTA_OK`/`OTA_VALIDATED`/`OTA_NET_*`, `FW_REPORT attrs=SoftwareVersion attempt=N err=0`, `NET_TOKEN_SET`/`NET_TOKEN_ERR`, `NET_CLIENT_CLOSED reason=…`, `USB_EVENT`; журнал: `JOURNAL_CAP src=… journal=0|1`, `JOURNAL_TX_START`/`JOURNAL_TX_END`/`JOURNAL_TX_ABORT`, `JOURNAL_ACK …`, `JOURNAL_ACK_TIMEOUT …`; повтор WOL: `WOL_RETRY attempt=N …`, `WOL_RETRY_SKIP reason=…`.
- **NVS:** namespace `alice_agent` — `wol_mac` (6 Б), `wol_enabled`, `hid_key` (0 SPACE/1 ESC/2 RCLICK/3 NONE), `hid_enabled`; `wifi_token` — 32 Б; Matter KVS (`esp_matter_kvs`/CHIP) — сопряжение. `RESET|PAIRING` стирает только Matter/KVS (настройки и токен остаются); `RESET|FULL` — также `alice_agent` и `wifi_token`; полный образ/`erase_flash` стирают всё.
- Если плата в boot-loop после стирания — это нормально для пустой платы; прошейте через мастер/ROM.
- Не запускайте `idf.py monitor` во время живого сопряжения/работы агента (он сбрасывает плату и занимает порт).

## Структура

| Файл | Назначение |
|---|---|
| `main/app_main.cpp` | Matter-эндпоинты (ep1, ep3, ep4–6), OnOff/Level/Keypad/Media-обработчики, состояние ПК (`pc`/`pending`/`sel`), WOL/HID, BOOT 5 с, `PAIR`/`RESET`, `SELECT`, `FW_REPORT`, LED-хуки, `HELLO`/`STATE`/`EV` |
| `main/alice_net.c/.h` | Wi‑Fi: TCP 3232, UDP discovery, AUTH (nonce/HMAC‑SHA256), `PROVISION`/токен, USB-приоритет, keepalive/B1, передача `@A|`-строк |
| `main/ota_update.c/.h` | OTA-сессия: слоты, `BEGIN/READY/DATA/ACK/END/OK/ABORT`, SHA‑256/размер/версия, rollback/валидация, приём по USB и AUTH‑TCP (`OTA_NET_*`) |
| `main/usb_link.c/.h` | TinyUSB composite CDC+HID, дескрипторы, iSerial, приём/отправка протокола и логов, HID-импульс/remote wakeup |
| `main/led_status.c/.h` | WS2812 (RMT, GPIO48): карта состояний, приоритеты OTA/BOOT/статус |
| `CMakeLists.txt` | `PROJECT_VER`/`PROJECT_VER_NUMBER`, C++17, `-Os`, проект `alice_matter` |
| `main/idf_component.yml`, `dependencies.lock` | фиксация esp-matter 1.5.1, esp_tinyusb, транзитивных компонентов |
| `partitions.csv`, `sdkconfig.defaults`, `sdkconfig` | разделы Flash, исходные и текущие настройки |

`managed_components/`, `build/`, `sdkconfig.old`, `*.log`, `*.bin`/`*.elf`/`*.map` — не коммитятся (см. `.gitignore` в корне).

## Ограничения

- 4 МБ Flash, два слота; app ~1,55 МБ; Secure Boot/шифрование Flash не включены; образы не подписаны (SHA‑256 — из фида/манифеста).
- Matter-параметры тестовые (DIY, не CSA); BLE после сопряжения выключен; пересопряжение — только `RESET|PAIRING` (или BOOT 5 с/мастер).
- OTA по Wi‑Fi — с 0.7.0+; HID — только USB; полный сброс — только USB; WOL из S5 — от BIOS/NIC.
- `managed_components` не патчить; обновление esp-matter 1.5.1~1 не внедрено.
- Не проверялось: multi-fabric, OTA через Matter, не‑Яндекс экосистемы, S5-WOL, TCP `PAIR|CLOSE`/`OPEN` на железе (USB — проверено); см. [docs/known-issues.md](../../docs/known-issues.md).

## Лицензия

Исходники прошивки — Apache License 2.0, Copyright 2026 Home Lab ([LICENSE](../../LICENSE)); сторонние компоненты (ESP-IDF, esp-matter/connectedhomeip, TinyUSB, mbedTLS, lwIP, nanopb и др.) — под своими лицензиями, см. [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md). `esptool` — внешний GPL‑2.0 инструмент, в прошивку/репозиторий не входит.
