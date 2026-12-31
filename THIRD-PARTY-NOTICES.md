# Third-party notices / Уведомления о сторонних компонентах

Проект **Home Lab / Smart PC On Dongle** (агент Smart PC, прошивка донгла, скрипты, документация) распространяется под **Apache License 2.0**, Copyright 2026 Home Lab (см. [LICENSE](LICENSE)).

Ниже перечислены сторонние компоненты, используемые при сборке, в поставке или в разработке. Полные тексты лицензий — по ссылкам и в исходных репозиториях компонентов. Перечисление не меняет условий лицензий этих компонентов.

## 1. Входит в поставляемые файлы

### `SmartPC-Setup-<ver>.exe` / `SmartPC.exe` (Windows-агент)

| Компонент | Лицензия | Где |
|---|---|---|
| .NET 8 Runtime / Windows Desktop Runtime (Microsoft Corporation) — self-contained `win-x64` | MIT | https://github.com/dotnet/runtime/blob/main/LICENSE.TXT |
| System.IO.Ports, System.Management, System.ServiceProcess.ServiceController, System.IO.Pipes.AccessControl (.NET Foundation / Microsoft) | MIT | https://github.com/dotnet/runtime/blob/main/LICENSE.TXT |
| Иконки приложения/трея, изображения мастера (`agent/src/AlicePC.App/Assets/*`) | собственные работы проекта (Apache‑2.0) | сгенерированы инструментом проекта; сторонние шрифты/картинки не встраиваются |

Служба и трей используют системные библиотеки Windows и системные шрифты (Segoe UI и т. п.); шрифты не распространяются вместе с проектом.

### Прошивка донгла (`releases/firmware-<ver>/`, сборка `firmware/alice_idf`)

| Компонент | Лицензия | Примечание |
|---|---|---|
| **ESP-IDF 5.5.5** (Espressif Systems) | Apache‑2.0 | https://github.com/espressif/esp-idf |
| **esp-matter 1.5.1** (Espressif) | Apache‑2.0 | managed-компонент `espressif/esp_matter`; содержит исходники Matter |
| **Matter / connectedhomeip** (Connectivity Standards Alliance) | Apache‑2.0 | входит в состав esp-matter; https://github.com/project-chip/connectedhomeip |
| **TinyUSB** (в составе `espressif/esp_tinyusb` 2.4.0, tinyusb 0.21.0~6) | MIT | https://github.com/hathach/tinyusb |
| **mbedTLS** (в составе ESP-IDF/CHIP) | Apache‑2.0 (либо GPL‑2.0+ по выбору, используется Apache‑2.0) | https://github.com/Mbed-TLS/mbedtls |
| **lwIP** (в составе ESP-IDF) | BSD‑3‑Clause | https://savannah.nongnu.org/projects/lwip/ |
| **nanopb** (в составе CHIP/esp-matter) | zlib | https://github.com/nanopb/nanopb |
| **Pigweed** и другие подкомпоненты connectedhomeip | Apache‑2.0 (преимущественно; см. лицензии компонентов) | поставляются как часть managed-компонентов |
| **ESP-IDF bootloader / FreeRTOS / newlib / SPI‑Flash / Wi‑Fi/BLE-библиотеки** (Espressif) | Apache‑2.0 (и BSD/MIT для отдельных подкомпонентов) | см. лицензии ESP-IDF |

`managed_components/` не коммитится, а генерируется Component Manager по `firmware/alice_idf/main/idf_component.yml` и `dependencies.lock`; полные тексты лицензий и `LICENSE`/`NOTICE` компонентов находятся в них после сборки. Собственные исходники прошивки — в `firmware/alice_idf/` (Apache‑2.0).

### Скрипты (`scripts/`) — не входят в поставку пользователю

| Компонент | Лицензия | Примечание |
|---|---|---|
| Python 3 (stdlib) | PSF License | запуск скриптов |
| **segno** (генерация QR) | BSD‑3‑Clause | https://github.com/heuer/segno |
| **Pillow** (PIL) | HPND (Historical Permission Notice and Disclaimer) | https://python-pillow.org/ |
| **zxing-cpp** (проверка декодирования QR, опционально) | Apache‑2.0 | https://github.com/zxing-cpp/zxing-cpp |
| **pyserial** (монитор/отправка в COM-порт) | BSD‑3‑Clause | https://github.com/pyserial/pyserial |

Эти пакеты ставятся локально (`tools/venv` или ваш venv) и не распространяются в `releases/`.

## 2. Только для сборки/тестов (не входят в поставку)

| Компонент | Лицензия | Примечание |
|---|---|---|
| **.NET 8 SDK** (Microsoft) | MIT | сборка агента; локально в `tools/dotnet8` |
| **xUnit**, **Microsoft.NET.Test.Sdk**, `xunit.runner.visualstudio` | Apache‑2.0 / MIT | только тесты агента |
| **Inno Setup 6** (jrsoftware.org) | Inno Setup License | компиляция установщика; https://jrsoftware.org/isinfo.php |
| **ESP-IDF tools** (XTensa GCC, CMake, Ninja, Python-окружение и др.) | соответствующие лицензии инструментов | локально в `tools/` |
| **esptool** (Espressif) | **GPL‑2.0** | **внешний** инструмент для ручной прошивки через ROM (не встраивается в прошивку/агент, не входит в репозиторий и поставку; при необходимости ставится пользователем отдельно: `pip install esptool`). См. https://github.com/espressif/esptool |

## 3. Товарные знаки и экосистемы

- **Matter**, **Matter over Wi‑Fi**, логотипы Connectivity Standards Alliance — товарные знаки CSA; проект не сертифицирован CSA и не использует логотипы сертификации.
- **«Дом с Алисой», «Яндекс», «Алиса»**, **Yandex Home** — товарные знаки их правообладателей; проект не аффилирован с Яндексом и не является официальным устройством Яндекса.
- **Windows**, **.NET** — товарные знаки Microsoft Corporation.
- **ESP32**, **ESP-IDF**, **ESP32‑S3** — товарные знаки Espressif Systems.
- Названия других продуктов упомянуты только для идентификации.

## 4. Лицензия проекта

Исходный код, документация, скрипты, изображения карточки/QR, собранные релизы (в пределах прав проекта) — **Apache License 2.0**, Copyright 2026 Home Lab. Полный текст — [LICENSE](LICENSE).

При распространлении изменённых файлов по Apache‑2.0 сохраняйте уведомления об авторских правах и указывайте, что файлы изменены. Сторонние компоненты остаются под своими лицензиями (см. выше). Уведомления в этом файле предоставлены для соблюдения лицензионных требований сторонних компонентов; они не изменяют условия лицензий.
