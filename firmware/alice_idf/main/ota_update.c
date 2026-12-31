/*
 * ota_update.c — OTA через USB CDC или AUTH-TCP (@A|OTA|...), см. ota_update.h,
 * docs/protocol.md (0.3.0) и
 *
 * Поток: usb_link/alice_net (RX-задача) -> ota_update_submit_line[_net]() -> очередь ->
 * задача `ota` (parsing, base64, SHA256, запись в неактивный слот, ACK/ERR, ребут).
 * Одна задача-владелец OTA-кадров и одна сессия на USB+TCP; RX-задача не блокируется
 * flash-операциями. 0.7.0: OTA по Wi-Fi = те же кадры по AUTH-TCP; USB OTA
 * без изменений. Валидация rollback не зависит от USB/агента/сети/pairing.
 * 0.7.1: m1a — первый BEGIN после обрыва TCP обрабатывается сразу (старая
 * сессия абортится, новый BEGIN → READY, без «потерянного» BEGIN); m1b — эпоха
 * клиента в ota_msg_t: строки закрытого/прежнего TCP-клиента отбрасываются;
 * m1c — close во время BEGIN (включая esp_ota_begin) ловится до READY (сессия не
 * остаётся осиротевшей); N6 — reason обрыва (peer_closed/usb_priority/…) в OTA_NET_ABORT.
 */
#include "ota_update.h"

#include <inttypes.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "esp_app_desc.h"
#include "esp_err.h"
#include "esp_log.h"
#include "esp_ota_ops.h"
#include "esp_system.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/queue.h"
#include "freertos/task.h"
#include "mbedtls/sha256.h"
#include "sdkconfig.h"
#include "alice_net.h"
#include "usb_link.h"

static const char *TAG = "ota";

#define OTA_TASK_STACK        6144
#define OTA_TASK_PRIORITY     4
/* 0.3.1: очередь RX под окно window=8 (+запас на повтор/backpressure).
 * 16×193 Б ≈ 3.1 КБ; heap ~131 КБ после OTA-модуля — запас есть. */
#define OTA_QUEUE_DEPTH       16
#define OTA_WRITE_BUF_SIZE    4096
#define OTA_MIN_IMAGE_SIZE    0x10000u   /* валидный app заведомо больше */
#define OTA_MIN_FREE_HEAP     32768u
#define OTA_REBOOT_DELAY_MS   600        /* успеть отдать OK/логи до ребута */
#define OTA_PROGRESS_STEP     131072u    /* лог OTA_PROGRESS каждые 128 КБ */

enum {
    OTA_ST_IDLE = 0,
    OTA_ST_RECEIVING,
    OTA_ST_REBOOTING,
};

typedef struct {
    char line[OTA_LINE_MAX + 1];
    bool from_net;   /* 0.7.0: строка пришла из AUTH-TCP (Wi-Fi), иначе USB CDC */
    uint32_t net_epoch;   /* 0.7.1 (m1b): alice_net_client_epoch() на момент постановки (0 — USB) */
} ota_msg_t;

static QueueHandle_t s_queue = NULL;
static TaskHandle_t s_task = NULL;
static ota_send_line_t s_send = NULL;
static ota_led_cb_t s_led = NULL;
static volatile bool s_inited = false;
/* 0.7.0: TCP-клиент закрылся при активной TCP-OTA-сессии → OTA-задача
 * абортит сессию (esp_ota_abort, слот не активируется) в течение ≤~1 с.
 * 0.7.1 (m1c/N6): флаг ставится при ЛЮБОМ закрытии TCP-клиента (без условия
 * RECEIVING && net) — чтобы поймать close во время BEGIN/esp_ota_begin; reason
 * сохраняется и попадает в лог OTA_NET_ABORT. */
static volatile bool s_net_abort_pending = false;
static char s_net_abort_reason[24] = "";

#ifdef CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE
static bool s_pending_verify = false;
static bool s_validated = false;
static bool s_validate_err_logged = false;
static int64_t s_init_ms = 0;
static char s_running_label[16] = "?";
#endif

static struct {
    int state;
    esp_ota_handle_t handle;
    const esp_partition_t *part;
    uint32_t size;
    uint32_t received;
    uint32_t next_seq;
    uint32_t last_progress;
    int64_t last_activity_ms;
    int64_t reboot_at_ms;
    uint8_t expected_sha[32];
    char version[24];
    uint8_t buf[OTA_WRITE_BUF_SIZE];
    size_t buf_used;
    mbedtls_sha256_context sha;
    bool sha_active;
    bool net;   /* 0.7.0: сессия идёт по AUTH-TCP (true) или по USB CDC (false) */
    uint32_t net_epoch;   /* 0.7.1 (m1b): эпоха TCP-клиента, открывшего сессию (0 — USB) */
} s_ota;

static int64_t ota_now_ms(void)
{
    return esp_timer_get_time() / 1000;
}

/* 0.7.1 (N6): причина последнего обрыва TCP-клиента для лога OTA_NET_ABORT
 * (peer_closed/recv_failed/usb_priority/token_changed/send_failed/stale/…). */
static const char *ota_net_abort_reason(void)
{
    return s_net_abort_reason[0] != '\0' ? s_net_abort_reason : "client_closed";
}

static void ota_send(const char *line)
{
    if (s_send == NULL) {
        return;
    }
    /* 0.7.0: ответы TCP-сессии — только в активный AUTH-TCP; при USB mounted
     * или уже закрытом клиенте не шлём их в USB-очередь/чужой канал. USB-сессия — как раньше. */
    if (s_ota.net && !alice_net_active()) {
        return;
    }
    s_send(line);
}

/* @A|OTA|ERR|code=<code> — формат OTA-кадра (одинаков для USB и TCP). Доставка:
 * строка из TCP — только если AUTH-TCP ещё активен; строка из USB — как раньше (mux). */
static void ota_send_err_ex(bool from_net, const char *code)
{
    char buf[80];
    snprintf(buf, sizeof(buf), "@A|OTA|ERR|code=%s", code);
    if (from_net) {
        if (alice_net_active()) {
            ota_send(buf);
        }
    } else if (s_send != NULL) {
        s_send(buf);
    }
}

static void ota_send_err(const char *code)
{
    /* Сессия net → ответ только в TCP; USB/IDLE → mux (как было). */
    ota_send_err_ex(s_ota.net, code);
}

static void ota_hex(const uint8_t *in, size_t n, char *out)
{
    static const char *hexdig = "0123456789abcdef";
    for (size_t i = 0; i < n; ++i) {
        out[2 * i] = hexdig[in[i] >> 4];
        out[2 * i + 1] = hexdig[in[i] & 0x0F];
    }
    out[2 * n] = '\0';
}

static int ota_hex_nibble(char c)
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

static bool ota_parse_sha256(const char *s, uint8_t out[32])
{
    if (s == NULL || strlen(s) != 64) {
        return false;
    }
    for (size_t i = 0; i < 32; ++i) {
        const int hi = ota_hex_nibble(s[2 * i]);
        const int lo = ota_hex_nibble(s[2 * i + 1]);
        if (hi < 0 || lo < 0) {
            return false;
        }
        out[i] = (uint8_t)((hi << 4) | lo);
    }
    return true;
}

static bool ota_valid_version(const char *v)
{
    if (v == NULL) {
        return false;
    }
    const size_t len = strlen(v);
    if (len < 1 || len > 23) {
        return false;
    }
    for (size_t i = 0; i < len; ++i) {
        const char c = v[i];
        const bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') ||
                        (c >= 'A' && c <= 'Z') || c == '.' || c == '_' || c == '-' || c == '+';
        if (!ok) {
            return false;
        }
    }
    return true;
}

static const char *ota_field(char **fields, size_t count, const char *key)
{
    const size_t klen = strlen(key);
    for (size_t i = 3; i < count; ++i) {
        if (strncmp(fields[i], key, klen) == 0 && fields[i][klen] == '=') {
            return fields[i] + klen + 1;
        }
    }
    return NULL;
}

static int ota_b64_val(char c)
{
    if (c >= 'A' && c <= 'Z') {
        return c - 'A';
    }
    if (c >= 'a' && c <= 'z') {
        return c - 'a' + 26;
    }
    if (c >= '0' && c <= '9') {
        return c - '0' + 52;
    }
    if (c == '+') {
        return 62;
    }
    if (c == '/') {
        return 63;
    }
    return -1;
}

/* Строгий base64: длина кратна 4; '=' только в конце (1–2); иной символ — ошибка.
 * Возвращает число decoded-байт или -1. */
static int ota_b64_decode(const char *in, uint8_t *out, size_t out_cap)
{
    if (in == NULL) {
        return -1;
    }
    const size_t in_len = strlen(in);
    if (in_len == 0 || (in_len % 4) != 0) {
        return -1;
    }
    size_t o = 0;
    for (size_t i = 0; i < in_len; i += 4) {
        const int a = ota_b64_val(in[i]);
        const int b = ota_b64_val(in[i + 1]);
        const int c = (in[i + 2] == '=') ? -2 : ota_b64_val(in[i + 2]);
        const int d = (in[i + 3] == '=') ? -2 : ota_b64_val(in[i + 3]);
        if (a < 0 || b < 0 || c == -1 || d == -1) {
            return -1;
        }
        if (c == -2 && d != -2) {
            return -1;
        }
        if ((c == -2 || d == -2) && (i + 4) != in_len) {
            return -1;
        }
        if (o >= out_cap) {
            return -1;
        }
        out[o++] = (uint8_t)((a << 2) | (b >> 4));
        if (c >= 0) {
            if (o >= out_cap) {
                return -1;
            }
            out[o++] = (uint8_t)(((b & 0x0F) << 4) | (c >> 2));
        }
        if (d >= 0) {
            if (o >= out_cap) {
                return -1;
            }
            out[o++] = (uint8_t)(((c & 0x03) << 6) | d);
        }
    }
    return (int)o;
}

/* Закрыть сессию. error=true — LED показывает красный паттерн ошибки OTA;
 * false (ABORT от клиента/обычное завершение) — возврат к обычному статусу. */
static void ota_cleanup_session(bool error)
{
    if (s_ota.handle != 0) {
        (void)esp_ota_abort(s_ota.handle);
        s_ota.handle = 0;
    }
    if (s_ota.sha_active) {
        mbedtls_sha256_free(&s_ota.sha);
        s_ota.sha_active = false;
    }
    s_ota.buf_used = 0;
    s_ota.state = OTA_ST_IDLE;
    s_ota.net = false;   /* 0.7.0: сессия завершена — транспорт сброшен */
    s_ota.net_epoch = 0;   /* 0.7.1 (m1b) */
    if (s_led != NULL) {
        s_led(error ? OTA_LED_EVENT_ERROR : OTA_LED_EVENT_IDLE);
    }
}

/* Отправить ERR и закрыть сессию (если была). */
static void ota_fail(const char *code, const char *detail)
{
    if (detail != NULL) {
        ESP_LOGW(TAG, "OTA_ERR code=%s detail=%s", code, detail);
    } else {
        ESP_LOGW(TAG, "OTA_ERR code=%s", code);
    }
    ota_send_err(code);
    ota_cleanup_session(true);
}

static esp_err_t ota_flush_buf(void)
{
    if (s_ota.buf_used == 0) {
        return ESP_OK;
    }
    const esp_err_t err = esp_ota_write(s_ota.handle, s_ota.buf, s_ota.buf_used);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "OTA_FLASH_WRITE_FAILED err=%d", (int)err);
        return err;
    }
    s_ota.buf_used = 0;
    return ESP_OK;
}

static void ota_handle_begin(char **fields, size_t count, bool from_net, uint32_t net_epoch)
{
    /* 0.7.1 (m1b): BEGIN от нового TCP-клиента при активной net-сессии прежнего
     * клиента — абортить прежнюю сессию (READY уйдёт только новому клиенту). */
    if (from_net && s_ota.state == OTA_ST_RECEIVING && s_ota.net && net_epoch != s_ota.net_epoch) {
        if (s_net_abort_pending) {
            s_net_abort_pending = false;   /* флаг относился к прежнему клиенту */
        }
        ESP_LOGW(TAG, "OTA_NET_ABORT reason=client_changed");
        ota_cleanup_session(true);
    }
    /* 0.7.0: если TCP-клиент закрылся, пока BEGIN стоял в очереди — старая
     * net-сессия (если была) абортится; новый BEGIN продолжает работу.
     * 0.7.1 (m1a/N6): причина — из ota_update_net_disconnected(). */
    if (s_net_abort_pending && s_ota.state == OTA_ST_RECEIVING && s_ota.net) {
        s_net_abort_pending = false;
        ESP_LOGW(TAG, "OTA_NET_ABORT reason=%s", ota_net_abort_reason());
        ota_cleanup_session(true);
    }
    if (s_ota.state != OTA_ST_IDLE) {
        ESP_LOGW(TAG, "OTA_BEGIN rejected busy state=%d", s_ota.state);
        ota_send_err_ex(from_net, "busy");
        return;
    }
    if (from_net) {
        /* OTA по TCP — только при активном AUTH-TCP и не при USB-приоритете. При USB mounted
         * net-задача уже закрывает клиента; здесь — страховка (без ответа в чужой канал). */
        if (usb_link_mounted()) {
            ESP_LOGW(TAG, "OTA_NET_REJECT reason=usb_priority");
            return;
        }
        if (!alice_net_active()) {
            ESP_LOGW(TAG, "OTA_NET_REJECT reason=client_inactive");
            return;
        }
        if (net_epoch != alice_net_client_epoch()) {
            /* 0.7.1 (m1b): строка уже не от текущего клиента. */
            ESP_LOGW(TAG, "OTA_NET_REJECT reason=client_changed");
            return;
        }
    }
    if (!ota_update_available()) {
        ota_send_err_ex(from_net, "no_slot");
        return;
    }
    const char *size_s = ota_field(fields, count, "size");
    const char *sha_s = ota_field(fields, count, "sha256");
    const char *ver_s = ota_field(fields, count, "version");
    if (size_s == NULL || sha_s == NULL || ver_s == NULL) {
        ota_send_err_ex(from_net, "bad_arg");
        return;
    }
    char *end = NULL;
    const unsigned long size = strtoul(size_s, &end, 10);
    if (end == size_s || *end != '\0') {
        ota_send_err_ex(from_net, "bad_arg");
        return;
    }
    uint8_t sha[32];
    if (!ota_parse_sha256(sha_s, sha)) {
        ota_send_err_ex(from_net, "bad_arg");
        return;
    }
    if (!ota_valid_version(ver_s)) {
        ota_send_err_ex(from_net, "bad_arg");
        return;
    }
    if (size < OTA_MIN_IMAGE_SIZE) {
        ota_send_err_ex(from_net, "too_small");
        return;
    }
    const esp_partition_t *upd = esp_ota_get_next_update_partition(NULL);
    const esp_partition_t *run = esp_ota_get_running_partition();
    if (upd == NULL || run == NULL || upd == run) {
        ESP_LOGW(TAG, "OTA_BEGIN no_slot upd=%p run=%p", (const void *)upd, (const void *)run);
        ota_send_err_ex(from_net, "no_slot");
        return;
    }
    if (size > upd->size) {
        ESP_LOGW(TAG, "OTA_BEGIN too_big size=%lu slot=%lu", size, (unsigned long)upd->size);
        ota_send_err_ex(from_net, "too_big");
        return;
    }
    if (esp_get_free_heap_size() < OTA_MIN_FREE_HEAP) {
        ESP_LOGW(TAG, "OTA_BEGIN no_mem heap=%u", (unsigned)esp_get_free_heap_size());
        ota_send_err_ex(from_net, "no_mem");
        return;
    }
    esp_ota_handle_t handle = 0;
    const esp_err_t err = esp_ota_begin(upd, OTA_WITH_SEQUENTIAL_WRITES, &handle);
    if (err != ESP_OK) {
        ESP_LOGW(TAG, "OTA_BEGIN begin_failed err=%d", (int)err);
        if (err == ESP_ERR_OTA_ROLLBACK_INVALID_STATE) {
            ota_send_err_ex(from_net, "rollback_pending");
        } else {
            ota_send_err_ex(from_net, "begin_failed");
        }
        return;
    }
    memset(&s_ota, 0, sizeof(s_ota));
    s_ota.net = from_net;   /* 0.7.0: транспорт сессии (ответы net-сессии — только в AUTH-TCP) */
    s_ota.net_epoch = net_epoch;   /* 0.7.1 (m1b): эпоха клиента сессии */
    s_ota.state = OTA_ST_RECEIVING;
    s_ota.handle = handle;
    s_ota.part = upd;
    s_ota.size = (uint32_t)size;
    s_ota.last_activity_ms = ota_now_ms();
    memcpy(s_ota.expected_sha, sha, sizeof(sha));
    strncpy(s_ota.version, ver_s, sizeof(s_ota.version) - 1);
    mbedtls_sha256_init(&s_ota.sha);
    if (mbedtls_sha256_starts(&s_ota.sha, 0) != 0) {
        ota_fail("begin_failed", "sha_init");
        return;
    }
    s_ota.sha_active = true;
    char hex[65];
    ota_hex(sha, sizeof(sha), hex);
    ESP_LOGI(TAG, "OTA_BEGIN size=%lu sha256=%s slot=%s version=%s", (unsigned long)s_ota.size,
             hex, upd->label, s_ota.version);
    if (from_net) {
        ESP_LOGI(TAG, "OTA_NET_BEGIN size=%lu sha256=%s slot=%s version=%s",
                 (unsigned long)s_ota.size, hex, upd->label, s_ota.version);
    }
    /* 0.7.1 (m1c): TCP-клиент мог закрыться/смениться, пока шёл esp_ota_begin или
     * сразу после присвоения state/net. Проверяем ДО READY; осиротевшую сессию не
     * оставляем (иначе она висела бы до timeout 30 с, а новый BEGIN получал busy). */
    if (from_net) {
        const bool changed = (net_epoch != alice_net_client_epoch());
        if (s_net_abort_pending || changed || !alice_net_active()) {
            if (s_net_abort_pending) {
                s_net_abort_pending = false;
            }
            ESP_LOGW(TAG, "OTA_NET_ABORT reason=%s", changed ? "client_changed" : ota_net_abort_reason());
            ota_cleanup_session(true);
            return;
        }
    }
    char ready[96];
    /* window — последним полем: старые парсеры (chunk/slot по ключам) его игнорируют. */
    snprintf(ready, sizeof(ready), "@A|OTA|READY|chunk=%u|slot=%s|window=%u",
             (unsigned)OTA_CHUNK_SIZE, upd->label, (unsigned)OTA_WINDOW_SIZE);
    ota_send(ready);
    if (s_led != NULL) {
        s_led(OTA_LED_EVENT_ACTIVE);
    }
}

static void ota_handle_data(char **fields, size_t count)
{
    if (s_ota.state == OTA_ST_REBOOTING) {
        ota_send_err("busy");
        return;
    }
    if (s_ota.state != OTA_ST_RECEIVING) {
        ota_send_err("not_started");
        return;
    }
    s_ota.last_activity_ms = ota_now_ms();
    if (count < 5) {
        ota_fail("bad_arg", "data_fields");
        return;
    }
    char *end = NULL;
    const unsigned long seq = strtoul(fields[3], &end, 10);
    if (end == fields[3] || *end != '\0' || seq > 0xFFFFFFul) {
        ota_fail("bad_arg", "seq_parse");
        return;
    }
    if (seq < (unsigned long)s_ota.next_seq) {
        /* 0.3.2 (M1, belt-and-suspenders): ЛЮБОЙ уже принятый seq (< next_seq) —
         * идемпотентный повтор: ACK без записи. Покрывает и потерю ACK последнего
         * seq (next_seq-1), и ретрансмит более старых seq окна (window=8): данные
         * уже в буфере/слоте, повторно не пишутся. seq > next_seq — bad_seq ниже. */
        char ack[40];
        snprintf(ack, sizeof(ack), "@A|OTA|ACK|%lu", seq);
        ota_send(ack);
        return;
    }
    if (seq != (unsigned long)s_ota.next_seq) {
        ESP_LOGW(TAG, "OTA_BAD_SEQ got=%lu expected=%lu", seq, (unsigned long)s_ota.next_seq);
        ota_fail("bad_seq", "seq_out_of_order");
        return;
    }
    uint8_t dec[OTA_CHUNK_SIZE + 8];
    const int len = ota_b64_decode(fields[4], dec, sizeof(dec));
    if (len <= 0) {
        ota_fail("bad_b64", "b64");
        return;
    }
    if (len > OTA_CHUNK_SIZE) {
        ota_fail("chunk_too_big", "chunk");
        return;
    }
    if ((uint32_t)len > (s_ota.size - s_ota.received)) {
        ota_fail("size_overflow", "overflow");
        return;
    }
    if (mbedtls_sha256_update(&s_ota.sha, dec, (size_t)len) != 0) {
        ota_fail("flash", "sha_update");
        return;
    }
    if (s_ota.buf_used + (size_t)len > sizeof(s_ota.buf)) {
        if (ota_flush_buf() != ESP_OK) {
            ota_fail("flash", "write");
            return;
        }
    }
    memcpy(s_ota.buf + s_ota.buf_used, dec, (size_t)len);
    s_ota.buf_used += (size_t)len;
    s_ota.received += (uint32_t)len;
    if (s_ota.buf_used == sizeof(s_ota.buf)) {
        if (ota_flush_buf() != ESP_OK) {
            ota_fail("flash", "write_full");
            return;
        }
    }
    s_ota.next_seq++;
    char ack[40];
    snprintf(ack, sizeof(ack), "@A|OTA|ACK|%lu", seq);
    ota_send(ack);
    if (s_ota.received - s_ota.last_progress >= OTA_PROGRESS_STEP || s_ota.received == s_ota.size) {
        s_ota.last_progress = s_ota.received;
        ESP_LOGI(TAG, "OTA_PROGRESS received=%lu/%lu", (unsigned long)s_ota.received,
                 (unsigned long)s_ota.size);
    }
}

static void ota_handle_end(void)
{
    if (s_ota.state == OTA_ST_REBOOTING) {
        ota_send_err("busy");
        return;
    }
    if (s_ota.state != OTA_ST_RECEIVING) {
        ota_send_err("not_started");
        return;
    }
    s_ota.last_activity_ms = ota_now_ms();
    if (s_ota.received != s_ota.size) {
        ESP_LOGW(TAG, "OTA_END size_mismatch received=%lu size=%lu",
                 (unsigned long)s_ota.received, (unsigned long)s_ota.size);
        ota_fail("size_mismatch", "received!=size");
        return;
    }
    if (ota_flush_buf() != ESP_OK) {
        ota_fail("flash", "flush_end");
        return;
    }
    uint8_t digest[32];
    if (mbedtls_sha256_finish(&s_ota.sha, digest) != 0) {
        ota_fail("sha_mismatch", "finish");
        return;
    }
    if (memcmp(digest, s_ota.expected_sha, sizeof(digest)) != 0) {
        ota_fail("sha_mismatch", "digest");
        return;
    }
    const esp_ota_handle_t handle = s_ota.handle;
    s_ota.handle = 0;
    const esp_err_t end_err = esp_ota_end(handle);
    if (end_err != ESP_OK) {
        ESP_LOGE(TAG, "OTA_END image_invalid err=%d", (int)end_err);
        ota_fail("image_invalid", "esp_ota_end");
        return;
    }
    esp_app_desc_t desc;
    memset(&desc, 0, sizeof(desc));
    if (esp_ota_get_partition_description(s_ota.part, &desc) != ESP_OK) {
        ota_fail("image_invalid", "desc");
        return;
    }
    if (strncmp(desc.project_name, "alice_matter", sizeof(desc.project_name)) != 0) {
        ESP_LOGE(TAG, "OTA_END project_mismatch image=%s", desc.project_name);
        ota_fail("image_invalid", "project");
        return;
    }
    if (strncmp(desc.version, s_ota.version, sizeof(desc.version)) != 0) {
        ESP_LOGE(TAG, "OTA_END version_mismatch image=%s want=%s", desc.version, s_ota.version);
        ota_fail("version_mismatch", "version");
        return;
    }
    const esp_err_t boot_err = esp_ota_set_boot_partition(s_ota.part);
    if (boot_err != ESP_OK) {
        ESP_LOGE(TAG, "OTA_END set_boot_failed err=%d", (int)boot_err);
        ota_fail("set_boot_failed", "set_boot");
        return;
    }
    char hex[65];
    ota_hex(s_ota.expected_sha, sizeof(s_ota.expected_sha), hex);
    ESP_LOGI(TAG, "OTA_OK size=%lu sha256=%s slot=%s version=%s", (unsigned long)s_ota.size, hex,
             s_ota.part->label, s_ota.version);
    if (s_ota.net) {
        ESP_LOGI(TAG, "OTA_NET_OK slot=%s version=%s", s_ota.part->label, s_ota.version);
    }
    char ok[OTA_LINE_MAX + 1];
    snprintf(ok, sizeof(ok), "@A|OTA|OK|size=%lu|sha256=%s|slot=%s|version=%s|reboot=1",
             (unsigned long)s_ota.size, hex, s_ota.part->label, s_ota.version);
    ota_send(ok);
    if (s_led != NULL) {
        s_led(OTA_LED_EVENT_OK);   /* зелёная вспышка до ребута (600 мс) */
    }
    if (s_ota.sha_active) {
        mbedtls_sha256_free(&s_ota.sha);
        s_ota.sha_active = false;
    }
    s_ota.buf_used = 0;
    s_ota.state = OTA_ST_REBOOTING;
    s_ota.reboot_at_ms = ota_now_ms() + OTA_REBOOT_DELAY_MS;
    s_ota.last_activity_ms = ota_now_ms();
}

static void ota_handle_abort(void)
{
    if (s_ota.state == OTA_ST_REBOOTING) {
        ota_send_err("busy");
        return;
    }
    if (s_ota.state == OTA_ST_RECEIVING) {
        ESP_LOGI(TAG, "OTA_ABORTED reason=agent");
        ota_cleanup_session(false);
    }
    ota_send("@A|OTA|ABORTED");
}

static void ota_dispatch_msg(const ota_msg_t *msg)
{
    char buf[OTA_LINE_MAX + 1];
    memcpy(buf, msg->line, sizeof(buf));
    buf[OTA_LINE_MAX] = '\0';
    char *fields[12];
    size_t count = 0;
    char *save = NULL;
    for (char *tok = strtok_r(buf, "|", &save); tok != NULL && count < 12;
         tok = strtok_r(NULL, "|", &save)) {
        fields[count++] = tok;
    }
    if (count < 3 || strcmp(fields[0], "@A") != 0 || strcmp(fields[1], "OTA") != 0) {
        ota_send_err("bad_arg");
        return;
    }
    const char *cmd = fields[2];
    const bool from_net = msg->from_net;
    const uint32_t net_epoch = msg->net_epoch;
    /* 0.7.0: строки из TCP обрабатываем только при активном AUTH-TCP (не при
     * USB-приоритете/закрытом клиенте); ответы в чужой канал не шлём. */
    if (from_net && !alice_net_active()) {
        return;
    }
    /* 0.7.1 (m1b): строка поставлена в очередь прежним/закрытым TCP-клиентом (эпоха
     * не совпадает с текущей) — молча отбрасываем: ответы не должны уйти новому
     * клиенту, а старый BEGIN не должен открыть сессию с чужим READY. */
    if (from_net && net_epoch != alice_net_client_epoch()) {
        return;
    }
    /* Строки уже закрытого TCP-клиента: если пришёл флаг обрыва — абортим net-сессию
     * (esp_ota_abort, слот не активируется; OK не шлём). 0.7.1 (m1a): для BEGIN после
     * аборта продолжаем обработку (fall-through) — новый BEGIN сразу получает READY;
     * 0.7.1 (N6): reason — из ota_update_net_disconnected(). */
    if (from_net && s_net_abort_pending) {
        s_net_abort_pending = false;
        if (s_ota.state == OTA_ST_RECEIVING && s_ota.net) {
            ESP_LOGW(TAG, "OTA_NET_ABORT reason=%s", ota_net_abort_reason());
            ota_cleanup_session(true);
            if (strcmp(cmd, "BEGIN") != 0) {
                return;
            }
        }
    }
    if (strcmp(cmd, "BEGIN") == 0) {
        ota_handle_begin(fields, count, from_net, net_epoch);
        return;
    }
    /* 0.7.1 (m1b, страховка): DATA/END/ABORT от клиента, который не открывал текущую
     * net-сессию — абортить сессию прежнего клиента и строку не применять. */
    if (from_net && s_ota.state == OTA_ST_RECEIVING && s_ota.net && net_epoch != s_ota.net_epoch) {
        ESP_LOGW(TAG, "OTA_NET_ABORT reason=client_changed");
        ota_cleanup_session(true);
        return;
    }
    /* 0.7.0: при активной сессии другого транспорта USB-строке — busy в USB (mux),
     * net-строку игнорируем (TCP-клиент уже закрывается; ответ слать некуда). */
    if (s_ota.state == OTA_ST_RECEIVING && from_net != s_ota.net) {
        if (!from_net) {
            ota_send_err_ex(false, "busy");
        }
        return;
    }
    if (strcmp(cmd, "DATA") == 0) {
        ota_handle_data(fields, count);
    } else if (strcmp(cmd, "END") == 0) {
        ota_handle_end();
    } else if (strcmp(cmd, "ABORT") == 0) {
        ota_handle_abort();
    } else {
        ESP_LOGW(TAG, "OTA_UNKNOWN_CMD %s", cmd);
        ota_send_err("bad_arg");
    }
}

static void ota_housekeeping(void)
{
    /* 0.7.0: быстрый abort net-OTA при обрыве TCP-клиента (флаг ставит
     * ota_update_net_disconnected из net_close_client). ≤~0.5–1 с (тик задачи). */
    if (s_net_abort_pending) {
        s_net_abort_pending = false;
        if (s_ota.state == OTA_ST_RECEIVING && s_ota.net) {
            ESP_LOGW(TAG, "OTA_NET_ABORT reason=%s", ota_net_abort_reason());
            ota_cleanup_session(true);
        }
    }
    const int64_t now = ota_now_ms();
    if (s_ota.state == OTA_ST_RECEIVING && (now - s_ota.last_activity_ms) > OTA_SESSION_TIMEOUT_MS) {
        ESP_LOGW(TAG, "OTA_TIMEOUT idle_ms=%lld", (long long)(now - s_ota.last_activity_ms));
        ota_send_err("timeout");
        ota_cleanup_session(true);
    }
    if (s_ota.state == OTA_ST_REBOOTING && now >= s_ota.reboot_at_ms) {
        ESP_LOGI(TAG, "OTA_REBOOT");
        vTaskDelay(pdMS_TO_TICKS(50));
        esp_restart();
    }
#ifdef CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE
    if (s_pending_verify && !s_validated && (now - s_init_ms) >= OTA_VALIDATE_DELAY_MS) {
        /* Валидация НЕ зависит от USB/агента/Wi-Fi/pairing: только успешная
         * инициализация приложения (ota_update_init в конце app_main). */
        const esp_err_t err = esp_ota_mark_app_valid_cancel_rollback();
        if (err == ESP_OK) {
            s_validated = true;
            s_pending_verify = false;
            ESP_LOGI(TAG, "OTA_VALIDATED fw=%s slot=%s", esp_app_get_description()->version,
                     s_running_label);
            if (s_led != NULL) {
                s_led(OTA_LED_EVENT_VALIDATED);   /* короткая зелёная вспышка */
            }
        } else if (!s_validate_err_logged) {
            s_validate_err_logged = true;
            ESP_LOGE(TAG, "OTA_VALIDATE_FAILED err=%d", (int)err);
        }
    }
#endif
}

static void ota_task(void *arg)
{
    (void)arg;
    ota_msg_t msg;
    while (true) {
        if (xQueueReceive(s_queue, &msg, pdMS_TO_TICKS(500)) == pdTRUE) {
            ota_dispatch_msg(&msg);
        }
        ota_housekeeping();
    }
}

bool ota_update_available(void)
{
    static int8_t cached = -1;
    if (cached < 0) {
        const esp_partition_t *upd = esp_ota_get_next_update_partition(NULL);
        const esp_partition_t *run = esp_ota_get_running_partition();
        cached = (upd != NULL && run != NULL && upd != run) ? 1 : 0;
    }
    return cached > 0;
}

bool ota_update_active(void)
{
    return s_ota.state != OTA_ST_IDLE;
}

bool ota_update_rebooting(void)
{
    return s_ota.state == OTA_ST_REBOOTING;
}

esp_err_t ota_update_init(ota_send_line_t send_line, ota_led_cb_t led_cb)
{
    if (s_inited) {
        return ESP_OK;
    }
    s_send = send_line;
    s_led = led_cb;
    s_queue = xQueueCreate(OTA_QUEUE_DEPTH, sizeof(ota_msg_t));
    if (s_queue == NULL) {
        return ESP_ERR_NO_MEM;
    }
#ifdef CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE
    s_init_ms = ota_now_ms();
    const esp_partition_t *run = esp_ota_get_running_partition();
    if (run != NULL) {
        strncpy(s_running_label, run->label, sizeof(s_running_label) - 1);
        esp_ota_img_states_t st = ESP_OTA_IMG_UNDEFINED;
        const esp_err_t serr = esp_ota_get_state_partition(run, &st);
        ESP_LOGI(TAG, "OTA_RUNNING slot=%s state=%d", s_running_label, (int)st);
        if (serr == ESP_OK && st == ESP_OTA_IMG_PENDING_VERIFY) {
            s_pending_verify = true;
            ESP_LOGI(TAG, "OTA_PENDING_VERIFY slot=%s fw=%s", s_running_label,
                     esp_app_get_description()->version);
        }
    }
#else
    const esp_partition_t *run = esp_ota_get_running_partition();
    ESP_LOGI(TAG, "OTA_RUNNING slot=%s rollback=0", run != NULL ? run->label : "?");
#endif
    s_ota.state = OTA_ST_IDLE;
    s_ota.handle = 0;
    s_inited = true;
    const BaseType_t ok = xTaskCreate(ota_task, "ota", OTA_TASK_STACK, NULL, OTA_TASK_PRIORITY, &s_task);
    if (ok != pdPASS) {
        s_inited = false;
        vQueueDelete(s_queue);
        s_queue = NULL;
        return ESP_ERR_NO_MEM;
    }
    ESP_LOGI(TAG, "OTA_INIT available=%d chunk=%u window=%u timeout_ms=%u",
             ota_update_available() ? 1 : 0, (unsigned)OTA_CHUNK_SIZE,
             (unsigned)OTA_WINDOW_SIZE, (unsigned)OTA_SESSION_TIMEOUT_MS);
    return ESP_OK;
}

static bool ota_submit_line(const char *line, bool from_net)
{
    if (!s_inited || line == NULL || s_queue == NULL) {
        return false;
    }
    if (strncmp(line, "@A|OTA|", 7) != 0) {
        return false;
    }
    ota_msg_t msg;
    memset(&msg, 0, sizeof(msg));
    msg.from_net = from_net;
    /* 0.7.1 (m1b): фиксируем эпоху клиента в момент постановки строки в очередь. */
    msg.net_epoch = from_net ? alice_net_client_epoch() : 0;
    size_t len = strnlen(line, OTA_LINE_MAX);
    if (len > OTA_LINE_MAX) {
        len = OTA_LINE_MAX;
    }
    memcpy(msg.line, line, len);
    msg.line[len] = '\0';
    if (xQueueSend(s_queue, &msg, 0) != pdTRUE) {
        ESP_LOGW(TAG, "OTA_QUEUE_FULL");
        ota_send_err_ex(from_net, "busy");
    }
    return true;
}

bool ota_update_submit_line(const char *line)
{
    return ota_submit_line(line, false);
}

bool ota_update_submit_line_net(const char *line)
{
    return ota_submit_line(line, true);
}

void ota_update_net_disconnected(const char *reason)
{
    if (!s_inited) {
        return;
    }
    /* 0.7.1 (N6): сохраняем причину обрыва (peer_closed/usb_priority/token_changed/…)
     * — она попадёт в лог OTA_NET_ABORT. */
    const char *r = (reason != NULL && reason[0] != '\0') ? reason : "client_closed";
    snprintf(s_net_abort_reason, sizeof(s_net_abort_reason), "%s", r);
    /* 0.7.1 (m1c): флаг ставим при ЛЮБОМ закрытии TCP-клиента. Раньше условие
     * RECEIVING && net теряло close во время BEGIN (state ещё IDLE / esp_ota_begin):
     * сессия оставалась осиротевшей до timeout 30 с. OTA-задача применяет флаг только
     * к активной net-сессии; для USB-сессии/IDLE он просто сбрасывается. Саму очистку
     * делает задача `ota` (ota_dispatch_msg/ota_handle_begin/ota_housekeeping). */
    s_net_abort_pending = true;
}
