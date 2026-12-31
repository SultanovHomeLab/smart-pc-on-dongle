/*
 * alice_net.h — сетевой транспорт AlicePC (прошивка 0.4.0).
 *
 * Дизайн: docs/architecture.md (§2–§4, §8).
 *  - TCP-сервер порт 3232: тот же протокол @A| (proto=2), один активный клиент;
 *  - UDP discovery порт 3232: `@A|DISC|v=1` → unicast ответ name/ip/port/fw/proto/net_ver/usb/auth;
 *  - AUTH (только TCP, до прикладных команд): nonce + HMAC-SHA256 (server_proof/client_proof);
 *  - per-device токен 32 Б (64 hex) в NVS `alice_agent/wifi_token`, провижининг только по USB;
 *  - USB приоритетен по факту перечисления (`usb_link_mounted()`): пока USB смонтирован,
 *    TCP-клиенты закрываются/отклоняются (`usb_priority`), вывод идёт только в USB;
 *  - логи в TCP НЕ идут (только UART0/USB);
 *  - mDNS не реализуется (отложен); ручной IP в агенте — fallback.
 */
#pragma once

#include <stdbool.h>
#include <stdint.h>
#include "esp_err.h"

#ifdef __cplusplus
extern "C" {
#endif

#define ALICE_NET_PORT      3232      /* TCP-сервер и UDP discovery (один номер) */
#define ALICE_NET_VER       1         /* net_ver: версия сетевого транспорта/auth */
#define ALICE_NET_LINE_MAX  192       /* предел @A|-строки (как usb_link) */

/* Строка протокола без \r\n от аутентифицированного TCP-клиента (буфер
 * изменяемый; вызывается из задачи alice_net). on_line = agentHandleNetLine. */
typedef void (*alice_net_line_cb_t)(char *line);

/* Запуск: загружает токен из NVS, создаёт TX-очередь (8×193 Б) и задачу
 * alice_net (стек 6144, prio 4). Сокеты создаются/пересоздаются в задаче
 * (bind может быть недоступен до Wi-Fi IP); ошибки сокетов логируются и
 * ретраятся каждые 2 с, Matter/USB не падают. Вызывать после nvs_flash_init(),
 * esp_matter::start() и usb_link_start() (достаточно один раз). */
esp_err_t alice_net_start(alice_net_line_cb_t on_line);

/* true, когда активен именно TCP: клиент аутентифицирован и USB не смонтирован
 * (`usb_link_mounted()==false`). Вызывается из agentProtocolWriteLine() из любых
 * задач; потокобезопасно (volatile-флаг + usb_link_mounted()). При USB mounted
 * всегда false; после отключения USB снова может стать true (без перезапуска). */
bool alice_net_active(void);

/* 0.7.1 (m1b): эпоха текущего TCP-клиента. Увеличивается на каждый
 * новый accept (0 — клиентов ещё не было, затем 1,2,…; переполнение → 1).
 * Нужна OTA-задаче, чтобы отбросить строки @A|OTA|…, поставленные в очередь
 * закрытым/прежним клиентом (эпоха фиксируется в ota_msg_t при постановке).
 * Потокобезопасно: 32-битное volatile-чтение из любой задачи. */
uint32_t alice_net_client_epoch(void);

/* 0.4.2 (N11): true, когда TCP-listen и UDP-discovery сокеты созданы и привязаны
 * (bind успешен) — для HELLO `net=1|net_ver=1` и диагностики. */
bool alice_net_ready(void);

/* Неблокирующе поставить строку @A|... в TCP TX-очередь (глубина 8×193 Б).
 * Вызывать только если alice_net_active(); при переполнении/без очереди — false. */
bool alice_net_send_line(const char *line);

/* USB-провижининг (вызывается из обработчика PROVISION только при src==USB):
 * 64 hex → 32 байта, NVS `alice_agent/wifi_token` blob[32]; идемпотентно (тот же
 * токен не пишется повторно); при смене токена увеличивает generation → задача
 * alice_net закрывает активный TCP (`token_changed`) и чистит TX-очередь.
 * Возвращает ESP_ERR_INVALID_ARG для битого/неверной длины hex (→ bad_token),
 * иные ошибки — NVS/not_ready. Значение токена НЕ логируется. */
esp_err_t alice_net_set_token_hex(const char *hex64);

/* Стереть токен (NVS erase + RAM; закрыть TCP через generation) — factory
 * reset (BOOT 5 с / TYPE) и PROVISION|CLEAR=1. ESP_OK, если токена нет. */
esp_err_t alice_net_erase_token(void);

/* Есть ли сохранённый токен (для ответа PROVISION|ok|...|token=0|1). */
bool alice_net_token_configured(void);

#ifdef __cplusplus
}
#endif
