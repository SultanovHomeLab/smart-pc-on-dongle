/*
 * usb_link.h — TinyUSB composite CDC ACM + HID (keyboard/mouse) транспорт
 * для AlicePC (ESP32-S3, ESP-IDF v5.5.5, esp_tinyusb 2.4.0).
 *
 * Содержит:
 *  - кастомные device/configuration/string дескрипторы: VID 0x303A, PID 0x82A0,
 *    CDC (2 интерфейса, IAD, EP 0x81/0x02/0x82) + HID (интерфейс 2, EP 0x83,
 *    report IDs 1=keyboard, 2=mouse);
 *  - инициализацию tinyusb_driver_install + tinyusb_cdcacm_init;
 *  - приём строк протокола через CDC (задача + callback RX), без VFS/stdin;
 *  - вывод protocol-строк (@A|...) атомарно, с резервом TX-FIFO;
 *  - перехват ESP_LOG через esp_log_set_vprintf и вывод логов в CDC, когда
 *    устройство смонтировано (иначе — в прежний sink, т.е. UART0), без
 *    блокировки при закрытом/отсутствующем COM-порте;
 *  - помощники HID/remote wakeup для alice_wake.c.
 *
 * Важно: НЕ использует tinyusb_console_init()/VFS: stdio-путь не даёт
 * атомарности кадра и резерва FIFO под протокол, а serial_monitor.py /
 * serial_send.py открывают порт с DTR=False/RTS=False, поэтому гейт по
 * DTR/RTS сломал бы совместимость. Гейт — только tud_mounted().
 */
#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include "esp_err.h"

#ifdef __cplusplus
extern "C" {
#endif

#define USB_LINK_CDC_ITF        0
/* Максимальная длина строки протокола без \r\n (docs/protocol.md). */
#define USB_LINK_MAX_LINE       192
/* Байты TX-FIFO CDC, зарезервированные под протокольные @A|-кадры.
 * Логи пишутся только если write_available > reserve, протокол — если
 * помещается весь кадр. TX_BUFSIZE=512 => логи занимают максимум 256 Б. */
#define USB_LINK_PROTO_RESERVE  256
/* Очередь исходящих @A|-кадров: протокольный слой (agentProtocolWriteLine)
 * кладёт сюда строку неблокирующе; задача usb_link отправляет её с ретраями.
 * Глубина 16: heartbeat 5 с + HELLO/STATE 30 с + EV + пик ACK окна OTA (window=8,
 * 0.3.1) — очередь не должна терять ACK при серии DATA подряд. */
#define USB_LINK_TX_QUEUE_DEPTH 16

/* Колбэк полной строки (без \r\n). Буфер изменяемый (char *, не const):
 * agentHandleProtocolLine() этапа A разбирает строку через strtok_r in-place.
 * Вызывается из задачи usb_link. */
typedef void (*usb_link_line_cb_t)(char *line);

/* Установить TinyUSB (PHY, драйвер, дескрипторы), CDC ACM, перехват ESP_LOG.
 * Вызывать после nvs_flash_init() и до/без зависимости от Matter.
 * При ошибке возвращает код; вызывающий (app_main) логирует и продолжает
 * работу без USB (WOL/остальное остаются доступны). */
esp_err_t usb_link_init(void);

/* Создать задачу приёма строк. Вызывать после esp_matter::start()/создания
 * эндпоинтов, чтобы обработчик HELLO/STATE мог безопасно обновлять атрибуты. */
esp_err_t usb_link_start(usb_link_line_cb_t cb);

/* true, когда USB сконфигурирован хостом (SetConfiguration). Не зависит от DTR. */
bool usb_link_mounted(void);

/* 0.7.7: эпоха монтирования USB (растёт на каждом ATTACHED) —
 * привязка capability журнала к конкретному подключению (агенту 0.7.14). */
uint32_t usb_link_mount_epoch(void);

/* Поставить строку протокола в TX-очередь (неблокирующе, из любой задачи,
 * включая Matter-callback). Задачу отправки выполняет задача usb_link.
 * Замена agentProtocolWriteLine(): строка без '\n'. */
bool usb_link_queue_line(const char *line);

/* Отправить одну полную строку протокола (добавляет '\n'), атомарно.
 * timeout_ms>0 — ретраи (5 мс) до истечения таймаута; 0 — одна попытка.
 * true только если весь кадр (включая '\n') поставлен в FIFO.
 * Вызывать из задачи usb_link (или иной задачи, которой можно ждать). */
bool usb_link_send_line(const char *line, uint32_t timeout_ms);

/* Счётчики потерь (диагностика). */
uint32_t usb_link_dropped_logs(void);
uint32_t usb_link_dropped_frames(void);

/* Строка-серийник USB ("REMOTEPC-<12HEX>", из eFuse base MAC). */
const char *usb_link_serial(void);

/* ---- HID / remote wakeup (для alice_wake.c) ---- */
bool usb_link_usb_suspended(void);
bool usb_link_hid_ready(void);
esp_err_t usb_link_remote_wakeup(void);
bool usb_link_hid_keyboard(uint8_t report_id, uint8_t modifier, const uint8_t keycode[6]);
bool usb_link_hid_mouse(uint8_t report_id, uint8_t buttons, int8_t x, int8_t y);

/* Готовый HID-импульс пробуждения: key — значение hid_key из NVS
 * (0 SPACE, 1 ESC, 2 RCLICK, 3 NONE). Если шина в suspend — remote wakeup и
 * ожидание resume; press -> 40 мс -> release (release с ретраями).
 * true только если прошли и press, и release; *mounted_out — tud_mounted()
 * на момент входа. Вызывать из задачи пробуждения (не из Matter-callback). */
bool usb_link_hid_pulse(uint8_t hid_key, bool *mounted_out);

#ifdef __cplusplus
}
#endif
