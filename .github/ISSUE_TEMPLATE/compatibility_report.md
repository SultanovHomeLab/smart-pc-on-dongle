---
name: "Совместимость / Compatibility report"
about: "Расскажите, как Smart PC On Dongle работает в вашей экосистеме умного дома (не Яндекс) / Tell us how Smart PC On Dongle works in your smart-home ecosystem (other than Yandex)"
title: "[Compatibility] <экосистема / ecosystem> — <работает / частично / не работает>"
labels: ["compatibility"]
assignees: []
---

<!--
Спасибо, что проверяете совместимость! / Thank you for testing compatibility!
Пожалуйста, не прикладывайте личные данные: MAC/IP-адреса, SSID, Wi-Fi-токен, логи config.json и полные логи без проверки.
Please do NOT attach personal data: MAC/IP addresses, SSID, the Wi-Fi token, config.json or unredacted full logs.
Логи без личных данных можно приложить файлом или вставить ключевые строки ниже.
-->

## 1. Экосистема / Ecosystem

- **Приложение/экосистема и версия** (например, Home Assistant 2026.x, Apple Home / iOS 19, Google Home, SmartThings, Aqara Home, VK Умный дом, «Мой умный дом»):
  - RU:
  - EN:
- **Платформа/хаб/координатор** (ОС и версия, модель хаба/станции, версия приложения, Thread/Wi‑Fi):
  - RU:
  - EN:
- **Версия прошивки донгла** (видно на вкладке «Статус» агента или в `@A|HELLO|fw=…`; например 0.7.5):
  - RU:
  - EN:
- **Версия агента Smart PC** (например 0.7.10) и версия Windows:
  - RU:
  - EN:

## 2. Результат / Result

- [ ] **Работает / Works** — всё основное (включение, выключение, сон/гибернация, статус, выбор режима)
- [ ] **Частично / Partially** — работает не всё (опишите ниже)
- [ ] **Не работает / Does not work** — устройство не добавляется или не управляется

**Что работает / What works** (отметьте и прокомментируйте):

- [ ] Добавление устройства по QR/коду / Add device by QR/code
- [ ] «Включить» (пробуждение ПК) / Turn on (wake PC)
- [ ] «Выключить» → гибернация / Turn off → hibernate
- [ ] «Выключить» → сон / Turn off → sleep
- [ ] «Выключить» → выключение / Turn off → shut down
- [ ] Статус ПК в приложении (включён/выключен) / PC state in the app
- [ ] Выбор режима переключателями / выбор в Яндекс‑приложении / Mode selection by switches
- [ ] Отображение версии прошивки / Firmware version shown

**Что не работает / What does not work** (опишите подробно: шаги, что ожидали, что получилось):

- RU:
- EN:

## 3. Описание / Description

Подробности: сообщения об ошибках, когда и как воспроизводится, что уже пробовали (пересопряжение, обновление прошивки, перезагрузка хаба и т. п.).

Details: error messages, when and how it reproduces, what you have tried (re‑pairing, firmware update, hub reboot, etc.).

## 4. Логи и скриншоты / Logs and screenshots

Ключевые строки лога/скриншоты (без MAC/IP/токена/SSID). Логи агента: `C:\ProgramData\SmartPC\logs\agent.log`, `dongle.log`; `tray.log` — `%LOCALAPPDATA%\SmartPC\logs\tray.log` (или `C:\ProgramData\SmartPC\logs\tray.log`). Лог донгла по USB — `scripts/serial_monitor.py COM<N> 115200`.

Key log lines/screenshots (no MAC/IP/token/SSID). Agent logs: `C:\ProgramData\SmartPC\logs\agent.log`, `dongle.log`; `tray.log` — `%LOCALAPPDATA%\SmartPC\logs\tray.log` (or `C:\ProgramData\SmartPC\logs\tray.log`).

```
<вставьте сюда / paste here>
```

## 5. Дополнительно / Anything else

- Другие экосистемы, в которых проверяли / Other ecosystems you tested:
- Пожелания / Suggestions:
- Готовы ли помочь с тестами/PR / Willing to help with tests/PRs:

---

> **Оговорка / Disclaimer:** проект DIY, неофициальный, не сертифицирован CSA и не аффилирован с Яндексом/Apple/Google и др. Совместимость с конкретными приложениями может меняться; отчёт пользователя — это опыт, а не гарантия. / DIY, unofficial, not CSA‑certified, not affiliated with Yandex/Apple/Google etc.; a user report is experience, not a guarantee.
