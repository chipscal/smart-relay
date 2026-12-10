#include "plugin/network_time.h"

#include <atomic>
#include <cstring>
#include <string_view>
#include <sys/time.h>

#include "esp_check.h"
#include "esp_event.h"
#include "esp_log.h"
#include "esp_netif.h"
#include "esp_netif_sntp.h"
#include "esp_sntp.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "lwip/tcpip.h"
#include "nvs.h"

#if !CONFIG_LWIP_DHCP_GET_NTP_SRV || CONFIG_LWIP_SNTP_MAX_SERVERS < 2
#error "Network time requires CONFIG_LWIP_DHCP_GET_NTP_SRV and at least two SNTP server slots"
#endif

namespace clab::plugins {
    static const char *TAG = "network_time";
    static constexpr char storage_namespace[] = "network_time";
    static constexpr char storage_key[] = "fallback";
    static constexpr char default_server[] = CONFIG_MAIN_NTP_FALLBACK_SERVER;
    static constexpr uint8_t dhcp_server_slot = 0;
    static constexpr uint8_t fallback_server_slot = 1;
    static constexpr uintptr_t fallback_in_dhcp_slot = 1u << 2;
    static char fallback_server[time_server_capacity];
    static bool initialized;
    static std::atomic<bool> synchronized {false};
    static std::atomic<uint32_t> last_sync_seconds {0};

    static constexpr bool server_name_is_valid(std::string_view server) {
        if (server.size() >= time_server_capacity)
            return false;
        if (server.empty())
            return true;

        size_t label_size = 0;
        for (size_t k = 0; k < server.size(); k++) {
            const auto ch = server[k];
            const bool alphanumeric = (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') ||
                    (ch >= '0' && ch <= '9');
            if (ch == '.') {
                if (label_size == 0 || server[k - 1] == '-')
                    return false;
                label_size = 0;
            } else if ((!alphanumeric && ch != '-') || (ch == '-' && label_size == 0) || ++label_size > 63) {
                return false;
            }
        }
        return label_size != 0 && server.back() != '-';
    }

    static_assert(default_server[0] != '\0' && server_name_is_valid(default_server),
            "CONFIG_MAIN_NTP_FALLBACK_SERVER must be a non-empty hostname or IPv4 address without a port");

    bool network_time_server_is_valid(const uint8_t *server, size_t size) {
        return server_name_is_valid({reinterpret_cast<const char *>(server), size});
    }

    esp_err_t network_time_get_server(char (&server)[time_server_capacity]) {
        nvs_handle_t handle;
        auto result = nvs_open(storage_namespace, NVS_READONLY, &handle);
        if (result == ESP_OK) {
            size_t size = sizeof(server);
            result = nvs_get_str(handle, storage_key, server, &size);
            nvs_close(handle);
        }
        if (result == ESP_ERR_NVS_NOT_FOUND) {
            memcpy(server, default_server, sizeof(default_server));
            return ESP_OK;
        }
        return result;
    }

    esp_err_t network_time_save_server(const char *server) {
        nvs_handle_t handle;
        auto result = nvs_open(storage_namespace, NVS_READWRITE, &handle);
        if (result != ESP_OK)
            return result;

        if (server[0] == '\0') {
            result = nvs_erase_key(handle, storage_key);
            if (result == ESP_ERR_NVS_NOT_FOUND)
                result = ESP_OK;
        } else {
            result = nvs_set_str(handle, storage_key, server);
        }
        if (result == ESP_OK)
            result = nvs_commit(handle);
        nvs_close(handle);
        return result;
    }

    bool network_time_is_synchronized() {
        return synchronized.load();
    }

    static uintptr_t server_reply_mask() {
        return (esp_sntp_getreachability(dhcp_server_slot) & 1u) |
                ((esp_sntp_getreachability(fallback_server_slot) & 1u) << 1);
    }

    static void log_sync_source(void *context) {
        const auto previous_replies = reinterpret_cast<uintptr_t>(context);
        const auto new_reply = server_reply_mask() & ~previous_replies;
        if (new_reply == (1u << fallback_server_slot) ||
                (new_reply == (1u << dhcp_server_slot) && (previous_replies & fallback_in_dhcp_slot))) {
            ESP_LOGI(TAG, "SNTP synchronization source: fallback server (%s)", fallback_server);
        } else if (new_reply == (1u << dhcp_server_slot)) {
            ESP_LOGI(TAG, "SNTP synchronization source: DHCP server (option 42)");
        } else {
            ESP_LOGW(TAG, "SNTP synchronization source could not be determined");
        }
    }

    static void on_time_sync(struct timeval *time) {
        last_sync_seconds.store(static_cast<uint32_t>(esp_timer_get_time() / 1000000));
        synchronized.store(true);
        ESP_LOGI(TAG, "UTC clock synchronized via SNTP: %lld", static_cast<long long>(time->tv_sec));
        // lwIP updates the replying server's reachability bit after this notification returns.
        auto previous_replies = server_reply_mask();
        // Before DHCP advertises a server, the configured fallback is also installed in slot zero.
        if (esp_sntp_getservername(dhcp_server_slot) != nullptr)
            previous_replies |= fallback_in_dhcp_slot;
        if (tcpip_try_callback(log_sync_source, reinterpret_cast<void *>(previous_replies)) != ERR_OK)
            ESP_LOGW(TAG, "Could not queue SNTP synchronization source logging");
    }

    static void monitor_sync(void *arg) {
        static constexpr uint32_t check_interval_ms = 60000;
        while (true) {
            const auto result = esp_netif_sntp_sync_wait(pdMS_TO_TICKS(check_interval_ms));
            if (result == ESP_OK)
                continue;

            const auto has_utc = network_time_is_synchronized();
            const auto last_sync = last_sync_seconds.load();
            const auto uptime = static_cast<uint32_t>(esp_timer_get_time() / 1000000);
            if (!has_utc || uptime - last_sync > CONFIG_LWIP_SNTP_UPDATE_DELAY / 1000 + check_interval_ms / 1000) {
                ESP_LOGW(TAG, "SNTP refresh pending: %s. %s", esp_err_to_name(result),
                        has_utc ? "Keeping the running UTC clock" : "Timed programs are paused");
            }
        }
    }

    esp_err_t network_time_init() {
        auto result = network_time_get_server(fallback_server);
        if (result != ESP_OK) {
            ESP_LOGW(TAG, "Cannot read saved SNTP fallback: %s. Using the default", esp_err_to_name(result));
            memcpy(fallback_server, default_server, sizeof(default_server));
        }

        // The default event loop and TCP/IP stack must exist before registering the DHCP integration.
        ESP_RETURN_ON_ERROR(esp_netif_init(), TAG, "Cannot initialize network stack");
        result = esp_event_loop_create_default();
        if (result != ESP_ERR_INVALID_STATE)
            ESP_RETURN_ON_ERROR(result, TAG, "Cannot initialize event loop");

        esp_sntp_config_t config = ESP_NETIF_SNTP_DEFAULT_CONFIG(fallback_server);
        config.start = false;
        config.server_from_dhcp = true;
        config.renew_servers_after_new_IP = true;
        config.index_of_first_server = fallback_server_slot;
        config.ip_event_to_renew = IP_EVENT_STA_GOT_IP;
        config.sync_cb = on_time_sync;
        result = esp_netif_sntp_init(&config);
        initialized = result == ESP_OK;
        return result;
    }

    esp_err_t network_time_start() {
        if (!initialized)
            return ESP_ERR_INVALID_STATE;
        ESP_LOGI(TAG, "Starting SNTP with DHCP priority and configured fallback");
        ESP_RETURN_ON_ERROR(esp_netif_sntp_start(), TAG, "Cannot start SNTP");
        if (xTaskCreate(monitor_sync, "network_time", 3072, nullptr, tskIDLE_PRIORITY + 1, nullptr) != pdPASS)
            ESP_LOGW(TAG, "Cannot start SNTP timeout monitoring");
        return ESP_OK;
    }
}
