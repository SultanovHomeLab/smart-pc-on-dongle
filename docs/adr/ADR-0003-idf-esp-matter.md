# ADR-0003: ESP-IDF и esp-matter из исходников вместо Arduino

## Статус
Accepted (2026-12-28)

## Контекст
Arduino-ядро `esp32:esp32` 3.3.10 содержит предкомпилированный esp-matter 1.4.1.
В нём `BasicInformation.VendorName`, `ProductName` и `SoftwareVersion` — managed-internal
атрибуты: запись через `esp_matter::attribute::update` после `Matter.begin()` не меняет
то, что видит контроллер. Подмена `DeviceInstanceInfoProvider` до инициализации стека
в Arduino приводит к `abort()` (`GetDeviceInstanceInfoProvider()`), а после
инициализации `BasicInformation` уже создан. В результате «Дом с Алисой» показывал
`Тест-вендор`, `Тест-продукт`, версию 0, а тип определялся как «другое устройство»;
медиа-кластеры приходилось объявлять вручную, без штатных обработчиков.

Нужна сборка, в которой метаданные устройства задаются штатно, а кластеры и
обработчики можно сопровождать и расширять.

## Рассмотренные варианты
1. Остаться на Arduino и искать обходные пути для managed-атрибутов.
   Отклонено: хрупко, зависит от внутренностей предкомпилированной библиотеки.
2. Полный git-клон esp-matter и connectedhomeip с `install.sh` и host-инструментами.
   Отклонено из-за практических ограничений: медленная сеть (GitHub ~100 КБ/с),
   гигабайты исходников и длинная сборка host-tools, которые для прошивки не нужны.
3. ESP-IDF и официальный managed-компонент `espressif/esp_matter` из реестра
   Espressif. Выбрано.

## Решение
- Прошивка ведётся в `firmware/alice_idf` на ESP-IDF **v5.5.5** (релизный архив с
  подмодулями; SHA-256 `48fffe90304573ef366bda06e38c92fd65c6f3636d785ce103ff82e4647964c8`;
  коммит `ff1bac0aeecdd2b797b9c3a558c6bd03629bc013`).
- esp-matter поставляется managed-компонентом **`espressif/esp_matter` 1.5.1**
  (Matter 1.5.1; esp-matter commit `f6dd6eace921ea05bc63dfa957a2486cf1dfb106`,
  connectedhomeip commit `b87051a95fc110c0cfbac278f232df55c89866de`). В архиве
  компонента есть и esp-matter, и исходники connectedhomeip, необходимые для ESP32.
  Версия зафиксирована в `main/idf_component.yml`; транзитивные версии — в
  `dependencies.lock` (включая IDF 5.5.5 и `espressif/esp_matter` 1.5.1).
  В реестре также доступно переиздание `1.5.1~1` (собрано из release/v1.5 HEAD
  `669d4a902e…`, connectedhomeip `2bb86b0e52`, README рекомендует IDF 5.5.5).
  Оно проверено вручную и оставлено как кандидат на плановое обновление; сборка и
  работа проверены на 1.5.1 с IDF 5.5.5.
- Компоненты собираются из исходников в `managed_components/`. Этот каталог
  генерируется Component Manager, игнорируется git и восстанавливается по lock-файлу.
  `managed_components` не патчим: при необходимости код esp-matter заменяется
  локальным компонентом или оформляется как отдельный проект.
- Метаданные: `CONFIG_CUSTOM_DEVICE_INSTANCE_INFO_PROVIDER=y`, собственный
  `DeviceInstanceInfoProvider` регистрируется через
  `esp_matter::set_custom_device_instance_info_provider()` **до** `esp_matter::start()`.
- Версия прошивки задаётся в `firmware/alice_idf/CMakeLists.txt`:
  `PROJECT_VER_NUMBER` → `SoftwareVersion`, `PROJECT_VER` → `SoftwareVersionString`
  (через `esp_app_desc_t`).
- Идентификаторы для тестового устройства: Vendor ID `0xFFF1` (тестовый),
  Product ID `0x8001`; дискриминатор и passcode — тестовые (в 0.5.0+ — **1443** и **59371482**;
  QR `MT:-24J0S0.038Y617P910`, ручной код `12863436235`; в первых сборках были 3840 и 20202021 — не используются).
- OTA отключён (см. ADR-0002). Один factory-раздел 0x380000, NVS 64 КБ.
  **Обновление (0.3.0+):** OTA включён — два OTA-слота по 1,875 МБ (`ota_0` 0x20000, `ota_1` 0x200000),
  `otadata` 0x1A000; rollback и безусловная валидация через 15 с; приём по USB CDC, с 0.7.0 — и по AUTH-TCP/Wi‑Fi.
  Разовый переход на OTA-таблицу — через ROM (BOOT+RESET), далее — OTA. См. [architecture.md](../architecture.md).

## Последствия
- Arduino-скетчи (`firmware/matter_probe`, `firmware/matter_tv_probe`) остаются
  историческим стендом и запасным вариантом; каноническая прошивка — IDF-проект.
- Появляется собственный код метаданных, штатные обёртки кластеров и возможность
  добавлять обработчики медиа-кластеров.
- Цена: локальный тулчейн ESP-IDF (~2 ГБ исходников и сотни МБ инструментов в
  `tools/`), длительная первая сборка Matter; host-инструменты (`chip-tool`) в этот
  набор не входят и при необходимости ставятся отдельно.
- Обновление версий выполняется осознанно: заменить версию в `idf_component.yml`/
  обновить IDF, пересобрать и проверить прошивку и сопряжение.
