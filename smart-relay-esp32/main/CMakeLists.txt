idf_component_register(SRC_DIRS "src" "src/ble"
                    INCLUDE_DIRS "include"
                    REQUIRES "nvs_flash" "driver" "freertos" "esp_rom" "esp_timer" "esp_netif" "esp_event"
                            "iot_services" "mbedtls" "bt" "app_update" "lwip"
                            "mqtt" "espressif__mosquitto")
