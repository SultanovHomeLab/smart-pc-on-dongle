# PUBLISH_CHECKLIST — публикация репозитория `SultanovHomeLab/smart-pc-on-dongle`

Служебная памятка сопровождающему. Секретов не содержит; в репозиторий входит. Значения — из фактических релизов и проверок (не выдумывать). Статус на 15:55: релизы 0.7.8/0.7.5, SHA/размеры, фиды, тесты, F2, скриншоты и зеркало SourceCraft заполнены; открыто — тег GitHub `v0.7.8` и GitHub Release (сопровождающий) и успешное самообновление «кнопкой» (0.7.9+).

- **Репозиторий:** `https://github.com/SultanovHomeLab/smart-pc-on-dongle` (организация и имя подтверждены пользователем 31.12.2026 ~11:30).
- **Raw-база:** `https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/` — используется в `updates/*.json` и в `agent/src/AlicePC.Core/Update/GitHubUpdate.cs` (`Owner`/`Repository`/`Branch`; при смене репозитория — одна правка здесь).
- **Версии:** агент **0.7.12** — публикуемый релиз (0.7.11 + S5 WOL, кнопки/крышка, скрытые настройки кнопок, совместимость Win10/11; 0.7.11 — предыдущий, в `releases/` заменён 0.7.12; 0.7.10/0.7.9/0.7.8/0.7.7 — история), прошивка **0.7.5** (в «Об устройстве» Яндекса — **75**).
- **Лицензия:** Apache‑2.0, «Copyright 2026 Home Lab» — подтверждено.
- **Пуш:** из подготовки НЕ выполняется; remote в staging не добавляется. Пуш делает ответственный за публикацию (владелец/сопровождающий).

- **Статус на 02.01.2027 (подготовка 0.7.12):** агент **0.7.12** = 0.7.11 + пробуждение из полного выключения (S5) по WOL, действия кнопок/крышки с учётом устройств, скрытые настройки кнопок, совместимость Win10/11: `SmartPC-Setup-0.7.12.exe` 62 877 202 Б `98CFC25B…`, `SmartPC.exe` 67 567 844 Б `5CA93E5C…`, внутренний README `95DBE26…` 735 868 Б, SUMS `D541199F…`, **775/775×3**. В staging: `agent/` 0.7.12 (санитизировано 103 файла, `dotnet test` **775/775**), `releases/agent-0.7.12/` (Setup/exe/THIRD‑PARTY байт‑в‑байт; публичный README `AD3804CF…` 81 104 Б; SUMS 4/4), `releases/agent-0.7.11/` удалён, `releases/firmware-0.7.5/` не тронут; `screenshots/v0.7.12/` — **8 файлов** (копии из `v0.7.11`: board, flash-board‑01…05, 03b, реальный `update_check_ru.png`); `v0.7.11/`, `v0.7.10/`, `v0.7.9/`, `v0.7.8/` оставлены историей. `updates/*.json` в подготовке не менялись (0.7.11); под 0.7.12 обновит сопровождающий (новый asset URL → `setup_url`, GitHub raw → `setup_fallback_url`, `exe_url`/`full_url`/`app_url` — SourceCraft RAW). **0.7.12 живьём ещё не проверялся** (тест 0.7.11→0.7.12 впереди); живой тест 0.7.10→0.7.11 пройден и живые формулировки сняты (`update_check_ru.png`), **WOL из S5 подтверждён живьём 01.01.2027, 21:19–21:20**. **Push/тег `v0.7.12`/Release — сопровождающий.**

- **Статус на 01.01.2027 16:10:** **GitHub Release v0.7.11 дополнен ассетом `SmartPC-Setup-0.7.11.exe`** (62 855 391 Б `e7060525…`; `gh release upload v0.7.11 …`; `download_count` виден на странице релиза); лишние `release_notes_*.md` ассеты, приложенные при создании релизов, удалены из всех четырёх GitHub Releases (v0.7.8–v0.7.11; заметки — в теле релиза). **Правило на будущее:** заметки — `--notes-file` в тело, а Setup — отдельным ассетом к GitHub Release (для счётчика скачиваний); в `releases/` файлы остаются. Звёзд/форков/наблюдателей — 0; трафик за 31.12.2026: 49 просмотров (15 уникальных), 74 клона (42 уникальных); источник — github.com (17) и web.telegram.org (3). README RU+EN и описание репозиториев — про «разовую покупку платы, без подписок».
- **Статус на 31.12 15:55:** GitHub `main` = `6f9fa04` (этот коммит — `docs/screenshots/SourceCraft` notes; см. `git log`); SourceCraft зеркало `sultanovhomelab/smart-pc-on-dongle` (публичный, `main` = `6f9fa04`); **релиз SourceCraft [`v0.7.8`](https://sourcecraft.dev/sultanovhomelab/smart-pc-on-dongle/releases/v0.7.8) опубликован** (тег `67ec31d`; вложения: `SmartPC-Setup-0.7.8.exe`, `smartpc-0.7.5.bin`, `smartpc-full-0.7.5.bin` + автоархивы; exe/bootloader/PT/manifest/SUMS — в репозитории). **Фиды — на GitHub** (`raw.githubusercontent.com/.../main/updates/*.json`), а ссылки на файлы в них (`setup_url`, `exe_url`, `full_url`, `app_url`) — на **RAW SourceCraft** (`raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/67ec31d…/releases/…`); агент проверяет обновления по фидам GitHub, скачивает — с SourceCraft. Скриншоты `screenshots/v0.7.8/` — 7 файлов (board + flash-board‑01/02/03/03b/04/05). **0.7.8 установлен вручную** (Setup `68BC6334…`, служба/трей 0.7.8, config `22AD42F5…`); **живой тест «кнопкой» 0.7.7→0.7.8 не прошёл из‑за канала:** GitHub raw ~100–140 КБ/с → тайм‑аут 300 с (19 528 384 из 62 830 959 Б); SourceCraft RAW ~170–200 КБ/с → обрыв `network … ResponseEnded` через ~2:37. **Тег GitHub `v0.7.8` и GitHub Release — за сопровождающий;** push из подготовки не выполняется.

- **Статус на 31.12 17:50 (подготовка 0.7.9):** агент **0.7.9** собран 17:45:07 (M1 исправлен): `SmartPC-Setup-0.7.9.exe` 62 851 677 Б `84A535C0…`, `SmartPC.exe` 67 554 173 Б `2298A0FC…`, внутренний README `1F6FFA3C…`, SUMS `A6254478…`, **751/751×3**. В staging: `agent/` 0.7.9 (санитизировано 100 файлов, `dotnet test` staging **751/751**), `releases/agent-0.7.9/` (Setup/exe/THIRD‑PARTY байт‑в‑байт; публичный README `F95CBFE6…` 61 787 Б; SUMS 4/4), `releases/agent-0.7.8/` удалён, `releases/firmware-0.7.5/` не тронут. `screenshots/v0.7.9/`: board + flash-board‑02/03/03b/04/05 (копии из `v0.7.8`; `v0.7.8/` оставлен историческим), **`flash-board-01.png` (0.7.9, одна кнопка) добавляет сопровождающий после установки 0.7.9** — README уже ссылается на него (пока единственная «битая» ссылка). `updates/*.json` НЕ менялись (обновит сопровождающий: `setup_url` — ассет SourceCraft `/api/attachments/<id>`, `setup_fallback_url` — GitHub raw, `exe_url`/`full_url`/`app_url` — SourceCraft RAW). **P.S. Push/тег/Release GitHub/SourceCraft — сопровождающий.**

- **Статус на 31.12 18:20 (подготовка 0.7.10):** агент **0.7.10** — технический выпуск (0.7.9 без изменений кода + бамп версии, для живого теста самообновления 0.7.9→0.7.10): `SmartPC-Setup-0.7.10.exe` 62 851 861 Б `3FF23D79…`, `SmartPC.exe` 67 554 179 Б `AF66A883…`, внутренний README `BB8B5FC0…` 676 016 Б, SUMS `60B72C79…`, **751/751×3**. В staging: `agent/` 0.7.10 (санитизировано 101 файл, `dotnet test` **751/751**), `releases/agent-0.7.10/` (Setup/exe/THIRD‑PARTY байт‑в‑байт; публичный README `B7A36DD9…` 62 842 Б; SUMS 4/4), `releases/agent-0.7.9/` удалён, `releases/firmware-0.7.5/` не тронут; `screenshots/v0.7.10/` — 6 файлов (копии из `v0.7.9`), `flash-board-01.png` (0.7.9/0.7.10, одна кнопка) добавляет сопровождающий; `v0.7.9/` и `v0.7.8/` оставлены историей. `updates/*.json` НЕ менялись (в staging 0.7.9 с ассетом SourceCraft `158805458948243977`); под 0.7.10 обновит сопровождающий (новый asset URL → `setup_url`, GitHub raw → `setup_fallback_url`, `exe_url`/`full_url`/`app_url` — SourceCraft RAW). **Push/тег `v0.7.10`/Release — сопровождающий.**

- **Статус на 31.12 20:30 (подготовка 0.7.11):** агент **0.7.11** = 0.7.10 + ясные формулировки проверки обновлений (только тексты; 17 значений L10n RU/EN + один аргумент вызова): `SmartPC-Setup-0.7.11.exe` 62 855 391 Б `E7060525…`, `SmartPC.exe` 67 554 353 Б `EDFA1E54…`, внутренний README `E079C154…` 693 253 Б, SUMS `8339BE73…`, **753/753×3**. В staging: `agent/` 0.7.11 (санитизировано 101 файл, `dotnet test` **753/753**), `releases/agent-0.7.11/` (Setup/exe/THIRD‑PARTY байт‑в‑байт; публичный README `5703C95A…` 68 945 Б; SUMS 4/4), `releases/agent-0.7.10/` удалён, `releases/firmware-0.7.5/` не тронут; `screenshots/v0.7.11/` — **7 файлов** (копии из `v0.7.10`, включая реальный `flash-board-01.png`), `v0.7.10/`, `v0.7.9/`, `v0.7.8/` оставлены историей. `updates/agent.json` обновлён сопровождающим — коммит `a1b6d86`: 0.7.11, `setup_url` = `https://sourcecraft.dev/api/attachments/158819791891643273`, `setup_fallback_url` = GitHub raw `releases/agent-0.7.11/SmartPC-Setup-0.7.11.exe`, `setup_size 62855391`, `setup_sha256 e7060525…`, `exe_url` = SourceCraft RAW на `ccec535`, `exe_size 67554353`, `exe_sha256 edfa1e54…`; `updates/firmware.json` — 0.7.5/75. **Живой тест 0.7.9→0.7.10 пройден (31.12.2026, 20:16–20:18)** и **живой тест 0.7.10→0.7.11 пройден (31.12.2026, 20:33:43–20:35:55)** — зафиксировано в README/CHANGELOG/docs; новые формулировки сняты живьём — `update_check_ru.png` (реальный 0.7.11, 31.12.2026 20:51). **Push/тег `v0.7.11`/Release — сопровождающий.**

## 1. Состав репозитория

| Путь | Содержимое | Статус |
|---|---|---|
| `README.md` | RU+EN: что это, что нового, покупка, прошивка платы, установка, настройка ПК, сопряжение (QR `MT:-24J0S0.038Y617P910`/код `12863436235`, вкладка «Сопряжение»), режимы/вкладки, обновления из GitHub (без «Источник»/«Обзор…»/поля-журнала), LED, ограничения/безопасность, FAQ, разработка, лицензии | готово; перепроверить по 0.7.8/0.7.5 |
| `CHANGELOG.md` | Агент 0.5.0→0.7.8, прошивка 0.5.0→0.7.5, архивные SHA (кратко), известные ограничения, roadmap | готово; вписать фактические SHA/даты 0.7.8 и 0.7.5 |
| `LICENSE` | Apache‑2.0, Copyright 2026 Home Lab | готово |
| `THIRD-PARTY-NOTICES.md` | Matter/CHIP, ESP‑IDF, TinyUSB, mbedTLS, lwIP, nanopb; .NET, Inno Setup, xUnit; Python‑скрипты; esptool GPL‑2.0 — внешний | готово |
| `.gitignore` | output/, build/, tools/, bin/obj, managed_components, sdkconfig.old, логи, служебный каталог подготовки, config.json | готово |
| `docs/` | `README.md` (индекс), `protocol.md`, `architecture.md`, `yandex-integration.md`, `updates.md`, `known-issues.md`, `adr/ADR-0001..0004` | готово |
| `agent/` | исходники 0.7.12: `src/` (без bin/obj; `Assets/Firmware/smartpc-full-0.7.5.bin` + manifest + QR), `tests/` (без bin/obj), `installer/AlicePC.iss`, `tools/IconGen` + `screenshot.ps1`, `README.md` (публичный), `VERSION`, `build.ps1`, `setup_tools.ps1`, `Directory.Build.props`, `AlicePC.sln`, `.gitignore` | **готово: 0.7.12 перекопированы, санитизированы (103 файла)** |
| `firmware/alice_idf/` | `main/*` (0.7.5), `CMakeLists.txt`, `partitions.csv`, `sdkconfig.defaults`, `sdkconfig` (без секретов), `dependencies.lock`, `main/idf_component.yml`, `README.md` | **готово: 0.7.5 (вкл. `main/wifi_stack_patch.c`, `--wrap` в `main/CMakeLists.txt`), санитизировано** |
| `scripts/` | `env_idf.ps1`, `build_idf.ps1`, `build_firmware_full.py`, `generate_matter_qr.py`, `matter_qr_payload.py`, `make_pairing_label.py`, `ota_release_selftest.py`, `serial_monitor.py`, `serial_send.py`, `wol_listen.py`, `mdns_probe.py`; QR по умолчанию — `pairing-qr.png`/`pairing-label.png` в корне | готово (синтаксис проверен) |
| `releases/agent-0.7.12/` | `SmartPC-Setup-0.7.12.exe`, `SmartPC.exe`, `README.md`, `SHA256SUMS.txt`, `THIRD-PARTY-NOTICES.txt` | **готово (5 файлов; SUMS 4/4; README = публичный с `../`→`../../`); `releases/agent-0.7.11/` удалён** |
| `releases/firmware-0.7.5/` | `smartpc-0.7.5.bin`, `smartpc-full-0.7.5.bin`, `smartpc-0.7.5_bootloader.bin`, `smartpc-0.7.5_partition_table.bin`, `smartpc-manifest.json`, `SHA256SUMS` | **готово (6 файлов; SUMS 5/5)** |
| `updates/agent.json`, `updates/firmware.json` | фиды | **в staging — 0.7.11 (`a1b6d86`: `setup_url` = ассет SourceCraft `158819791891643273`, `setup_fallback_url` = GitHub raw `releases/agent-0.7.11/…`, `exe_url` — SourceCraft RAW на `ccec535`; `firmware.json` — 0.7.5/75); под 0.7.12 фид обновит сопровождающий после загрузки `SmartPC-Setup-0.7.12.exe` в SourceCraft Release (новый asset URL → `setup_url`, `setup_fallback_url` — GitHub raw `releases/agent-0.7.12/…`, `setup_size 62877202`, `setup_sha256 98cfc25b…`, `exe_size 67567844`, `exe_sha256 5ca93e5c…`, `exe_url`/`full_url`/`app_url` — SourceCraft RAW); в подготовке staging 0.7.12 `updates/*.json` не тронуты** |
| `pairing-label.png`, `pairing-qr.png` | карточка и QR; payload/код публичные | готово (декодируются в `MT:-24J0S0.038Y617P910`) |
| `screenshots/v0.7.12/` | `board-esp32-s3-super-mini.png`, `flash-board-01.png` (реальный UI 0.7.10: вкладка «Обновление», одна кнопка; 1042×912, 56 038 Б), `flash-board-02.png`, `flash-board-03.png`, `flash-board-03b.png`, `flash-board-04.png`, `flash-board-05.png`, `update_check_ru.png` (реальный диалог 0.7.11, 31.12.2026 20:51; 396×165, 6 453 Б) (копии из `v0.7.11`; встроены в README) | **готово (8 из 8 файлов); `v0.7.11/`, `v0.7.10/`, `v0.7.9/`, `v0.7.8/` оставлены историей** |
| `.github/ISSUE_TEMPLATE/` | `compatibility_report.md` (RU/EN: экосистема, версия, платформа, прошивка, результат, описание, логи), `config.yml` (Issues открыты, ссылка на README) | готово |

Служебные файлы подготовки (локальный санитайзер, генератор/проверка фидов, отчёты, планы) в репозиторий **не входят**: каталог подготовки указан в `.gitignore`; в коммите его быть не должно.

### Исключено и почему

- `output/` — логи, отчёты, ревью, демо, старые релизы (0.5.0–0.7.6), релизные каталоги локальной сборки; в репозитории только актуальные `releases/` (0.7.8 + 0.7.5). История старых версий — в `CHANGELOG.md`. (`output/` как **каталог сборки** остаётся в `build.ps1`/`.iss`/README/docs и gitignored.)
- `tools/`, `build/`, `agent/**/bin`, `obj`, `artifacts/`, `screenshots/` внутри agent, `managed_components/`, `firmware/alice_idf/build/`, `sdkconfig.old`, `*.log`, `*.elf/map`, временные `*.bin` — сборка/мусор; `managed_components` восстанавливается по `dependencies.lock`.
- Память проекта (внутренние планы, handoff, отчёты, ревью), правила для агентов, служебные каталоги IDE/DSH — внутреннее; публичные версии — `docs/*` и `docs/adr/*`.
- `C:\ProgramData\SmartPC\config.json`, `logs/`, `tray.log`, `*.log`, дампы, `wifi_token`, реальные MAC/IP/SSID/serial, личные пути и имена — **никогда**.
- Исходный `agent/README.md` (500+ КБ, с внутренними логами/датами/окнами/адресами) — заменён публичным (RU+EN, 0.7.8); `releases/agent-0.7.8/README.md` = тот же публичный README (см. §3: SHA256SUMS пересчитывается).
- Промежуточные релизы (0.5.0–0.6.0, 0.7.0–0.7.6) в `releases/` не выкладываются; SHA — в CHANGELOG (архивная таблица).

## 2. Санитизация — кратко

Паттерны (значения замаскированы; полный перечень — во внутреннем отчёте подготовки, который не публикуется): реальный MAC донгла `04D4…`, MAC NIC ПК `1C:29:…`, MAC из логов `F4:B2:…`, полный iSerial `REMOTEPC-…`, IP `192.168.0.***`, SSID `WiFi**`, личный логин и e‑mail, путь пользователя `C:\Users\…`, каталог проекта `C:\Coding\…`, внутренние ссылки на память проекта и отчёты, номера внутренних задач, имена ролей/участников, старые имена каталогов локальной сборки, старое имя организации. **По текущей копии:** все перечисленные — 0 совпадений (кроме разрешённых исключений ниже). После замены на финальные 0.7.8/0.7.5 санитайзер и аудит **повторить**.

Разрешено/публично (оставлено осознанно):
- тестовые Setup‑параметры: VID `0xFFF1`, PID `0x8001`, disc `1443`, passcode `59371482`, QR `MT:-24J0S0.038Y617P910`, код `12863436235`, AUTH‑тег `HomeLab-AUTH-v1` (пометка «тестовые/DIY» в README/docs);
- примеры MAC/IP в документации: `02A1B2C3D4E5`/`02-A1-B2-C3-D4-E5`, `192.168.1.50` (вымышленные);
- префикс USB iSerial `REMOTEPC-` (формат `REMOTEPC-<MAC платы>` — часть прошивки; полный серийник реальной платы отсутствует);
- публичные SHA‑256 релизов/примеров, SHA в `dependencies.lock`, тестовые векторы (`00112233…`, `ffeeddcc…`);
- `output/` как каталог сборки в `build.ps1`/`.iss`/README/docs (gitignored; `output/agent_release_<ver>`, `output/release/<ver>`) — не внутренние отчёты;
- даты релизов в `CHANGELOG.md`; `example.invalid` в одном тест‑фикстуре (`ImageTests.cs`);
- служебный каталог подготовки — в `.gitignore` (в репозитории его нет).

## 3. Релизы и SHA

| Артефакт | Размер | SHA‑256 |
|---|---|---|
| `releases/agent-0.7.12/SmartPC-Setup-0.7.12.exe` | 62 877 202 | `98cfc25bd6537ba2e4537a3298db352705065238b907de7c56563a1e7cce61b4` |
| `releases/agent-0.7.12/SmartPC.exe` | 67 567 844 | `5ca93e5cd327da1ee8ee1b426f6734b52e715d35ab1627b70096d0247205c06a` |
| `releases/firmware-0.7.5/smartpc-0.7.5.bin` | 1 547 360 | `d2826576c5312f9d3110299e970f04cb9a96624ebb57377c48df7d720a1aec52` |
| `releases/firmware-0.7.5/smartpc-full-0.7.5.bin` | 1 678 432 | `a48ca16f2cde259344115766547067ee062c0a6ff54cba9c7b618108020076d6` |
| `releases/firmware-0.7.5/smartpc-0.7.5_bootloader.bin` | 20 912 | `38a0833aff8327029349bb2f1841593b6ad058464f5c132eb1beffb5d7fbd556` |
| `releases/firmware-0.7.5/smartpc-0.7.5_partition_table.bin` | 3 072 | `4e68a9bf99dad74ebf4393312d79e328ae02d61a5a91786108228f1f5e3390cd` |
| `releases/firmware-0.7.5/smartpc-manifest.json` | 1 933 | `dff3f6796b77451c3679d71146172f2e141dcf57d7e349cde819b5a4d657b0c1` |
| `releases/agent-0.7.12/README.md` | 81 104 | `ad3804cfb600fc2779ab4b4b4b0eab2311ca1280da3e9a3a9f2a105e310abc69` (публичный `agent/README.md` staging `7d08ae5c…`, 81 062 Б; в копии релиза 14 относительных ссылок `../` → `../../`) |
| `releases/agent-0.7.12/THIRD-PARTY-NOTICES.txt` | 1 564 | `3bef7daecade90b2352b24f3ee111e1928b1c56c4eea27b58b4979c34f186978` |

Порядок при готовности релизов:
1. Скопировать из локального релиза прошивки 0.7.5 → `releases/firmware-0.7.5/` (6 файлов без изменений; `SHA256SUMS` — 5 строк).
2. Скопировать из локального релиза агента 0.7.12: `SmartPC-Setup-0.7.12.exe`, `SmartPC.exe`, `THIRD-PARTY-NOTICES.txt` без изменений; `README.md` заменить публичным `agent/README.md` (0.7.12; внутренний README 736 КБ не публиковать); **пересчитать `SHA256SUMS.txt`** (4 строки: README.md, Setup, exe, THIRD-PARTY-NOTICES.txt); в копии релиза относительные ссылки `../` заменить на `../../` (14 шт.) и отметить замену README.
3. Проверить: `SHA256SUMS.txt` (4/4), `SHA256SUMS` (5/5), совпадение с исходными релизными каталогами.
4. Скопировать финальные исходники: `agent/` (0.7.12, без bin/obj/artifacts/screenshots; **включая** `src/AlicePC.Core/Assets/Firmware/smartpc-full-0.7.5.bin` + `smartpc-manifest.json` + `pairing-qr.png`, `tools/IconGen`), `firmware/alice_idf/` (0.7.5: `main/*`, `CMakeLists.txt`, `partitions.csv`, `sdkconfig.defaults`, `sdkconfig`, `dependencies.lock`, `main/idf_component.yml`). **Проверить соответствие релизам:** `agent/VERSION`=0.7.12, `EmbeddedFirmware`/`Assets/Firmware` = 0.7.5, `firmware/CMakeLists.txt` = 0.7.5/75, `app_main.cpp` = 0.7.5.
5. Прогнать локальный санитайзер по финальной копии и полный аудит; проверить, что публичные `agent/README.md` и `firmware/alice_idf/README.md` не перезаписаны копированием.
6. Обновить `updates/agent.json` и `updates/firmware.json` по схеме из `docs/updates.md` (0.7.12: `setup_url` — **ассет релиза SourceCraft** `https://sourcecraft.dev/api/attachments/<id>`; `setup_fallback_url` — GitHub raw `.../releases/agent-0.7.12/SmartPC-Setup-0.7.12.exe` (абсолютный https ≤500, без пробелов; при некорректном поле фид отвергается); `exe_url` — SourceCraft RAW; `setup_size` 62 877 202, `setup_sha256` `98CFC25B…`, `exe_size` 67 567 844, `exe_sha256` `5CA93E5C…`; `firmware.json` = манифест 0.7.5 с `full_url`/`app_url` на SourceCraft RAW (хеш коммита); **выполняет сопровождающий после загрузки Setup в SourceCraft Release**; проверить GET: ассет отдаёт 302 → `storage.yandexcloud.net`, Range 206; `HEAD` у ассета 404).
7. Обновлять `CHANGELOG.md`/`README.md`/`PUBLISH_CHECKLIST.md` фактическими SHA/размерами/датами. **F2 заполнен (факты 14:3x):** причина — переполнение стека задачи `wifi` (6656 Б) при логировании через лог‑хук ESP_LOG→USB CDC и гонка общего буфера; фикс — стек `wifi` 9728 Б, потокобезопасный лог‑хук, CHIP 12288 Б; проверено — 8 первых добавлений подряд (6 на `logfix2` + 2 на финальной 0.7.5) без паник/перезагрузок. `TBD`/`TODO(F2)` из README/CHANGELOG/known-issues убраны. **15:55:** добавлены фактические скриншоты (включая `flash-board-03b.png`), зеркало SourceCraft, оговорка о медленном канале; `TBD` в публичных `.md` не осталось. **0.7.9:** 0.7.8–0.7.9 заменены; F2 и ограничение 0.7.8 (один поток/300 с) — в истории; `releases/agent-0.7.8/` удалён; 0.7.9 — headless (751×3), живьём не проверялся.
8. Проверить сборку/тесты staging‑агента, если позволяет окружение: `tools\dotnet8\dotnet.exe test publish_staging\agent\tests\AlicePC.Tests\AlicePC.Tests.csproj -c Release` (ссылки на `tools\` корня) либо `dotnet test` из PATH; результат записать в этот файл (блок «Проверки» ниже).
9. Проверить ссылки README/docs (все относительные ссылки существуют), декодирование QR (`zxingcpp`/сканер), `matter_qr_payload.py` → `MT:-24J0S0.038Y617P910`.
10. Убедиться, что служебный каталог подготовки не попадёт в коммит (`.gitignore`); удалить временные файлы.

### Проверки (заполнить фактами)

- `SHA256SUMS.txt` агента 0.7.12: **4/4 OK** (README.md `ad3804cf…`, Setup `98cfc25b…`, exe `5ca93e5c…`, THIRD‑PARTY `3bef7dae…`; Setup/exe/THIRD‑PARTY побайтно совпадают с локальным релизным каталогом агента 0.7.12; локальный release README `95DBE26…` 735 868 Б — внутренний, не публикуется); `SHA256SUMS` прошивки: **5/5 OK** (файлы побайтно совпадают с локальным релизом 0.7.5).
- `updates/*.json` в подготовке staging 0.7.12 **не менялись** (в staging — 0.7.11, `a1b6d86`: ассет SourceCraft `158819791891643273`, `setup_fallback_url` — GitHub raw `releases/agent-0.7.11/…`); под 0.7.12 обновит сопровождающий после загрузки `SmartPC-Setup-0.7.12.exe` в SourceCraft Release (новый asset URL → `setup_url`, `setup_fallback_url` — GitHub raw `releases/agent-0.7.12/SmartPC-Setup-0.7.12.exe`, `setup_size 62877202`, `setup_sha256 98cfc25b…`, `exe_url`/`full_url`/`app_url` — SourceCraft RAW на коммит с фидами, `exe_size 67567844`, `exe_sha256 5ca93e5c…`; проверить GET 302 → `storage.yandexcloud.net`, Range 206).
- `dotnet test` staging‑агента 0.7.12: **775/775 пройдено, 0 падений** (`tools\dotnet8\dotnet.exe test agent\tests\AlicePC.Tests\AlicePC.Tests.csproj -c Release`, ~31 с; headless; лог `output\staging_dotnet_test_012.log`). Санитайзер 0.7.12: 103 файла; реальных MAC/внутренних маркеров — 0; `GitHubUpdate.cs` (комментарий с внутренним маркером) нейтрализован.
- QR: `pairing-qr.png`/`pairing-label.png` декодируются в `MT:-24J0S0.038Y617P910`: проверено ранее (файлы не менялись).
- Относительные ссылки README/docs: **все резолвятся, битых нет** (`screenshots/v0.7.12/` — 8 из 8 файлов, включая реальный `flash-board-01.png` и `update_check_ru.png`; `v0.7.11/`, `v0.7.10/`, `v0.7.9/`, `v0.7.8/` оставлены историей). Ссылки внутри `releases/agent-0.7.12/README.md` проверены — 0 битых.

## 4. Git: коммит и тег

> **Статус:** 14:50 — root‑commit `2702b0d` (210 файлов). 14:54 — push `2702b0d` + `67ec31d` (GitHub и SourceCraft). 15:55–16:00 — скриншоты v0.7.8, SourceCraft/фиды, `d2b588a`, тег `v0.7.8` и GitHub Release v0.7.8. 17:50 — подготовка 0.7.9 (`08599ee`), затем публикация 0.7.9 (`810e9a9`: SourceCraft asset primary + GitHub fallback). **18:20 (0.7.10):** в staging — исходники 0.7.10 (санитизировано 101 файл), `releases/agent-0.7.10/` (Setup/exe/THIRD‑PARTY байт‑в‑байт; README `b7a36dd9…` 62 842 Б; SUMS 4/4; 0.7.9 удалён), `screenshots/v0.7.10/` (6/7; `flash-board-01.png` — сопровождающий), публичные README/CHANGELOG/docs/PUBLISH_CHECKLIST под 0.7.10; `dotnet test` staging 751/751; `updates/*.json` не тронуты (0.7.9 с ассетом); **локальный коммит в ветке `main`, без push и без тега**. **20:30 (0.7.11):** в staging — исходники 0.7.11 (санитизировано 101 файл), `releases/agent-0.7.11/` (Setup/exe/THIRD‑PARTY байт‑в‑байт; README `5703c95a…` 68 945 Б; SUMS 4/4; 0.7.10 удалён), `screenshots/v0.7.11/` (7/7, включая реальный `flash-board-01.png`), публичные README/CHANGELOG/docs/PUBLISH_CHECKLIST/screenshots-README под 0.7.11 (живой тест 0.7.9→0.7.10 — факты; живой тест 0.7.11 — см. 20:36); `dotnet test` staging 753/753; `updates/*.json` не тронуты (0.7.10); **локальный коммит в ветке `main`, без push и без тега**. **20:36 (живой тест 0.7.10→0.7.11):** пройден (20:33:43–20:35:55; SourceCraft asset `158819791891643273`, `parts=4 multi=1`, 97,8 с, докачка после зависания сегмента p2; установка; `config.json` сохранён; exe `edfa1e54…`; `serviceVersion 0.7.11`; fw 0.7.5; авточек без ошибок); новые формулировки позже сняты живьём — `update_check_ru.png` (реальный 0.7.11, 31.12.2026 20:51); docs post-test — коммит «Document live test 0.7.10→0.7.11» (см. `git log`). Push/тег `v0.7.11`/Release — сопровождающий. **02.01.2027 (0.7.12):** в staging — исходники 0.7.12 (санитизировано 103 файла; `dotnet test` staging **775/775**), `releases/agent-0.7.12/` (Setup/exe/THIRD‑PARTY байт‑в‑байт; README `ad3804cf…` 81 104 Б; SUMS 4/4; 0.7.11 удалён), `screenshots/v0.7.12/` (**8/8**, включая реальный `flash-board-01.png` и `update_check_ru.png`), публичные README/CHANGELOG/docs/PUBLISH_CHECKLIST/screenshots-README/agent README под 0.7.12 (живой тест 0.7.10→0.7.11 и живые формулировки `update_check_ru.png`; живое подтверждение S5 WOL 01.01.2027 21:19–21:20; 0.7.12 живьём ещё не проверялся); `updates/*.json` не тронуты (0.7.11); **локальный коммит в ветке `main`, без push и без тега**. Push/тег `v0.7.12`/Release — сопровождающий.

Локальные `user.name`/`user.email` для этого репозитория задаются из личных данных владельца (в файлы репозитория они не записываются; значения — у ответственного). Пример:

```powershell
cd publish_staging
git init -b main
git config user.name "<git user.name владельца>"
git config user.email "<git user.email владельца>"
git add -A
git status --short
git commit -m "Home Lab Smart PC 0.7.8 with firmware 0.7.5"
git tag -a v0.7.8 -m "Home Lab Smart PC 0.7.8 + firmware 0.7.5 (Yandex version 75)"
git log --oneline --decorate
git tag -n
git status            # должно быть clean
git remote -v         # пусто: remote не добавляем
```

Проверить: `git ls-files` — нет служебного каталога подготовки, `output/`, `bin/`, `obj/`, `*.log`, `config.json`, `*.exe` вне `releases/`; размер: `git count-objects -vH`; ~130+ МБ бинарников (Setup ~63 МБ + exe ~67 МБ + firmware ~3.2 МБ). При 0.7.8 — тег `v0.7.8`, коммит «Home Lab Smart PC 0.7.8 with firmware 0.7.5».

**Пуш (делает ответственный за публикацию, НЕ эта подготовка):**

```powershell
# репозиторий/org уже созданы: https://github.com/SultanovHomeLab/smart-pc-on-dongle
git remote add origin https://github.com/SultanovHomeLab/smart-pc-on-dongle.git
git push -u origin main --tags
```

- GitHub → Releases (делает **сопровождающий**): создать **`v0.7.8`** и приложить assets: `SmartPC-Setup-0.7.8.exe`, `SmartPC.exe`, `README.md`, `SHA256SUMS.txt`, `THIRD-PARTY-NOTICES.txt`, `smartpc-0.7.5.bin`, `smartpc-full-0.7.5.bin`, `smartpc-0.7.5_bootloader.bin`, `smartpc-0.7.5_partition_table.bin`, `smartpc-manifest.json`, `SHA256SUMS`, `updates/agent.json`, `updates/firmware.json` (или ссылку на raw). Отдельный релиз `v0.7.5` для прошивки не обязателен. **SourceCraft Release `v0.7.8` уже опубликован** (тег `67ec31d`): вложения — `SmartPC-Setup-0.7.8.exe`, `smartpc-0.7.5.bin`, `smartpc-full-0.7.5.bin` + автоархивы исходников.
- **GitHub Pages не нужен.** Зеркало — SourceCraft; других сторонних площадок не трогать.
- После push: проверить GET фидов на GitHub и файлов на SourceCraft RAW (нужен хеш коммита; HEAD не поддерживается), «Проверить обновления» в установленном 0.7.8, живой тест «Обновить прошивку» (USB/Wi‑Fi). **Живой тест «Обновить агент» 0.7.7→0.7.8 кнопкой не прошёл из‑за канала** (GitHub raw — тайм‑аут 300 с; SourceCraft RAW — обрыв `ResponseEnded`); 0.7.8 установлен вручную; для проверки самообновления нужен следующий релиз (0.7.9+), где планируются многопоточная загрузка/докачка/прогресс. `git ls-remote`/`git tag` на GitHub.

## 5. Что проверить перед push (сводно)

- [ ] `git status` clean; в коммите только публичные файлы; служебного каталога подготовки нет.
- [ ] `releases/` — только `agent-0.7.8` (+ `firmware-0.7.5`); старых 0.5.x–0.7.6 нет.
- [x] SHA 4/4 (агент) и 5/5 (прошивка) совпадают с исходными релизами; фиды — валидный JSON: лежат на GitHub (`raw.githubusercontent.com/.../main/updates/*.json`), а абсолютные HTTPS‑URL файлов внутри них ведут на SourceCraft RAW (`raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/67ec31d…/releases/…`); `updates/firmware.json` = manifest + абсолютные URL.
- [ ] `agent/VERSION`=0.7.8; `EmbeddedFirmware` = 0.7.5; `firmware/CMakeLists.txt` = 0.7.5/75; CHANGELOG/README — те же версии; «Яндекс 75».
- [ ] Санитизация: нет реальных MAC/IP/SSID/serial/токенов/личных путей/внутренних отчётов/памяти проекта/номеров задач/правил для агентов/старых релизных каталогов/прежнего имени org/личного логина и e‑mail; `config.json` и логов нет; служебный каталог не в коммите.
- [ ] QR/код/passcode/VID/PID/AUTH‑тег — как в README; QR декодируется; `pairing-label.png`/`pairing-qr.png` актуальны.
- [x] `README.md`/docs: нет упоминаний несуществующих UI‑элементов (строка «Источник», «Обзор…», поле‑лог — отсутствуют в 0.7.8); ссылки рабочие; **в `screenshots/v0.7.8/` есть `board-esp32-s3-super-mini.png` и `flash-board-01.png`, `02`, `03`, `03b`, `04`, `05`**; шаги 5–7 и подписи соответствуют фактическим кадрам; EN‑секция — зеркало (включая зеркало SourceCraft, оговорку о медленном канале); бейджи/ссылки корректны.
- [ ] `.github/ISSUE_TEMPLATE/compatibility_report.md` и `config.yml` на месте; формулировки совместимости честные (Яндекс — проверено; другие — не проверялись, приглашение; DIY/без CSA).
- [ ] Лицензии: Apache‑2.0 + THIRD‑PARTY; esptool помечен как внешний GPL‑2.0.
- [ ] Тесты staging‑агента (если запускались) — результат записан; `dotnet test` 0 ошибок.
- [ ] `git tag` — annotated `v0.7.8` (ставит сопровождающий после push/проверки); GitHub и SourceCraft `main` содержат новый коммит; GET фидов GitHub и SourceCraft RAW отвечают.
- [ ] GitHub Release `v0.7.8` создан с assets (сопровождающий); SourceCraft Release `v0.7.8` уже опубликован; фид указывает на 0.7.8.

## 6. Вопросы/решения пользователя

| Вопрос | Решение по умолчанию | Статус |
|---|---|---|
| Организация/репозиторий | `SultanovHomeLab/smart-pc-on-dongle` | **подтверждено** 31.12.2026 ~11:30 |
| Copyright holder | «Copyright 2026 Home Lab», Apache‑2.0 | подтверждено |
| Скриншоты | `screenshots/v0.7.8/` (RU/EN) — снимаются после установки 0.7.8; если не готовы — каталог не публикуется/пуст, README это допускает | ждёт съёмки |
| ADR в публичном `docs/` | ключевые 4 ADR (0001–0004) адаптированы; ADR‑0002 помечен как частично заменённый, ADR‑0004 переписан кратко | включено |
| Объём бинарников | только 0.7.8 + 0.7.5 (~130–135 МБ); старые версии не храним | подтверждено |
| Финальный тег | **`v0.7.8`**; 0.7.7 — промежуточный тестовый билд (в репозиторий не входит); живой тест самообновления 0.7.7→0.7.8 выполняется до публикации | решено |
| esptool GPL‑2.0 | только пометка в THIRD‑PARTY/README (внешний инструмент, не в репозитории) | включено |
| GitHub Release | один релиз `v0.7.8` с assets агента и прошивки; отдельный `v0.7.5` не обязателен | решено |
| `sdkconfig` в репозитории | включён (воспроизводимость; секретов нет) | по умолчанию |

## 7. Текущее состояние подготовки

Готовы: `LICENSE`, `README.md`, `CHANGELOG.md`, `THIRD-PARTY-NOTICES.md`, `.gitignore`, `docs/*` (protocol, architecture, yandex-integration, updates, known-issues, adr, индекс), публичные `agent/README.md` и `firmware/alice_idf/README.md`, `scripts/`, `pairing-*.png`, `screenshots/README.md`, этот чеклист. Временно: `agent/` (0.7.6) и `firmware/` (0.7.4) — санитизированы, заменяются на 0.7.8/0.7.5. Пусто и ждёт релизов: `releases/`, `updates/`. Git не инициализирован; коммитов/тегов нет.

При возобновлении: скопировать релизы → исходники → санитизация/аудит → фиды → обновить фактические SHA/даты в README/CHANGELOG/чеклисте → тесты → `git init`/commit/tag → отчёт.
