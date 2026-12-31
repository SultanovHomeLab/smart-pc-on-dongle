/*
 * ota_update.h — OTA обновление прошивки AlicePC через USB CDC или AUTH-TCP (@A|OTA|...).
 *
 * 0.3.0; 0.7.0: тот же протокол/кадры по Wi-Fi (AUTH-TCP).
 * 0.7.1: m1 (a/b/c) — устойчивость reconnect/abort OTA по Wi-Fi; N6 —
 * reason обрыва в OTA_NET_ABORT.
 * Протокол и дизайн — docs/protocol.md,
 *
 *  - 2 OTA-слота (ota_0/ota_1) + otadata; активный слот не пишется;
 *  - BEGIN/READY/DATA(base64, chunk<=128, READY window=8)/ACK/END/OK/ABORT/ABORTED/ERR;
 *    READY 0.3.1+: `@A|OTA|READY|chunk=128|slot=ota_X|window=8` (window — последним
 *    полем). Приёмник принимает и chunk=120 (старые агенты); window — подсказка
 *    клиенту, что можно слать до 8 DATA подряд без ожидания каждого ACK;
 *    приём идёт FIFO с ACK на каждый seq; повтор любого уже принятого seq
 *    (seq < next_seq) идемпотентен: ACK без записи (0.3.2: не только последнего);
 *  - SHA256 + размер + валидность образа + version; set_boot_partition + ребут;
 *  - при обрыве/ошибке/таймауте (30 с) — esp_ota_abort, текущий слот цел;
 *  - rollback (CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE): валидация через 15 с после
 *    успешной инициализации приложения, НЕЗАВИСИМО от USB/агента/сети/pairing.
 *
 * Вся работа с flash/SHA/протоколом — в отдельной задаче `ota`; RX-задачи
 * (usb_link / alice_net) только копируют строку в очередь (не блокируются).
 * 0.7.0: одна очередь/задача и одна сессия на оба транспорта (USB и TCP
 * взаимоисключающи: при USB mounted TCP закрыт). Для TCP-сессии ответы идут
 * только в активный AUTH-TCP; при обрыве TCP-клиента сессия быстро
 * абортится (ota_update_net_disconnected → esp_ota_abort, слот не активируется).
 * 0.7.1: (a) первый BEGIN после обрыва TCP обрабатывается (старая сессия
 * абортится, новый BEGIN → READY); (b) строки @A|OTA|… закрытого/прежнего
 * TCP-клиента отбрасываются по эпохе клиента; (c) закрытие TCP во время
 * BEGIN/esp_ota_begin фиксируется до READY (сессия не остаётся осиротевшей).
 */
#pragma once

#include <stdbool.h>
#include "esp_err.h"

#ifdef __cplusplus
extern "C" {
#endif

#define OTA_CHUNK_SIZE          128     /* максимум decoded-байт в одном DATA (0.3.1+) */
#define OTA_WINDOW_SIZE         8       /* READY window: DATA подряд без ожидания ACK */
#define OTA_LINE_MAX            192     /* предел строки протокола (@A|) */
#define OTA_SESSION_TIMEOUT_MS  30000   /* таймаут сессии без активности */
#define OTA_VALIDATE_DELAY_MS   15000   /* валидация после успешной инициализации */

typedef void (*ota_send_line_t)(const char *line); /* agentProtocolWriteLine */

/* События LED-индикации OTA (0.3.1): ровный янтарь во время сессии,
 * красный паттерн при ошибке, короткая зелёная вспышка при OK/валидации. */
typedef enum {
    OTA_LED_EVENT_IDLE = 0,     /* сессия завершена/прервана — обычный статус */
    OTA_LED_EVENT_ACTIVE,       /* идёт приём (BEGIN..END) */
    OTA_LED_EVENT_ERROR,        /* ошибка/таймаут — красный паттерн */
    OTA_LED_EVENT_OK,           /* образ принят, идёт ребут (600 мс) */
    OTA_LED_EVENT_VALIDATED,    /* pending-образ подтверждён (15 с) */
} ota_led_event_t;

typedef void (*ota_led_cb_t)(ota_led_event_t event); /* индикация OTA (может быть NULL) */

/* Создать очередь и задачу `ota`, зафиксировать состояние загрузки.
 * Вызывать в КОНЦЕ app_main: после esp_matter::start(), эндпоинтов, задач и
 * usb_link_init() (ошибка USB не фатальна). Валидация после OTA-ребута идёт
 * через OTA_VALIDATE_DELAY_MS от этого момента и не зависит от USB/агента. */
esp_err_t ota_update_init(ota_send_line_t send_line, ota_led_cb_t led_cb);

/* Передать строку @A|OTA|... из RX-задачи (копирует в очередь, не блокирует).
 * true — строка принята/обработана (включая ERR busy при переполнении очереди);
 * false — модуль не инициализирован (вызывающий шлёт ERR unavailable). */
bool ota_update_submit_line(const char *line);

/* 0.7.0: строка @A|OTA|... из AUTH-TCP (Wi-Fi). Формат/семантика/лимиты
 * те же, что у USB OTA; очередь и задача `ota` общие (один OTA одновременно).
 * 0.7.1 (m1b): внутри фиксируется эпоха текущего TCP-клиента (alice_net_client_epoch);
 * строки, поставленные прежним/закрытым клиентом, отбрасываются без ответа.
 * true — строка принята/обработана; false — модуль не инициализирован. */
bool ota_update_submit_line_net(const char *line);

/* 0.7.0: TCP-клиент закрыт/потерян (вызывается alice_net при
 * net_close_client). Если идёт OTA-сессия по TCP — она будет прервана
 * (esp_ota_abort, слот не активируется, OK не шлётся) в течение ≤~1 с;
 * для USB-сессии/IDLE — no-op для сессии. Безопасно вызывать в любом состоянии.
 * 0.7.1 (m1c): флаг ставится при любом закрытии (в т.ч. во время BEGIN —
 * сессия абортится до READY); N6: reason (peer_closed/usb_priority/…) сохраняется
 * и пишется в лог `OTA_NET_ABORT reason=<reason>`. */
void ota_update_net_disconnected(const char *reason);

/* Доступен ли OTA (есть неактивный OTA-слот): для поля `ota=<0|1>` в HELLO. */
bool ota_update_available(void);

/* Используется ли OTA-раздел сейчас (для индикации/диагностики). */
bool ota_update_active(void);

/* true между отправкой @A|OTA|OK и перезагрузкой: прочие @A|-строки не шлём
 * (агент ждёт переподключения). */
bool ota_update_rebooting(void);

#ifdef __cplusplus
}
#endif
