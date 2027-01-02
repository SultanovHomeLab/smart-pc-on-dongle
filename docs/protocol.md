# Протокол донгл ↔ Windows-агент (`@A|` v2)

Актуально для **агента Smart PC 0.7.16** и **прошивки Smart PC On Dongle 0.7.8**. Изменения протокола — только с увеличением `proto`.
Связанные документы: [архитектура](architecture.md), [OTA](protocol.md#ota-протокол), [автообновления](updates.md), [ADR-0004](adr/ADR-0004-usb-hid-wol-agent.md).

## Транспорт и кадрирование

- **USB:** виртуальный COM-порт (TinyUSB composite CDC ACM + HID), 115200 8N1 (для CDC скорость не важна); ASCII.
- **Wi‑Fi:** TCP-сервер донгла на порту **3232** (один клиент), те же текстовые кадры `@A|` v2; UDP discovery на 3232. Перед протоколом — AUTH (см. [Wi‑Fi транспорт](#wi-fi-транспорт)). USB всегда в приоритете.
- Кадр — одна строка, оканчивается `\n` (`\r\n` допустим), поля через `|`, значения `key=value`; **максимум 192 байта** (превышение — строка игнорируется). Кодировка ASCII.
- Протокольные строки в обе стороны начинаются с `@A|`. Остальные строки в порту — отладочные логи прошивки (ESP_LOG); агент их не разбирает как протокол (пишет в debug-лог). Прошивка строки без `@A|` игнорирует.
- `proto=2`. Неизвестные поля/события получатель игнорирует; неизвестная команда → `ERR`.
- Подключение: агент открывает порт и шлёт `HELLO`; донгл отвечает `HELLO` + `STATE`. Донгл может периодически повторять `HELLO`/`STATE` (раз в 30 с); агент может слать `GET`.
- Агент находит USB-порт по `VID_303A&PID_82A0` (или probe `@A|HELLO` по доступным портам), при необходимости — ручной COM. Пропал порт — переподключение (обычно каждые 2 с; после сна — чаще, см. B1).

## Команды агента → донглу

| Команда | Ответ | Смысл |
|---|---|---|
| `@A\|HELLO\|agent=<ver>[\|journal=1]` | `HELLO` + `STATE` | рукопожатие/обновление статуса после подключения; `journal=1` (агент 0.7.14+, прошивка 0.7.7+) — запрос журнала событий донгла |
| `@A\|JOURNAL\|ACK\|last_seq=<n>` | — (ответа нет) | подтверждение получения и записи батча журнала (агент 0.7.14+); донгл очищает записи с `seq ≤ last_seq` |
| `@A\|GET` | `HELLO` + `STATE` | запросить снимок состояния |
| `@A\|STATE\|ON` | — (при изменении — `STATE`) | ПК работает; heartbeat каждые **5 с**; обновляет `lastOn` |
| `@A\|STATE\|OFF` | — (при изменении — `STATE`) | ПК выключен/уходит в сон; без запуска действий |
| `@A\|CONFIG\|WOL_MAC=<12HEX>\|HID_KEY=<SPACE\|ESC\|RCLICK\|NONE>\|WOL_ENABLED=<0\|1>\|HID_ENABLED=<0\|1>` | `CONFIG` или `ERR` | изменить/сохранить настройки донгла (NVS). Поля опциональны; MAC — `AABBCCDDEEFF`, `AA:BB:CC:DD:EE:FF` или `AA-BB-…` |
| `@A\|SELECT\|sel=<4\|5\|6>` | `STATE` (новый `sel`) + `SELECT\|ok\|sel=<ep>`; ошибка — `ERR\|cmd=SELECT\|reason=<bad_arg\|not_ready\|internal>` | **выбор режима выключения** (0.5.0+): 4=hibernate, 5=sleep, 6=shutdown. Меняет выбранную «лампу» (ep4–6, ровно одна ON) и `ModeSelect.CurrentMode`; **не** действие питания: `pc`/`pending` не трогает, ПК не будит/не выключает; идемпотентно (`already=1`); USB и AUTH-TCP; лог `ACTION_SELECT <action> source=agent already=<0\|1>` |
| `@A\|TEST\|WOL` | `EV\|WAKE\|…\|reason=test` | только WOL (без HID и без изменения состояния) — диагностика |
| `@A\|TEST\|HID` | `EV\|WAKE\|…\|reason=test` | только HID-импульс; на включённом ПК может напечатать пробел |
| `@A\|PROVISION\|TOKEN=<64hex>` / `@A\|PROVISION\|CLEAR=1` | `PROVISION\|ok\|…` / `ERR` | токен Wi‑Fi-доступа; **только USB** |
| `@A\|OTA\|…` | `OTA\|…` | обновление прошивки: USB CDC или AUTH-TCP (0.7.0+); см. [OTA](#ota-протокол) |
| `@A\|PAIR` / `@A\|PAIR\|OPEN` / `@A\|PAIR\|CLOSE` | `PAIR\|…` / `ERR` | статус и окно сопряжения (0.6.0+); см. [Управление сопряжением](#управление-сопряжением) |
| `@A\|RESET\|PAIRING` / `@A\|RESET\|FULL` | `RESET\|ok\|…` / `ERR` | сброс сопряжения / полный сброс (FULL — только USB); 0.6.0+ |

`TEST WOL`/`TEST HID` — диагностика: выполняются независимо от `WOL_ENABLED`/`HID_ENABLED`; при отсутствии MAC/клавиши в NVS отправляется `EV|WAKE` с `wol=0`/`hid=0`. Обычный `reason=cmd` учитывает `WOL_ENABLED`/`HID_ENABLED`.

Legacy (для отладки/скриптов; агент не использует): `STATE ON`, `STATE OFF` — эквивалент `@A|STATE|ON/OFF`; `TYPE 0xXXXX [rev]` — временный harness смены типа. `VOLUME`/ep2 (Speaker) удалены из продукта.

## События и ответы донгла → агенту

| Строка | Когда | Поля |
|---|---|---|
| `@A\|HELLO\|fw=<ver>\|proto=2\|lamps=<ep>,<ep>,<ep>\|wol=<0\|1>\|mac=<12HEX\|->\|hid=<…>\|wol_enabled=<0\|1>\|hid_enabled=<0\|1>\|ota=1\|net=<0\|1>\|net_ver=<0\|1>\|journal=1>` | ответ на `HELLO`/`GET`, при старте (best effort) | `lamps` — ID «лампочек» (4,5,6); `wol` — capability (1 = WOL поддерживается); `mac` — целевой MAC WOL или `-`; `hid` — выбранная клавиша; `ota` — поддержка OTA (0.3.0+); `net`/`net_ver` — сеть и её версия (0.4.0+; на старте возможен транзитный `net=0` до ~2 с) |
| `@A\|JOURNAL\|seq=<n>\|t=<uptime_ms>\|ev=<TYPE>\|<k>=<v>…` | после `HELLO`+`STATE` (0.7.8+; в 0.7.7 — после `HELLO` с `journal=1`) или `GET` при активной capability, если журнал не пуст (прошивка 0.7.7+) | событие журнала донгла; `t` — миллисекунды с загрузки донгла (`esp_timer`); доп. поля `k=v` в порядке провода; строка ≤136 Б |
| `@A\|JOURNAL\|end=1\|first_seq=<n>\|last_seq=<n>` | конец батча журнала | `first_seq` — `seq` первой записи батча (с 0.7.8; в 0.7.7 поля нет), `last_seq` — последнего; пустой журнал — `end` не отправляется |
| `@A\|STATE\|pc=<0\|1>\|pending=<0\|1>\|sel=<ep>\|lamps=<ep>:<0\|1>,…` | при изменении `pc`/`pending`/`sel`/ламп; после `HELLO`/`GET` | `pc` — основной OnOff (фактический или оптимистичный при `pending=1`); `sel` — выбранная лампа |
| `@A\|EV\|MAIN_OFF\|sel=<ep>` | команда Off/Toggle-в-Off на ep1, когда до неё `pc=1` и `pending=0` | агент выполняет действие, назначенное лампе `sel`; ровно одно событие на команду; при Off, когда уже `pc=0`, не отправляется |
| `@A\|EV\|WAKE\|wol=<0\|1>\|hid=<0\|1>\|hid_mounted=<0\|1>\|reason=<cmd\|test>` | после попытки пробуждения | `wol=1` — WOL отправлен; `hid=1` — HID-импульс; `hid_mounted` — был ли HID смонтирован |
| `@A\|EV\|FACTORY_RESET\|reason=button` | перед сбросом сопряжения кнопкой BOOT (best effort) | агент показывает уведомление/пишет лог |
| `@A\|CONFIG\|ok\|wol=…\|mac=…\|hid=…\|wol_enabled=…\|hid_enabled=…` | после успешного `CONFIG` | полный применённый набор; сохраняется в NVS |
| `@A\|SELECT\|ok\|sel=<ep>` | после успешного `SELECT` | перед ним приходит `STATE` с новым `sel`; ошибки — `ERR\|cmd=SELECT\|reason=…` |
| `@A\|ERR\|cmd=<…>\|reason=<…>` | неизвестная/некорректная команда или ошибка | `bad_mac`, `bad_key`, `bad_arg`, `unknown_cmd`, `not_ready`, `usb_only`, `commissioned`, `internal`, … |

Примеры:

```
@A|HELLO|fw=0.7.8|proto=2|lamps=4,5,6|wol=1|mac=02A1B2C3D4E5|hid=SPACE|wol_enabled=1|hid_enabled=1|ota=1|net=1|net_ver=1|journal=1
@A|STATE|pc=1|pending=0|sel=6|lamps=4:0,5:0,6:1
@A|EV|MAIN_OFF|sel=6
@A|EV|WAKE|wol=1|hid=1|hid_mounted=1|reason=cmd
```

После `HELLO` агент получает `HELLO` и `STATE`, применяет `CONFIG` (MAC/HID), если его данные отличаются от полученных, и начинает heartbeat `STATE|ON` (служба работает = ПК работает). Если ПК засыпает/выключается, служба шлёт `STATE|OFF`; после резюме/старта — снова `STATE|ON`.

## Журнал событий донгла (прошивка 0.7.7+, агент 0.7.14+; `first_seq` — 0.7.8+/0.7.15+)

- Донгл ведёт в RAM **кольцевой** журнал последних событий (**64** записи; при переполнении затираются самые старые, `seq` монотонный с 1). Назначение — разбор того, что донгл делал, пока ПК спал (тогда агент не читал USB CDC). Журнал не переживает перезагрузку донгла.
- Агент 0.7.14+ добавляет в `HELLO` `|journal=1`: `@A|HELLO|agent=0.7.15|journal=1`. Донгл отправляет журнал только такому агенту (capability — из `HELLO` этой сессии; при смене эпохи USB/TCP снимается); старые агенты журнал не получают. `HELLO` донгла содержит `|journal=1` (совместимое поле; старые агенты его игнорируют). **0.7.15:** после выхода из сна/гибернации агент после `STATE|ON` заново шлёт `HELLO` с `journal=1` (`HELLO_TX reason=system_resume`) — донгл переустанавливает capability и отдаёт записи, накопленные во сне; двойной Resume шлёт HELLO дважды (идемпотентно; батч в ожидании ACK не дублируется).
- Донгл → агент (после `HELLO` с `journal=1` или `GET` при активной capability, если журнал не пуст; ASCII ≤192 Б; `t` — **миллисекунды от старта донгла** по `esp_timer_get_time()/1000`). **0.7.8:** донгл сначала ставит в TX-очередь `HELLO+STATE`, и только затем вызывает `journalHandleHello` — порядок `HELLO → STATE → JOURNAL`; в 0.7.7 выдача могла начаться до готовности канала, и первая строка терялась.
  - `@A|JOURNAL|seq=<n>|t=<uptime_ms>|ev=<TYPE>|<k>=<v>…` — событие; дополнительные поля `k=v` в порядке провода; например `@A|JOURNAL|seq=12|t=37267147|ev=WOL|sent=12|failed=0|retry=0|ip=192.168.1.50`. Максимальная длина строки — 136 Б.
  - `@A|JOURNAL|end=1|first_seq=<n>|last_seq=<n>` — конец батча: `first_seq` — `seq` первой записи батча, `last_seq` — последней (с 0.7.8; в 0.7.7 — `end=1|last_seq=<n>`). Пустой журнал — `end` не отправляется.
- Агент → донгл: `@A|JOURNAL|ACK|last_seq=<n>` — подтверждение получения и записи батча в лог. Донгл очищает записи с `seq ≤ last_seq` (события, пришедшие во время выдачи, остаются); ACK принимается только в ожидании ACK, с соединения батча и при `last_seq ≤ batchLast`; чужой/некорректный ACK отклоняется (`JOURNAL_ACK rejected reason=conn_changed|bad_last_seq`). Нет ACK за ~10 с → записи остаются и будут повторены позже (по следующему `HELLO`/`GET`; повторно — только по триггеру, не по внутреннему таймеру). Новые события во время выдачи не теряются. Выдача привязана к соединению: при смене транспорта/реконнекте/снятии capability — `JOURNAL_TX_ABORT … reason=conn_changed|capability_lost|no_transport|send_failed stage=line|end`, `end` не шлётся, записи целы, полный батч переотдаётся на новом соединении с самой ранней записи. **Агент 0.7.15:** батч принимается только если все `seq` от `first_seq` до `last_seq` пришли ровно по одному разу (порядок не важен); неполный батч — `Warn "JOURNAL incomplete first=… last=… got=…"`, без записи `[JOURNAL]` и без ACK (буфер очищен), донгл повторит его по таймауту ACK 10 с. `end` без `first_seq` (0.7.7) — проверка не выполняется (fallback). `end` с битым/отрицательным `first_seq` или `first_seq > last_seq` — не end (без ACK).
- **Типы событий и поля:** `ALICE_CMD` (`cmd=ON|OFF|TOGGLE`), `WAKE_START` (`reason=cmd|pending=1`), `WOL` (`sent`, `failed`, `retry=0|1`, `ip`, `try=N` только у повтора, `err=no_mac|no_ip|socket|send_failed`, `test=1`), `HID` (`sent`, `mounted`, `unavail`, `key=SPACE|ESC|RCLICK`, `test`), `WAKE` (`wol`, `hid`, `mounted`, `reason=cmd|test`), `WAKE_TIMEOUT` (`age_ms`, `pc=0`), `AGENT_STATE` (`on=0|1`, `source=agent|legacy`, `pending_cleared=1`), `MAIN_OFF` (`sel`, `action`), `MAIN_OFF_CANCELLED` (`pending=1`), `WIFI_UP` (`ip`, `changed=1`), `WIFI_DOWN` (`ip`), `USB_MOUNTED`/`USB_UNMOUNTED`, `HEARTBEAT_TIMEOUT` (`age_ms`). События пишутся всегда, в том числе когда агент спит/отсутствует; Wi‑Fi/USB-события — поллинг раз в 1 с.
- **Восстановление времени агентом:** своего RTC у донгла нет. В логах ESP-IDF префикс `I (<n>)` — **миллисекунды** с загрузки (не микросекунды), но при `CONFIG_LOG_TIMESTAMP_SOURCE_RTOS=y`, `FREERTOS_HZ=100` это RTOS-мс с квантованием 10 мс (`base + ticks×10 мс`), а `t` — `esp_timer` мс; шкалы не бит-в-бит одинаковы, расхождение порядка **≤~0,1 с** — для хронологии журнала не критично. Агент считает `bootWall = местное время приёма − I_ms` по свежей лог-строке донгла (`I (31662107) …`), время события = `bootWall + t_ms`, и пишет в `dongle.log` строку `[JOURNAL] <местное время> seq=… ev=… k=v…`; без якоря или при нереалистичном `t` — честно `[JOURNAL] t=<ms>ms …`. Якорь обновляется каждой свежей строкой `I (<ms>)` (включая `HEAP_FREE_NOW` ~раз в 10 с и после ребута донгла). Событие, время которого уходит в будущее > now + 10 мин, сбрасывает устаревший якорь.
- **Агент:** батч копится до `end=1`, события пишутся в `dongle.log` строками `[JOURNAL] …`; ACK уходит **только после успешной записи всего батча** (строгий логгер: ошибка записи/битый кадр/переполнение батча — без ACK); журнал в окне handshake логируется, ACK откладывается до установления канала. В `agent.log` — одна строка на батч `JOURNAL rx count=N last_seq=…`. С 0.7.15 неполный по `first_seq` батч не пишется и не ACK-ится (см. выше); при ошибке записи — без ACK (0.7.14). Дубликаты не фильтруются — строки могут повториться.

## Состояние и переходы (донгл)

Обозначения: `pc` — атрибут OnOff ep1; `pending` — идёт ожидание пробуждения; `lastOn` — время последнего `STATE|ON` от агента; `gSelected` — выбранная «лампа» (ep4–6, NONVOLATILE через `ModeSelect.CurrentMode`).

1. **On / Toggle-из-Off от контроллера** (до команды `pc=0`): `pc := 1` (оптимистично); `pending := 1`; `lastOn := now`; запустить WOL и/или HID и таймер `pending` на **120 с**; отправить `STATE`. Если до команды `pc=1` — ничего не пробуждать.
2. **Off / Toggle-из-On от контроллера:** если `pending=1` — отменить пробуждение (`pending:=0`, таймер стоп), `pc := 0`, **не** отправлять `MAIN_OFF`; иначе (ПК работал) — `pc := 0`, `pending:=0`, отправить `MAIN_OFF sel=<gSelected>`, `STATE`. Если до команды `pc=0` — ничего не отправлять.
3. **`STATE|ON` от агента:** `lastOn := now`; `pending := 0`; если `pc=0` → `pc := 1` и `STATE`; если `pc=1` — heartbeat без изменений. Команда от агента никогда не запускает MAIN_OFF.
4. **`STATE|OFF` от агента:** `lastOn := 0`; `pending := 0`; если `pc=1` → `pc := 0` и `STATE`; MAIN_OFF не отправлять.
5. **Таймер пробуждения (120 с):** `pending := 0`; если `pc=1` и `lastOn` старше 120 с — `pc := 0`, `STATE`, лог `WAKE_TIMEOUT`.
6. **Heartbeat-таймаут (проверка раз в 1 с):** если `pc=1`, `pending=0` и `now - lastOn > 20 с` → `pc := 0`, `STATE`, лог `HEARTBEAT_TIMEOUT` (Яндекс покажет «выключено»).
7. **Boot донгла:** `pc := 0`; `pending := 0`; `lastOn := 0`; выбранный режим восстанавливается (`restoreActionSelectionFromModeSelect`); `STATE`/`HELLO` best effort. Агент при подключении пришлёт `STATE|ON`.
8. **Выбор режима** (On/Toggle-из-Off на ep4–6, ChangeToMode ep3, `SELECT` от агента): при изменении `sel`/ламп — `STATE`; `MAIN_OFF` не отправляется; активную «лампу» выключить нельзя (snap-back, `ACTION_KEEP`).

`pc` обновляется через `attribute::update` ep1 OnOff (с флагом «локальное обновление», чтобы не принять за команду). При optimistic On команда контроллера уже выставила `pc=1`. Команда On, когда `pc=0`, но ПК уже включён и агент ещё не подключился, может отправить HID-пробел — редкий случай; после подключения агента состояние синхронизируется.

## WOL и HID

- Целевой MAC и параметры — в NVS (namespace **`alice_agent`**): `wol_mac` blob[6], `wol_enabled` u8, `hid_key` u8 (0 SPACE / 1 ESC / 2 RCLICK / 3 NONE), `hid_enabled` u8. При пустом MAC WOL пропускается (лог `WAKE_NO_MAC`), HID всё равно пробуется.
- WOL: UDP сокет, `SO_BROADCAST`; magic packet 102 Б (6×0xFF + 16×MAC); порты 9 и 7; адреса `255.255.255.255` и subnet broadcast из `esp_netif_get_ip_info`; 3 отправки с интервалом ~200 мс. Ошибки логируются, Matter не блокируется.
- **Повтор WOL при пробуждении из гибернации (0.7.7+):** пока идёт `pending`, донгл повторяет WOL каждые ~10 с, пока ПК не подтвердит включение (первый пакет — WOL + HID/пробел один раз + `EV|WAKE`; повторы — только WOL: `retry=1`, `try=N`, без HID и `EV|WAKE`; до 120 с — до 11 повторов; при `wol_enabled=0` повторов нет; остановка — `STATE|ON/OFF`, Off, `WAKE_TIMEOUT`, boot, поколение pending). Логи `WOL_RETRY attempt=N sent=… failed=… ip=… err=…`, `WOL_RETRY_SKIP reason=…`.- При одновременном WOL+HID (оба включены) WOL может разбудить ПК, а HID-пробел затем попадёт на экран входа/в поле; для стабильного WOL рекомендуется `HID_ENABLED=0` или `HID_KEY=NONE`. WOL по Microsoft официально S3/S4; из S5/fast startup — зависит от BIOS/NIC.
- HID: только если `tud_mounted()` и `hid_enabled=1`; `SPACE`: HID_KEY_SPACE нажать, ~30–50 мс, отпустить; `ESC`: HID_KEY_ESCAPE; `RCLICK`: правая кнопка мыши; `NONE` — не отправлять. При `reason=cmd` HID отправляется только при `pc` до команды = 0 и `hid_enabled=1`.
- **HID remote wakeup (S3/S4):** при suspended-шине одного `tud_hid_keyboard_report` недостаточно — TinyUSB сам remote wakeup не шлёт. В configuration descriptor включён `REMOTE_WAKEUP` (`TUSB_DESC_CONFIG_ATT_REMOTE_WAKEUP`), включены `CONFIG_TINYUSB_SUSPEND_CALLBACK`/`RESUME_CALLBACK`; при `tud_suspended()` вызывается `tinyusb_remote_wakeup()`, затем press → ~40 мс → release. S3/S4 — при разрешённом пробуждении HID в Windows; S5 обычно не будит (WOL — основной путь).
- Отправка WOL/HID — в отдельной задаче/таймере (не в Matter-callback), с логом `WAKE …` и `EV|WAKE`.
- Протокольные строки пишутся в CDC/USB-TCP атомарно; при отсутствии хоста не блокируют стек. Логи — через `ESP_LOG*` (UART/консоль); в TCP-сокет идут только `@A|`-строки.
- В sdkconfig USB Serial/JTAG как консоль выключен (`CONFIG_ESP_CONSOLE_UART_DEFAULT=y`, `CONFIG_ESP_CONSOLE_SECONDARY_NONE=y`); CDC не гейтится по DTR/RTS (монитор/скрипты открывают порт с `dtr=False, rts=False`); гейт — `tud_mounted()`.

## Сброс сопряжения кнопкой BOOT

- BOOT — GPIO0 (active low), RESET — EN (аппаратный сброс, прошивкой не читается). Задача кнопки опрашивает GPIO0 с антидребезгом; удержание **5 с** → `esp_matter::factory_reset()`, лог `BUTTON_FACTORY_RESET`, событие `@A|EV|FACTORY_RESET|reason=button` (best effort), перезагрузка. После неё устройство не сопряжено и открывает окно сопряжения (15 мин); пользователь удаляет старую запись в Яндексе и добавляет заново по QR.
- Не срабатывает, если BOOT удерживается с момента включения (это ROM download mode). BOOT+RESET при включении — загрузчик, не сброс сопряжения. Короткое нажатие не используется.
- **BOOT 5 с** — аварийный путь; штатный — «Сбросить сопряжение» в агенте (вкладка «Сопряжение»). После сброса старый pairing недействителен; Wi‑Fi-креды стираются (до нового добавления в Яндекс Wi‑Fi не поднимается).

## Windows-агент: поведение

- **Служба** (LocalSystem): при старте подключается к донглу, шлёт `HELLO`; получив `HELLO`/`STATE`, применяет конфиг (MAC/HID, `CONFIG`) и запускает heartbeat `STATE|ON` каждые 5 с. **Соответствие режимов фиксировано:** ep4→`hibernate`, ep5→`sleep`, ep6→`shutdown`; `lamps.*.action` в конфиге игнорируется, `name` не используется. На `EV|MAIN_OFF sel=<ep>`:
  - сразу `STATE|OFF` (при планировании), лог `ACTION scheduled … delay=Ns`; действие выполняется через **`powerDelaySeconds`** (по умолчанию **10 с**, 0–60) — работает и без донгла;
  - `shutdown` — **`shutdown.exe /s /f /t <delay>`** запускается сразу (без второй задержки в агенте); отмена — `shutdown.exe /a` (коды 0/1116 = успех); после истечения `/t` — watchdog 75 с → `POWER_ACTION_NOT_COMPLETED`, `STATE|ON`;
  - `hibernate` — `shutdown.exe /h` (или `SetSuspendState(true,false,false)`), `sleep` — `SetSuspendState(false,false,false)`; таймер задержки и отмена — в агенте; watchdog 35/40 с;
  - **отмена** (`cancelAction` через pipe, трей/UI): снять план, `STATE|ON`, лог `ACTION cancelled`; повторный `MAIN_OFF` во время отсчёта → `busy`/already scheduled;
  - **On во время отсчёта** = отмена: `EV|WAKE|reason=cmd`, `STATE pc=1` после OFF-ack (и при reconnect) снимают план, для shutdown вызывается `shutdown /a`, `STATE|ON` без дубля, лог `ACTION cancelled reason=remote_on`; `TEST WOL` (`reason=test`) не отменяет; эхо собственного heartbeat (`STATE pc=1` без `pending`/`WAKE` в окне ~2 с) не считается On.
- **Watchdog/гонка hibernate/Resume:** pending/watchdog взводятся **до** запуска действия; `OnPowerEvent(Suspend/Resume)`/`OnShutdown` снимают pending и увеличивают generation/id; поздний возврат `shutdown.exe /h` после Resume не перевзводит watchdog и не шлёт лишний `STATE|ON`; после Resume `STATE|ON` и heartbeat идут сразу. Принятый риск: при очень медленной гибернации/выключении возможен транзиентный watchdog (35/40/75 с); `Suspend`/`OnShutdown` затем исправляют состояние.
- **Служба и питание:** `CanShutdown=true`, `CanHandlePowerEvent=true`: `OnPowerEvent(Suspend)` → отмена watchdog/`STATE|OFF`; `OnPowerEvent(Resume)` → `STATE|ON`; `OnShutdown` → `STATE|OFF`. При ручном выключении/сне состояние в Яндексе меняется сразу, без ожидания 20-секундного таймаута. При аварийном отключении питания/зависании — таймаут донгла.
- **Трей/UI:** иконка состояния связи; меню «Статус», «Сопряжение», «Настройки», «Настройки системы», «Обновление», «Отменить: …», «Выход». Окно — вкладки **«Статус»** (связь, ПК, выбранный режим + радио `@A|SELECT`, блок QR/кода, баннер запланированного действия с «Отменить действие»), **«Сопряжение»** (состояние, кнопки, QR), **«Настройки»** (COM, Wi‑Fi-резерв, WOL/HID, задержка, язык, логи/конфиг), **«Настройки системы»** (питание Windows, пробуждение, Wake on Pattern Match, чек-лист BIOS), **«Обновление»** (версии, автообновление из GitHub, «Обновить из файла…», OTA прошивки по USB/Wi‑Fi, «Прошить новую плату»). Подробно — [README](../README.md) и [agent/README.md](../agent/README.md).
- **Безопасность (модель S1):** системные настройки применяет служба LocalSystem по запросу трея; UAC не запрашивается; любой интерактивный пользователь этого ПК (включая RDP) может их изменить; подтверждение в UI — защита от случайного нажатия, не граница безопасности. `otaStart`/`pairOpen`/`resetDevice` по named pipe доступны любому интерактивному пользователю (та же модель).
- **Обновление прошивки (OTA):** по USB CDC (0.3.0+) и по AUTH-TCP/Wi‑Fi (0.7.0+). Источник — фид из репозитория (см. [updates.md](updates.md)), локальный манифест/папка релиза, HTTPS-URL или файл `.bin`. Проверка размера, SHA-256, версии; `BEGIN/READY/DATA/ACK/END/OK`, `ABORT`; при `rollback_pending`/обрыве — повтор; после reboot — ожидание `HELLO fw=<новая> ota=1`. Во время ожидающего power action/при PC off OTA не запускается. **Первый переход на 0.7.x с 0.5.0–0.6.0 — только по USB.**
- **Resume (0.7.15):** при существующем канале после `NotifySystemResume()` агент шлёт `STATE|ON`, затем `HELLO|agent=<ver>|journal=1` (в `agent.log` — `HELLO_TX reason=system_resume`); при ошибке записи/без канала HELLO уходит штатным reconnect-handshake. Донгл отвечает `HELLO+STATE` (обычный snapshot). Двойной Resume шлёт HELLO дважды — идемпотентно.
- **Язык:** русский, если язык системы/UI русский, иначе английский; ручной выбор сохраняется. Установщик — RU/EN.
- **Конфиг** (`config.json`, `version: 3`; поля `wifi: {enabled, host, port, token}` — токен redacted в статусе/логах):
  ```json
  {
    "version": 3,
    "language": "auto",
    "powerDelaySeconds": 10,
    "lamps": {
      "4": { "name": "", "action": "hibernate" },
      "5": { "name": "", "action": "sleep" },
      "6": { "name": "", "action": "shutdown" }
    },
    "wol": { "enabled": true, "mac": "02A1B2C3D4E5" },
    "hid": { "enabled": true, "key": "SPACE" },
    "port": { "mode": "auto", "name": "", "probe": false },
    "wifi": { "enabled": true, "host": "", "port": 3232, "token": "<redacted>" }
  }
  ```
  (MAC в примере — вымышленный; реальный MAC определяется автоматически или задаётся вручную.)
- **WOL MAC автоопределение:** физический адаптер Ethernet (не виртуальный/loopback/Bluetooth) со статусом Up; при отсутствии — первый физический; в UI можно выбрать другой/ввести вручную.
- **Установщик:** self-contained .NET 8 win-x64; Inno Setup; служба `SmartPC` (LocalSystem), трей, автозапуск; тихая установка `/VERYSILENT` также запускает трей (0.7.6+).

## OTA-протокол

Актуально: USB CDC (0.3.0+) и AUTH-TCP/Wi‑Fi (0.7.0+); кадры, лимиты и тайминги одинаковые. В `HELLO` — `|ota=1`. Ошибки OTA — **`@A|OTA|ERR|code=<code>`** (не `ERR|cmd=OTA`). На прошивках 0.5.0–0.6.0 по TCP приходит `@A|ERR|cmd=OTA|reason=usb_only` (OTA по Wi‑Fi там нет).

- Агент → донгл: `@A|OTA|BEGIN|size=<n>|sha256=<64HEX>|version=<x.y.z>` → `@A|OTA|READY|chunk=<120|128>|slot=<ota_0|ota_1>|window=<N>`;
  `@A|OTA|DATA|<seq>|<base64≤chunk Б>` → `@A|OTA|ACK|<seq>` (повтор последнего seq идемпотентен; `ACK N` означает «все seq ≤ N приняты»); в 0.3.0 `chunk=120` без `window` (stop-and-wait); в 0.3.1+ `chunk=128|window=8` — можно отправить до `window` DATA подряд, затем собрать ACK; при переполнении очереди — `ERR busy`; `@A|OTA|END` → `@A|OTA|OK|size=..|sha256=..|slot=..|version=..|reboot=1` (ребут ~0.6–1.1 с; после `OK` донгл не шлёт `@A|`-строки до ребута); `@A|OTA|ABORT` → `ABORTED`; ошибки — `@A|OTA|ERR|code=<…>`: `busy`, `no_slot`, `too_big`, `too_small`, `bad_arg`, `no_mem`, `begin_failed`, `not_started`, `bad_seq`, `bad_b64`, `chunk_too_big`, `size_overflow`, `size_mismatch`, `sha_mismatch`, `image_invalid`, `version_mismatch`, `set_boot_failed`, `flash`, `timeout`, `rollback_pending`, `unavailable`.
- Строки ≤192 Б; таймаут сессии 30 с → `ERR timeout` + abort; `OTA_PROGRESS` каждые 128 КБ — логами; сессия OTA идёт отдельной задачей (RX-задача не блокируется flash); буфер 4096, SHA-256 инкрементально. `timeout` 30 с — fallback; при обрыве TCP/USB-mount — быстрый abort (`OTA_NET_ABORT` ≤~1 с), слот не активируется; повтор — с `BEGIN`/`seq=0`.
- **Rollback/валидация:** `CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE=y`; после OTA-reboot приложение в `PENDING_VERIFY` безусловно валидируется через **15 с** после полного `app_main`; падение до валидации → bootloader откатывает на прежний слот; пока `PENDING_VERIFY` — `BEGIN` → `ERR rollback_pending`. Слоты: `ota_0 0x20000 0x1E0000`, `ota_1 0x200000 0x1E0000`; NVS `0x9000/0x10000`, `phy_init 0x19000`, `otadata 0x1A000/0x2000` не двигаются → pairing/`alice_agent` сохраняются.
- **`CONFIG` и MAC:** `WOL_MAC` принимается как 12HEX (`AABBCCDDEEFF`) или `AA:BB:…`/`AA-BB-…`.
- **LED во время OTA:** цикл 3 цветов (жёлтый → голубой → пурпурный, 450 мс); ошибка/таймаут — 3 красные вспышки; `OK` — зелёная вспышка до ребута; валидация — бело-зелёная вспышка 650 мс.
- **Прошивки 0.7.0 → 0.7.1:** в 0.7.0 первый `BEGIN` в пределах ~0.5 с после обрыва TCP мог быть потерян; в 0.7.1+ обрабатывается сразу (fall-through), запоздалые строки закрытого клиента отбрасываются по эпохе, закрытие во время `BEGIN` ловится до `READY`.
- **Same-version OTA** принимается: `BEGIN version` сверяется с `desc.version` образа; агент даёт «Переустановить текущую версию» (`otaForce`). Более старые версии не предлагаются.
- **После ребута:** Wi‑Fi поднимается сам (креды в NVS не трогаются); агент ждёт реконнект (Wi‑Fi: fast-окно 30 с, общее ожидание 35 с; USB: 90 с), затем `HELLO fw=<новая>` → `OTA done`. Если новая прошивка не запустилась — `HELLO fw=<прежняя>` → `version_mismatch`. `OTA_VALIDATED` ~15 с после старта (в лог; на зарядке CDC нет — подтверждение `HELLO fw=…` + повторный `BEGIN → READY`, не `rollback_pending`). **0.7.3+:** `reconnected`/`OTA done` — только по новому соединению (после реального разрыва/ребута), не по старому.
- **Логи прошивки:** `OTA_NET_BEGIN`, `OTA_NET_OK`, `OTA_NET_ABORT reason=<peer_closed|usb_priority|token_changed|recv_failed|send_failed|stale|client_closed|…>`, `OTA_NET_REJECT`, `OTA_RUNNING slot=<…> state=<…>`, `OTA_PENDING_VERIFY slot=<…> fw=<…>`, `OTA_VALIDATED fw=… slot=…`, `OTA_PROGRESS`.
- **Агент:** подтверждение перед OTA; прогресс 0→100 %, «Отменить» до `END`; отмена после `END` невозможна; при ошибке «Обновить прошивку» ещё раз запускает `BEGIN` с seq 0 (авторетраев нет). **Первый переход 0.5.0/0.6.0 → 0.7.0 — только по USB**; по Wi‑Fi — с установленной 0.7.0+. При подключённом USB обновление идёт по USB; воткнутый посреди Wi‑Fi-OTA USB прерывает сетевую сессию (повторить по USB).

## Wi‑Fi транспорт

Источники: `firmware/alice_idf/main/alice_net.c/.h`, `app_main.cpp`; `agent/src/AlicePC.Core/Connectivity/*`.

- **Транспорт:** донгл — TCP-сервер на порту **3232** (один клиент; те же кадры `@A|` v2, что по USB CDC); UDP discovery на 3232; в TCP-сокет идут только `@A|`-строки. **USB — приоритет:** пока USB смонтирован, новый TCP-accept получает `@A|ERR|cmd=AUTH|reason=usb_priority` и закрывается; активный TCP-клиент закрывается (`NET_CLIENT_CLOSED reason=usb_priority`). Агент воспринимает `usb_priority` как «переключись на USB».
- **Discovery (UDP 3232):** клиент шлёт `@A|DISC|v=1` (11 байт, **без `\n`**; ≤64 Б, broadcast+subnet); донгл отвечает `@A|DISC|v=1|name=SmartPCOn-C70C|ip=192.168.1.50|port=3232|fw=0.7.7|proto=2|net_ver=1|usb=0|auth=1` (при USB — `usb=1`; имя/версия/IP — пример). Принимается только `v=1`; `v=2`/мусор игнорируются. Если discovery не нашёл — ручной IP/порт.
- **AUTH (nonce/HMAC-SHA256, только по TCP):**
  ```
  C→S: @A|AUTH|ver=1|nonce=<32hex>                          (client_nonce = 16 случайных байт)
  S→C: @A|AUTH|ver=1|challenge=<32hex>|server_proof=<64hex> (server_nonce = 16 байт; ≤134 Б)
  C→S: @A|AUTH|proof=<64hex>                                (без ver; ≤78 Б)
  S→C: @A|AUTH|ok|ver=1
  server_proof = HMAC-SHA256(token32, "HomeLab-AUTH-v1|S|" + client_nonce + "|" + server_nonce)
  client_proof = HMAC-SHA256(token32, "HomeLab-AUTH-v1|C|" + client_nonce + "|" + server_nonce)
  ```
  Токен — 32 случайных байта (64 hex), хранится в NVS `alice_agent/wifi_token`. После `AUTH|ok` донгл **не шлёт HELLO проактивно** — агент сам отправляет `@A|HELLO|agent=…`. Повторный `AUTH` после ok → `ERR|cmd=AUTH|reason=bad_arg`. Ошибки: `ERR|cmd=AUTH|reason=<no_token|busy|usb_priority|bad_auth|bad_arg|rate_limited|timeout>` + закрытие соединения; rate-limit 5 попыток/60 с, успешный AUTH сбрасывает счётчик; в логах токен/proof не печатаются.
- **Провижининг токена (только по USB):** `C→S (USB): @A|PROVISION|TOKEN=<64hex>` → `S→C: @A|PROVISION|ok|net=1|net_ver=1|token=1`; `C→S (USB): @A|PROVISION|CLEAR=1` → `…|ok|net=1|net_ver=1|token=0`. По TCP → `ERR|cmd=PROVISION|reason=usb_only`, токен не меняется. Ошибки: `usb_only`, `bad_token` (не 64 hex), `not_ready`. Токен не логируется. `BOOT` 5 с / `RESET` стирают `wifi_token` (и `alice_agent` при FULL); после `RESET|PAIRING` `PROVISION` идемпотентен → `NET_TOKEN unchanged len=64`; после `RESET|FULL` — `NET_TOKEN_SET len=64`.
- **`HELLO`:** `@A|HELLO|fw=0.7.8|proto=2|lamps=4,5,6|wol=1|mac=02A1B2C3D4E5|hid=SPACE|wol_enabled=1|hid_enabled=1|ota=1|net=1|net_ver=1|journal=1`. `net=1|net_ver=1` — только при успешном старте сети **и** привязанных сокетах; на старте возможен транзитный `net=0|net_ver=0` (до ~2 с) — агент перезапрашивает `HELLO`/`GET`; устойчивый `net=0` значит «сеть не поднялась, работай по USB».
- **Команды по TCP после AUTH:** `HELLO/GET/STATE/CONFIG/TEST/SELECT/PAIR/RESET|PAIRING/OTA` — тот же протокол v2; `MAIN_OFF`/выбор/лампы/действия работают; `PROVISION` → `usb_only`; `RESET|FULL` → `usb_only`; `DISC` по TCP игнорируется.
- **Wi‑Fi-only (USB не смонтирован):** `HELLO … hid_enabled=1` (настройка), но HID физически недоступен: `TEST|HID` → `@A|EV|WAKE|wol=0|hid=0|hid_mounted=0|reason=test`; `TEST|WOL` → WOL-пакет; `EV|WAKE` — `hid=0|hid_mounted=0`. WOL — основной путь пробуждения; агент не пытается HID и не ждёт `hid=1`.
- **Безопасность:** управление по LAN только после AUTH; токен — 32 случайных байта; не слать токен/proof куда попало — только на найденный discovery/указанный пользователем IP; discovery открыт (имя/IP/версия/`usb`/`auth`), но не даёт управления; трафик не шифруется (HMAC защищает аутентификацию, не конфиденциальность). Модель доверия — доверенная домашняя LAN; при AP isolation discovery не работает → ручной IP.

## Управление сопряжением

Команды `@A|PAIR` и `@A|RESET` — «включить режим сопряжения и показать QR», «сбросить сопряжение», «сбросить устройство полностью». Формат строк — как весь `@A|` (≤192 Б, поля `|`, команды case-sensitive). Доступны по USB и по аутентифицированному TCP, **кроме `RESET|FULL` — только USB**. Терминология: «сопряжение», «режим сопряжения», «сопрячь» (EN — “pairing”).

### `@A|PAIR` — статус / окно сопряжения

- Запрос: `@A|PAIR` или `@A|PAIR|GET` → `@A|PAIR|state|commissioned=<0|1>|fabrics=<n>|window=<0|1>|remaining=<сек>`
  - `commissioned=1` ⇔ `fabrics>0`; `fabrics=<n>` — число fabric'ов;
  - `window=1` — окно сопряжения открыто; `remaining` — секунд до закрытия (0, если закрыто); для окон через `PAIR|OPEN` и авто-окна (900 с) — точное; для окна, открытого внешним коммишнером с меньшим таймаутом, `remaining` — оценка сверху (≤900), `window` авторитетен.
- `@A|PAIR|OPEN` — **только для несопряжённого донгла (`fabrics=0`)**; в 0.7.2+:
  - `fabrics=0`: → `@A|PAIR|ok|window=1|remaining=<сек>` (≈900; если окно уже открыто — идемпотентно `ok` с фактическим остатком, окно не переоткрывается и не продлевается). Внутри — `OpenBasicCommissioningWindow(900, kAllSupported)` (BLE-реклама `MATTER-1443`/disc 1443/VID 0xFFF1/PID 0x8001). При активном fail-safe → `internal`.
  - **`fabrics>0` (сопряжён):** окно **не открывается**, `OpenBasicCommissioningWindow` не вызывается; ответ — **`@A|ERR|cmd=PAIR|reason=commissioned`**; состояние не меняется; лог `PAIR_OPEN_REJECTED reason=commissioned fabrics=<n> window=<0|1>`; ребута нет. Причина: после сопряжения BLE штатно выключен (`CONFIG_USE_BLE_ONLY_FOR_COMMISSIONING=y` → `deinit_ble_if_commissioned` → `BLEMgr().Shutdown()`), повторное открытие окна с BLE-рекламой невозможно. **Пересопряжение/подключение к другому дому — через `@A|RESET|PAIRING`** (ребут → fabrics=0 → авто-окно 15 мин с BLE-рекламой) или `RESET|FULL`. История: в 0.6.0–0.7.1 `OPEN` на сопряжённом возвращал `ok`, но BLE-рекламы не было, а по USB вызов из USB-задачи приводил к ребуту; исправлено в 0.7.2 (отказ `commissioned` + стек USB RX 8192).
- `@A|PAIR|CLOSE` → `@A|PAIR|ok|window=0|remaining=0` (идемпотентно).
- **0.7.3+ (CHIP-поток):** `OPEN`/`CLOSE` выполняются в CHIP-задаче через `PlatformMgr().ScheduleWork(pairWindowWorkCallback)` + бинарный семафор (`gPairWorkDone`, ожидание ≤1500 мс; `gPairWorkMutex` ≤500 мс / `gPairWorkBusy`); вызывающий USB/TCP-поток **не держит** `ScopedChipStackLock`, callback лок **не берёт**. Ответы/ошибки прежние; типичная задержка ≤~50 мс, худший путь ~2,5 с; при таймауте/сбое work — `@A|ERR|cmd=PAIR|reason=internal`, логи `PAIR_OPEN_FAILED`/`PAIR_CLOSE_FAILED reason=internal err=work_timeout`. **История:** в 0.7.2 `PAIR|CLOSE` на несопряжённом по USB при открытом окне → ребут донгла; в 0.7.3 исправлено (проверено: `CLOSE` → `ok|window=0` без ребута, `OPEN` после `CLOSE` → `ok|window=1|remaining=900` без ребута, BLE-реклама стоп/старт).
- Ошибки: `@A|ERR|cmd=PAIR|reason=<bad_arg|not_ready|internal|commissioned>` (`commissioned` — 0.7.2+; `internal` — также при таймауте/сбое CHIP-work в 0.7.3+).
- `@A|PAIR` без подкоманды = `GET`; лишние поля после подкоманды игнорируются; пустой хвост `@A|PAIR|` = GET.
- Логи: `PAIR_STATE commissioned=… fabrics=… window=… remaining=…`, `PAIR_OPEN ok window=1 remaining=… already=…`, `PAIR_OPEN_REJECTED reason=commissioned fabrics=<n> window=<0|1>`, `PAIR_CLOSE ok window=0`, `PAIR_OPEN_FAILED reason=<…> err=<…>`, `PAIR_CLOSE_FAILED/PAIR_OPEN_FAILED reason=internal err=work_timeout`.
- **Агент (0.7.3+):** при `commissioned=1 && window=0` кнопка «Включить режим сопряжения и показать QR» неактивна, `PAIR|OPEN` не отправляется; в карточке — подсказка «Донгл уже сопряжён. Для повторного сопряжения нажмите „Сбросить сопряжение“ — окно сопряжения откроется автоматически после перезагрузки.»; `reason=commissioned` маппится в ту же подсказку (не ошибка). При `window=1` — «Показать QR» (0.7.5+: только QR + перечитывание состояния, без отправки `PAIR|OPEN`). Агент 0.7.1 и старее на `commissioned` показывают общее сообщение (совместимо, без ребута).

### `@A|RESET|PAIRING` — сбросить сопряжение

- Запрос: `@A|RESET|PAIRING` (USB и AUTH-TCP) → ответ **до ребута** `@A|RESET|ok|kind=pairing|reboot=1`, затем ребут (ok ставится в TX-очередь, ребут — отложенным one-shot `esp_timer` на 500 мс; Matter fabrics/KVS стираются через `esp_matter::factory_reset()`; OTA-слоты не затрагиваются).
- Что стирается: Matter fabrics/KVS (`esp_matter_kvs`, CHIP KVS, Wi‑Fi-креды). **Сохраняются** `alice_agent` (MAC/WOL/HID/настройки/имя) и `wifi_token`. После ребута устройство не сопряжено, автоматически открывается окно сопряжения на 15 мин (BLE adv, disc 1443); Wi‑Fi до нового добавления в «Дом с Алисой» не поднимается. После нового pairing `PROVISION` идемпотентен → `NET_TOKEN unchanged len=64`.
- Ошибки: `@A|ERR|cmd=RESET|reason=<bad_arg|usb_only|not_ready|nvs|internal>`. NVS-ошибка pre-erase (порядок FULL: `wifi_token` → `alice_agent` → `esp_matter_kvs`, token — 3 попытки; для PAIRING стирается только `esp_matter_kvs`, `alice_agent`/`wifi_token` не трогаются) → `RESET_ABORTED`, ребута нет, pairing не тронут. Повторный RESET до ребута → `internal`.
- Логи: `RESET_REQUESTED kind=<pairing|full> src=<usb|tcp>`, `RESET_ABORTED kind=… reason=<not_ready|nvs|internal> [step=token|alice_agent|matter_kvs] err=…`, `RESET_SCHEDULED kind=… reboot_delay_ms=500`, `RESET_REBOOT kind=… delay_ms=…`, `RESET_FACTORY_RESET kind=… err=…`, `RESET_REJECTED kind=full reason=usb_only src=tcp` / `kind=… reason=in_progress`.

### `@A|RESET|FULL` — полный сброс (как из коробки), только USB

- Запрос: `@A|RESET|FULL` — **только USB**; по TCP → `@A|ERR|cmd=RESET|reason=usb_only` (проверяется после валидности kind; команда не выполняется, ничего не стирается).
- Ответ до ребута: `@A|RESET|ok|kind=full|reboot=1`, затем ребут. Стирается Matter (fabrics/KVS) + `alice_agent` + `wifi_token` + настройки → «как из коробки» (прошивка остаётся). После — окно 15 мин автоматически; `wifi_token`/`alice_agent` пусты → агент по USB делает `PROVISION` (ожидается `NET_TOKEN_SET len=64`), затем новое сопряжение по карточке `MT:-24J0S0.038Y617P910` / код `12863436235`.
- Ошибки те же; NVS-ошибка → abort без сброса. Логи: `RESET_REQUESTED kind=full`, `RESET_ABORTED reason=…`.

### Правила для агента

- `@A|PAIR` без подкоманды = GET; подкоманды `GET|OPEN|CLOSE`, неизвестная → `bad_arg`; `RESET`: `PAIRING|FULL`, нет/неизвестно → `bad_arg`; лишние поля игнорируются.
- **Событий `EV|…` для PAIR/RESET нет** — только прямые ответы. После `RESET|ok` агент ожидает разрыв связи и **не ретраит сброс**, а переподключается (USB COM / discovery) и запрашивает `@A|PAIR`; после сброса авто-окно уже открыто (`window=1`) → показывает QR/код/инструкцию.
- На прошивке 0.5.0 команды неизвестны → `@A|ERR|cmd=PAIR|reason=unknown_cmd` / `cmd=RESET|reason=unknown_cmd` → агент показывает «требуется прошивка 0.6.0» и не ломает остальное (OTA/выбор/действия работают).
- QR/параметры не зависят от сбросов и не меняются: `MT:-24J0S0.038Y617P910`, код `12863436235`; BOOT 5 с и BOOT+RESET остаются аварийными/сервисными.

### B1 — быстрый reconnect после сна

- `NET_IDLE_TIMEOUT_MS` 90 000 → **30 000** (сессия без RX закрывается через 30 с, `NET_CLIENT_CLOSED reason=idle_timeout`).
- При новом TCP-подключении старый клиент без RX ≥ **20 000 мс** (AUTH_OK; до AUTH — 2 с) вытесняется (`NET_CLIENT_STALE … action=evict`), новый принимается сразу; «свежий» старый — по-прежнему `@A|ERR|cmd=AUTH|reason=busy`. Инвариант «один клиент» и обязательный AUTH сохранены.
- TCP keepalive: `SO_KEEPALIVE` + `TCP_KEEPIDLE=15` / `TCP_KEEPINTVL=5` / `TCP_KEEPCNT=3`; лог `NET_KEEPALIVE enabled/…`.
- Агент шлёт heartbeat `@A|STATE|ON` каждые 5 с (пока `_pcOn`), watchdog `GET` — при отсутствии RX ≥10 с. После resume агент ~30 с повторяет подключение чаще (каждые 1–2 с вместо 2 с), discovery идёт с паузой 1–2 с вместо 5–8 с; «Wi‑Fi cooldown» не перезаписывает последнюю реальную причину.
- Логи: `NET_CLIENT_STALE … action=evict|close`, `NET_KEEPALIVE …`, `NET_CLIENT_CLOSED reason=…`.

## Диагностика и совместимость

- `serial_monitor.py`/`serial_send.py` работают с USB COM-портом (TinyUSB CDC): монитор показывает и логи, и `@A|`-строки; отправка `@A|HELLO`, `@A|STATE|ON`, legacy `STATE ON`. Монитор/скрипты открывают порт с `dtr=False, rts=False` (без сброса платы).
- После перехода на TinyUSB номер COM-порта может измениться; искать по `VID_303A&PID_82A0` (рабочий донгл) и `VID_303A&PID_1001` (ROM-загрузчик).
- Проверка WOL без сна ПК: `@A|TEST|WOL` + UDP-приёмник на портах 9/7; HID — `@A|TEST|HID` и `powercfg -devicequery wake_armed`.
- Логи агента: `C:\ProgramData\SmartPC\logs\agent.log`, `dongle.log`; `%LOCALAPPDATA%\SmartPC\logs\tray.log` (fallback; при повышенном трее — `C:\ProgramData\SmartPC\logs\tray.log`). Технические детали сопряжения — строки `PAIR detail: …` в `tray.log`.
- **Журнал событий донгла (0.7.15 + прошивка 0.7.8; также 0.7.14 + 0.7.7):** в `dongle.log` — строки `[JOURNAL] <местное время> seq=… ev=… k=v…`; в `agent.log` — `JOURNAL rx count=N last_seq=…`, после сна — `HELLO_TX reason=system_resume`, при неполном батче — `JOURNAL incomplete first=… last=… got=…` (без записи/ACK, донгл повторит). Прошивка 0.7.6 журнал не шлёт — строки появятся только после OTA до 0.7.7+. Кольцо — 64 события в RAM, после перезагрузки донгла пусто; при потерянном ACK строки могут повториться; без якоря `I (<ms>)` — `[JOURNAL] t=<ms>ms …`.
- **Совместимость версий:** тег Wi‑Fi AUTH `HomeLab-AUTH-v1` и имена файлов `smartpc-*` — с 0.5.0; агенты 0.4.x по Wi‑Fi с прошивкой 0.5.0+ не соединяются. Первый переход на 0.7.x с 0.5.0–0.6.0 — только по USB. Прошивки 0.5.0–0.6.0 по Wi‑Fi отвечают на OTA `ERR|cmd=OTA|reason=usb_only`.
- **Публичные тестовые параметры (DIY, не для продакшена):** Vendor ID `0xFFF1`, Product ID `0x8001`, discriminator `1443`, passcode `59371482`, QR `MT:-24J0S0.038Y617P910`, код `12863436235`, AUTH-тег `HomeLab-AUTH-v1`; USB VID/PID `303A:82A0` (донгл) и `303A:1001` (ROM). Виртуальные MAC/IP в примерах этой документации (`02A1B2C3D4E5`, `192.168.1.50`) — вымышленные.
