# Обновления: фиды на GitHub, файлы — SourceCraft (автообновление агента и прошивки)

**Источник автообновлений:** агент 0.7.8+ читает два стабильных JSON‑фида, лежащих в репозитории **GitHub** (`SultanovHomeLab/smart-pc-on-dongle`). **Ссылки на файлы внутри фидов** для 0.7.9: `setup_url` — **ассет релиза SourceCraft** (`https://sourcecraft.dev/api/attachments/<id>` → 302 → подписанный `storage.yandexcloud.net`, поддерживает Range 206); новое необязательное поле **`setup_fallback_url`** — запасной GitHub raw; `exe_url`, `full_url`, `app_url` — SourceCraft RAW (`raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/<commit>/…`). То есть **фиды — GitHub, скачивание Setup и образов — SourceCraft**; GitHub `releases/` и релиз `v0.7.9` на SourceCraft остаются ручным запасным путём. Скачивать файлы вручную не нужно; «Обновить из файла…» / «Обновить агент из файла…» — для офлайна.

Базовые URL:

```
# фиды (GitHub raw, ветка main)
https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/
# файлы обновлений (SourceCraft RAW; нужен хеш коммита, ветка не поддерживается)
https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/<commit>/
# ассет релиза SourceCraft (основной setup_url; отдаёт 302 на подписанный storage.yandexcloud.net)
https://sourcecraft.dev/api/attachments/<id>
```

Зеркало/релиз: [SourceCraft — smart-pc-on-dongle](https://sourcecraft.dev/sultanovhomelab/smart-pc-on-dongle), [релиз v0.7.11](https://sourcecraft.dev/sultanovhomelab/smart-pc-on-dongle/releases/v0.7.11) (вложения: `SmartPC-Setup-0.7.11.exe`, `smartpc-0.7.5.bin`, `smartpc-full-0.7.5.bin` + автоархивы исходников). GitHub: [SultanovHomeLab/smart-pc-on-dongle](https://github.com/SultanovHomeLab/smart-pc-on-dongle) — витрина, зеркало исходников и фидов; тег/Release GitHub ведутся отдельно. В [GitHub Release v0.7.11](https://github.com/SultanovHomeLab/smart-pc-on-dongle/releases/tag/v0.7.11) дополнительно приложен **ассет** `SmartPC-Setup-0.7.11.exe` (62 855 391 Б, `e7060525…`): GitHub показывает для него число скачиваний; на автообновление это не влияет (фид по‑прежнему ведёт на ассет SourceCraft, запасной — GitHub raw).

## Файлы

| URL | Что это |
|---|---|
| `updates/firmware.json` (GitHub) | фид прошивки — тот же манифест, что `releases/firmware-0.7.5/smartpc-manifest.json`, но `full_url`/`app_url` — **абсолютные HTTPS‑URL на SourceCraft RAW** |
| `updates/agent.json` (GitHub) | фид агента: версия, заметки, `setup_url` (ассет SourceCraft), `setup_fallback_url` (GitHub raw, опционально), `exe_url` (SourceCraft RAW), размеры и SHA‑256 |
| `releases/firmware-0.7.5/smartpc-full-0.7.5.bin`, `smartpc-0.7.5.bin`, … (GitHub) | образы прошивки (полный/приложение и сегменты) — копии для ручного скачивания; те же файлы лежат в релизе `v0.7.11` на SourceCraft |
| `releases/agent-0.7.11/SmartPC-Setup-0.7.11.exe`, `SmartPC.exe`, …, `SHA256SUMS.txt` (GitHub) | установщик и exe агента — копии для ручного скачивания; Setup также в релизе `v0.7.11` на SourceCraft |

Сырые файлы `raw.githubusercontent.com` отдаются по HTTPS с `Content-Type: application/octet-stream`/`text/plain`; агент ограничивает размеры (манифест/фид — небольшие, образ — не больше слота) и проверяет SHA‑256.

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
  "full_url": "https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/<commit>/releases/firmware-0.7.5/smartpc-full-0.7.5.bin",
  "app_size": 1547360,
  "app_sha256": "<sha256 app>",
  "app_url": "https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/<commit>/releases/firmware-0.7.5/smartpc-0.7.5.bin",
  "segments": [ { "name": "bootloader", "offset": 0, "size": 20912, "sha256": "…" },
                { "name": "partition_table", "offset": 32768, "size": 3072, "sha256": "…" },
                { "name": "app", "offset": 131072, "size": 1547360, "sha256": "…" } ],
  "ota": { "chunk": 128, "proto": 2, "capability": "ota=1", "firstOtaVersion": "0.3.0", "window": 8 },
  "write": { "mode": "segments", "preserve": ["nvs", "phy_init", "otadata"], "full_range_flash_wipes_nvs": true },
  "flash": { "size": 4194304, "mode": "dio", "freq": "80m" }
}
```

- `full_url`/`app_url` — **абсолютные HTTPS** на SourceCraft RAW (вместо `<commit>` подставляется актуальный хеш коммита SourceCraft: для 0.7.8 это был `67ec31d…`; для 0.7.9 — коммит, на который указывает обновлённый фид); размеры и SHA‑256 обязательны и проверяются агентом до старта и после загрузки. Ветка `main` в SourceCraft RAW не работает (нужен хеш коммита).
- `minVersion` — минимальная версия, с которой разрешено обновление; `version`/`fwVersionNumber` — версия и число для Яндекса.
- Файлы `smartpc-manifest.json` в `releases/firmware-<ver>/` и `updates/firmware.json` должны совпадать по `version`, `sha256`, `size`, `segments`; отличаются только URL (в релизе — относительные, в фиде — абсолютные).
- **Первый переход на 0.7.x с 0.5.0–0.6.0 — только по USB** (старые прошивки не принимают OTA по TCP). Начиная с 0.7.0 обновление идёт по USB (если подключён) или по Wi‑Fi (донгл на зарядке). **0.7.3+:** `reconnected`/`OTA done` — только по новому соединению после ребута.

## `updates/agent.json`

```json
{
  "schemaVersion": 1,
  "version": "0.7.11",
  "releasedAt": "2026-12-31T…",
  "notes": "…",
  "setup_url": "https://sourcecraft.dev/api/attachments/<id>",
  "setup_fallback_url": "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/agent-0.7.11/SmartPC-Setup-0.7.11.exe",
  "setup_size": 62855391,
  "setup_sha256": "e7060525ed6f88b875ee08e512067c8c8934d741db2e95a669cf9996fa27978b",
  "exe_url": "https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/<commit>/releases/agent-0.7.11/SmartPC.exe",
  "exe_size": 67554353,
  "exe_sha256": "edfa1e54aa370372d3d1571a0e6034caa32a65f63eb693c6eee49eea5f12cef3"
}
```

- `setup_url`/`setup_size`/`setup_sha256` — установщик (обязательны; `setup_size` — 1 МиБ…160 МиБ, реальный Setup ~63 МБ). В 0.7.9+ `setup_url` — **ассет релиза SourceCraft** (`sourcecraft.dev/api/attachments/<id>` → 302 → подписанный `storage.yandexcloud.net`).
- **`setup_fallback_url`** (новое необязательное поле в 0.7.9) — запасной URL Setup, **абсолютный https, ≤500 символов, без пробелов в раскодированной строке**; если поле задано некорректно — **фид отвергается**. В 0.7.9+ — GitHub raw (`.../releases/agent-0.7.10/SmartPC-Setup-0.7.10.exe`). При сбое основного зеркала загрузчик переключается на запасной URL **с нуля**.
- `exe_url`/`exe_size`/`exe_sha256` — отдельный `SmartPC.exe` (**необязательны**, но если `exe_url` указан — все три поля обязательны); `exe` агентом не скачивается, `exe`‑фолбэка нет; `exe_url` — SourceCraft RAW. `notes` — необязательно, ≤2000 символов; `schemaVersion=1`; `version` — строгий semver `x.y.z`. Неизвестные поля игнорируются. Фид агента — не больше 64 КиБ; таймаут запроса фида — 8 с; оба фида запрашиваются параллельно.
- **Лимиты 500 символов / без пробелов относятся только к полям фида** (`setup_url`, `setup_fallback_url`, `exe_url` и т. п.). **Редиректы** (подписанный `storage.yandexcloud.net`‑URL длиной ~531 символ с `%20` в `response-content-disposition`) валидируются по `Uri`: абсолютный https + хост, ≤5 хопов; лимит длины на них **не** распространяется (M1, исправлено в 0.7.9; в 0.7.8 длинный подписанный redirect отклонялся как «небезопасный»). `HEAD` не используется (у `api/attachments/<id>` он 404): перед сегментами выполняется GET‑проба `Range: bytes=0-0`.
- Агент сравнивает `version` со своей версией; при более новой — предлагает «Обновить агент». **Установка — только по нажатию кнопки и после подтверждения в окне** (тихой автоматической установки нет). Агент скачивает `SmartPC-Setup-<ver>.exe` загрузчиком `SetupDownloader` (см. ниже) в `%LOCALAPPDATA%\SmartPC\updates`, проверяет размер и SHA‑256 и запускает установщик тихо: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` через `ShellExecute` с `runas` — Windows показывает запрос UAC. Установщик (0.7.6+) останавливает старую службу, обновляет файлы, перезапускает службу и запускает новый трей; данные в `C:\ProgramData\SmartPC` сохраняются. Отмена UAC/ошибка до запуска — установленная версия не меняется; непроверенные временные файлы удаляются. Если версия в фиде равна установленной — обновление агента не предлагается.
- **Проверка:** `Invoke-WebRequest`/`curl` (GET) по обоим фидам (GitHub raw), по `setup_url` (ассет SourceCraft → 302 → storage; проверить, что Range отдаёт 206 и итоговый размер совпадает) и по запасному `setup_fallback_url` (GitHub raw); SHA‑256 скачанных файлов должны совпадать с фидом и с `SHA256SUMS`/`SHA256SUMS.txt` в `releases/…`; `setup_size`/`exe_size` — с фактическими размерами. Для `raw.sourcecraft.tech` нужен хеш коммита; `HEAD` не поддерживается.

## Загрузчик Setup (0.7.9+)

- **Многопоточная Range‑загрузка (`SetupDownloader`):** канал режет одно соединение до ~100–200 КБ/с, поэтому Setup (~62,8 МБ) качается **2–6 параллельными Range‑сегментами** (число = ceil(размер / 16 МиБ); для 62 851 677 Б — **4 потока**). Каждый сегмент — в свой временный файл (`…exe.m<зеркало>.p<i>`), докачка с текущей длины (повтор запрашивает `Range: bytes=<начало+уже_скачано>-<конец>`), до **3 попыток** на запрос с backoff (1 с / 2 с), **idle‑таймаут 60 с** на запрос без байт, общий дедлайн **15 минут**.
- **Проба Range:** `GET Range: bytes=0-0`; **206 → многопоточно**, **200 → один поток** (сервер игнорирует Range; докачка тогда с нуля).
- **Свежий 302 на каждый запрос:** подписанный S3‑URL живёт ~60 с и не кэшируется — **каждый Range‑запрос и каждый повтор снова идут через исходный URL** (`api/attachments/<id>` или GitHub raw), Range сохраняется на каждом хопе; редиректы только HTTPS, ≤5 хопов.
- **Fallback:** загрузчик идёт по URL по порядку (`setup_url` → `setup_fallback_url`); при сбое зеркала — **следующий URL с нуля** (временные файлы зеркала удаляются).
- **Склейка и проверка до `Move`:** сегменты склеиваются в `…exe.part`, проверяются **размер и SHA‑256** по фиду, и только потом файл переименовывается в `SmartPC-Setup-<версия>.exe`; при любой ошибке временные файлы удаляются; уже проверенный файл переиспользуется (кэш, без сети).
- **Прогресс в UI:** `IProgress<(Done, Total)>` из загрузчика → строка статуса **«Скачивание: NN% (X,Y / 62,8 МБ)»** (EN `Downloading: NN% (X / Y)`), не чаще ~5 раз/с (порог 200 мс; финальные 100% показываются всегда), значения монотонно растут. OTA‑полоса/подпись не затрагиваются.
- **В замере на канале автора** многопоточная загрузка дала ~745 КБ/с (ориентир, не гарантия). **Живой тест 0.7.9→0.7.10 пройден** (31.12.2026, 20:16–20:18: SourceCraft asset `api/attachments/158806814832509449`, `parts=4 multi=1`, 88,6 с (~709 КБ/с), `mirrors=2`, не fallback; установка; `config.json` сохранён; exe `af66a883…`; `serviceVersion 0.7.10`; m2 подтверждён — без «Доступно…»). **Живой тест 0.7.10→0.7.11 пройден** (31.12.2026, 20:33:43–20:35:55: SourceCraft asset `api/attachments/158819791891643273`, `parts=4 multi=1`, 97,8 с; сегмент p2 подвис → докачка/idle-таймаут сработали; не fallback; установка; `config.json` сохранён; exe `edfa1e54…`; `serviceVersion 0.7.11`; fw 0.7.5; авточек без ошибок). **Новые формулировки в живом диалоге 0.7.11 ещё не сняты** (трей после установки запущен elevated) — проверены тестами и ревью; живой диалог — при следующем открытии вкладки «Обновление».

## «Обновить агент из файла…» (0.7.9+)

- Новая кнопка: выбрать уже скачанный `SmartPC-Setup-*.exe` → SHA‑256 считается локально → сравнение с **последней записью фида агента** (версия, размер, контрольная сумма):
  - **совпадает** → подтверждение и запуск тем же `TryLaunch` (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`, UAC/runas);
  - **не совпадает** (фид известен) → отказ, ничего не запускается;
  - **фид недоступен** (офлайн/ошибка) → предупреждение «целостность не проверена» и запуск только после явного подтверждения.
- Кнопка не требует доступного обновления в фиде и не зависит от донгла/OTA. Это способ установить Setup, скачанный вручную из `releases/agent-0.7.11/` (GitHub) или из релиза `v0.7.11` на SourceCraft.

## Как пользоваться в агенте (0.7.9+)

Вкладка **«Обновление»** не содержит строки «Источник», кнопки «Обзор…» и поля-журнала: фиды GitHub уже встроены, а подробности операций пишутся в `agent.log`/`tray.log`. На вкладке:
- текущие версии агента и прошивки, состояние связи (USB/Wi‑Fi), доступность обновлений, прогресс и сообщение о результате/ошибке;
- **«Проверить обновления»** — агент сам запрашивает `updates/agent.json` и `updates/firmware.json`, сравнивает версии и **предлагает** только реально устанавливаемые обновления; скачивание и установка — **только по кнопке**, не автоматически. Проверка выполняется и фоном: трей сам запрашивает фиды через ~15 с после запуска и далее раз в 6 ч (без диалогов и без установки). **m2 (0.7.9):** при ручной проверке на актуальных версиях «Доступно обновление…»/«Что нового» больше не показываются вместе с «Установлена актуальная версия» — только короткое сообщение; «Доступно…» — только для устанавливаемого обновления; «тихо» (без диалога) — только фоновый авточек;
- **«Обновить агент»** — когда в фиде более новая версия агента: скачивает `SmartPC-Setup-<ver>.exe` многопоточным загрузчиком (ассет SourceCraft, запасной GitHub raw; прогресс «Скачивание: NN%»), проверяет размер/SHA‑256 и запускает установку (UAC);
- **«Обновить агент из файла…»** — установка локального `SmartPC-Setup-*.exe` с проверкой SHA‑256 по фиду (см. выше);
- **«Обновить прошивку»** — когда в фиде более новая прошивка: скачивает образ по `app_url`/`full_url` (SourceCraft RAW), проверяет размер/SHA‑256 и передаёт по USB или Wi‑Fi (активный канал; см. ограничения);
- **«Обновить из файла…»** — офлайн-обновление прошивки: `smartpc-*.bin` или локальная папка релиза/`smartpc-manifest.json`; для прошивки — «Переустановить текущую версию» (та же версия), более старые не предлагаются. Установщик агента офлайн ставится вручную (`SmartPC-Setup-0.7.11.exe` из `releases/agent-0.7.11/`) или кнопкой «Обновить агент из файла…»;
- прогресс-бар и подпись остаются видны до ухода с вкладки/сворачивания/закрытия окна (0.7.3+); идущий OTA виден всегда;
- в конце вкладки — секция **«Прошить или восстановить плату»** с **одной кнопкой «Прошить или восстановить плату…»** (0.7.9+; EN “Flash or restore the board…”): она открывает мастер прошивки, где выбирается режим «Новая плата (только что из коробки)» / «Восстановить мою плату (если сопряжена — сопряжение сохранится)». Встроенная прошивка 0.7.5 используется **только** для прошивки платы, не для OTA.

При ошибке сети/фида агент сообщает понятным текстом и не меняет текущую версию; повтор — по кнопке. Автоматической установки без согласия нет: запуск обновления — только по нажатию.

## Сообщения проверки обновлений (0.7.11)

Только тексты (17 значений L10n RU/EN) и один аргумент вызова — логика/поведение не менялись. Каждая строка с версией называет владельца:

- **Агент:** «Агент: установлена последняя версия ({0}).» / “Agent: the latest version is installed ({0}).”; «Агент: доступно обновление {0} (установлена {1}). Нажмите «Обновить агент».» / “Agent: update {0} is available (installed: {1}). Click “Update agent”.”; «Агент: не удалось проверить обновление. Проверьте подключение к интернету и повторите.».
- **Прошивка донгла:** «Прошивка донгла: установлена актуальная версия ({0}).» / “Dongle firmware: the installed version is up to date ({0}).”; «Прошивка донгла: доступно обновление {0}» + «Размер: {1} байт»; «Прошивка донгла готова к обновлению: {0}. Нажмите «Обновить прошивку».» / “Dongle firmware is ready to update: {0}. Click “Update firmware”.”; «Прошивка донгла готова к переустановке: {0}. …»; «Прошивка донгла: в источнике та же версия {0} — она будет установлена заново.»; «Прошивка донгла: донгл не подключён — проверьте подключение и повторите.»; «Прошивка донгла: обновление пока недоступно — установлена старая прошивка, нужен разовый переход (подробности — в README).»; «Прошивка донгла: для обновления нужна версия не ниже {0} (установлена {1}).»; «Прошивка донгла: в источнике версия {0} старше установленной ({1}); обновление не предлагается.»; «Текущая версия прошивки донгла {0} будет установлена заново.»; «Прошивка донгла: эта версия уже установлена ({0}). Выберите другой файл.».
- **Статусная строка:** «Доступно: агент X · прошивка донгла Y»; «Агент и прошивка донгла: установлены последние версии.» / “Agent and dongle firmware: the latest versions are installed.”.
- **Где видно:** строка статуса вкладки «Обновление», детали ручной проверки (сначала строки агента, затем прошивки; порядок и логика m2 не менялись), notice‑сообщения (needDongle/needOta/minVersion), лог `UPDATE check result: …`, подтверждения переустановки/«из файла…», подписи OTA.
## Аккаунт GitHub/SourceCraft, сеть и доверие

- **Аккаунт не нужен ни на GitHub, ни на SourceCraft.** Оба репозитория публичные: фиды `updates/agent.json` и `updates/firmware.json` читаются **анонимно по HTTPS** с `raw.githubusercontent.com`; Setup скачивается анонимно по HTTPS с ассета SourceCraft (`sourcecraft.dev/api/attachments/<id>` → 302 → подписанный `storage.yandexcloud.net`) или с запасного GitHub raw (`setup_fallback_url`); образы прошивки — с SourceCraft RAW. Никакого входа/токена, регистрации или подписки нет.
- **Внешние соединения.** Фоновая проверка (через ~15 с после запуска трея, далее раз в 6 ч) и кнопка «Проверить обновления» — это HTTPS GET за двумя фидами на GitHub; при доступном обновлении (и по кнопке) файлы скачиваются с SourceCraft (Setup — ассет; образ прошивки — `app_url`/`full_url`, в `%TEMP%\SmartPC\ota`). Заголовок запроса — только `User-Agent: SmartPC/<версия>` (из прикладных данных); никакие данные, идентификаторы или токены не отправляются. Остальная сеть агента — резервный канал к собственному донглу (UDP 3232 discovery + TCP 3232/AUTH).
- **Установка только по кнопке.** «Обновить агент» → подтверждение → многопоточное скачивание `SmartPC-Setup-<ver>.exe` в `%LOCALAPPDATA%\SmartPC\updates` → проверка размера и SHA‑256 из `agent.json` → запуск Setup тихо (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`) через `ShellExecute runas`, то есть с запросом **UAC**. UAC — это права администратора Windows, **не вход в GitHub или SourceCraft**. Отмена UAC/ошибка — установленная версия не меняется. Фоновая автопроверка только сообщает о доступном обновлении и ничего не устанавливает. **«Обновить агент из файла…»** сверяет SHA‑256 локального Setup с фидом (совпал → запуск; не совпал → отказ; фид недоступен → предупреждение «целостность не проверена» + явное подтверждение).
- **Модель доверия.** HTTPS + SHA‑256 из того же фида; **Authenticode‑подписи у установщика нет** (и у OTA‑образов прошивки подписи нет). Компрометация GitHub‑ или SourceCraft‑аккаунта/репозитория (или подмена HTTPS) позволила бы подменить фид или Setup; барьер — только диалог подтверждения + UAC. Рекомендации: 2FA и защита обеих организаций, минимум прав у участников.
- **Для РФ / медленный канал.** В 0.7.8 загрузка Setup (~60 МБ) была **однопоточной с общим тайм‑аутом 300 с**; на медленном канале (GitHub raw ~100–140 КБ/с; SourceCraft RAW ~170–200 КБ/с) она могла не уложиться (тайм‑аут) или оборваться (`ResponseEnded`). **Исправлено в 0.7.9:** 2–6 параллельных Range‑сегментов, докачка, idle‑таймаут 60 с, общий дедлайн 15 мин, запасной GitHub raw и прогресс «Скачивание: NN%»; в замере на канале автора — ~745 КБ/с (ориентир, не гарантия). Если канал всё же не даёт скачать Setup — установите 0.7.9 вручную из `releases/agent-0.7.9/` (GitHub) или из релиза `v0.7.9` на SourceCraft; автообновление не обязательно, «Обновить из файла…»/«Обновить агент из файла…» сохранены. **Живой тест 0.7.9→0.7.10 пройден** (31.12.2026, 20:16–20:18: SourceCraft asset, `parts=4 multi=1`, 88,6 с (~709 КБ/с), не fallback; установка; `config.json` сохранён; exe `af66a883…`; `serviceVersion 0.7.10`; m2 подтверждён). **Живой тест 0.7.10→0.7.11 пройден** (31.12.2026, 20:33:43–20:35:55: SourceCraft asset, `parts=4 multi=1`, 97,8 с, не fallback; установка; `config.json` сохранён; exe `edfa1e54…`; `serviceVersion 0.7.11`; fw 0.7.5).

## Как выпустить обновление

1. **Прошивка:** поднять версию в `firmware/alice_idf/CMakeLists.txt` (`PROJECT_VER`, `PROJECT_VER_NUMBER` = major*100+minor*10+patch; minor/patch ≤ 9), собрать, выпустить `releases/firmware-<ver>/` (`scripts/build_firmware_full.py`, `scripts/ota_release_selftest.py --release-dir …`), принять ревью.
2. **Агент:** поднять `agent/VERSION`, встроить актуальный full‑образ прошивки (`agent/src/AlicePC.Core/Assets/Firmware/smartpc-full-<ver>.bin` + `smartpc-manifest.json`), прогнать тесты (`tools\dotnet8\dotnet.exe test …`), собрать `agent/build.ps1` → `output\agent_release_<ver>\`, принять ревью.
3. **Скопировать релизы в репозитории** (GitHub и зеркало SourceCraft — одинаковый набор файлов в `releases/`):
   - `releases/firmware-<fw-ver>/`: `smartpc-<fw-ver>.bin`, `smartpc-full-<fw-ver>.bin`, `smartpc-<fw-ver>_bootloader.bin`, `smartpc-<fw-ver>_partition_table.bin`, `smartpc-manifest.json`, `SHA256SUMS`;
   - `releases/agent-<agent-ver>/`: `SmartPC-Setup-<agent-ver>.exe`, `SmartPC.exe`, `README.md`, `SHA256SUMS.txt`, `THIRD-PARTY-NOTICES.txt`.
4. **Опубликовать Setup как ассет релиза SourceCraft:** создать релиз `v<agent-ver>` в SourceCraft и загрузить `SmartPC-Setup-<agent-ver>.exe` (при необходимости — `smartpc-<fw-ver>.bin`, `smartpc-full-<fw-ver>.bin` + автоархивы исходников). Получить постоянный URL ассета `https://sourcecraft.dev/api/attachments/<id>` — он идёт в `setup_url` (редирект 302 на подписанный `storage.yandexcloud.net`, поддерживает Range 206).
5. **Обновить фиды:**
   - `updates/firmware.json` — скопировать манифест и заменить `full_url`/`app_url` на абсолютные `https://raw.sourcecraft.tech/raw/sultanovhomelab/smart-pc-on-dongle/<commit>/releases/firmware-<fw-ver>/…` (нужен хеш коммита SourceCraft); остальные поля (`version`, `sha256`, `size`, `segments`, `ota`, `notes`) — из манифеста; GitHub `releases/` остаётся копией для ручного скачивания;
   - `updates/agent.json` — `version`, `notes`, `setup_url` (ассет SourceCraft `https://sourcecraft.dev/api/attachments/<id>`), `setup_fallback_url` (GitHub raw на `releases/agent-<agent-ver>/SmartPC-Setup-<agent-ver>.exe`; абсолютный https ≤500, без пробелов), `setup_size`, `setup_sha256`, `exe_url` (SourceCraft RAW), `exe_size`, `exe_sha256`.
6. **Проверить** SHA/размеры: `SHA256SUMS` (прошивка, 5 файлов), `SHA256SUMS.txt` (агент, 4 файла), `setup_sha256`/`exe_sha256`, `size`/`app_size`/`segments` фида; затем `Invoke-WebRequest` (GET) по фидам на GitHub, по `setup_url` (ассет → 302 → storage; Range должен вернуть 206), по `setup_fallback_url` и по `app_url`/`full_url` (SourceCraft RAW; хеш коммита должен существовать).
7. **Обновить** `CHANGELOG.md`, `README.md` (версии, «Что нового»), при необходимости `docs/known-issues.md`; `PUBLISH_CHECKLIST.md` — актуальные SHA.
8. `git add -A && git commit -m "Publish agent <agent-ver>"`; опубликовать в **оба** репозитория (`git push origin main --tags` — GitHub, `git push sourcecraft main --tags` — SourceCraft); создать GitHub Release `v<agent-ver>`: заметки — в тело релиза (`--notes-file`), а **установщик `SmartPC-Setup-<agent-ver>.exe` приложить ассетом к GitHub Release** — так GitHub показывает число скачиваний (`gh release upload v<agent-ver> releases/agent-<agent-ver>/SmartPC-Setup-<agent-ver>.exe --repo SultanovHomeLab/smart-pc-on-dongle`); файлы в `releases/` при этом остаются. При необходимости обновить релиз SourceCraft (вложения: `SmartPC-Setup-<ver>.exe`, `smartpc-<fw-ver>.bin`, `smartpc-full-<fw-ver>.bin`). Push/тег/Release выполняет сопровождающий.
9. **Откат:** старые `releases/…` не удалять (кроме случая, когда версия заменена по решению сопровождающего — тогда она остаётся в истории git); чтобы откатить предложение, вернуть `updates/*.json` на прежнюю версию отдельным коммитом (или пометить фид как `channel` не тот — клиент читает `channel: stable`). Уже установленные версии не откатываются автоматически (агент не предлагает более старую версию; ручной откат — «Обновить из файла…» с образом той же/новой версии или переустановка).
10. **Важно:** фиды — в GitHub (`main`), файлы — в обоих репозиториях; `setup_url` — ассет SourceCraft (`/api/attachments/<id>`), `setup_fallback_url` — GitHub raw; URL прошивки и `exe_url` — SourceCraft RAW с конкретным хешем коммита (ветка `main` в SourceCraft RAW не работает). Менять org/репо/коммит — заменить URL в фидах; адрес фидов в агенте задан одной константой в исходниках (`GitHubUpdate.cs`, см. `agent/README.md`). GitHub — витрина и зеркало исходников/фидов; SourceCraft — зеркало и источник файлов для автообновлений. **Порядок выпуска 0.7.11:** сначала загрузить Setup в SourceCraft Release и получить URL ассета, затем обновить `updates/agent.json` (ассет + GitHub‑raw fallback), `updates/firmware.json` (SourceCraft RAW на коммит с фидами), закоммитить/запушить в оба репозитория, после чего — GitHub Release и тег.

## Безопасность фидов

- Только **HTTPS**: фиды — `raw.githubusercontent.com`/`github.com`, Setup — `sourcecraft.dev` (ассет) → 302 → `storage.yandexcloud.net` и запасной `raw.githubusercontent.com`, образы/`exe` — `raw.sourcecraft.tech`; HTTP и редиректы на HTTP агент отклоняет.
- **Редиректы** проверяются по `Uri` (https + хост), ≤5 хопов; **лимит 500 символов и запрет пробелов применяются только к полям фида** (`setup_url`, `setup_fallback_url`, `exe_url`), а не к подписанным redirect‑URL (M1, 0.7.9): длинный (с `%20`) `storage.yandexcloud.net`‑URL допустим и не считается небезопасным.
- **SHA‑256 в фиде — контроль целостности, не подпись**; доверие — к обоим репозиториям/организациям (GitHub `SultanovHomeLab`, SourceCraft `sultanovhomelab`) и TLS. Компрометация любого из репозиториев/аккаунтов (или подмена HTTPS) позволяет предложить подменённый фид/Setup/образ; используйте 2FA и защиту организаций.
- **Authenticode‑подписи нет** ни у установщика, ни у OTA‑образов прошивки; **аккаунт/токен не нужен ни на GitHub, ни на SourceCraft** (анонимный HTTPS); из прикладных данных в запросе — только `User-Agent: SmartPC/<версия>`.
- Размеры и таймауты ограничены (фид ≤64 КиБ, запрос фида 8 с; Setup — до 160 МиБ, 3 попытки/backoff, idle 60 с, дедлайн 15 мин); установщик агента запускается только по нажатию пользователя (UAC); «Обновить агент из файла…» при известном фиде отказывает при несовпадении SHA‑256; образ прошивки проверяется до старта и после загрузки (size/SHA‑256/версия/сегменты), OTA‑слот и rollback защищают от неудачной прошивки.
- **Не** храните в фидах секреты/токены; в `config.json` и логах — ничего публичного.

## История ограничений

- **0.7.8:** Setup загружался **одним потоком с общим тайм‑аутом 300 с**; на медленном канале тайм‑аут или обрыв (`ResponseEnded`) — живой тест 0.7.7→0.7.8 «кнопкой» не прошёл, 0.7.8 установлен вручную. **Исправлено в 0.7.9** (многопоточный Range, докачка, idle 60 с, дедлайн 15 мин, fallback, прогресс).
- **0.7.9 / 0.7.10:** оба проверены **headless** (751 тест, 3 прогона); **живой тест самообновления 0.7.9→0.7.10 пройден (31.12.2026, 20:16–20:18):** SourceCraft asset `api/attachments/158806814832509449`, `parts=4 multi=1`, 88,6 с (~709 КБ/с), `mirrors=2`, не fallback; установка; `config.json` сохранён; exe `af66a883…`; `serviceVersion 0.7.10`; m2 подтверждён (после обновления ручная проверка без «Доступно…»). **0.7.11** — 0.7.10 + ясные формулировки проверки обновлений (только тексты; 753 теста ×3); **живой тест 0.7.10→0.7.11 пройден (31.12.2026, 20:33:43–20:35:55):** SourceCraft asset `api/attachments/158819791891643273`, `parts=4 multi=1`, 97,8 с (сегмент p2 подвис → докачка/idle-таймаут сработали), не fallback; установка; `config.json` сохранён; exe `edfa1e54…`; `serviceVersion 0.7.11`; fw 0.7.5; авточек без ошибок. **Новые формулировки в живом диалоге 0.7.11 ещё не сняты** (трей после установки запущен elevated) — проверены тестами и ревью; живой диалог — при следующем открытии вкладки «Обновление»; UAC-окно отдельно не проверялось (UAC в системе отключён).
