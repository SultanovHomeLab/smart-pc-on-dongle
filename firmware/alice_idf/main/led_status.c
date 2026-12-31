/*
 * led_status.c — индикация AlicePC на WS2812 (GRB, GPIO48) через аппаратный RMT TX.
 *
 * Версия 0.3.0+: вывод через RMT TX (ESP-IDF 5.5, driver/rmt_tx.h):
 *   - канал RMT TX 10 МГц (0.1 мкс/тик), mem_block_symbols=48, trans_queue_depth=4;
 *   - bytes encoder, msb_first=true, пиксель GRB = 3 байта (G,R,B);
 *   - T0H=0.3 мкс (3 тика), T0L=0.9 мкс (9), T1H=0.8 мкс (8), T1L=0.4 мкс (4),
 *     бит 1.2 мкс — в допусках WS2812; eot_level=0; между кадрами >=40 мс (latch >50 мкс).
 *   - вывод только из задачи led_status при смене цвета (40 мс тик), не из ISR;
 *   - RMT-драйвер уже доступен (CONFIG_RMT_* в sdkconfig), новых компонентов/Kconfig нет.
 * Яркость заметно снижена (см. цвета ниже), чтобы не слепить.
 * Маленький диод питания не управляется.
 *
 * Карта (0.3.1 — отчётливые состояния без «переливания»):
 *   boot — белый 1.2 с; pairing — синее мигание 500 мс; нет IP — жёлтое мигание 500 мс;
 *   нет IP >30 с — красное мигание 150 мс; online pc=0 — ровный синий; pc=1 — ровный
 *   зелёный; pending — плавный бело-голубой пульс (период 1 с, сглаженный); wake —
 *   белая вспышка 400 мс; BOOT hold — жёлто-красное мигание 100 мс; factory reset —
 *   красно-белое 90 мс; ошибка USB — красное мигание 150 мс.
 *   OTA (приоритет выше статуса/pending/wake): активная сессия — 3 контрастных
 *   цвета бегут по кругу: жёлтый → голубой → пурпурный, по 450 мс на цвет
 *   (отчётливо видно, что идёт прошивка; не совпадает с ровным синим/зелёным);
 *   ошибка/таймаут — 3 быстрых красных вспышки + пауза (~2.4 с), затем статус;
 *   OK — зелёная вспышка до ребута; валидация — короткая бело-зелёная вспышка
 *   (заметна и на зелёном статусе).
 * Яркость — как в 0.3.0 (пользователь: «яркости достаточно»).
 */
#include "led_status.h"

#include <string.h>

#include <driver/gpio.h>
#include <driver/rmt_tx.h>
#include <esp_err.h>
#include <esp_log.h>
#include <esp_netif.h>
#include <esp_timer.h>
#include <freertos/FreeRTOS.h>
#include <freertos/task.h>

static const char *TAG = "led";

#define LED_GPIO            GPIO_NUM_48
#define LED_TASK_STACK      4096
#define LED_TASK_PRIORITY   2
#define LED_TICK_MS         40
#define LED_PIXELS          1
/* RMT: 10 МГц -> 0.1 мкс/тик; WS2812: T0H=0.3, T0L=0.9; T1H=0.8, T1L=0.4 мкс. */
#define LED_RMT_RESOLUTION_HZ  (10 * 1000 * 1000)
#define LED_RMT_T0H_TICKS   3
#define LED_RMT_T0L_TICKS   9
#define LED_RMT_T1H_TICKS   8
#define LED_RMT_T1L_TICKS   4

typedef struct {
    uint8_t r;
    uint8_t g;
    uint8_t b;
} led_rgb_t;

/* Приглушённые цвета (снижено ~в 2–3 раза от прежнего; не слепит). */
static const led_rgb_t kOff    = {0, 0, 0};
static const led_rgb_t kBlue   = {0, 0, 50};
static const led_rgb_t kGreen  = {0, 45, 0};
static const led_rgb_t kRed    = {50, 0, 0};
static const led_rgb_t kYellow = {45, 30, 0};
static const led_rgb_t kWhite  = {35, 35, 35};
/* OTA-сессия (уточнение пользователя): 3 контрастных цвета по кругу,
 * по 450 мс: жёлтый → голубой → пурпурный. Не совпадают с ровным синим/зелёным. */
#define LED_OTA_CYCLE_MS 450
static const led_rgb_t kOtaCycle[3] = {
    {55, 32, 0},   /* жёлтый */
    {0, 40, 55},   /* голубой */
    {55, 0, 45},   /* пурпурный */
};
static const led_rgb_t kPendLow = {0, 5, 50};   /* pending: синий ... */
static const led_rgb_t kPendHi  = {20, 45, 62}; /* ... плавно к бело-голубому */

static volatile int s_link = LED_LINK_BOOT;
static volatile bool s_pc_on = false;
static volatile bool s_pc_pending = false;
static volatile bool s_button_hold = false;
static volatile bool s_factory_reset = false;
static volatile bool s_ota_active = false;
static volatile int64_t s_ota_ok_until_ms = 0;
static volatile int64_t s_ota_validated_until_ms = 0;
static volatile int64_t s_ota_err_until_ms = 0;
static volatile int64_t s_ota_err_start_ms = 0;
static volatile int64_t s_ota_cycle_start_ms = 0;
static volatile int64_t s_wake_until_ms = 0;
static int64_t s_no_ip_since_ms = 0;
static int64_t s_boot_ms = 0;
static rmt_channel_handle_t s_rmt_chan = NULL;
static rmt_encoder_handle_t s_rmt_encoder = NULL;
static bool s_rmt_ready = false;

/* WS2812: порядок байт GRB; пакет 24 бита на пиксель. Вызывать из задачи LED. */
static void led_write(const led_rgb_t *c)
{
    if (!s_rmt_ready || s_rmt_chan == NULL || s_rmt_encoder == NULL) {
        return;
    }
    uint8_t grb[3 * LED_PIXELS];
    for (int i = 0; i < LED_PIXELS; ++i) {
        grb[3 * i + 0] = c->g;
        grb[3 * i + 1] = c->r;
        grb[3 * i + 2] = c->b;
    }
    rmt_transmit_config_t tx_cfg = {};
    tx_cfg.loop_count = 0;
    tx_cfg.flags.eot_level = 0;      /* после кадра линия низкая (latch >50 мкс до след. кадра) */
    tx_cfg.flags.queue_nonblocking = 0;
    esp_err_t err = rmt_transmit(s_rmt_chan, s_rmt_encoder, grb, sizeof(grb), &tx_cfg);
    if (err != ESP_OK) {
        ESP_LOGW(TAG, "LED_RMT_TX_FAILED err=%d", (int)err);
        return;
    }
    err = rmt_tx_wait_all_done(s_rmt_chan, 50);
    if (err != ESP_OK) {
        ESP_LOGW(TAG, "LED_RMT_WAIT_FAILED err=%d", (int)err);
    }
}

static bool led_wifi_has_ip(void)
{
    static int64_t last_check_ms = 0;
    static bool last_has_ip = false;
    const int64_t now = esp_timer_get_time() / 1000;
    if (now - last_check_ms < 250) {
        return last_has_ip;
    }
    last_check_ms = now;
    esp_netif_t *netif = esp_netif_get_handle_from_ifkey("WIFI_STA_DEF");
    esp_netif_ip_info_t info;
    memset(&info, 0, sizeof(info));
    last_has_ip = (netif != NULL && esp_netif_get_ip_info(netif, &info) == ESP_OK &&
                   info.ip.addr != 0);
    return last_has_ip;
}

static inline bool led_blink(int64_t now_ms, int64_t half_period_ms)
{
    return ((now_ms / half_period_ms) % 2) == 0;
}

/* Смешать два цвета: permille 0..1000 (0 = a, 1000 = b). */
static led_rgb_t led_mix(const led_rgb_t *a, const led_rgb_t *b, int32_t permille)
{
    if (permille < 0) {
        permille = 0;
    } else if (permille > 1000) {
        permille = 1000;
    }
    led_rgb_t o;
    o.r = (uint8_t)((int32_t)a->r + ((int32_t)b->r - (int32_t)a->r) * permille / 1000);
    o.g = (uint8_t)((int32_t)a->g + ((int32_t)b->g - (int32_t)a->g) * permille / 1000);
    o.b = (uint8_t)((int32_t)a->b + ((int32_t)b->b - (int32_t)a->b) * permille / 1000);
    return o;
}

/* Плавное «дыхание» lo<->hi за period_ms (сглаженный треугольник, smoothstep). */
static led_rgb_t led_breath(int64_t now_ms, int64_t period_ms,
                            const led_rgb_t *lo, const led_rgb_t *hi)
{
    int64_t ph = now_ms % period_ms;
    if (ph < 0) {
        ph = 0;
    }
    const int32_t tri = (ph * 2 <= period_ms) ? (int32_t)(ph * 2000 / period_ms)
                                              : (int32_t)((period_ms - ph) * 2000 / period_ms);
    /* s = x^2*(3-2x), x = tri/1000 -> permille 0..1000 */
    const int32_t s = (int32_t)((int64_t)tri * tri * (3000 - 2 * tri) / 1000000);
    return led_mix(lo, hi, s);
}

static led_rgb_t led_compute(int64_t now_ms)
{
    if (s_factory_reset) {
        // Сброс сопряжения: быстрое красно-белое мигание до перезагрузки.
        return led_blink(now_ms, 90) ? kRed : kWhite;
    }
    if (s_button_hold) {
        // Удержание BOOT: жёлто-красное мигание (видно, что идёт отсчёт).
        return led_blink(now_ms, 100) ? kYellow : kRed;
    }
    // Ошибка OTA: 3 быстрых красных вспышки (120 мс) + пауза (~2.4 с), затем статус.
    if (s_ota_err_until_ms != 0 && now_ms < s_ota_err_until_ms) {
        const int64_t t = now_ms - s_ota_err_start_ms;
        const int64_t p = t % 1500;
        if (p < 720) {
            return ((p / 120) % 2 == 0) ? kRed : kOff;
        }
        return kOff;
    }
    if (s_ota_active) {
        // OTA-сессия: жёлтый → голубой → пурпурный по 450 мс (приоритет выше статуса).
        const int64_t t = now_ms - s_ota_cycle_start_ms;
        const int64_t idx = (t < 0 ? 0 : (t / LED_OTA_CYCLE_MS) % 3);
        return kOtaCycle[(int)idx];
    }
    // Успех OTA: зелёная вспышка до ребута (600 мс) / после валидации.
    if (s_ota_ok_until_ms != 0 && now_ms < s_ota_ok_until_ms) {
        return kGreen;
    }
    if (s_ota_validated_until_ms != 0 && now_ms < s_ota_validated_until_ms) {
        // Короткий белый предвестник + зелёный: заметно и на ровном зелёном (pc=1).
        const int64_t t = now_ms - (s_ota_validated_until_ms - 650);
        return (t < 130) ? kWhite : kGreen;
    }
    if (s_wake_until_ms != 0 && now_ms < s_wake_until_ms) {
        // Отправлено пробуждение (WOL/HID).
        return kWhite;
    }
    switch (s_link) {
    case LED_LINK_PAIRING:
        return led_blink(now_ms, 500) ? kBlue : kOff;
    case LED_LINK_ERROR:
        return led_blink(now_ms, 150) ? kRed : kOff;
    case LED_LINK_ONLINE:
        if (!led_wifi_has_ip()) {
            if (s_no_ip_since_ms == 0) {
                s_no_ip_since_ms = now_ms;
            }
            if (now_ms - s_no_ip_since_ms > 30000) {
                // Нет IP дольше 30 с после сопряжения — ошибка подключения.
                return led_blink(now_ms, 150) ? kRed : kOff;
            }
            return led_blink(now_ms, 500) ? kYellow : kOff;
        }
        s_no_ip_since_ms = 0;
        if (s_pc_pending) {
            // Идёт пробуждение (pending): плавный бело-голубой пульс (1 с).
            return led_breath(now_ms, 1000, &kPendLow, &kPendHi);
        }
        return s_pc_on ? kGreen : kBlue;
    case LED_LINK_BOOT:
    default:
        if (now_ms - s_boot_ms < 1200) {
            return kWhite;
        }
        return led_blink(now_ms, 500) ? kBlue : kOff;
    }
}

static void led_status_task(void *arg)
{
    (void)arg;
    led_rgb_t last = {0, 0, 0};
    bool first = true;
    while (true) {
        const int64_t now_ms = esp_timer_get_time() / 1000;
        const led_rgb_t c = led_compute(now_ms);
        if (first || c.r != last.r || c.g != last.g || c.b != last.b) {
            led_write(&c);
            last = c;
            first = false;
        }
        vTaskDelay(pdMS_TO_TICKS(LED_TICK_MS));
    }
}

static esp_err_t led_rmt_init(void)
{
    rmt_tx_channel_config_t chan_cfg = {};
    chan_cfg.gpio_num = LED_GPIO;
    chan_cfg.clk_src = RMT_CLK_SRC_DEFAULT;
    chan_cfg.resolution_hz = LED_RMT_RESOLUTION_HZ;
    chan_cfg.mem_block_symbols = 48;   /* 24 бита/пиксель; 48 символов с запасом */
    chan_cfg.trans_queue_depth = 4;
    chan_cfg.intr_priority = 0;
    chan_cfg.flags.invert_out = false;
    chan_cfg.flags.with_dma = false;
    chan_cfg.flags.io_loop_back = false;
    chan_cfg.flags.io_od_mode = false;
    chan_cfg.flags.allow_pd = false;
    chan_cfg.flags.init_level = 0;
    esp_err_t err = rmt_new_tx_channel(&chan_cfg, &s_rmt_chan);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "LED_RMT_CHANNEL_FAILED err=%d", (int)err);
        s_rmt_chan = NULL;
        return err;
    }
    rmt_bytes_encoder_config_t enc_cfg = {};
    enc_cfg.bit0.level0 = 1;
    enc_cfg.bit0.duration0 = LED_RMT_T0H_TICKS;
    enc_cfg.bit0.level1 = 0;
    enc_cfg.bit0.duration1 = LED_RMT_T0L_TICKS;
    enc_cfg.bit1.level0 = 1;
    enc_cfg.bit1.duration0 = LED_RMT_T1H_TICKS;
    enc_cfg.bit1.level1 = 0;
    enc_cfg.bit1.duration1 = LED_RMT_T1L_TICKS;
    enc_cfg.flags.msb_first = true;
    err = rmt_new_bytes_encoder(&enc_cfg, &s_rmt_encoder);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "LED_RMT_ENCODER_FAILED err=%d", (int)err);
        (void)rmt_del_channel(s_rmt_chan);
        s_rmt_chan = NULL;
        s_rmt_encoder = NULL;
        return err;
    }
    err = rmt_enable(s_rmt_chan);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "LED_RMT_ENABLE_FAILED err=%d", (int)err);
        (void)rmt_del_encoder(s_rmt_encoder);
        (void)rmt_del_channel(s_rmt_chan);
        s_rmt_chan = NULL;
        s_rmt_encoder = NULL;
        return err;
    }
    s_rmt_ready = true;
    return ESP_OK;
}

esp_err_t led_status_init(void)
{
    s_boot_ms = esp_timer_get_time() / 1000;
    s_link = LED_LINK_BOOT;
    s_pc_on = false;
    s_pc_pending = false;
    s_button_hold = false;
    s_factory_reset = false;
    s_ota_active = false;
    s_ota_ok_until_ms = 0;
    s_ota_validated_until_ms = 0;
    s_ota_err_until_ms = 0;
    s_ota_err_start_ms = 0;
    s_ota_cycle_start_ms = 0;
    s_wake_until_ms = 0;
    s_no_ip_since_ms = 0;
    const esp_err_t rmt_err = led_rmt_init();
    if (rmt_err != ESP_OK) {
        // RMT не поднялся: LED не управляется (не роняем прошивку), задача работает вхолостую.
        ESP_LOGE(TAG, "LED_DISABLED rmt_err=%d", (int)rmt_err);
    }
    if (xTaskCreate(led_status_task, "led_status", LED_TASK_STACK, NULL, LED_TASK_PRIORITY,
                    NULL) != pdPASS) {
        ESP_LOGE(TAG, "LED_TASK_CREATE_FAILED");
        return ESP_ERR_NO_MEM;
    }
    ESP_LOGI(TAG, "LED_WS2812_READY gpio=48 order=GRB rmt=%d res_hz=%d",
             s_rmt_ready ? 1 : 0, LED_RMT_RESOLUTION_HZ);
    return ESP_OK;
}

void led_status_set_link(led_link_t link)
{
    s_link = (int)link;
}

void led_status_set_pc(bool pc_on, bool pending)
{
    s_pc_on = pc_on;
    s_pc_pending = pending;
}

void led_status_pulse_wake(void)
{
    s_wake_until_ms = esp_timer_get_time() / 1000 + 400;
}

void led_status_set_button_hold(bool held)
{
    s_button_hold = held;
}

void led_status_set_factory_reset(void)
{
    s_factory_reset = true;
}

void led_status_ota_event(led_ota_event_t event)
{
    const int64_t now = esp_timer_get_time() / 1000;
    switch (event) {
    case LED_OTA_EVENT_ACTIVE:
        s_ota_active = true;
        s_ota_ok_until_ms = 0;
        s_ota_validated_until_ms = 0;
        s_ota_err_until_ms = 0;
        s_ota_cycle_start_ms = now;   /* цикл начинается с жёлтого */
        break;
    case LED_OTA_EVENT_IDLE:
        s_ota_active = false;
        break;
    case LED_OTA_EVENT_OK:
        s_ota_active = false;
        s_ota_ok_until_ms = now + 900;   /* ребут через 600 мс — зелёная вспышка видна */
        break;
    case LED_OTA_EVENT_ERROR:
        s_ota_active = false;
        s_ota_err_start_ms = now;
        s_ota_err_until_ms = now + 2400; /* 3 красных вспышки + пауза, затем статус */
        break;
    case LED_OTA_EVENT_VALIDATED:
        s_ota_active = false;
        s_ota_validated_until_ms = now + 650; /* бело-зелёная вспышка */
        break;
    default:
        break;
    }
}
