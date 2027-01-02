/*
 * usb_link.c — реализация композита CDC ACM + HID keyboard/mouse для AlicePC.
 * Проверено сборкой (IDF 5.5.5, esp_tinyusb 2.4.0).
 */
#include "usb_link.h"

#include <stdarg.h>
#include <stdio.h>
#include <string.h>

#include "sdkconfig.h"
#include "esp_err.h"
#include "esp_log.h"
#include "esp_mac.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "freertos/semphr.h"
#include "freertos/queue.h"

#include "tinyusb.h"
#include "tinyusb_default_config.h"
#include "tinyusb_cdc_acm.h"
#include "class/hid/hid_device.h"

static const char *TAG = "usb_link";

/* 0.7.2: RX-задача USB вызывает обработчики агента; стек 4096
 * переполнялся на @A|PAIR|OPEN → OpenBasicCommissioningWindow() (глубокий путь
 * CHIP/BLE). 0.7.3 вынесла OPEN/CLOSE в CHIP-поток, но 0.7.5-тест с USB-стеком
 * 4096 показал падение на @A|PAIR|CLOSE (порча TWDT-списка; high-water USB 852 Б
 * на idle) — возвращаем 8192. */
#define USB_LINK_TASK_STACK   8192

/* ============================ USB descriptors ============================ */

#define ALICE_USB_VID          0x303A
#define ALICE_USB_PID          0x82A0
#define ALICE_USB_BCD_DEVICE   0x0200

/* Интерфейсы: CDC Communication 0, CDC Data 1, HID 2 (как в ADR-0004). */
enum {
    ITF_CDC = 0,
    ITF_CDC_DATA = 1,
    ITF_HID = 2,
    ITF_COUNT = 3,
};

/* Индексы строк. Максимум в esp_tinyusb — 8 (USB_STRING_DESCRIPTOR_ARRAY_SIZE). */
enum {
    STR_LANGID = 0,
    STR_MANUFACTURER = 1,
    STR_PRODUCT = 2,
    STR_SERIAL = 3,
    STR_CDC = 4,
    STR_HID = 5,
    STR_COUNT = 6,
};

/* Report IDs внутри одного HID-интерфейса. */
enum {
    HID_REPORT_ID_KEYBOARD = 1,
    HID_REPORT_ID_MOUSE = 2,
};

/* Дескриптор отчётов: клавиатура (report ID 1) + мышь (report ID 2).
 * bInterfaceProtocol = 0 (не boot): Windows использует report protocol и
 * создаёт HID-клавиатуру и HID-мышь по top-level collections. */
static const uint8_t s_hid_report_desc[] = {
    TUD_HID_REPORT_DESC_KEYBOARD(HID_REPORT_ID(HID_REPORT_ID_KEYBOARD)),
    TUD_HID_REPORT_DESC_MOUSE(HID_REPORT_ID(HID_REPORT_ID_MOUSE)),
};

/* Собственный configuration descriptor: HID в default-дескриптор esp_tinyusb
 * не входит, поэтому composite задаётся вручную.
 * Endpoint layout: CDC notif IN 0x81 (8 B), CDC data OUT 0x02 / IN 0x82 (64 B),
 * HID IN 0x83 (16 B, interval 10 ms). TUD_CDC_DESCRIPTOR содержит IAD (IF0-1). */
#define ALICE_CONFIG_TOTAL_LEN \
    (TUD_CONFIG_DESC_LEN + TUD_CDC_DESC_LEN + TUD_HID_DESC_LEN)

static const uint8_t s_config_desc[] = {
    TUD_CONFIG_DESCRIPTOR(1, ITF_COUNT, 0, ALICE_CONFIG_TOTAL_LEN,
                          TUSB_DESC_CONFIG_ATT_REMOTE_WAKEUP, 500),
    TUD_CDC_DESCRIPTOR(ITF_CDC, STR_CDC, 0x81, 8, 0x02, 0x82, 64),
    TUD_HID_DESCRIPTOR(ITF_HID, STR_HID, false, sizeof(s_hid_report_desc), 0x83, 16, 10),
};

_Static_assert(sizeof(s_config_desc) == ALICE_CONFIG_TOTAL_LEN,
               "configuration descriptor length mismatch");

/* Device descriptor: composite device class (IAD) 0xEF/0x02/0x01. */
static const tusb_desc_device_t s_device_desc = {
    .bLength = sizeof(tusb_desc_device_t),
    .bDescriptorType = TUSB_DESC_DEVICE,
    .bcdUSB = 0x0200,
    .bDeviceClass = TUSB_CLASS_MISC,
    .bDeviceSubClass = MISC_SUBCLASS_COMMON,
    .bDeviceProtocol = MISC_PROTOCOL_IAD,
    .bMaxPacketSize0 = CFG_TUD_ENDPOINT0_SIZE,
    .idVendor = ALICE_USB_VID,
    .idProduct = ALICE_USB_PID,
    .bcdDevice = ALICE_USB_BCD_DEVICE,
    .iManufacturer = STR_MANUFACTURER,
    .iProduct = STR_PRODUCT,
    .iSerialNumber = STR_SERIAL,
    .bNumConfigurations = 1,
};

static char s_serial[24];
static const char s_langid[2] = {0x09, 0x04}; /* English (US) */
static const char *s_strings[STR_COUNT];

/* ============================ HID callbacks ============================ */

/* Обязательные HID-callback'и TinyUSB (в esp_tinyusb они не определены). */
uint8_t const *tud_hid_descriptor_report_cb(uint8_t instance)
{
    (void)instance;
    return s_hid_report_desc;
}

uint16_t tud_hid_get_report_cb(uint8_t instance, uint8_t report_id,
                               hid_report_type_t report_type, uint8_t *buffer,
                               uint16_t reqlen)
{
    (void)instance;
    (void)report_id;
    (void)report_type;
    (void)buffer;
    (void)reqlen;
    return 0; /* STALL GET_REPORT: отчёты только исходящие (IN) */
}

/* SET_REPORT / OUT: LEDs клавиатуры и прочее не используем. */
void tud_hid_set_report_cb(uint8_t instance, uint8_t report_id,
                           hid_report_type_t report_type,
                           uint8_t const *buffer, uint16_t bufsize)
{
    (void)instance;
    (void)report_id;
    (void)report_type;
    (void)buffer;
    (void)bufsize;
}

/* ============================ HID helpers ============================ */

bool usb_link_usb_suspended(void)
{
    return tud_inited() && tud_suspended();
}

bool usb_link_hid_ready(void)
{
    return usb_link_mounted() && tud_hid_ready();
}

esp_err_t usb_link_remote_wakeup(void)
{
    /* esp_tinyusb: требует CONFIG_TINYUSB_SUSPEND_CALLBACK=y (флаг remote
     * wakeup от хоста) и tud_suspended(); при отсутствии — INVALID_STATE /
     * NOT_ALLOWED. */
    return tinyusb_remote_wakeup();
}

bool usb_link_hid_keyboard(uint8_t report_id, uint8_t modifier, const uint8_t keycode[6])
{
    /* TinyUSB 0.21: первый аргумент — report ID (0 — без report ID). */
    return tud_hid_keyboard_report(report_id, modifier, keycode);
}

bool usb_link_hid_mouse(uint8_t report_id, uint8_t buttons, int8_t x, int8_t y)
{
    return tud_hid_mouse_report(report_id, buttons, x, y, 0, 0);
}

/* ---- Готовый HID-импульс (используется agentSendHidPulse в app_main) ---- */

enum {
    ALICE_HID_KEY_SPACE = 0,
    ALICE_HID_KEY_ESC = 1,
    ALICE_HID_KEY_RCLICK = 2,
    ALICE_HID_KEY_NONE = 3,
};

#define ALICE_HID_HOLD_MS          40
#define ALICE_HID_PRESS_WAIT_MS    200
#define ALICE_HID_RELEASE_WAIT_MS  1000

static bool wait_hid_ready(uint32_t timeout_ms)
{
    const int64_t deadline = esp_timer_get_time() + (int64_t)timeout_ms * 1000;
    for (;;) {
        if (usb_link_hid_ready()) {
            return true;
        }
        if (esp_timer_get_time() >= deadline) {
            return usb_link_hid_ready();
        }
        vTaskDelay(pdMS_TO_TICKS(5));
    }
}

/* release с ретраями: нельзя оставить клавишу/кнопку зажатой. */
static bool release_keyboard_report(void)
{
    const int64_t deadline = esp_timer_get_time() + (int64_t)ALICE_HID_RELEASE_WAIT_MS * 1000;
    for (;;) {
        if (wait_hid_ready(50) && usb_link_hid_keyboard(HID_REPORT_ID_KEYBOARD, 0, NULL)) {
            return true;
        }
        if (esp_timer_get_time() >= deadline) {
            return false;
        }
        vTaskDelay(pdMS_TO_TICKS(5));
    }
}

static bool release_mouse_report(void)
{
    const int64_t deadline = esp_timer_get_time() + (int64_t)ALICE_HID_RELEASE_WAIT_MS * 1000;
    for (;;) {
        if (wait_hid_ready(50) && usb_link_hid_mouse(HID_REPORT_ID_MOUSE, 0, 0, 0)) {
            return true;
        }
        if (esp_timer_get_time() >= deadline) {
            return false;
        }
        vTaskDelay(pdMS_TO_TICKS(5));
    }
}

bool usb_link_hid_pulse(uint8_t hid_key, bool *mounted_out)
{
    if (mounted_out != NULL) {
        *mounted_out = usb_link_mounted();
    }
    if (!usb_link_mounted()) {
        ESP_LOGW(TAG, "HID_NOT_MOUNTED");
        return false;
    }
    if (hid_key > ALICE_HID_KEY_NONE || hid_key == ALICE_HID_KEY_NONE) {
        ESP_LOGW(TAG, "HID_KEY_NONE");
        return false;
    }

    /* S3/S4: шина в suspend. Без remote wakeup хост не начнёт опрос
     * interrupt IN, поэтому сначала просим resume и ждём его. */
    if (usb_link_usb_suspended()) {
        const esp_err_t werr = usb_link_remote_wakeup();
        ESP_LOGI(TAG, "HID_REMOTE_WAKEUP err=%d", (int)werr);
        const int64_t deadline = esp_timer_get_time() + 300 * 1000;
        while (usb_link_usb_suspended() && esp_timer_get_time() < deadline) {
            vTaskDelay(pdMS_TO_TICKS(5));
        }
        if (usb_link_usb_suspended()) {
            ESP_LOGW(TAG, "HID_RESUME_TIMEOUT");
            return false;
        }
    }

    if (!wait_hid_ready(ALICE_HID_PRESS_WAIT_MS)) {
        ESP_LOGW(TAG, "HID_NOT_READY");
        return false;
    }

    if (hid_key == ALICE_HID_KEY_RCLICK) {
        if (!usb_link_hid_mouse(HID_REPORT_ID_MOUSE, MOUSE_BUTTON_RIGHT, 0, 0)) {
            ESP_LOGW(TAG, "HID_PRESS_FAILED key=RCLICK");
            return false;
        }
        vTaskDelay(pdMS_TO_TICKS(ALICE_HID_HOLD_MS));
        const bool released = release_mouse_report();
        if (!released) {
            ESP_LOGE(TAG, "HID_RELEASE_FAILED key=RCLICK");
        }
        return released;
    }

    uint8_t keycode[6] = {0};
    keycode[0] = (hid_key == ALICE_HID_KEY_SPACE) ? HID_KEY_SPACE : HID_KEY_ESCAPE;
    if (!usb_link_hid_keyboard(HID_REPORT_ID_KEYBOARD, 0, keycode)) {
        ESP_LOGW(TAG, "HID_PRESS_FAILED key=%u", (unsigned)hid_key);
        return false;
    }
    vTaskDelay(pdMS_TO_TICKS(ALICE_HID_HOLD_MS));
    const bool released = release_keyboard_report();
    if (!released) {
        ESP_LOGE(TAG, "HID_RELEASE_FAILED key=%u", (unsigned)hid_key);
    }
    return released;
}

/* ============================ TX / log hook ============================ */

#define USB_LOG_BUF_SIZE 256

static SemaphoreHandle_t s_tx_mutex;
static SemaphoreHandle_t s_log_mutex;
static QueueHandle_t s_tx_queue;
static vprintf_like_t s_prev_vprintf;
/* Одна строка лога; доступ только под s_log_mutex (см. usb_log_vprintf). */
static char s_log_line[USB_LOG_BUF_SIZE];
static volatile uint32_t s_log_drops;
static volatile uint32_t s_frame_drops;
/* 0.7.7: эпоха монтирования — capability журнала привязана к
 * текущему подключению USB (см. usb_link_mount_epoch()). */
static volatile uint32_t s_mount_epoch = 0;

bool usb_link_mounted(void)
{
    return tud_inited() && tud_mounted();
}

uint32_t usb_link_mount_epoch(void)
{
    return s_mount_epoch;
}

const char *usb_link_serial(void)
{
    return s_serial;
}

uint32_t usb_link_dropped_logs(void)
{
    return s_log_drops;
}

uint32_t usb_link_dropped_frames(void)
{
    return s_frame_drops;
}

/* Записать в CDC одну строку лога. Никогда не блокирует: если хост не
 * смонтирован/нет места/мьютекс занят — дроп. Гарантирует, что на проводе
 * каждый кусок лога заканчивается '\n' (иначе следующий @A|-кадр склеился бы
 * с недописанной строкой лога). Логи занимают только часть FIFO сверх
 * USB_LINK_PROTO_RESERVE, зарезервированной под протокол. */
static void log_emit(const char *data, size_t len)
{
    if (len == 0) {
        return;
    }
    const bool need_nl = (data[len - 1] != '\n');
    const size_t total = len + (need_nl ? 1 : 0);

    if (!usb_link_mounted() || s_tx_mutex == NULL ||
        xSemaphoreTake(s_tx_mutex, 0) != pdTRUE) {
        s_log_drops += (uint32_t)total;
        return;
    }

    const uint32_t avail = tud_cdc_n_write_available(USB_LINK_CDC_ITF);
    if (avail <= USB_LINK_PROTO_RESERVE ||
        (avail - USB_LINK_PROTO_RESERVE) < total) {
        s_log_drops += (uint32_t)total;
        xSemaphoreGive(s_tx_mutex);
        return;
    }

    size_t queued = tinyusb_cdcacm_write_queue(USB_LINK_CDC_ITF,
                                               (const uint8_t *)data, len);
    if (queued == len && need_nl) {
        const uint8_t nl = '\n';
        if (tinyusb_cdcacm_write_queue(USB_LINK_CDC_ITF, &nl, 1) != 1) {
            queued = len - 1; /* на практике не бывает: место проверено выше */
        }
    }
    if (queued < len) {
        s_log_drops += (uint32_t)(total - queued);
    }
    (void)tinyusb_cdcacm_write_flush(USB_LINK_CDC_ITF, 0);
    xSemaphoreGive(s_tx_mutex);
}

/* esp_log_set_vprintf(): в IDF 5.5.5 у нас CONFIG_LOG_VERSION_1=y, поэтому
 * esp_log_va() просто вызывает перехватчик с уже собранной строкой (уровень,
 * timestamp, тег и '\n' включены в format) БЕЗ общей блокировки. Отсюда:
 *  - s_log_line форматируется и отправляется только под s_log_mutex (он
 *    отдельный от s_tx_mutex, который берёт log_emit);
 *  - общего буфера-накопителя и memmove больше нет: один вызов хука = один
 *    vsnprintf прямо в статический буфер + одна запись в CDC. Это устраняет
 *    и гонку (раньше s_log_len меняли параллельно, и memmove получал
 *    отрицательную длину), и chunk[160]/memmove из стека вызывающей задачи;
 *  - до mount отдаём лог прежнему sink'у (UART0). */
static int usb_log_vprintf(const char *fmt, va_list args)
{
    if (s_prev_vprintf == NULL) {
        return 0;
    }
    if (!usb_link_mounted()) {
        return s_prev_vprintf(fmt, args);
    }
    if (s_log_mutex == NULL ||
        xSemaphoreTake(s_log_mutex, pdMS_TO_TICKS(20)) != pdTRUE) {
        return 0;
    }

    va_list copy;
    va_copy(copy, args);
    const int n = vsnprintf(s_log_line, sizeof(s_log_line), fmt, copy);
    va_end(copy);
    if (n > 0) {
        size_t len = (size_t)n;
        if (len >= sizeof(s_log_line)) {
            len = sizeof(s_log_line) - 1;
            s_log_drops += (uint32_t)((size_t)n - len);
        }
        log_emit(s_log_line, len);
    }
    xSemaphoreGive(s_log_mutex);
    return n;
}

/* ============================ CDC event callbacks ============================ */

static TaskHandle_t s_link_task;
static usb_link_line_cb_t s_line_cb;

/* RX: только будим задачу; сама вычитывает FIFO полностью (до 0) и собирает
 * строки. Не парсим протокол в callback'е TinyUSB-задачи. */
static void cdc_rx_callback(int itf, cdcacm_event_t *event)
{
    (void)event;
    if (itf == USB_LINK_CDC_ITF && s_link_task != NULL) {
        xTaskNotifyGive(s_link_task);
    }
}

/* DTR/RTS: только диагностика. Гейтить вывод по DTR/RTS нельзя:
 * scripts/serial_monitor.py и serial_send.py открывают порт с dtr=False/rts=False. */
static void cdc_line_state_callback(int itf, cdcacm_event_t *event)
{
    if (itf == USB_LINK_CDC_ITF) {
        ESP_LOGD(TAG, "CDC_LINE_STATE dtr=%d rts=%d",
                 event->line_state_changed_data.dtr ? 1 : 0,
                 event->line_state_changed_data.rts ? 1 : 0);
    }
}

static void cdc_line_coding_callback(int itf, cdcacm_event_t *event)
{
    (void)itf;
    (void)event;
    /* Скорость CDC ACM для протокола не важна (виртуальный порт). */
}

/* События esp_tinyusb (attach/detach/suspend/resume). */
static void usb_device_event_cb(tinyusb_event_t *event, void *arg)
{
    (void)arg;
    switch (event->id) {
    case TINYUSB_EVENT_ATTACHED:
        s_mount_epoch++;
        if (s_mount_epoch == 0) {
            s_mount_epoch = 1;
        }
        ESP_LOGI(TAG, "USB_MOUNTED vid=0x%04X pid=0x%04X serial=%s",
                 ALICE_USB_VID, ALICE_USB_PID, s_serial);
        break;
    case TINYUSB_EVENT_DETACHED:
        ESP_LOGW(TAG, "USB_UNMOUNTED");
        break;
#ifdef CONFIG_TINYUSB_SUSPEND_CALLBACK
    case TINYUSB_EVENT_SUSPENDED:
        ESP_LOGI(TAG, "USB_SUSPENDED remote_wakeup=%d",
                 event->suspended.remote_wakeup ? 1 : 0);
        break;
#endif
#ifdef CONFIG_TINYUSB_RESUME_CALLBACK
    case TINYUSB_EVENT_RESUMED:
        ESP_LOGI(TAG, "USB_RESUMED");
        break;
#endif
    default:
        break;
    }
}

/* ============================ RX task ============================ */

static void usb_link_task(void *arg)
{
    (void)arg;
    char chunk[128];
    char line[USB_LINK_MAX_LINE + 1];
    size_t line_len = 0;
    bool overflow = false;

    while (true) {
        /* RX-callback будит задачу; таймаут — страховка от пропущенного notify. */
        (void)ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(50));

        for (;;) {
            size_t rx = 0;
            esp_err_t err = tinyusb_cdcacm_read(USB_LINK_CDC_ITF, (uint8_t *)chunk,
                                                sizeof(chunk), &rx);
            if (err != ESP_OK || rx == 0) {
                break;
            }
            for (size_t i = 0; i < rx; ++i) {
                const char c = chunk[i];
                if (c == '\r' || c == '\n') {
                    if (overflow) {
                        overflow = false;
                        line_len = 0;
                        continue;
                    }
                    if (line_len == 0) {
                        continue;
                    }
                    line[line_len] = '\0';
                    line_len = 0;
                    if (s_line_cb != NULL) {
                        s_line_cb(line);
                    }
                } else if (!overflow) {
                    if (line_len < USB_LINK_MAX_LINE) {
                        line[line_len++] = c;
                    } else {
                        /* >192 байт: игнорируем строку до перевода строки. */
                        overflow = true;
                        line_len = 0;
                    }
                }
            }
        }

        /* Отправляем накопленные @A|-кадры (agentProtocolWriteLine кладёт их
         * в очередь неблокирующе). Ретраи — до USB_LINK_TX_TIMEOUT_MS. */
        char item[USB_LINK_MAX_LINE + 1];
        while (s_tx_queue != NULL &&
               xQueueReceive(s_tx_queue, item, 0) == pdTRUE) {
            if (!usb_link_send_line(item, 250)) {
                ESP_LOGW(TAG, "PROTO_TX_DROPPED len=%u", (unsigned)strlen(item));
            }
        }
    }
}

/* ============================ Public API ============================ */

esp_err_t usb_link_init(void)
{
    if (s_tx_mutex == NULL) {
        s_tx_mutex = xSemaphoreCreateMutex();
        if (s_tx_mutex == NULL) {
            return ESP_ERR_NO_MEM;
        }
    }
    if (s_tx_queue == NULL) {
        s_tx_queue = xQueueCreate(USB_LINK_TX_QUEUE_DEPTH,
                                  USB_LINK_MAX_LINE + 1);
        if (s_tx_queue == NULL) {
            return ESP_ERR_NO_MEM;
        }
    }
    if (s_log_mutex == NULL) {
        s_log_mutex = xSemaphoreCreateMutex();
        if (s_log_mutex == NULL) {
            return ESP_ERR_NO_MEM;
        }
    }

    uint8_t mac[6] = {0};
    if (esp_efuse_mac_get_default(mac) != ESP_OK) {
        memset(mac, 0, sizeof(mac));
    }
    snprintf(s_serial, sizeof(s_serial), "REMOTEPC-%02X%02X%02X%02X%02X%02X",
             mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]);

    s_strings[STR_LANGID] = s_langid;
    s_strings[STR_MANUFACTURER] = "Home Lab";
    s_strings[STR_PRODUCT] = "Smart PC On Dongle";
    s_strings[STR_SERIAL] = s_serial;
    s_strings[STR_CDC] = "Smart PC On CDC";
    s_strings[STR_HID] = "Smart PC On HID";

    /* Логи: до mount — UART (прежний sink), после mount — CDC. */
    if (s_prev_vprintf == NULL) {
        s_prev_vprintf = esp_log_set_vprintf(usb_log_vprintf);
    }

    tinyusb_config_t tusb_cfg = TINYUSB_DEFAULT_CONFIG(usb_device_event_cb);
    tusb_cfg.descriptor.device = &s_device_desc;
    tusb_cfg.descriptor.full_speed_config = s_config_desc;
    tusb_cfg.descriptor.string = s_strings;
    tusb_cfg.descriptor.string_count = STR_COUNT;
    /* S3 — full-speed; high_speed_config/qualifier не используются. */
    tusb_cfg.task.size = 4096;
    tusb_cfg.task.priority = 5;
    tusb_cfg.pm_lock_enable = false;

    esp_err_t err = tinyusb_driver_install(&tusb_cfg);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "USB_INIT_FAILED driver_install err=%d", (int)err);
        /* Вернуть логи на прежний sink (UART), чтобы не потерять диагностику. */
        if (s_prev_vprintf != NULL) {
            (void)esp_log_set_vprintf(s_prev_vprintf);
            s_prev_vprintf = NULL;
        }
        return err;
    }

    tinyusb_config_cdcacm_t acm_cfg = {
        .cdc_port = TINYUSB_CDC_ACM_0,
        .callback_rx = cdc_rx_callback,
        .callback_rx_wanted_char = NULL,
        .callback_line_state_changed = cdc_line_state_callback,
        .callback_line_coding_changed = cdc_line_coding_callback,
    };
    err = tinyusb_cdcacm_init(&acm_cfg);
    if (err != ESP_OK) {
        ESP_LOGE(TAG, "USB_INIT_FAILED cdcacm_init err=%d", (int)err);
        if (s_prev_vprintf != NULL) {
            (void)esp_log_set_vprintf(s_prev_vprintf);
            s_prev_vprintf = NULL;
        }
        return err;
    }

    ESP_LOGI(TAG, "USB_INIT_OK serial=%s cdc=0 hid=1", s_serial);
    /* tinyusb_console_init() НЕ вызываем: см. комментарий в usb_link.h. */
    return ESP_OK;
}

esp_err_t usb_link_start(usb_link_line_cb_t cb)
{
    if (s_link_task != NULL) {
        return ESP_ERR_INVALID_STATE;
    }
    s_line_cb = cb;
    if (xTaskCreate(usb_link_task, "alice_usb", USB_LINK_TASK_STACK, NULL, 5, &s_link_task) != pdPASS) {
        s_link_task = NULL;
        return ESP_ERR_NO_MEM;
    }
    return ESP_OK;
}

bool usb_link_send_line(const char *line, uint32_t timeout_ms)
{
    if (line == NULL) {
        return false;
    }
    const size_t len = strnlen(line, USB_LINK_MAX_LINE + 1);
    if (len == 0 || len > USB_LINK_MAX_LINE ||
        memchr(line, '\n', len) != NULL || memchr(line, '\r', len) != NULL) {
        s_frame_drops++;
        return false;
    }

    char buf[USB_LINK_MAX_LINE + 2];
    memcpy(buf, line, len);
    buf[len] = '\n';
    const size_t total = len + 1;
    const int64_t deadline_us = esp_timer_get_time() + (int64_t)timeout_ms * 1000;

    for (;;) {
        bool ok = false;
        bool tried = false;
        if (usb_link_mounted() && s_tx_mutex != NULL &&
            xSemaphoreTake(s_tx_mutex, pdMS_TO_TICKS(20)) == pdTRUE) {
            tried = true;
            const uint32_t avail = tud_cdc_n_write_available(USB_LINK_CDC_ITF);
            if (avail >= total) {
                const size_t q = tinyusb_cdcacm_write_queue(USB_LINK_CDC_ITF,
                                                            (const uint8_t *)buf, total);
                ok = (q == total);
            }
            (void)tinyusb_cdcacm_write_flush(USB_LINK_CDC_ITF, 0);
            xSemaphoreGive(s_tx_mutex);
            if (ok) {
                return true;
            }
        }
        if (timeout_ms == 0 || (timeout_ms > 0 && esp_timer_get_time() >= deadline_us)) {
            (void)tried;
            s_frame_drops++;
            return false;
        }
        vTaskDelay(pdMS_TO_TICKS(5));
    }
}

bool usb_link_queue_line(const char *line)
{
    if (line == NULL || s_tx_queue == NULL) {
        return false;
    }
    char item[USB_LINK_MAX_LINE + 1];
    const size_t len = strnlen(line, USB_LINK_MAX_LINE + 1);
    if (len == 0 || len > USB_LINK_MAX_LINE) {
        s_frame_drops++;
        return false;
    }
    memcpy(item, line, len);
    item[len] = '\0';
    if (xQueueSend(s_tx_queue, item, 0) != pdTRUE) {
        s_frame_drops++;
        return false;
    }
    return true;
}
