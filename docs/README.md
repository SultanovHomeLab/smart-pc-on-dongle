# Документация

Публичная документация проекта **Home Lab / Smart PC On Dongle** (агент Smart PC 0.7.16, прошивка 0.7.8). Внутренние заметки разработки в репозиторий не входят.

| Документ | О чём |
|---|---|
| [../README.md](../README.md) | Главный документ: что это, что купить, установка, прошивка платы, настройка ПК, сопряжение, режимы, обновления, FAQ, разработка (RU+EN). |
| [../CHANGELOG.md](../CHANGELOG.md) | История версий: агент 0.5.0→0.7.16, прошивка 0.5.0→0.7.8; исправления, изменения, известные ограничения. |
| [../agent/README.md](../agent/README.md) | Руководство по агенту Smart PC: вкладки, установка, сопряжение, OTA и автообновление, прошивка платы, настройки системы, логи/конфиг, безопасность, сборка. |
| [../firmware/alice_idf/README.md](../firmware/alice_idf/README.md) | Прошивка донгла: железо, эндпоинты, сборка ESP-IDF, разделы Flash, OTA, LED, отладка. |
| [protocol.md](protocol.md) | Протокол `@A|` v2: транспорт, команды, события, журнал событий донгла (`@A|JOURNAL`/ACK, `first_seq`/полнота батча, порядок `HELLO+STATE→JOURNAL`, HELLO после resume; 0.7.7+/0.7.14+), состояния, OTA (USB и Wi‑Fi), Wi‑Fi/AUTH, управление сопряжением, B1. |
| [architecture.md](architecture.md) | Архитектура: компоненты, потоки данных, модель доверия, сборка и публикация. |
| [yandex-integration.md](yandex-integration.md) | Как устройство выглядит и работает в «Доме с Алисой»; версия/кэш, уведомления, пересопряжение, ограничения. |
| [updates.md](updates.md) | Автообновление: фиды `updates/agent.json`, `updates/firmware.json` на GitHub; 0.7.9+ — многопоточный Range‑загрузчик Setup (ассет SourceCraft + запасной GitHub raw `setup_fallback_url`), «Обновить агент из файла…», M1/m2; как выпустить обновление и проверить фиды. |
| [known-issues.md](known-issues.md) | Известные проблемы и ограничения, что исправлено, что не проверялось; безопасность и принятые риски. |
| [adr/](adr/) | Архитектурные решения: [0001 Matter over Wi‑Fi](adr/ADR-0001-matter-first.md), [0002 обновления через ПК-агент](adr/ADR-0002-usb-agent-updates.md), [0003 ESP-IDF + esp-matter](adr/ADR-0003-idf-esp-matter.md), [0004 USB HID + WOL + Windows-агент](adr/ADR-0004-usb-hid-wol-agent.md). |
| [../PUBLISH_CHECKLIST.md](../PUBLISH_CHECKLIST.md) | Служебный чеклист публикации: состав, санитизация, SHA, шаги push/Releases. **В репозиторий входит** как памятка сопровождающему; секретов не содержит. |

## С чего начать

- **Пользователю:** [главный README](../README.md) → раздел «Быстрый старт»; затем [yandex-integration.md](yandex-integration.md) и [known-issues.md](known-issues.md).
- **Разработчику прошивки:** [firmware/alice_idf/README.md](../firmware/alice_idf/README.md), [protocol.md](protocol.md), [architecture.md](architecture.md), [ADR-0003](adr/ADR-0003-idf-esp-matter.md), [ADR-0004](adr/ADR-0004-usb-hid-wol-agent.md).
- **Разработчику агента:** [agent/README.md](../agent/README.md), [protocol.md](protocol.md), [updates.md](updates.md), [architecture.md](architecture.md).
- **Сопровождающему релизы:** [updates.md](updates.md), [PUBLISH_CHECKLIST.md](../PUBLISH_CHECKLIST.md), [CHANGELOG.md](../CHANGELOG.md).

## Лицензия и благодарности

Код — Apache License 2.0, Copyright 2026 Home Lab ([LICENSE](../LICENSE)); сторонние компоненты — [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md). «Дом с Алисой», «Яндекс», «Алиса» — товарные знаки их правообладателей; проект не аффилирован с Яндексом. Проект любительский (DIY): тестовые VID/PID/DAC, без сертификации CSA и без подписи образов.
