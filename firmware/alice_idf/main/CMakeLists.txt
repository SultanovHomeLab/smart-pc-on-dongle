idf_component_register(SRC_DIRS "."
                       INCLUDE_DIRS ".")

target_compile_options(${COMPONENT_LIB} PRIVATE "-DCHIP_HAVE_CONFIG_H")

# 0.7.5 (F2): стек задачи Wi-Fi "wifi" (6656 Б) переполнялся в
# wifi_hw_stop -> wifi_log -> esp_log -> usb_log_vprintf (watchpoint на OTA).
# Перехватываем xTaskCreatePinnedToCore и добавляем "wifi" 3072 Б (wifi_stack_patch.c).
target_link_options(${COMPONENT_LIB} INTERFACE "-Wl,--wrap=xTaskCreatePinnedToCore")
