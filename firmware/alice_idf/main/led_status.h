/*
 * led_status.h — индикация состояния AlicePC на встроенном WS2812 (GRB, GPIO48).
 *
 * большой 4-контактный светодиод на ESP32-S3 Super Mini — WS2812/WS2818
 * GRB на GPIO48 (по документации сообщества; проверяется визуально). Маленький
 * диод, вероятно, индикатор питания — не управляется.
 *
 * Модуль не блокирует Matter/Wi-Fi/USB: отдельная задача низкого приоритета
 * раз в ~40 мс вычисляет цвет и обновляет пиксель (аппаратный RMT TX, 0.3.0+).
 * Модуль только читает состояние (link/pc/wifi/button/wake); логику state machine
 * и протокол не меняет.
 */
#pragma once

#include <stdbool.h>
#include "esp_err.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef enum {
    LED_LINK_BOOT = 0,   // старт: белая вспышка, затем синее мигание (если link не задан)
    LED_LINK_PAIRING,    // не сопряжено / открыто окно pairing: синее мигание
    LED_LINK_ONLINE,     // сопряжено: нет IP — жёлтое мигание; IP — цвет по состоянию ПК
    LED_LINK_ERROR,      // ошибка (Wi-Fi/USB/критическая): красное мигание
} led_link_t;

/* Создать задачу индикации и настроить GPIO48. Вызывать после инициализации
 * GPIO/планировщика (в app_main до/после Matter — не критично). */
esp_err_t led_status_init(void);

/* Базовое состояние связи (PAIRING/ONLINE/ERROR/BOOT). */
void led_status_set_link(led_link_t link);

/* Состояние ПК для режима ONLINE: pc=0 — синий, pc=1 — зелёный,
 * pending=1 — голубое мигание (идёт пробуждение). */
void led_status_set_pc(bool pc_on, bool pending);

/* Короткая белая вспышка (~400 мс) после отправки WOL/HID. */
void led_status_pulse_wake(void);

/* Удержание BOOT: быстрое жёлто-красное мигание; отпускание — вернуть обычный
 * режим. factory_reset — красно-белое мигание до перезагрузки. */
void led_status_set_button_hold(bool held);
void led_status_set_factory_reset(void);

/* События OTA-индикации (0.3.1). Приоритет: factory reset/BOOT hold >
 * ошибка OTA > активная OTA-сессия > OK/validated > wake > статус связи/ПК.
 *  - ACTIVE    — 3 контрастных цвета по кругу: жёлтый → голубой → пурпурный по 450 мс
 *                (отчётливо видно «бегающие цвета», не совпадает с ровным синим/зелёным);
 *  - ERROR     — 3 быстрых красных вспышки + пауза (~2.4 с), затем обычный статус;
 *  - OK        — зелёная вспышка до ребута (~0.6–0.9 с);
 *  - VALIDATED — короткая бело-зелёная вспышка (~0.65 с), заметна и на зелёном статусе;
 *  - IDLE      — сессия снята (ABORT) — обычный статус. */
typedef enum {
    LED_OTA_EVENT_IDLE = 0,
    LED_OTA_EVENT_ACTIVE,
    LED_OTA_EVENT_ERROR,
    LED_OTA_EVENT_OK,
    LED_OTA_EVENT_VALIDATED,
} led_ota_event_t;

void led_status_ota_event(led_ota_event_t event);

#ifdef __cplusplus
}
#endif
