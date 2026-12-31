/*
 * alice_net.c — сетевой транспорт AlicePC (прошивка 0.4.0).
 *
 * Дизайн: docs/architecture.md (§2–§4, §8).
 *  - TCP-сервер 3232 (один активный клиент; второй → ERR|cmd=AUTH|reason=busy);
 *  - UDP discovery 3232 (@A|DISC|v=1 → unicast name/ip/port/fw/proto/net_ver/usb/auth);
 *  - AUTH (только TCP, до прикладных команд): nonce 16 Б + HMAC-SHA256
 *    (server_proof тег S, client_proof тег C), constant-time, 2 с/шаг,
 *    1 попытка/соединение, rate-limit 5/60 с на IP → блок 60 с;
 *  - 0.6.0 (B1): idle после AUTH 30 с без RX (было 90 с), TCP keepalive
 *    (SO_KEEPALIVE + TCP_KEEPIDLE/INTVL/CNT, lwIP LWIP_TCP_KEEPALIVE=1), а при новом
 *    подключении «мёртвый» старый клиент (нет RX ≥20 с) вытесняется (`NET_CLIENT_STALE`);
 *    «свежий» старый — по-прежнему busy (инвариант «один активный клиент»);
 *  - per-device токен 32 Б (64 hex) в NVS `alice_agent/wifi_token`;
 *  - USB-приоритет: при usb_link_mounted() TCP-клиенты закрываются/отклоняются
 *    (usb_priority), alice_net_active()==false; после отключения USB TCP снова доступен;
 *  - логи в TCP не идут (только UART0/USB); токен/ proof/ nonce не логируются;
 *  - discovery ≤10 ответов/с; запрос ≤64 Б; без токена/MAC в ответе.
 *
 * Поток: задача alice_net (select 100 мс) принимает/читает строки; on_line
 * (agentHandleNetLine в app_main) обрабатывает прикладные @A|-строки в контексте
 * этой задачи; ответы идут через agentProtocolWriteLine → alice_net_send_line
 * (неблокирующая TX-очередь), которую задача вычитывает и отправляет в сокет.
 */
#include "alice_net.h"

#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/time.h>
#include <unistd.h>

#include "esp_app_desc.h"
#include "esp_err.h"
#include "esp_log.h"
#include "esp_mac.h"
#include "esp_netif.h"
#include "esp_random.h"
#include "esp_system.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/queue.h"
#include "freertos/task.h"
#include "lwip/inet.h"
#include "lwip/sockets.h"
#include "mbedtls/md.h"
#include "nvs.h"
#include "ota_update.h"
#include "usb_link.h"

static const char *TAG = "alice_net";

#define NET_TX_DEPTH              8
#define NET_TASK_STACK            6144
#define NET_TASK_PRIO             4
#define NET_SELECT_MS             100
#define NET_AUTH_TIMEOUT_MS       2000
#define NET_IDLE_TIMEOUT_MS       30000  /* 0.6.0 (B1): было 90000; агент шлёт heartbeat/GET каждые 5–10 с */
#define NET_CLIENT_STALE_MS       20000  /* 0.6.0 (B1): старый клиент без RX ≥20 с вытесняется новым accept */
#define NET_KEEPALIVE_IDLE_S      15     /* 0.6.0 (B1): TCP keepalive — простой до первой пробы, с */
#define NET_KEEPALIVE_INTVL_S     5      /* интервал между пробами, с */
#define NET_KEEPALIVE_CNT         3      /* число проб до разрыва */
#define NET_SEND_DEADLINE_MS      250  /* прямой ответ (challenge/ok/ERR), мс */
#define NET_TX_BUDGET_MS          100  /* 0.4.1 (M4): общий бюджет дренажа TX за итерацию */
#define NET_TX_MAX_LINES_PER_ITER 2    /* 0.4.1 (M4): не более 2 строк за итерацию */
#define NET_BIND_RETRY_MS         2000
#define NET_DISC_MAX_PER_SEC      10
#define NET_AUTH_MAX_FAILS        5
#define NET_AUTH_WINDOW_MS        60000
#define NET_AUTH_BLOCK_MS         60000
#define NET_AUTH_IP_SLOTS         4
#define NET_SERVER_PROTO          2
#define NET_DEV_NAME_LEN          24

typedef enum {
    AUTH_NONE = 0,
    AUTH_WAIT_REQUEST,
    AUTH_WAIT_PROOF,
    AUTH_OK,
} net_auth_state_t;

typedef struct {
    bool used;
    uint32_t ip;              /* network byte order */
    uint8_t fails;
    int64_t window_start_ms;
    int64_t blocked_until_ms;
} net_auth_fail_t;

static QueueHandle_t s_tx_queue = NULL;
static alice_net_line_cb_t s_on_line = NULL;
static volatile bool s_inited = false;
static volatile bool s_net_ready = false;   /* 0.4.2 (N11): сокеты созданы/привязаны */
/* 0.4.1 (M2): s_token/s_has_token/s_token_gen — только под s_token_lock
 * (net-задача читает снимок, USB/BOOT/TYPE-задачи пишут). */
static portMUX_TYPE s_token_lock = portMUX_INITIALIZER_UNLOCKED;
static volatile bool s_has_token = false;
static volatile uint32_t s_token_gen = 0;
static volatile bool s_client_authed = false;
static volatile uint32_t s_tx_drops = 0;
static uint8_t s_token[32];

static int s_listen_fd = -1;
static int s_udp_fd = -1;
static int s_client_fd = -1;
static net_auth_state_t s_auth_state = AUTH_NONE;
static uint32_t s_client_ip = 0;
/* 0.7.1 (m1b): эпоха TCP-клиента — растёт на каждый accept; OTA-задача
 * по ней отбрасывает строки, оставшиеся в очереди от закрытого/прежнего клиента. */
static volatile uint32_t s_client_epoch = 0;
static int64_t s_auth_deadline_ms = 0;
static int64_t s_last_rx_ms = 0;
static uint32_t s_client_token_gen = 0;

/* AUTH: nonce/ожидаемый client_proof (hex lowercase). */
static char s_cn_hex[33];
static char s_sn_hex[33];
static uint8_t s_expected_proof[32];

/* RX-буфер клиента (одна строка ≤192 Б; длиннее — игнор до \n). */
static char s_rx_line[ALICE_NET_LINE_MAX + 1];
static size_t s_rx_len = 0;
static bool s_rx_overflow = false;

static net_auth_fail_t s_auth_fails[NET_AUTH_IP_SLOTS];
static int64_t s_disc_window_ms = 0;
static int s_disc_count = 0;

/* ------------------------------------------------------------------ utils */

static int64_t net_now_ms(void)
{
    return esp_timer_get_time() / 1000;
}

static void net_reset_rx(void)
{
    s_rx_len = 0;
    s_rx_overflow = false;
}

static void net_hex_encode_lower(const uint8_t *in, size_t n, char *out)
{
    static const char *dig = "0123456789abcdef";
    for (size_t i = 0; i < n; ++i) {
        out[2 * i] = dig[in[i] >> 4];
        out[2 * i + 1] = dig[in[i] & 0x0F];
    }
    out[2 * n] = '\0';
}

static int net_hex_nibble(char c)
{
    if (c >= '0' && c <= '9') {
        return c - '0';
    }
    if (c >= 'a' && c <= 'f') {
        return c - 'a' + 10;
    }
    if (c >= 'A' && c <= 'F') {
        return c - 'A' + 10;
    }
    return -1;
}

/* Строгий hex: ровно 2*out_len символов (регистр любой) → out_len байт. */
static bool net_hex_decode(const char *s, uint8_t *out, size_t out_len)
{
    if (s == NULL || strlen(s) != out_len * 2) {
        return false;
    }
    for (size_t i = 0; i < out_len; ++i) {
        const int hi = net_hex_nibble(s[2 * i]);
        const int lo = net_hex_nibble(s[2 * i + 1]);
        if (hi < 0 || lo < 0) {
            return false;
        }
        out[i] = (uint8_t)((hi << 4) | lo);
    }
    return true;
}

/* Constant-time сравнение (XOR-аккумулятор; без early-exit по байтам). */
static bool net_ct_equal(const uint8_t *a, const uint8_t *b, size_t n)
{
    uint8_t acc = 0;
    for (size_t i = 0; i < n; ++i) {
        acc = (uint8_t)(acc | (uint8_t)(a[i] ^ b[i]));
    }
    return acc == 0;
}

static void net_ip_str(uint32_t ip, char out[16])
{
    struct in_addr a;
    a.s_addr = ip;
    const char *s = inet_ntoa(a);
    if (s == NULL) {
        s = "?";
    }
    snprintf(out, 16, "%s", s);
}

/* HMAC-SHA256(key, msg) через mbedTLS (MBEDTLS_MD_C включён; libmbedcrypto). */
static bool net_hmac_sha256(const uint8_t *key, size_t key_len, const char *msg, uint8_t out[32])
{
    const mbedtls_md_info_t *info = mbedtls_md_info_from_type(MBEDTLS_MD_SHA256);
    if (info == NULL || msg == NULL) {
        return false;
    }
    return mbedtls_md_hmac(info, key, key_len, (const unsigned char *)msg, strlen(msg), out) == 0;
}

/* send_all с deadline (select на запись; не блокирует задачу дольше deadline). */
static bool net_send_all(int fd, const char *data, size_t len, int64_t deadline_ms)
{
    size_t off = 0;
    while (off < len) {
        /* 0.4.1 (M4/M2): USB приоритетен — прерываем отправку клиенту, как только
         * USB смонтирован (net-задача закроет клиент с usb_priority). */
        if (fd == s_client_fd && usb_link_mounted()) {
            return false;
        }
        const int64_t now = net_now_ms();
        if (now >= deadline_ms) {
            return false;
        }
        fd_set wfds;
        FD_ZERO(&wfds);
        FD_SET(fd, &wfds);
        const int64_t rem = deadline_ms - now;
        struct timeval tv;
        tv.tv_sec = (long)(rem / 1000);
        tv.tv_usec = (long)((rem % 1000) * 1000);
        const int sel = select(fd + 1, NULL, &wfds, NULL, &tv);
        if (sel < 0) {
            if (errno == EINTR) {
                continue;
            }
            return false;
        }
        if (sel == 0) {
            return false;
        }
        const int n = (int)send(fd, data + off, len - off, 0);
        if (n > 0) {
            off += (size_t)n;
            continue;
        }
        if (n < 0 && (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR)) {
            continue;
        }
        return false;
    }
    return true;
}

/* Отправить одну @A|-строку (+ '\n') в сокет с явным deadline (мс). */
static bool net_send_line_fd_deadline(int fd, const char *line, int64_t deadline_ms)
{
    if (fd < 0 || line == NULL) {
        return false;
    }
    const size_t len = strlen(line);
    if (len == 0 || len > ALICE_NET_LINE_MAX) {
        return false;
    }
    char buf[ALICE_NET_LINE_MAX + 2];
    memcpy(buf, line, len);
    buf[len] = '\n';
    return net_send_all(fd, buf, len + 1, deadline_ms);
}

/* Прямой ответ (challenge/ok/ERR): deadline 250 мс (0.4.1: было 500); при USB
 * mounted отправка клиенту прерывается сразу (см. net_send_all). */
static bool net_send_line_fd(int fd, const char *line)
{
    return net_send_line_fd_deadline(fd, line, net_now_ms() + NET_SEND_DEADLINE_MS);
}

/* ------------------------------------------------------- token (NVS/state) */

/* 0.4.1 (M2): снимок токена/поколения под критической секцией. out/gen могут
 * быть NULL. Возвращает has_token; при has=false out обнуляется. */
static bool net_token_snapshot(uint8_t out[32], uint32_t *gen_out)
{
    bool has;
    taskENTER_CRITICAL(&s_token_lock);
    has = s_has_token;
    if (out != NULL) {
        if (has) {
            memcpy(out, s_token, 32);
        } else {
            memset(out, 0, 32);
        }
    }
    if (gen_out != NULL) {
        *gen_out = s_token_gen;
    }
    taskEXIT_CRITICAL(&s_token_lock);
    return has;
}

/* Записать RAM-копию токена и увеличить generation (под критической секцией):
 * RAM-копия меняется атомарно, net-задача закроет активный TCP (token_changed). */
static void net_token_store_ram(const uint8_t *tok, bool has)
{
    taskENTER_CRITICAL(&s_token_lock);
    if (has && tok != NULL) {
        memcpy(s_token, tok, 32);
        s_has_token = true;
    } else {
        memset(s_token, 0, sizeof(s_token));
        s_has_token = false;
    }
    s_token_gen = s_token_gen + 1;
    taskEXIT_CRITICAL(&s_token_lock);
}

static void net_load_token(void)
{
    uint8_t tok[32];
    memset(tok, 0, sizeof(tok));
    bool has = false;
    nvs_handle_t h;
    if (nvs_open("alice_agent", NVS_READONLY, &h) == ESP_OK) {
        size_t len = sizeof(tok);
        if (nvs_get_blob(h, "wifi_token", tok, &len) == ESP_OK && len == sizeof(tok)) {
            has = true;
        }
        nvs_close(h);
    }
    taskENTER_CRITICAL(&s_token_lock);
    memcpy(s_token, tok, sizeof(s_token));
    s_has_token = has;
    taskEXIT_CRITICAL(&s_token_lock);
}

esp_err_t alice_net_set_token_hex(const char *hex64)
{
    if (hex64 == NULL) {
        return ESP_ERR_INVALID_ARG;
    }
    uint8_t token[32];
    if (!net_hex_decode(hex64, token, sizeof(token))) {
        return ESP_ERR_INVALID_ARG;
    }
    uint8_t cur[32];
    if (net_token_snapshot(cur, NULL) && net_ct_equal(cur, token, sizeof(token))) {
        ESP_LOGI(TAG, "NET_TOKEN unchanged len=64");
        return ESP_OK;
    }
    nvs_handle_t h;
    esp_err_t err = nvs_open("alice_agent", NVS_READWRITE, &h);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "NET_TOKEN_NVS_FAILED err=%d", (int)err);
        return err;
    }
    err = nvs_set_blob(h, "wifi_token", token, sizeof(token));
    if (err == ESP_OK) {
        err = nvs_commit(h);
    }
    nvs_close(h);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "NET_TOKEN_NVS_FAILED err=%d", (int)err);
        return err;
    }
    net_token_store_ram(token, true);   /* generation++ → token_changed */
    ESP_LOGI(TAG, "NET_TOKEN_SET len=64");
    return ESP_OK;
}

esp_err_t alice_net_erase_token(void)
{
    nvs_handle_t h;
    esp_err_t err = nvs_open("alice_agent", NVS_READWRITE, &h);
    if (err == ESP_OK) {
        const esp_err_t e = nvs_erase_key(h, "wifi_token");
        if (e != ESP_OK && e != ESP_ERR_NVS_NOT_FOUND) {
            err = e;
        }
        if (err == ESP_OK) {
            err = nvs_commit(h);
        }
        nvs_close(h);
    }
    /* 0.4.1 (M3): RAM-копию обнуляем ВСЕГДА (даже при ошибке NVS) и увеличиваем
     * generation — активный TCP закрывается. При сбое NVS ключ в NVS может остаться,
     * поэтому вызывающий (BOOT/TYPE) обязан проверить результат и не делать reset. */
    net_token_store_ram(NULL, false);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "NET_TOKEN_ERASE_FAILED err=%d ram_cleared=1", (int)err);
        return err;
    }
    ESP_LOGI(TAG, "NET_TOKEN_ERASED");
    return ESP_OK;
}

bool alice_net_token_configured(void)
{
    return net_token_snapshot(NULL, NULL);
}

/* ----------------------------------------------------------- public output */

bool alice_net_active(void)
{
    /* USB приоритетен по факту перечисления: при mounted — всегда false
     * (даже если net-задача ещё не успела закрыть клиент). */
    return s_client_authed && !usb_link_mounted();
}

uint32_t alice_net_client_epoch(void)
{
    return s_client_epoch;
}

bool alice_net_ready(void)
{
    return s_net_ready;
}

bool alice_net_send_line(const char *line)
{
    if (line == NULL || s_tx_queue == NULL) {
        return false;
    }
    char item[ALICE_NET_LINE_MAX + 1];
    const size_t len = strnlen(line, ALICE_NET_LINE_MAX + 1);
    if (len == 0 || len > ALICE_NET_LINE_MAX) {
        return false;
    }
    memcpy(item, line, len);
    item[len] = '\0';
    if (xQueueSend(s_tx_queue, item, 0) != pdTRUE) {
        /* 0.4.1 (N7): атомарный счётчик + лог (потери TX-кадров видны). */
        const uint32_t drops = __atomic_add_fetch(&s_tx_drops, 1, __ATOMIC_RELAXED);
        ESP_LOGW(TAG, "NET_TX_QUEUE_FULL len=%u drops_total=%u", (unsigned)len,
                 (unsigned)drops);
        return false;
    }
    return true;
}

/* -------------------------------------------------------------- rate limit */

static bool net_ip_blocked(uint32_t ip)
{
    const int64_t now = net_now_ms();
    for (size_t i = 0; i < NET_AUTH_IP_SLOTS; ++i) {
        if (s_auth_fails[i].used && s_auth_fails[i].ip == ip &&
            s_auth_fails[i].blocked_until_ms > now) {
            return true;
        }
    }
    return false;
}

static void net_auth_note_fail(uint32_t ip, const char *reason)
{
    const int64_t now = net_now_ms();
    net_auth_fail_t *slot = NULL;
    net_auth_fail_t *free_slot = NULL;
    net_auth_fail_t *oldest = &s_auth_fails[0];
    for (size_t i = 0; i < NET_AUTH_IP_SLOTS; ++i) {
        if (s_auth_fails[i].used && s_auth_fails[i].ip == ip) {
            slot = &s_auth_fails[i];
            break;
        }
        if (!s_auth_fails[i].used && free_slot == NULL) {
            free_slot = &s_auth_fails[i];
        }
        if (s_auth_fails[i].window_start_ms < oldest->window_start_ms) {
            oldest = &s_auth_fails[i];
        }
    }
    if (slot == NULL) {
        slot = (free_slot != NULL) ? free_slot : oldest;
        slot->used = true;
        slot->ip = ip;
        slot->fails = 0;
        slot->window_start_ms = now;
        slot->blocked_until_ms = 0;
    }
    if (now - slot->window_start_ms > NET_AUTH_WINDOW_MS) {
        slot->fails = 0;
        slot->window_start_ms = now;
        slot->blocked_until_ms = 0;
    }
    if (slot->fails < 255) {
        slot->fails++;
    }
    if (slot->fails >= NET_AUTH_MAX_FAILS) {
        slot->blocked_until_ms = now + NET_AUTH_BLOCK_MS;
    }
    char ipstr[16];
    net_ip_str(ip, ipstr);
    ESP_LOGW(TAG, "NET_AUTH_FAIL ip=%s reason=%s attempts=%u", ipstr, reason,
             (unsigned)slot->fails);
}

static void net_auth_note_ok(uint32_t ip)
{
    for (size_t i = 0; i < NET_AUTH_IP_SLOTS; ++i) {
        if (s_auth_fails[i].used && s_auth_fails[i].ip == ip) {
            s_auth_fails[i].used = false;
            s_auth_fails[i].fails = 0;
            s_auth_fails[i].blocked_until_ms = 0;
        }
    }
}

/* --------------------------------------------------------------- client mgmt */

/* Опустошить TX-очередь; возвращает число выброшенных строк (для лога/счётчика). */
static uint32_t net_drain_tx(void)
{
    uint32_t n = 0;
    if (s_tx_queue == NULL) {
        return 0;
    }
    char item[ALICE_NET_LINE_MAX + 1];
    while (xQueueReceive(s_tx_queue, item, 0) == pdTRUE) {
        ++n;
    }
    return n;
}

/* 0.4.1 (M4/N7): выбросить очередь TX с логом/счётчиком (не терять молча). */
static void net_drop_queued(const char *reason)
{
    const uint32_t n = net_drain_tx();
    if (n > 0) {
        const uint32_t total = __atomic_add_fetch(&s_tx_drops, n, __ATOMIC_RELAXED);
        ESP_LOGW(TAG, "NET_TX_DROPPED count=%u reason=%s drops_total=%u", (unsigned)n, reason,
                 (unsigned)total);
    }
}

static void net_close_client(const char *reason)
{
    /* 0.7.0: OTA по Wi‑Fi (AUTH-TCP). Если по этому клиенту шла OTA-сессия,
     * её закрытие (peer_closed/recv_failed/usb_priority/token_changed/send_failed/stale/…)
     * → быстрый abort в задаче `ota` (esp_ota_abort, слот не активируется, OK не шлётся).
     * Для USB-OTA/IDLE — no-op. Вызываем до сброса состояния клиента. */
    ota_update_net_disconnected(reason);
    if (s_client_fd >= 0) {
        ESP_LOGI(TAG, "NET_CLIENT_CLOSED reason=%s", reason);
        close(s_client_fd);
        s_client_fd = -1;
    }
    s_client_authed = false;
    s_auth_state = AUTH_NONE;
    s_client_ip = 0;
    s_client_token_gen = 0;
    s_cn_hex[0] = '\0';
    s_sn_hex[0] = '\0';
    memset(s_expected_proof, 0, sizeof(s_expected_proof));
    net_reset_rx();
    /* 0.4.1 (M4/N7): не терять TX-кадры молча — считаем и логируем. */
    net_drop_queued(reason);
}

/* 0.6.0 (B1): TCP keepalive для клиентского сокета. Best-effort: при отказе
 * setsockopt сессия работает как раньше (app-level stale/idle всё равно сработают).
 * lwIP в ESP-IDF собран с LWIP_TCP_KEEPALIVE=1 (port/include/lwipopts.h), поэтому
 * TCP_KEEPIDLE/INTVL/CNT доступны. Не логируем ничего секретного (только параметры). */
static void net_enable_keepalive(int fd)
{
    int one = 1;
    if (setsockopt(fd, SOL_SOCKET, SO_KEEPALIVE, &one, sizeof(one)) != 0) {
        ESP_LOGW(TAG, "NET_KEEPALIVE failed errno=%d opt=SO_KEEPALIVE", errno);
        return;
    }
    int idle = NET_KEEPALIVE_IDLE_S;
    int intvl = NET_KEEPALIVE_INTVL_S;
    int cnt = NET_KEEPALIVE_CNT;
    const int r1 = setsockopt(fd, IPPROTO_TCP, TCP_KEEPIDLE, &idle, sizeof(idle));
    const int r2 = setsockopt(fd, IPPROTO_TCP, TCP_KEEPINTVL, &intvl, sizeof(intvl));
    const int r3 = setsockopt(fd, IPPROTO_TCP, TCP_KEEPCNT, &cnt, sizeof(cnt));
    if (r1 != 0 || r2 != 0 || r3 != 0) {
        ESP_LOGW(TAG, "NET_KEEPALIVE partial errno=%d idle=%d intvl=%d cnt=%d r=%d/%d/%d",
                 errno, idle, intvl, cnt, r1, r2, r3);
        return;
    }
    ESP_LOGI(TAG, "NET_KEEPALIVE enabled idle=%ds intvl=%ds cnt=%d", idle, intvl, cnt);
}

/* ---------------------------------------------------------------- sockets */

static int net_open_tcp_listener(void)
{
    const int fd = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (fd < 0) {
        ESP_LOGW(TAG, "NET_BIND_FAILED tcp socket errno=%d", errno);
        return -1;
    }
    int one = 1;
    (void)setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, sizeof(one));
    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_ANY);
    addr.sin_port = htons(ALICE_NET_PORT);
    if (bind(fd, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        ESP_LOGW(TAG, "NET_BIND_FAILED tcp bind errno=%d", errno);
        close(fd);
        return -1;
    }
    if (listen(fd, 2) != 0) {
        ESP_LOGW(TAG, "NET_BIND_FAILED tcp listen errno=%d", errno);
        close(fd);
        return -1;
    }
    return fd;
}

static int net_open_udp(void)
{
    const int fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (fd < 0) {
        ESP_LOGW(TAG, "NET_BIND_FAILED udp socket errno=%d", errno);
        return -1;
    }
    int one = 1;
    (void)setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, sizeof(one));
    (void)setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &one, sizeof(one));
    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_ANY);
    addr.sin_port = htons(ALICE_NET_PORT);
    if (bind(fd, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        ESP_LOGW(TAG, "NET_BIND_FAILED udp bind errno=%d", errno);
        close(fd);
        return -1;
    }
    return fd;
}

/* ------------------------------------------------------------- discovery */

static void net_handle_discovery(int udp_fd)
{
    char buf[80];
    struct sockaddr_in src;
    socklen_t slen = sizeof(src);
    const int n = (int)recvfrom(udp_fd, buf, sizeof(buf) - 1, 0, (struct sockaddr *)&src, &slen);
    if (n <= 0) {
        return;
    }
    buf[n] = '\0';
    /* 0.4.1 (N2): принимаем только `@A|DISC|v=1` (возможны доп. поля после `|`). */
    if (n > 64 || strncmp(buf, "@A|DISC|v=1", 11) != 0 || (buf[11] != '\0' && buf[11] != '|')) {
        return;
    }
    /* rate-limit: ≤10 ответов/с (лишние запросы игнорируем). */
    const int64_t now = net_now_ms();
    if (now - s_disc_window_ms >= 1000) {
        s_disc_window_ms = now;
        s_disc_count = 0;
    }
    if (s_disc_count >= NET_DISC_MAX_PER_SEC) {
        return;
    }
    /* Отвечаем только при наличии IPv4 на Wi-Fi STA; иначе молчим. */
    esp_netif_t *netif = esp_netif_get_handle_from_ifkey("WIFI_STA_DEF");
    if (netif == NULL) {
        return;
    }
    esp_netif_ip_info_t info;
    memset(&info, 0, sizeof(info));
    if (esp_netif_get_ip_info(netif, &info) != ESP_OK || info.ip.addr == 0) {
        return;
    }
    s_disc_count++;
    struct in_addr ipa;
    ipa.s_addr = info.ip.addr;
    const char *ipstr = inet_ntoa(ipa);
    if (ipstr == NULL) {
        return;
    }
    uint8_t mac[6] = {0, 0, 0, 0, 0, 0};
    (void)esp_efuse_mac_get_default(mac);
    char name[NET_DEV_NAME_LEN];
    snprintf(name, sizeof(name), "SmartPCOn-%02X%02X", mac[4], mac[5]);
    const bool usb = usb_link_mounted();
    char resp[160];
    const int rlen = snprintf(resp, sizeof(resp),
                              "@A|DISC|v=1|name=%s|ip=%s|port=%d|fw=%s|proto=%u|net_ver=%u|usb=%d|auth=1",
                              name, ipstr, ALICE_NET_PORT, esp_app_get_description()->version,
                              (unsigned)NET_SERVER_PROTO, (unsigned)ALICE_NET_VER, usb ? 1 : 0);
    if (rlen <= 0 || rlen >= (int)sizeof(resp)) {
        return;
    }
    const int s = (int)sendto(udp_fd, resp, (size_t)rlen, 0, (struct sockaddr *)&src, slen);
    if (s == rlen) {
        ESP_LOGD(TAG, "NET_DISC_REPLY ip=%s usb=%d", ipstr, usb ? 1 : 0);
    }
}

/* ------------------------------------------------------------------ AUTH */

static void net_auth_send_err(int fd, const char *reason)
{
    char buf[80];
    snprintf(buf, sizeof(buf), "@A|ERR|cmd=AUTH|reason=%s", reason);
    (void)net_send_line_fd(fd, buf);
}

/* Неудача AUTH: ERR + rate-limit + закрытие соединения (1 попытка/соединение). */
static void net_auth_fail(const char *reason)
{
    const uint32_t ip = s_client_ip;
    net_auth_note_fail(ip, reason);
    if (s_client_fd >= 0) {
        net_auth_send_err(s_client_fd, reason);
    }
    net_close_client("auth_failed");
}

/* Обработка строки в состоянии до AUTH_OK. */
static void net_handle_auth_line(char *line)
{
    char *fields[12];
    size_t fc = 0;
    char *save = NULL;
    for (char *tok = strtok_r(line, "|", &save); tok != NULL && fc < 12;
         tok = strtok_r(NULL, "|", &save)) {
        fields[fc++] = tok;
    }
    if (fc < 3 || strcmp(fields[0], "@A") != 0 || strcmp(fields[1], "AUTH") != 0) {
        net_auth_fail("bad_arg");
        return;
    }
    const char *ver = NULL;
    const char *nonce = NULL;
    const char *proof = NULL;
    for (size_t i = 2; i < fc; ++i) {
        if (strncmp(fields[i], "ver=", 4) == 0) {
            ver = fields[i] + 4;
        } else if (strncmp(fields[i], "nonce=", 6) == 0) {
            nonce = fields[i] + 6;
        } else if (strncmp(fields[i], "proof=", 6) == 0) {
            proof = fields[i] + 6;
        }
    }
    char ipstr[16];
    net_ip_str(s_client_ip, ipstr);
    /* 0.4.1 (M2): generation/токен могли измениться между строками уже принятого
     * chunk'а — проверяем ПЕРЕД использованием ключа; HMAC считаем по снимку
     * токена под критической секцией (без гонки torn/нулевого ключа). */
    if (s_client_token_gen != s_token_gen) {
        net_close_client("token_changed");
        return;
    }
    uint8_t tok[32];
    uint32_t tok_gen = 0;
    if (!net_token_snapshot(tok, &tok_gen) || tok_gen != s_client_token_gen) {
        net_close_client("token_changed");
        return;
    }
    if (s_auth_state == AUTH_WAIT_REQUEST) {
        if (ver == NULL || strcmp(ver, "1") != 0 || nonce == NULL) {
            net_auth_fail("bad_arg");
            return;
        }
        uint8_t cn[16];
        if (!net_hex_decode(nonce, cn, sizeof(cn))) {
            net_auth_fail("bad_arg");
            return;
        }
        uint8_t sn[16];
        esp_fill_random(sn, sizeof(sn));
        net_hex_encode_lower(cn, sizeof(cn), s_cn_hex);
        net_hex_encode_lower(sn, sizeof(sn), s_sn_hex);
        char msg[96];
    /* 0.5.0: тег протокола AUTH сменён на HomeLab-AUTH-v1 (бренд Home Lab);
     * старые агенты 0.4.x по Wi‑Fi к 0.5.0 не подключатся (USB/OTA работают). */
    snprintf(msg, sizeof(msg), "HomeLab-AUTH-v1|S|%s|%s", s_cn_hex, s_sn_hex);
        uint8_t mac[32];
        if (!net_hmac_sha256(tok, sizeof(tok), msg, mac)) {
            ESP_LOGE(TAG, "NET_AUTH_HMAC_FAILED");
            net_close_client("auth_internal");
            return;
        }
        char proof_hex[65];
        net_hex_encode_lower(mac, sizeof(mac), proof_hex);
        char resp[ALICE_NET_LINE_MAX + 1];
        snprintf(resp, sizeof(resp), "@A|AUTH|ver=1|challenge=%s|server_proof=%s", s_sn_hex,
                 proof_hex);
        if (!net_send_line_fd(s_client_fd, resp)) {
            net_close_client("send_failed");
            return;
        }
    snprintf(msg, sizeof(msg), "HomeLab-AUTH-v1|C|%s|%s", s_cn_hex, s_sn_hex);
        if (!net_hmac_sha256(tok, sizeof(tok), msg, s_expected_proof)) {
            ESP_LOGE(TAG, "NET_AUTH_HMAC_FAILED");
            net_close_client("auth_internal");
            return;
        }
        s_auth_state = AUTH_WAIT_PROOF;
        s_auth_deadline_ms = net_now_ms() + NET_AUTH_TIMEOUT_MS;
        ESP_LOGI(TAG, "NET_AUTH_CHALLENGE ip=%s", ipstr);
        return;
    }
    if (s_auth_state == AUTH_WAIT_PROOF) {
        /* Кадр proof — `@A|AUTH|proof=<64hex>` (без ver; design §2.2/§4.3). */
        if (proof == NULL) {
            net_auth_fail("bad_arg");
            return;
        }
        uint8_t got[32];
        if (!net_hex_decode(proof, got, sizeof(got))) {
            net_auth_fail("bad_auth");
            return;
        }
        /* constant-time сравнение decoded байтов; hex-строки не сравниваем. */
        if (!net_ct_equal(got, s_expected_proof, sizeof(got))) {
            net_auth_fail("bad_auth");
            return;
        }
        /* 0.4.2 (N12): переход в AUTH_OK — под тем же локом, что и смена токена:
         * либо токен уже сменён (→ token_changed), либо AUTH_OK фиксируется до
         * возможной смены (дальше gen-несовпадение закроет сессию в цикле/перед
         * следующей строкой). Микроокно «проверка → AUTH_OK» закрыто. */
        bool ok_to_auth = false;
        taskENTER_CRITICAL(&s_token_lock);
        if (s_client_token_gen == s_token_gen) {
            s_auth_state = AUTH_OK;
            s_client_authed = true;
            ok_to_auth = true;
        }
        taskEXIT_CRITICAL(&s_token_lock);
        if (!ok_to_auth) {
            net_close_client("token_changed");
            return;
        }
        s_last_rx_ms = net_now_ms();
        net_auth_note_ok(s_client_ip);
        if (!net_send_line_fd(s_client_fd, "@A|AUTH|ok|ver=1")) {
            net_close_client("send_failed");
            return;
        }
        ESP_LOGI(TAG, "NET_AUTH_OK ip=%s", ipstr);
        return;
    }
    /* AUTH_OK: повторный AUTH в прикладной протокол не форвардим. */
    net_auth_send_err(s_client_fd, "bad_arg");
}

/* Обработка строки после AUTH_OK: только @A|... (логи/мусор игнорируем). */
static void net_handle_client_line(char *line)
{
    /* 0.4.1 (M2): не обрабатываем прикладные строки из уже принятого chunk'а,
     * если USB смонтирован или сменился/стёрт токен (закрытие до форварда). */
    if (usb_link_mounted()) {
        net_close_client("usb_priority");
        return;
    }
    if (s_client_token_gen != s_token_gen) {
        net_close_client("token_changed");
        return;
    }
    if (s_auth_state != AUTH_OK) {
        net_handle_auth_line(line);
        return;
    }
    if (strncmp(line, "@A|", 3) != 0) {
        return;
    }
    if (strncmp(line, "@A|AUTH|", 9) == 0) {
        net_auth_send_err(s_client_fd, "bad_arg");
        return;
    }
    if (strncmp(line, "@A|DISC|", 9) == 0) {
        return;   /* discovery — только UDP */
    }
    /* 0.4.2 (N12): повторная проверка непосредственно перед форвардом (снимок
     * токена/поколения + USB). Остаточное микроокно между проверкой и вызовом
     * on_line — принято: смена токена/USB-mount закроют сессию до следующей
     * строки/в цикле, а команда уже аутентифицирована действующим токеном. */
    uint32_t on_gen = 0;
    const bool on_has = net_token_snapshot(NULL, &on_gen);
    if (usb_link_mounted()) {
        net_close_client("usb_priority");
        return;
    }
    if (!on_has || on_gen != s_client_token_gen) {
        net_close_client("token_changed");
        return;
    }
    if (s_on_line != NULL) {
        /* app_main: agentHandleNetLine. @A|OTA|… перехватывается до прикладного
         * протокола и уходит в ota_update_submit_line_net() (0.7.0+; usb_only для
         * OTA больше не используется). Эпоха клиента фиксируется там же (0.7.1). */
        s_on_line(line);
    }
}

/* Одно чтение из клиентского сокета (после select; не блокирует). */
static void net_handle_client_rx(void)
{
    char chunk[128];
    const int n = (int)recv(s_client_fd, chunk, sizeof(chunk), 0);
    if (n < 0) {
        if (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR) {
            return;
        }
        net_close_client("recv_failed");
        return;
    }
    if (n == 0) {
        net_close_client("peer_closed");
        return;
    }
    s_last_rx_ms = net_now_ms();
    for (int i = 0; i < n; ++i) {
        const char c = chunk[i];
        if (c == '\r' || c == '\n') {
            if (s_rx_overflow) {
                s_rx_overflow = false;
                s_rx_len = 0;
                continue;
            }
            if (s_rx_len == 0) {
                continue;
            }
            s_rx_line[s_rx_len] = '\0';
            s_rx_len = 0;
            net_handle_client_line(s_rx_line);
            if (s_client_fd < 0) {
                return;
            }
            s_last_rx_ms = net_now_ms();
        } else if (!s_rx_overflow) {
            if (s_rx_len < ALICE_NET_LINE_MAX) {
                s_rx_line[s_rx_len++] = c;
            } else {
                /* >192 Б: игнорируем строку до перевода строки (как usb_link). */
                s_rx_overflow = true;
                s_rx_len = 0;
            }
        }
    }
}

/* ---------------------------------------------------------------- accept */

static void net_handle_accept(void)
{
    struct sockaddr_in peer;
    socklen_t plen = sizeof(peer);
    const int fd = accept(s_listen_fd, (struct sockaddr *)&peer, &plen);
    if (fd < 0) {
        return;
    }
    int nodelay = 1;
    (void)setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &nodelay, sizeof(nodelay));
    const uint32_t ip = (uint32_t)peer.sin_addr.s_addr;
    char ipstr[16];
    net_ip_str(ip, ipstr);
    if (usb_link_mounted()) {
        (void)net_send_line_fd(fd, "@A|ERR|cmd=AUTH|reason=usb_priority");
        close(fd);
        ESP_LOGI(TAG, "NET_CONN_REJECT ip=%s reason=usb_priority", ipstr);
        return;
    }
    uint32_t tok_gen = 0;
    const bool has_token = net_token_snapshot(NULL, &tok_gen);
    if (!has_token) {
        (void)net_send_line_fd(fd, "@A|ERR|cmd=AUTH|reason=no_token");
        close(fd);
        ESP_LOGI(TAG, "NET_CONN_REJECT ip=%s reason=no_token", ipstr);
        return;
    }
    if (s_client_fd >= 0) {
        /* 0.6.0 (B1): мёртвый/зависший старый клиент (нет RX дольше порога)
         * вытесняется новым подключением — иначе после resume ПК донгл держал старый
         * TCP-слот до idle и агент получал busy (27,7 с / 9,6 с). «Свежий» старый
         * клиент — по-прежнему busy: инвариант «один активный клиент» и AUTH сохранены.
         * Для не прошедшего AUTH порог = NET_AUTH_TIMEOUT_MS (2 с). */
        const int64_t age = net_now_ms() - s_last_rx_ms;
        const int64_t stale_ms = (s_auth_state == AUTH_OK) ? NET_CLIENT_STALE_MS : NET_AUTH_TIMEOUT_MS;
        if (age >= stale_ms) {
            char oldstr[16];
            net_ip_str(s_client_ip, oldstr);
            ESP_LOGW(TAG, "NET_CLIENT_STALE ip=%s age_ms=%lld threshold_ms=%lld auth=%d action=evict reason=new_connection",
                     oldstr, (long long)age, (long long)stale_ms, s_auth_state == AUTH_OK ? 1 : 0);
            net_close_client("stale");
        } else {
            (void)net_send_line_fd(fd, "@A|ERR|cmd=AUTH|reason=busy");
            close(fd);
            ESP_LOGI(TAG, "NET_CONN_REJECT ip=%s reason=busy age_ms=%lld threshold_ms=%lld", ipstr,
                     (long long)age, (long long)stale_ms);
            return;
        }
    }
    if (net_ip_blocked(ip)) {
        close(fd);
        ESP_LOGW(TAG, "NET_CONN_REJECT ip=%s reason=rate_limited", ipstr);
        return;
    }
    s_client_fd = fd;
    /* 0.7.1 (m1b): новая эпоха клиента (0 зарезервирован за «клиентов не было»). */
    s_client_epoch++;
    if (s_client_epoch == 0) {
        s_client_epoch = 1;
    }
    s_client_ip = ip;
    s_auth_state = AUTH_WAIT_REQUEST;
    s_client_token_gen = tok_gen;   /* generation из того же снимка (M2) */
    s_client_authed = false;
    s_auth_deadline_ms = net_now_ms() + NET_AUTH_TIMEOUT_MS;
    s_last_rx_ms = net_now_ms();
    net_reset_rx();
    net_enable_keepalive(fd);
    ESP_LOGI(TAG, "NET_CLIENT_ACCEPTED ip=%s", ipstr);
}

/* -------------------------------------------------------------- main task */

static void alice_net_task(void *arg)
{
    (void)arg;
    int64_t last_bind_try_ms = 0;
    char item[ALICE_NET_LINE_MAX + 1];
    while (true) {
        const int64_t now = net_now_ms();
        /* Сокеты: создать/пересоздать (bind может быть не готов до Wi-Fi IP). */
        if (s_listen_fd < 0 || s_udp_fd < 0) {
            if (now - last_bind_try_ms >= NET_BIND_RETRY_MS) {
                last_bind_try_ms = now;
                if (s_listen_fd < 0) {
                    s_listen_fd = net_open_tcp_listener();
                }
                if (s_udp_fd < 0) {
                    s_udp_fd = net_open_udp();
                }
                if (s_listen_fd >= 0 && s_udp_fd >= 0) {
                    s_net_ready = true;   /* 0.4.2 (N11): bind/готовность сокетов */
                    ESP_LOGI(TAG, "NET_SERVER_READY tcp=%d udp=%d port=%d", s_listen_fd, s_udp_fd,
                             ALICE_NET_PORT);
                }
            }
        }
        /* USB приоритетен: смонтирован → закрыть TCP-клиент и очистить TCP TX. */
        if (usb_link_mounted()) {
            if (s_client_fd >= 0) {
                net_close_client("usb_priority");
            } else {
                net_drop_queued("usb_priority");
            }
        }
        /* Смена/стирание токена → активный клиент требует повторного AUTH. */
        if (s_client_fd >= 0 && s_client_token_gen != s_token_gen) {
            net_close_client("token_changed");
        }

        /* 0.4.1 (M4): если в TX-очереди есть строки для активного TCP-клиента —
         * не ждём 100 мс в select (дренаж по 2 строки не должен растягиваться). */
        const bool tx_pending = (s_tx_queue != NULL && s_client_fd >= 0 &&
                                 s_auth_state == AUTH_OK &&
                                 uxQueueMessagesWaiting(s_tx_queue) > 0);
        fd_set rfds;
        FD_ZERO(&rfds);
        int maxfd = -1;
        if (s_listen_fd >= 0) {
            FD_SET(s_listen_fd, &rfds);
            if (s_listen_fd > maxfd) {
                maxfd = s_listen_fd;
            }
        }
        if (s_udp_fd >= 0) {
            FD_SET(s_udp_fd, &rfds);
            if (s_udp_fd > maxfd) {
                maxfd = s_udp_fd;
            }
        }
        if (s_client_fd >= 0) {
            FD_SET(s_client_fd, &rfds);
            if (s_client_fd > maxfd) {
                maxfd = s_client_fd;
            }
        }
        if (maxfd >= 0) {
            struct timeval tv;
            tv.tv_sec = 0;
            tv.tv_usec = tx_pending ? 0 : NET_SELECT_MS * 1000;
            const int sel = select(maxfd + 1, &rfds, NULL, NULL, &tv);
            if (sel > 0) {
                if (s_listen_fd >= 0 && FD_ISSET(s_listen_fd, &rfds)) {
                    net_handle_accept();
                }
                if (s_udp_fd >= 0 && FD_ISSET(s_udp_fd, &rfds)) {
                    net_handle_discovery(s_udp_fd);
                }
                if (s_client_fd >= 0 && FD_ISSET(s_client_fd, &rfds)) {
                    net_handle_client_rx();
                }
            } else if (sel < 0 && errno != EINTR) {
                ESP_LOGW(TAG, "NET_SELECT_ERR errno=%d", errno);
                vTaskDelay(pdMS_TO_TICKS(100));
            }
        } else {
            vTaskDelay(pdMS_TO_TICKS(100));
        }

        /* Таймауты: AUTH 2 с/шаг; idle 30 с после AUTH (0.6.0 B1; было 90 с). */
        const int64_t now2 = net_now_ms();
        if (s_client_fd >= 0) {
            if (s_auth_state != AUTH_OK) {
                if (now2 >= s_auth_deadline_ms) {
                    net_close_client("auth_timeout");
                }
            } else if (now2 - s_last_rx_ms > NET_IDLE_TIMEOUT_MS) {
                char oldstr[16];
                net_ip_str(s_client_ip, oldstr);
                ESP_LOGW(TAG, "NET_CLIENT_STALE ip=%s age_ms=%lld threshold_ms=%d auth=1 action=close reason=idle_timeout",
                         oldstr, (long long)(now2 - s_last_rx_ms), NET_IDLE_TIMEOUT_MS);
                net_close_client("idle_timeout");
            }
        }

        /* Вычитать TX-очередь и отправить активному TCP-клиенту.
         * 0.4.1 (M4): не более 2 строк и общий бюджет 100 мс на итерацию — медленный
         * клиент не задерживает usb_priority/таймауты/discovery; не успевшая строка
         * остаётся в очереди (backpressure), при ошибке/таймауте — закрытие клиента
         * с логом NET_TX_FAILED / NET_TX_DROPPED (без молчаливой потери). */
        if (s_client_fd >= 0 && s_auth_state == AUTH_OK && s_tx_queue != NULL) {
            const int64_t tx_deadline = net_now_ms() + NET_TX_BUDGET_MS;
            for (int n = 0; n < NET_TX_MAX_LINES_PER_ITER; ++n) {
                if (xQueueReceive(s_tx_queue, item, 0) != pdTRUE) {
                    break;
                }
                if (!net_send_line_fd_deadline(s_client_fd, item, tx_deadline)) {
                    const bool usb = usb_link_mounted();
                    /* 0.4.2 (N14): упавшая строка тоже учитывается в drops_total. */
                    const uint32_t total = __atomic_add_fetch(&s_tx_drops, 1, __ATOMIC_RELAXED);
                    ESP_LOGW(TAG, "NET_TX_FAILED reason=%s line_len=%u drops_total=%u",
                             usb ? "usb_priority" : "send_failed", (unsigned)strlen(item),
                             (unsigned)total);
                    net_close_client(usb ? "usb_priority" : "send_failed");
                    break;
                }
            }
        } else if (s_client_fd < 0) {
            net_drop_queued("no_client");
        }
    }
}

/* ------------------------------------------------------------------- start */

esp_err_t alice_net_start(alice_net_line_cb_t on_line)
{
    if (s_inited) {
        return ESP_OK;
    }
    s_on_line = on_line;
    if (s_tx_queue == NULL) {
        s_tx_queue = xQueueCreate(NET_TX_DEPTH, ALICE_NET_LINE_MAX + 1);
        if (s_tx_queue == NULL) {
            return ESP_ERR_NO_MEM;
        }
    }
    net_load_token();
    taskENTER_CRITICAL(&s_token_lock);
    s_token_gen = s_token_gen + 1;
    taskEXIT_CRITICAL(&s_token_lock);
    if (xTaskCreate(alice_net_task, "alice_net", NET_TASK_STACK, NULL, NET_TASK_PRIO, NULL) !=
        pdPASS) {
        vQueueDelete(s_tx_queue);
        s_tx_queue = NULL;
        return ESP_ERR_NO_MEM;
    }
    s_inited = true;
    const bool has_tok = net_token_snapshot(NULL, NULL);   /* N12: чтение под локом */
    ESP_LOGI(TAG, "NET_START port=%u token=%d net_ver=%u free_heap=%u", (unsigned)ALICE_NET_PORT,
             has_tok ? 1 : 0, (unsigned)ALICE_NET_VER,
             (unsigned)esp_get_free_heap_size());
    return ESP_OK;
}
