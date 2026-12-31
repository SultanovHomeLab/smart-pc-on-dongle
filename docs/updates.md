# Обновления: фиды на GitHub, файлы — SourceCraft (автообновление агента и прошивки)

**Источник автообновлений:** агент 0.7.8+ читает два стабильных JSON‑фида, лежащих в репозитории **GitHub** (`SultanovHomeLab/smart-pc-on-dongle`), а ссылки на файлы внутри этих фидов (`setup_url`, `exe_url`, `full_url`, `app_url`) ведут на **RAW‑зеркало SourceCraft** (`raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/<commit>/…`). То есть **фиды — GitHub, скачивание Setup и образов — SourceCraft** (быстрее из РФ); GitHub `releases/` и релиз `v0.7.8` на SourceCraft остаются ручным запасным путём. Скачивать файлы вручную не нужно; «Обновить из файла…» и локальная папка релиза — для офлайна.

Базовые URL:

```
# фиды (GitHub raw, ветка main)
https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/
# файлы обновлений (SourceCraft RAW; нужен хеш коммита, ветка не поддерживается)
https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/67ec31d8aba5ed42d3b11218cf87d5fc4846f4ab/
```

Зеркало/релиз: [SourceCraft — smart-pc-on-dongle](https://sourcecraft.dev/sultanovhomelab/smart-pc-on-dongle), [релиз v0.7.8](https://sourcecraft.dev/sultanovhomelab/smart-pc-on-dongle/releases/v0.7.8) (вложения: `SmartPC-Setup-0.7.8.exe`, `smartpc-0.7.5.bin`, `smartpc-full-0.7.5.bin` + автоархивы исходников). GitHub: [SultanovHomeLab/smart-pc-on-dongle](https://github.com/SultanovHomeLab/smart-pc-on-dongle) — витрина, зеркало исходников и фидов; тег/Release GitHub ведутся отдельно.

## Файлы

| URL | Что это |
|---|---|
| `updates/firmware.json` (GitHub) | фид прошивки — тот же манифест, что `releases/firmware-0.7.5/smartpc-manifest.json`, но `full_url`/`app_url` — **абсолютные HTTPS‑URL на SourceCraft RAW** |
| `updates/agent.json` (GitHub) | фид агента: версия, заметки, `setup_url`/`exe_url` (SourceCraft RAW), размеры и SHA‑256 |
| `releases/firmware-0.7.5/smartpc-full-0.7.5.bin`, `smartpc-0.7.5.bin`, … (GitHub) | образы прошивки (полный/приложение и сегменты) — копии для ручного скачивания; те же файлы лежат в релизе `v0.7.8` на SourceCraft |
| `releases/agent-0.7.8/SmartPC-Setup-0.7.8.exe`, `SmartPC.exe`, … (GitHub) | установщик и exe агента — копии для ручного скачивания; Setup также в релизе `v0.7.8` на SourceCraft |

Сырые файлы `raw.githubusercontent.com` отдаются по HTTPS с `Content-Type: application/octet-stream`/`text/plain`; агент ограничивает размеры (манифест/фид — небольшие, образ — не больше слота) и проверяет SHA-256.

## `updates/firmware.json`

Схема — **schemaVersion 1** (совместима с манифестом прошивки; агент читает её как манифест). Ключевые поля:

```json
{
  "schemaVersion": 1,
  "product": "Smart PC On Dongle",
  "version": "0.7.5",
  "fwVersionNumber": 75,
  "minVersion": "0.3.0",
  "channel": "stable",
  "releasedAt": "2026-12-31T…",
  "notes": "…",
  "size": 1678432,
  "sha256": "<sha256 полного образа>",
  "full_url": "https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/67ec31d8aba5ed42d3b11218cf87d5fc4846f4ab/releases/firmware-0.7.5/smartpc-full-0.7.5.bin",
  "app_size": 1547360,
  "app_sha256": "<sha256 app>",
  "app_url": "https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/67ec31d8aba5ed42d3b11218cf87d5fc4846f4ab/releases/firmware-0.7.5/smartpc-0.7.5.bin",
  "segments": [ { "name": "bootloader", "offset": 0, "size": 20912, "sha256": "…" },
                { "name": "partition_table", "offset": 32768, "size": 3072, "sha256": "…" },
                { "name": "app", "offset": 131072, "size": 1547360, "sha256": "…" } ],
  "ota": { "chunk": 128, "proto": 2, "capability": "ota=1", "firstOtaVersion": "0.3.0", "window": 8 },
  "write": { "mode": "segments", "preserve": ["nvs", "phy_init", "otadata"], "full_range_flash_wipes_nvs": true },
  "flash": { "size": 4194304, "mode": "dio", "freq": "80m" }
}
```

- `full_url`/`app_url` — **абсолютные HTTPS** на SourceCraft RAW (в примере — коммит `67ec31d…`; при выпуске фида подставляется актуальный коммит); размеры и SHA-256 обязательны и проверяются агентом до старта и после загрузки.
- `minVersion` — минимальная версия, с которой разрешено обновление; `version`/`fwVersionNumber` — версия и число для Яндекса.
- Файлы `smartpc-manifest.json` в `releases/firmware-<ver>/` и `updates/firmware.json` должны совпадать по `version`, `sha256`, `size`, `segments`; отличаются только URL (в релизе — относительные, в фиде — абсолютные).
- **Первый переход на 0.7.x с 0.5.0–0.6.0 — только по USB** (старые прошивки не принимают OTA по TCP). Начиная с 0.7.0 обновление идёт по USB (если подключён) или по Wi‑Fi (донгл на зарядке). **0.7.3+:** `reconnected`/`OTA done` — только по новому соединению после ребута.

## `updates/agent.json`

```json
{
  "schemaVersion": 1,
  "version": "0.7.8",
  "releasedAt": "2026-12-31T…",
  "notes": "…",
  "setup_url": "https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/67ec31d8aba5ed42d3b11218cf87d5fc4846f4ab/releases/agent-0.7.8/SmartPC-Setup-0.7.8.exe",
  "setup_size": 62830959,
  "setup_sha256": "68bc633417c68b834920e94ea704c0c9540daa5fd1fb1816cd448d0920cf3a32",
  "exe_url": "https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/67ec31d8aba5ed42d3b11218cf87d5fc4846f4ab/releases/agent-0.7.8/SmartPC.exe",
  "exe_size": 67539467,
  "exe_sha256": "b1552d002aab7f30efd729885df9cec6e0c567079c4934d0f0d335b82bc6a54e"
}
```

- `setup_url`/`setup_size`/`setup_sha256` — установщик (обязательны; `setup_size` — 1 МиБ…160 МиБ, реальный Setup ~60 МиБ); `exe_url`/`exe_size`/`exe_sha256` — отдельный `SmartPC.exe` (**необязательны**, но если `exe_url` указан — все три поля обязательны). В 0.7.8 `setup_url`/`exe_url` — **абсолютные HTTPS на SourceCraft RAW** (коммит `67ec31d…`); `notes` — необязательно, ≤2000 символов; `schemaVersion=1`; `version` — строгий semver `x.y.z`. Неизвестные поля игнорируются. Фид агента — не больше 64 КиБ; таймаут запроса фида — 8 с; оба фида запрашиваются параллельно.
- Агент сравнивает `version` со своей версией; при более новой — предлагает «Обновить агент». **Установка — только по нажатию кнопки и после подтверждения в окне** (тихой автоматической установки нет). Агент скачивает `SmartPC-Setup-<ver>.exe` в `%LOCALAPPDATA%\SmartPC\updates`, проверяет размер и SHA‑256 и запускает установщик тихо: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` через `ShellExecute` с `runas` — Windows показывает запрос UAC. Установщик (0.7.6+) останавливает старую службу, обновляет файлы, перезапускает службу и запускает новый трей; данные в `C:\ProgramData\SmartPC` сохраняются. Отмена UAC/ошибка до запуска — установленная версия не меняется; частично скачанный файл удаляется. Если версия в фиде равна установленной — обновление агента не предлагается.
- **Проверка:** `Invoke-WebRequest`/`curl` по обоим фидам (GitHub raw) и по URL файлов внутри них (SourceCraft RAW); SHA-256 скачанных файлов должны совпадать с фидом и с `SHA256SUMS`/`SHA256SUMS.txt` в `releases/…`; `setup_size`/`exe_size` — с фактическими размерами. Для `raw.sourcecraft.tech` нужен хеш коммита (ветка `main` в RAW не работает — 404); `HEAD` не поддерживается (проверяйте GET).

## Как пользоваться в агенте (0.7.8+)

Вкладка **«Обновление»** не содержит строки «Источник», кнопки «Обзор…» и поля-журнала: фиды GitHub уже встроены, а подробности операций пишутся в `agent.log`/`tray.log`. На вкладке:
- текущие версии агента и прошивки, состояние связи (USB/Wi‑Fi), доступность обновлений, прогресс и сообщение о результате/ошибке;
- **«Проверить обновления»** — агент сам запрашивает `updates/agent.json` и `updates/firmware.json`, сравнивает версии и **предлагает** доступные обновления; скачивание и установка — **только по кнопке**, не автоматически. Проверка выполняется и фоном: трей сам запрашивает фиды через ~15 с после запуска и далее раз в 6 ч (без диалогов и без установки), а при наличии новой версии показывает предложение; кнопка «Проверить обновления» запускает проверку вручную;
- **«Обновить агент»** — когда в фиде более новая версия агента: скачивает `SmartPC-Setup-<ver>.exe` по `setup_url` (SourceCraft RAW), проверяет размер/SHA‑256 и запускает установку (UAC);
- **«Обновить прошивку»** — когда в фиде более новая прошивка: скачивает образ по `app_url`/`full_url` (SourceCraft RAW), проверяет размер/SHA‑256 и передаёт по USB или Wi‑Fi (активный канал; см. ограничения);
- **«Обновить из файла…»** — офлайн-обновление прошивки: `smartpc-*.bin` или локальная папка релиза/`smartpc-manifest.json`; для прошивки — «Переустановить текущую версию» (та же версия), более старые не предлагаются. Установщик агента офлайн ставится вручную (`SmartPC-Setup-<ver>.exe` из `releases/agent-<ver>/`);
- прогресс-бар и подпись остаются видны до ухода с вкладки/сворачивания/закрытия окна (0.7.3+); идущий OTA виден всегда;
  - «Прошить новую плату…» / «Восстановить мою плату…» — в конце вкладки; встроенная прошивка 0.7.5 используется **только** для прошивки платы, не для OTA.

При ошибке сети/фида агент сообщает понятным текстом и не меняет текущую версию; повтор — по кнопке. Автоматической установки без согласия нет: запуск обновления — только по нажатию.

## Аккаунт GitHub/SourceCraft, сеть и доверие

- **Аккаунт не нужен ни на GitHub, ни на SourceCraft.** Оба репозитория публичные: фиды `updates/agent.json` и `updates/firmware.json` читаются **анонимно по HTTPS** с `raw.githubusercontent.com`, а Setup и образы прошивки скачиваются **анонимно по HTTPS с RAW SourceCraft** (`raw.sourcecraft.tech`, коммит `67ec31d…`). Никакого входа/токена, регистрации или подписки нет.
- **Внешние соединения.** Фоновая проверка (через ~15 с после запуска трея, далее раз в 6 ч) и кнопка «Проверить обновления» — это HTTPS GET за двумя фидами на GitHub; при доступном обновлении (и по кнопке) файлы скачиваются с SourceCraft RAW: Setup — в `%LOCALAPPDATA%\SmartPC\updates`, app‑образ прошивки — в `%TEMP%\SmartPC\ota`. Заголовок запроса — только `User-Agent: SmartPC/<версия>`; никакие данные, идентификаторы или токены не отправляются. Остальная сеть агента — резервный канал к собственному донглу (UDP 3232 discovery + TCP 3232/AUTH).
- **Установка только по кнопке.** «Обновить агент» → подтверждение → скачивание `SmartPC-Setup-<ver>.exe` (SourceCraft RAW, `setup_url` из `agent.json`) в `%LOCALAPPDATA%\SmartPC\updates` → проверка размера и SHA‑256 из фида → запуск Setup тихо (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`) через `ShellExecute runas`, то есть с запросом **UAC**. UAC — это права администратора Windows, **не вход в GitHub или SourceCraft**. Отмена UAC/ошибка — установленная версия не меняется. Фоновая автопроверка только сообщает о доступном обновлении и ничего не устанавливает.
- **Модель доверия.** HTTPS + SHA‑256 из того же фида; **Authenticode‑подписи у установщика нет** (и у OTA‑образов прошивки подписи нет). Компрометация GitHub‑ или SourceCraft‑аккаунта/репозитория (или подмена HTTPS) позволила бы подменить фид или Setup; барьер — только диалог подтверждения + UAC. Рекомендации: 2FA и защита обеих организаций, минимум прав у участников.
- **Для РФ / медленный канал.** GitHub raw может быть медленным (`~100–140 КБ/с` в живой проверке), SourceCraft RAW — быстрее (`~170–200 КБ/с`), но тоже не гарантирован. **Ограничение 0.7.8:** загрузка Setup (~63 МБ) — **один поток, общий тайм‑аут 300 с**; на медленном канале агент может не успеть (тайм‑аут) или соединение оборвётся (`ResponseEnded`). Тогда установите 0.7.8 вручную из `releases/agent-0.7.8/SmartPC-Setup-0.7.8.exe` (GitHub) или из релиза `v0.7.8` на SourceCraft. Автообновление не обязательно: «Обновить из файла…» (OTA из файла/папки релиза) и ручной Setup работают без него. **В 0.7.9 планируются** многопоточная загрузка, докачка и прогресс (0.7.9 ещё не выпущена).

## Как выпустить обновление

1. **Прошивка:** поднять версию в `firmware/alice_idf/CMakeLists.txt` (`PROJECT_VER`, `PROJECT_VER_NUMBER` = major*100+minor*10+patch; minor/patch ≤ 9), собрать, выпустить `releases/firmware-<ver>/` (`scripts/build_firmware_full.py`, `scripts/ota_release_selftest.py --release-dir …`), принять ревью.
2. **Агент:** поднять `agent/VERSION`, встроить актуальный full-образ прошивки (`agent/src/AlicePC.Core/Assets/Firmware/smartpc-full-<ver>.bin` + `smartpc-manifest.json`), прогнать тесты (`tools\dotnet8\dotnet.exe test …`), собрать `agent/build.ps1` → `output\agent_release_<ver>\`, принять ревью.
3. **Скопировать релизы в репозитории** (GitHub и зеркало SourceCraft — одинаковый набор файлов в `releases/`):
   - `releases/firmware-<fw-ver>/`: `smartpc-<fw-ver>.bin`, `smartpc-full-<fw-ver>.bin`, `smartpc-<fw-ver>_bootloader.bin`, `smartpc-<fw-ver>_partition_table.bin`, `smartpc-manifest.json`, `SHA256SUMS`;
   - `releases/agent-<agent-ver>/`: `SmartPC-Setup-<agent-ver>.exe`, `SmartPC.exe`, `README.md`, `SHA256SUMS.txt`, `THIRD-PARTY-NOTICES.txt`.
4. **Обновить фиды:**
   - `updates/firmware.json` — скопировать манифест и заменить `full_url`/`app_url` на абсолютные `https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/<commit>/releases/firmware-<fw-ver>/…` (в 0.7.8 — коммит `67ec31d8aba5ed42d3b11218cf87d5fc4846f4ab`); остальные поля (`version`, `sha256`, `size`, `segments`, `ota`, `notes`) — из манифеста; GitHub `releases/` остаётся копией для ручного скачивания;
   - `updates/agent.json` — `version`, `notes`, `setup_url` (SourceCraft RAW на тот же коммит), `setup_size`, `setup_sha256`, `exe_url` (SourceCraft RAW), `exe_size`, `exe_sha256`.
5. **Проверить** SHA/размеры: `SHA256SUMS` (прошивка, 5 файлов), `SHA256SUMS.txt` (агент, 4 файла), `setup_sha256`/`exe_sha256`, `size`/`app_size`/`segments` фида; затем `Invoke-WebRequest` (GET) по фидам на GitHub и по абсолютным URL файлов из них (SourceCraft RAW; хеш коммита должен существовать в SourceCraft).
6. **Обновить** `CHANGELOG.md`, `README.md` (версии, «Что нового»), при необходимости `docs/known-issues.md`; `PUBLISH_CHECKLIST.md` — актуальные SHA.
7. `git add -A && git commit -m "Home Lab Smart PC <agent-ver> with firmware <fw-ver>"`; опубликовать в **оба** репозитория (`git push origin main --tags` — GitHub, `git push sourcecraft main --tags` — SourceCraft); при необходимости — GitHub Release и релиз SourceCraft (вложения: `SmartPC-Setup-<ver>.exe`, `smartpc-<fw-ver>.bin`, `smartpc-full-<fw-ver>.bin`). Push/тег/Release выполняет сопровождающий.
8. Убедиться, что URL отвечают (кэш raw ~минуты): `curl -s <updates/agent.json>`, `curl -s <updates/firmware.json>` (GitHub) и `curl -s <setup_url>`/`<app_url>` (SourceCraft RAW; нужен GET и существующий хеш коммита); затем — проверка в агенте: «Проверить обновления» → «Обновить агент»/«Обновить прошивку».
9. **Откат:** старые `releases/…` не удалять; чтобы откатить предложение, вернуть `updates/*.json` на прежнюю версию отдельным коммитом (или пометить фид как `channel` не тот — клиент читает `channel: stable`). Уже установленные версии не откатываются автоматически (агент не предлагает более старую версию; ручной откат — «Обновить из файла…» с образом той же/новой версии или переустановка).
10. **Важно:** фиды — в GitHub (`main`), файлы — в обоих репозиториях; URL файлов в фидах указывают на SourceCraft RAW с конкретным хешем коммита (ветка `main` в SourceCraft RAW не работает). Менять org/репо/коммит — заменить базовый URL в фидах; адрес фидов в агенте задан одной константой в исходниках (`GitHubUpdate.cs`, см. `agent/README.md`). GitHub — витрина и зеркало исходников/фидов; SourceCraft — зеркало и источник файлов для автообновлений.

## Безопасность фидов

- Только **HTTPS**: фиды — `raw.githubusercontent.com`/`github.com`, файлы — `raw.sourcecraft.tech`/`sourcecraft.dev`; HTTP и редиректы на HTTP агент отклоняет.
- **SHA‑256 в фиде — контроль целостности, не подпись**; доверие — к обоим репозиториям/организациям (GitHub `SultanovHomeLab`, SourceCraft `sultanovhomelab`) и TLS. Компрометация любого из репозиториев/аккаунтов (или подмена HTTPS) позволяет предложить подменённый фид/Setup/образ; используйте 2FA и защиту организаций.
- **Authenticode‑подписи нет** ни у установщика, ни у OTA‑образов прошивки; **аккаунт/токен не нужен ни на GitHub, ни на SourceCraft** (анонимный HTTPS); в запросе — только `User-Agent: SmartPC/<версия>`.
- Размеры ограничены; установщик агента запускается только по нажатию пользователя (UAC); образ прошивки проверяется до старта и после загрузки (size/SHA-256/версия/сегменты), OTA-слот и rollback защищают от неудачной прошивки.
- **Не** храните в фидах секреты/токены; в `config.json` и логах — ничего публичного.
