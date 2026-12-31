# Обновления из GitHub (автообновление агента и прошивки)

Репозиторий — **источник автообновлений** агент 0.7.8+ читает два стабильных JSON-фида и сам скачивает установщик агента и образ прошивки из `releases/`. Скачивать файлы вручную не нужно; «Обновить из файла…» и локальная папка релиза остаются для офлайна.

Базовый URL (предполагаемый; при смене org/репозитория меняется одной заменой):

```
https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/
```

## Файлы

| URL | Что это |
|---|---|
| `updates/firmware.json` | фид прошивки — тот же манифест, что `releases/firmware-0.7.5/smartpc-manifest.json`, но с **абсолютными HTTPS-URL** на файлы релиза |
| `updates/agent.json` | фид агента: версия, заметки, URL/размер/SHA-256 установщика и exe |
| `releases/firmware-0.7.5/smartpc-full-0.7.5.bin`, `smartpc-0.7.5.bin`, … | образы прошивки (полный/приложение и сегменты) |
| `releases/agent-0.7.8/SmartPC-Setup-0.7.8.exe`, `SmartPC.exe`, … | установщик и exe агента |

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
  "size": 1676656,
  "sha256": "<sha256 полного образа>",
  "full_url": "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/firmware-0.7.5/smartpc-full-0.7.5.bin",
  "app_size": 1545584,
  "app_sha256": "<sha256 app>",
  "app_url": "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/firmware-0.7.5/smartpc-0.7.5.bin",
  "segments": [ { "name": "bootloader", "offset": 0, "size": 20912, "sha256": "…" },
                { "name": "partition_table", "offset": 32768, "size": 3072, "sha256": "…" },
                { "name": "app", "offset": 131072, "size": 1545584, "sha256": "…" } ],
  "ota": { "chunk": 128, "proto": 2, "capability": "ota=1", "firstOtaVersion": "0.3.0", "window": 8 },
  "write": { "mode": "segments", "preserve": ["nvs", "phy_init", "otadata"], "full_range_flash_wipes_nvs": true },
  "flash": { "size": 4194304, "mode": "dio", "freq": "80m" }
}
```

- `full_url`/`app_url` — **абсолютные HTTPS**; размеры и SHA-256 обязательны и проверяются агентом до старта и после загрузки.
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
  "setup_url": "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/agent-0.7.8/SmartPC-Setup-0.7.8.exe",
  "setup_size": 0,
  "setup_sha256": "<sha256 SmartPC-Setup-0.7.8.exe>",
  "exe_url": "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/agent-0.7.8/SmartPC.exe",
  "exe_size": 0,
  "exe_sha256": "<sha256 SmartPC.exe>"
}
```

- `setup_url`/`setup_size`/`setup_sha256` — установщик (обязательны; `setup_size` — 1 МиБ…160 МиБ, реальный Setup ~60 МиБ); `exe_url`/`exe_size`/`exe_sha256` — отдельный `SmartPC.exe` (**необязательны**, но если `exe_url` указан — все три поля обязательны); `notes` — необязательно, ≤2000 символов; `schemaVersion=1`; `version` — строгий semver `x.y.z`. Неизвестные поля игнорируются. Фид агента — не больше 64 КиБ; таймаут запроса — 8 с; оба фида запрашиваются параллельно.
- Агент сравнивает `version` со своей версией; при более новой — предлагает «Обновить агент». **Установка — только по нажатию кнопки и после подтверждения в окне** (тихой автоматической установки нет). Агент скачивает `SmartPC-Setup-<ver>.exe` в `%LOCALAPPDATA%\SmartPC\updates`, проверяет размер и SHA‑256 и запускает установщик тихо: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` через `ShellExecute` с `runas` — Windows показывает запрос UAC. Установщик (0.7.6+) останавливает старую службу, обновляет файлы, перезапускает службу и запускает новый трей; данные в `C:\ProgramData\SmartPC` сохраняются. Отмена UAC/ошибка до запуска — установленная версия не меняется; частично скачанный файл удаляется. Если версия в фиде равна установленной — обновление агента не предлагается.
- **Проверка:** `Invoke-WebRequest`/`curl` по обоим URL; SHA-256 скачанных файлов должны совпадать с фидом и с `SHA256SUMS`/`SHA256SUMS.txt` в `releases/…`; `setup_size`/`exe_size` — с фактическими размерами.

## Как пользоваться в агенте (0.7.8+)

Вкладка **«Обновление»** не содержит строки «Источник», кнопки «Обзор…» и поля-журнала: фиды GitHub уже встроены, а подробности операций пишутся в `agent.log`/`tray.log`. На вкладке:
- текущие версии агента и прошивки, состояние связи (USB/Wi‑Fi), доступность обновлений, прогресс и сообщение о результате/ошибке;
- **«Проверить обновления»** — агент сам запрашивает `updates/agent.json` и `updates/firmware.json`, сравнивает версии и **предлагает** доступные обновления; скачивание и установка — **только по кнопке**, не автоматически. Проверка выполняется и фоном: трей сам запрашивает фиды через ~15 с после запуска и далее раз в 6 ч (без диалогов и без установки), а при наличии новой версии показывает предложение; кнопка «Проверить обновления» запускает проверку вручную;
- **«Обновить агент»** — когда в фиде более новая версия агента: скачивает `SmartPC-Setup-<ver>.exe`, проверяет размер/SHA‑256 и запускает установку (UAC);
- **«Обновить прошивку»** — когда в фиде более новая прошивка: скачивает образ, проверяет размер/SHA‑256 и передаёт по USB или Wi‑Fi (активный канал; см. ограничения);
- **«Обновить из файла…»** — офлайн-обновление прошивки: `smartpc-*.bin` или локальная папка релиза/`smartpc-manifest.json`; для прошивки — «Переустановить текущую версию» (та же версия), более старые не предлагаются. Установщик агента офлайн ставится вручную (`SmartPC-Setup-<ver>.exe` из `releases/agent-<ver>/`);
- прогресс-бар и подпись остаются видны до ухода с вкладки/сворачивания/закрытия окна (0.7.3+); идущий OTA виден всегда;
  - «Прошить новую плату…» / «Восстановить мою плату…» — в конце вкладки; встроенная прошивка 0.7.5 используется **только** для прошивки платы, не для OTA.

При ошибке сети/фида агент сообщает понятным текстом и не меняет текущую версию; повтор — по кнопке. Автоматической установки без согласия нет: запуск обновления — только по нажатию.

## Аккаунт GitHub, сеть и доверие

- **Аккаунт GitHub не нужен.** Репозиторий `SultanovHomeLab/smart-pc-on-dongle` публичный: `updates/agent.json`, `updates/firmware.json` и файлы из `releases/…` скачиваются **анонимно по HTTPS** с `raw.githubusercontent.com`. Никакого входа/токена GitHub, регистрации или подписки нет.
- **Единственное новое сетевое соединение.** Фоновая проверка (через ~15 с после запуска трея, далее раз в 6 ч) и кнопка «Проверить обновления» — это HTTPS GET за двумя фидами. Заголовок запроса — только `User-Agent: SmartPC/<версия>`; никакие данные, идентификаторы или токены не отправляются. Остальная сеть агента — резервный канал к собственному донглу (UDP 3232 discovery + TCP 3232/AUTH).
- **Установка только по кнопке.** «Обновить агент» → подтверждение → скачивание `SmartPC-Setup-<ver>.exe` в `%LOCALAPPDATA%\SmartPC\updates` → проверка размера и SHA‑256 из `agent.json` → запуск Setup тихо (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`) через `ShellExecute runas`, то есть с запросом **UAC**. UAC — это права администратора Windows, **не вход в GitHub**. Отмена UAC/ошибка — установленная версия не меняется.
- **Модель доверия.** HTTPS + SHA‑256 из того же фида; **Authenticode‑подписи у установщика нет** (и у OTA‑образов прошивки подписи нет). Компрометация GitHub‑аккаунта/репозитория позволила бы подменить фид или Setup; барьер — только диалог подтверждения + UAC. Рекомендации: 2FA и защита организации, минимум прав у участников.
- **Для РФ.** GitHub может быть медленным или недоступным. Автообновление не обязательно: «Обновить из файла…» (OTA из файла/папки релиза) и ручной запуск `SmartPC-Setup-<ver>.exe` из `releases/` работают без GitHub.

## Как выпустить обновление

1. **Прошивка:** поднять версию в `firmware/alice_idf/CMakeLists.txt` (`PROJECT_VER`, `PROJECT_VER_NUMBER` = major*100+minor*10+patch; minor/patch ≤ 9), собрать, выпустить `releases/firmware-<ver>/` (`scripts/build_firmware_full.py`, `scripts/ota_release_selftest.py --release-dir …`), принять ревью.
2. **Агент:** поднять `agent/VERSION`, встроить актуальный full-образ прошивки (`agent/src/AlicePC.Core/Assets/Firmware/smartpc-full-<ver>.bin` + `smartpc-manifest.json`), прогнать тесты (`tools\dotnet8\dotnet.exe test …`), собрать `agent/build.ps1` → `output\agent_release_<ver>\`, принять ревью.
3. **Скопировать релизы в репозиторий:**
   - `releases/firmware-<fw-ver>/`: `smartpc-<fw-ver>.bin`, `smartpc-full-<fw-ver>.bin`, `smartpc-<fw-ver>_bootloader.bin`, `smartpc-<fw-ver>_partition_table.bin`, `smartpc-manifest.json`, `SHA256SUMS`;
   - `releases/agent-<agent-ver>/`: `SmartPC-Setup-<agent-ver>.exe`, `SmartPC.exe`, `README.md`, `SHA256SUMS.txt`, `THIRD-PARTY-NOTICES.txt`.
4. **Обновить фиды:**
   - `updates/firmware.json` — скопировать манифест и заменить `full_url`/`app_url` на абсолютные `https://raw.githubusercontent.com/<owner>/<repo>/main/releases/firmware-<fw-ver>/…`; остальные поля (`version`, `sha256`, `size`, `segments`, `ota`, `notes`) — из манифеста;
   - `updates/agent.json` — `version`, `notes`, `setup_url`, `setup_size`, `setup_sha256`, `exe_url`, `exe_size`, `exe_sha256`.
5. **Проверить** SHA/размеры: `SHA256SUMS` (прошивка, 5 файлов), `SHA256SUMS.txt` (агент, 4 файла), `setup_sha256`/`exe_sha256`, `size`/`app_size`/`segments` фида; затем `Invoke-WebRequest` по абсолютным URL из фидов (после push).
6. **Обновить** `CHANGELOG.md`, `README.md` (версии, «Что нового»), при необходимости `docs/known-issues.md`; `PUBLISH_CHECKLIST.md` — актуальные SHA.
7. `git add -A && git commit -m "Home Lab Smart PC <agent-ver> with firmware <fw-ver>" && git tag -a v<agent-ver> -m "…" && git push origin main --tags`.
8. Убедиться, что raw-URL отвечают (кэш raw ~минуты): `curl -s <updates/agent.json>`, `curl -s <updates/firmware.json>`; затем — проверка в агенте: «Проверить обновления» → «Обновить агент»/«Обновить прошивку».
9. **Откат:** старые `releases/…` не удалять; чтобы откатить предложение, вернуть `updates/*.json` на прежнюю версию отдельным коммитом (или пометить фид как `channel` не тот — клиент читает `channel: stable`). Уже установленные версии не откатываются автоматически (агент не предлагает более старую версию; ручной откат — «Обновить из файла…» с образом той же/новой версии или переустановка).
10. **Важно:** фиды и бинарники — в одном репозитории/ветке `main`; менять org/репо — заменить базовый URL в фидах и в сборке агента (одна константа в исходниках агента — см. `agent/README.md`).

## Безопасность фидов

- Только **HTTPS** (`raw.githubusercontent.com`/`github.com`); HTTP и редиректы на HTTP агент отклоняет.
- **SHA-256 в фиде — контроль целостности, не подпись** доверие — к репозиторию и TLS. Компрометация репозитория/аккаунта позволяет предложить подменённый образ; используйте 2FA и защиту org.
- **Authenticode‑подписи нет** ни у установщика, ни у OTA‑образов прошивки; **аккаунт GitHub/токен не нужен** (анонимный HTTPS); в запросе — только `User-Agent: SmartPC/<версия>`.
- Размеры ограничены; установщик агента запускается только по нажатию пользователя (UAC); образ прошивки проверяется до старта и после загрузки (size/SHA-256/версия/сегменты), OTA-слот и rollback защищают от неудачной прошивки.
- **Не** храните в фидах секреты/токены; в `config.json` и логах — ничего публичного.
