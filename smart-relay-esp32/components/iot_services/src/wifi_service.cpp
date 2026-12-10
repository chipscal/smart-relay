#include "iot_services/wifi_service.h"

#include <algorithm>
#include <string.h>
#include "freertos/FreeRTOS.h"
#include "freertos/event_groups.h"
#include "esp_wifi.h"
#include "esp_event.h"
#include "esp_check.h"

static const char *TAG = "iot_services::wifi_service";

#ifndef CONFIG_IOT_WIFI_PW_ID
    #define CONFIG_IOT_WIFI_PW_ID ""
#endif

#if CONFIG_IOT_WIFI_WPA3_SAE_PWE_HUNT_AND_PECK
#define IOT_WIFI_SAE_MODE WPA3_SAE_PWE_HUNT_AND_PECK
#define IOT_WIFI_H2E_IDENTIFIER ""
#elif CONFIG_IOT_WIFI_WPA3_SAE_PWE_HASH_TO_ELEMENT
#define IOT_WIFI_SAE_MODE WPA3_SAE_PWE_HASH_TO_ELEMENT
#define IOT_WIFI_H2E_IDENTIFIER CONFIG_IOT_WIFI_PW_ID
#elif CONFIG_IOT_WIFI_WPA3_SAE_PWE_BOTH
#define IOT_WIFI_SAE_MODE WPA3_SAE_PWE_BOTH
#define IOT_WIFI_H2E_IDENTIFIER CONFIG_IOT_WIFI_PW_ID
#endif

#if CONFIG_IOT_WIFI_AUTH_OPEN
#define IOT_WIFI_SCAN_AUTH_MODE_THRESHOLD WIFI_AUTH_OPEN
#elif CONFIG_IOT_WIFI_AUTH_WEP
#define IOT_WIFI_SCAN_AUTH_MODE_THRESHOLD WIFI_AUTH_WEP
#elif CONFIG_IOT_WIFI_AUTH_WPA_PSK
#define IOT_WIFI_SCAN_AUTH_MODE_THRESHOLD WIFI_AUTH_WPA_PSK
#elif CONFIG_IOT_WIFI_AUTH_WPA2_PSK
#define IOT_WIFI_SCAN_AUTH_MODE_THRESHOLD WIFI_AUTH_WPA2_PSK
#elif CONFIG_IOT_WIFI_AUTH_WPA_WPA2_PSK
#define IOT_WIFI_SCAN_AUTH_MODE_THRESHOLD WIFI_AUTH_WPA_WPA2_PSK
#elif CONFIG_IOT_WIFI_AUTH_WPA3_PSK
#define IOT_WIFI_SCAN_AUTH_MODE_THRESHOLD WIFI_AUTH_WPA3_PSK
#elif CONFIG_IOT_WIFI_AUTH_WPA2_WPA3_PSK
#define IOT_WIFI_SCAN_AUTH_MODE_THRESHOLD WIFI_AUTH_WPA2_WPA3_PSK
#elif CONFIG_IOT_WIFI_AUTH_WAPI_PSK
#define IOT_WIFI_SCAN_AUTH_MODE_THRESHOLD WIFI_AUTH_WAPI_PSK
#endif

#define IOT_WIFI_CONNECTED_BIT BIT0
#define IOT_WIFI_STOPPED_BIT   BIT1

namespace clab::iot_services {

    static EventGroupHandle_t wifi_events;
    static esp_netif_t *wifi_netif;
    static bool wifi_started;
    static bool wifi_trying;

    static void wifi_event_handler(void *arg, esp_event_base_t base, int32_t event_id, void *event_data) {
        if (base == WIFI_EVENT && event_id == WIFI_EVENT_STA_START) {
            wifi_trying = true;
            esp_wifi_connect();
        } else if (base == WIFI_EVENT && event_id == WIFI_EVENT_STA_STOP) {
            wifi_trying = false;
            xEventGroupSetBits(wifi_events, IOT_WIFI_STOPPED_BIT);
        } else if (base == WIFI_EVENT && event_id == WIFI_EVENT_STA_DISCONNECTED) {
            xEventGroupClearBits(wifi_events, IOT_WIFI_CONNECTED_BIT);
            if (wifi_trying)
                esp_wifi_connect();
        } else if (base == IP_EVENT && event_id == IP_EVENT_STA_GOT_IP && wifi_trying) {
            xEventGroupSetBits(wifi_events, IOT_WIFI_CONNECTED_BIT);
            ESP_LOGI(TAG, "Wi-Fi station obtained an IPv4 address");
        }
    }

    esp_err_t wifi_deinit() {
        if (!wifi_started)
            return ESP_OK;

        xEventGroupClearBits(wifi_events, IOT_WIFI_STOPPED_BIT);
        ESP_RETURN_ON_ERROR(esp_wifi_stop(), TAG, "Cannot stop Wi-Fi");
        const auto bits = xEventGroupWaitBits(wifi_events, IOT_WIFI_STOPPED_BIT, pdTRUE, pdTRUE, pdMS_TO_TICKS(1000));
        if (!(bits & IOT_WIFI_STOPPED_BIT))
            return ESP_ERR_TIMEOUT;

        wifi_started = false;
        return ESP_OK;
    }

    static esp_err_t wifi_prepare() {
        if (wifi_events != nullptr)
            return ESP_OK;

        ESP_RETURN_ON_ERROR(esp_netif_init(), TAG, "Cannot initialize network stack");
        const auto loop_result = esp_event_loop_create_default();
        if (loop_result != ESP_ERR_INVALID_STATE)
            ESP_RETURN_ON_ERROR(loop_result, TAG, "Cannot initialize event loop");

        wifi_init_config_t wifi_init_cfg = WIFI_INIT_CONFIG_DEFAULT();
        wifi_init_cfg.nvs_enable = false;
        auto result = esp_wifi_init(&wifi_init_cfg);
        if (result != ESP_OK)
            return result;

        wifi_netif = esp_netif_create_default_wifi_sta();
        wifi_events = xEventGroupCreate();
        if (wifi_netif != nullptr && wifi_events != nullptr) {
            result = esp_wifi_set_storage(WIFI_STORAGE_RAM);
            if (result == ESP_OK)
                result = esp_wifi_set_mode(WIFI_MODE_STA);
            if (result == ESP_OK)
                result = esp_event_handler_register(WIFI_EVENT, ESP_EVENT_ANY_ID, wifi_event_handler, nullptr);
            if (result == ESP_OK) {
                result = esp_event_handler_register(IP_EVENT, IP_EVENT_STA_GOT_IP, wifi_event_handler, nullptr);
                if (result == ESP_OK)
                    return ESP_OK;

                esp_event_handler_unregister(WIFI_EVENT, ESP_EVENT_ANY_ID, wifi_event_handler);
            }
        } else {
            result = ESP_ERR_NO_MEM;
        }

        if (wifi_events != nullptr) {
            vEventGroupDelete(wifi_events);
            wifi_events = nullptr;
        }

        if (wifi_netif != nullptr) {
            esp_netif_destroy_default_wifi(wifi_netif);
            wifi_netif = nullptr;
        }

        esp_wifi_deinit();
        return result;
    }

    esp_err_t wifi_init(const uint8_t *ssid, size_t ssid_size, const uint8_t *password, size_t password_size) {
        wifi_config_t config = {};
        if (ssid == nullptr || password == nullptr || ssid_size == 0 || ssid_size > sizeof(config.sta.ssid) ||
                password_size > sizeof(config.sta.password))
            return ESP_ERR_INVALID_ARG;

        ESP_RETURN_ON_ERROR(wifi_prepare(), TAG, "Cannot prepare Wi-Fi");
        ESP_RETURN_ON_ERROR(wifi_deinit(), TAG, "Cannot stop previous Wi-Fi session");

        memcpy(config.sta.ssid, ssid, ssid_size);
        memcpy(config.sta.password, password, password_size);
        config.sta.threshold.authmode = password_size == 0 ? WIFI_AUTH_OPEN : IOT_WIFI_SCAN_AUTH_MODE_THRESHOLD;
        config.sta.sae_pwe_h2e = IOT_WIFI_SAE_MODE;
        memcpy(config.sta.sae_h2e_identifier, IOT_WIFI_H2E_IDENTIFIER,
                std::min(sizeof(config.sta.sae_h2e_identifier), sizeof(IOT_WIFI_H2E_IDENTIFIER)));
        ESP_RETURN_ON_ERROR(esp_wifi_set_config(WIFI_IF_STA, &config), TAG, "Cannot set station configuration");
        xEventGroupClearBits(wifi_events, IOT_WIFI_CONNECTED_BIT);
        ESP_RETURN_ON_ERROR(esp_wifi_start(), TAG, "Cannot start Wi-Fi");
        wifi_started = true;
        ESP_LOGI(TAG, "Wi-Fi station started");
        return ESP_OK;
    }

    bool wifi_wait_for_ip(uint32_t timeout_ms) {
        return wifi_events && (xEventGroupWaitBits(wifi_events, IOT_WIFI_CONNECTED_BIT,
                pdFALSE, pdTRUE, pdMS_TO_TICKS(timeout_ms)) & IOT_WIFI_CONNECTED_BIT);
    }

    esp_err_t wifi_get_ip(uint32_t *address, uint32_t *netmask, uint32_t *gw) {
        if (!wifi_wait_for_ip(0))
            return ESP_ERR_INVALID_STATE;

        esp_netif_ip_info_t info;
        ESP_RETURN_ON_ERROR(esp_netif_get_ip_info(wifi_netif, &info), TAG, "Cannot read Wi-Fi address");
        if (address != nullptr)
            *address = info.ip.addr;
        if (netmask != nullptr)
            *netmask = info.netmask.addr;
        if (gw != nullptr)
            *gw = info.gw.addr;

        return ESP_OK;
    }
}
