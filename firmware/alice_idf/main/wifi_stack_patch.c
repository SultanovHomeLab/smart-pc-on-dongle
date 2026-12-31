/* 0.7.5 (F2): стек задачи Wi-Fi "wifi" (ppTask) = 6656 Б
 * не вмещает глубокий путь остановки Wi-Fi (wifi_hw_stop -> ... -> wifi_log) +
 * ESP_LOG + наш vprintf-хук (vsnprintf/_svfprintf_r). Watchpoint в UART на OTA:
 * "Stack canary watchpoint triggered (wifi)", backtrace через usb_log_vprintf.
 * ESP-IDF 5.5.5 не даёт Kconfig/API для размера стека этой задачи (размер
 * зашит в libesp_wifi.a, задача создаётся её обёрткой через
 * xTaskCreatePinnedToCore), поэтому перехватываем создание линкером
 * (--wrap=xTaskCreatePinnedToCore в main/CMakeLists.txt) и добавляем 3072 Б
 * только задаче с именем "wifi". Логи Wi-Fi сохраняются.
 * Это фикс первопричины; при необходимости значение можно увеличить. */

#include <stdint.h>
#include <string.h>

#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "esp_log.h"

#define WIFI_TASK_NAME            "wifi"
#define WIFI_TASK_STACK_EXTRA     3072U

static const char *const TAG = "wifi_stack";

/* Настоящая функция FreeRTOS (переименована линкером из-за --wrap). */
extern BaseType_t __real_xTaskCreatePinnedToCore(TaskFunction_t pxTaskCode,
                                                  const char *const pcName,
                                                  const uint32_t ulStackDepth,
                                                  void *const pvParameters,
                                                  UBaseType_t uxPriority,
                                                  TaskHandle_t *const pxCreatedTask,
                                                  const BaseType_t xCoreID);

BaseType_t __wrap_xTaskCreatePinnedToCore(TaskFunction_t pxTaskCode,
                                          const char *const pcName,
                                          const uint32_t ulStackDepth,
                                          void *const pvParameters,
                                          UBaseType_t uxPriority,
                                          TaskHandle_t *const pxCreatedTask,
                                          const BaseType_t xCoreID)
{
    uint32_t stack_depth = ulStackDepth;
    if (pcName != NULL && strcmp(pcName, WIFI_TASK_NAME) == 0) {
        stack_depth += WIFI_TASK_STACK_EXTRA;
        ESP_LOGI(TAG, "WIFI_STACK_PATCH name=%s stack=%u->%u",
                 pcName, (unsigned)ulStackDepth, (unsigned)stack_depth);
    }
    return __real_xTaskCreatePinnedToCore(pxTaskCode, pcName, stack_depth,
                                          pvParameters, uxPriority,
                                          pxCreatedTask, xCoreID);
}
