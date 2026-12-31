cmake_minimum_required(VERSION 3.16)

# Версия для Matter:
#   SoftwareVersion       -> PROJECT_VER_NUMBER (целое)
#   SoftwareVersionString -> PROJECT_VER (esp_app_desc.version)
# Оба значения должны быть заданы до project(). Меняем версию только здесь.
# 0.7.0: OTA по Wi‑Fi (по AUTH-TCP; те же кадры @A|OTA|…, что по USB) +
# ниты 0.6.0 (N4 атомарный claim RESET, N5 таймер до ok, N2 мёртвые TINYUSB_DESC_*).
# 0.7.1: m1 (a/b/c) ревью 0.7.0 — OTA по Wi‑Fi: (a) первый BEGIN после обрыва TCP
# обрабатывается сразу; (b) эпоха клиента в ota_msg_t — старые from_net-строки отбрасываются;
# (c) close во время BEGIN/esp_ota_begin ловится до READY; N5 комментарий alice_net.c;
# N6 reason обрыва в OTA_NET_ABORT. USB OTA/PAIR/RESET/B1/SELECT — без изменений.
# 0.7.2: @A|PAIR|OPEN на уже сопряжённом донгле (fabrics>0) → ERR cmd=PAIR
# reason=commissioned: BLE после коммиссионинга штатно выключен (CONFIG_USE_BLE_ONLY_FOR_
# COMMISSIONING), окно не открываем/не вызываем OpenBasicCommissioningWindow, ребута нет;
# пересопряжение — RESET|PAIRING (ребут → авто-окно 15 мин с BLE-рекламой). Стек USB
# RX-задачи 4096→8192: OPEN из USB-задачи (и на несопряжённом после истечения окна) больше
# не переполняет стек. OTA/остальное без изменений.
# 0.7.3: @A|PAIR|CLOSE на несопряжённом по USB стабильно ребутил донгл (0.7.2,
# даже со стеком usb 8192) — OPEN/CLOSE окна сопряжения вынесены в CHIP-поток
# (PlatformMgr().ScheduleWork + семафор, ожидание ≤1.5 с; ответ агенту как раньше).
# GET — как прежде. Сохранено: fabrics>0 OPEN → ERR commissioned; fabrics=0 OPEN →
# ok|window=1|remaining=900 (идемпотентно); CLOSE → ok|window=0|remaining=0 (идемпотентно,
# BLE-реклама прекращается); ошибки bad_arg|not_ready|internal|commissioned; RESET/B1/OTA/SELECT.
# 0.7.4: только репорт BasicInformation.SoftwareVersion подписанному контроллеру
# после старта/OTA: MatterReportingAttributeChangeCallback(0, BasicInformation::Id,
# SoftwareVersion::Id) в CHIP-задаче через PlatformMgr().ScheduleWork (CHIP-стек-лок держит
# CHIP-задача, свой не берём); попытки 10/25/45/75/120 с от старта Matter, только при fabrics>0,
# логи FW_REPORT; PAIR/OTA/RESET/B1/SELECT/STATE — без изменений.
# 0.7.5 (F2): диагностика причины ребута после Wi-Fi join (см. output\f2_first_wifi_join_report.md):
# esp_reset_reason() на входе в app_main и после esp_matter::start(), логи RESET_REASON <name> raw=<n>
# в первых тиках (1/3/6/10) и reset=<name> raw=<n> в HEAP_FREE_NOW; поведение/протокол/тайминги не
# меняются. Версия 0.7.5/75. (Фикс по результату диагностики — в финальной 0.7.5.)
# Версия в Яндексе — «без точек»: major*100+minor*10+patch (0.7.5 -> 75, 0.7.4 -> 74, 0.7.3 -> 73, 0.7.2 -> 72, 0.7.1 -> 71, 0.7.0 -> 70, 0.6.0 -> 60,
# 0.5.0 -> 50; 0.4.3 -> 43; 1.0.0 -> 100; ведущий ноль числом не показывается;
# ограничение minor/patch <= 9).
set(PROJECT_VER "0.7.5")
set(PROJECT_VER_NUMBER 75)

include($ENV{IDF_PATH}/tools/cmake/project.cmake)

project(alice_matter)

# Как в примерах esp-matter: C++17, оптимизация по размеру, CHIP_HAVE_CONFIG_H.
idf_build_set_property(CXX_COMPILE_OPTIONS "-std=gnu++17;-Os;-DCHIP_HAVE_CONFIG_H;-Wno-overloaded-virtual" APPEND)
idf_build_set_property(C_COMPILE_OPTIONS "-Os" APPEND)
