#include "ble/provisioning.h"
#include "ble/gatt_ota.h"
#include "ble/broker_setup.h"

#include <atomic>
#include <cstring>

#include "esp_log.h"
#include "esp_random.h"
#include "esp_system.h"
#include "freertos/FreeRTOS.h"
#include "freertos/queue.h"
#include "freertos/task.h"
#include "host/ble_store.h"
#include "iot_services/wifi_service.h"
#include "nvs.h"
#include "plugin/network_time.h"
#include "services/gatt/ble_svc_gatt.h"

using namespace clab::iot_services;
using clab::plugins::time_server_capacity;

static constexpr uint32_t INITIAL_PASSKEY = 762801;
static constexpr uint8_t PROTOCOL_VERSION = 1;
static constexpr size_t HEADER_SIZE = 7;
static constexpr size_t MAX_FRAME_SIZE = HEADER_SIZE + 32 + 64;
static constexpr char STORAGE_NAMESPACE[] = "wifi_setup";
static constexpr char STORAGE_KEY[] = "profile_v1";
static const char *TAG = "wifi_setup";

extern "C" const ble_uuid128_t provisioning_service_uuid =
        BLE_UUID128_INIT(0x10,0x71,0xf6,0x95,0xe9,0x1d,0x22,0x90,0x73,0x48,0x4a,0x0d,0xb0,0x20,0x58,0xfc);
static const ble_uuid128_t command_uuid =
        BLE_UUID128_INIT(0x11,0x71,0xf6,0x95,0xe9,0x1d,0x22,0x90,0x73,0x48,0x4a,0x0d,0xb0,0x20,0x58,0xfc);
static const ble_uuid128_t status_uuid =
        BLE_UUID128_INIT(0x12,0x71,0xf6,0x95,0xe9,0x1d,0x22,0x90,0x73,0x48,0x4a,0x0d,0xb0,0x20,0x58,0xfc);
static const ble_uuid128_t time_server_uuid =
        BLE_UUID128_INIT(0x13,0x71,0xf6,0x95,0xe9,0x1d,0x22,0x90,0x73,0x48,0x4a,0x0d,0xb0,0x20,0x58,0xfc);
static const ble_uuid128_t broker_setup_uuid =
        BLE_UUID128_INIT(0x14,0x71,0xf6,0x95,0xe9,0x1d,0x22,0x90,0x73,0x48,0x4a,0x0d,0xb0,0x20,0x58,0xfc);

enum provisioning_status_t : uint8_t {
    READY,
    APPLYING,
    SAVED,
    NETWORK_FAILED,
    STORAGE_FAILED
};

struct wifi_profile_t {
    uint32_t passkey;
    uint8_t ssid_size;
    uint8_t password_size;
    uint8_t address[6];
    uint8_t ssid[32];
    uint8_t password[64];
};

static wifi_profile_t saved_profile;
static bool has_settings;
static QueueHandle_t requests;
static QueueHandle_t time_server_requests;
static std::atomic<provisioning_status_t> status {READY};
static uint8_t frame[MAX_FRAME_SIZE];
static size_t received_size;
static uint8_t time_server_frame[time_server_capacity];
static size_t time_server_received_size;

static bool valid_credentials(const wifi_profile_t &profile) {
    if (profile.ssid_size == 0 || profile.ssid_size > sizeof(profile.ssid) ||
            profile.password_size > sizeof(profile.password) ||
            (profile.password_size != 0 && profile.password_size < 8) ||
            memchr(profile.ssid, 0, profile.ssid_size) || memchr(profile.password, 0, profile.password_size))
        return false;

    if (profile.password_size == sizeof(profile.password)) {
        for (const auto digit : profile.password) {
            if (!((digit >= '0' && digit <= '9') || (digit >= 'A' && digit <= 'F') ||
                    (digit >= 'a' && digit <= 'f')))
                return false;
        }
    }

    return true;
}

esp_err_t provisioning_init(void) {
    requests = xQueueCreate(1, sizeof(wifi_profile_t));
    if (!requests)
        return ESP_ERR_NO_MEM;
    time_server_requests = xQueueCreate(1, time_server_capacity);
    if (!time_server_requests)
        return ESP_ERR_NO_MEM;

    nvs_handle_t handle;
    auto result = nvs_open(STORAGE_NAMESPACE, NVS_READONLY, &handle);
    if (result == ESP_ERR_NVS_NOT_FOUND)
        return ESP_OK;
    if (result != ESP_OK)
        return result;

    size_t size = sizeof(saved_profile);
    result = nvs_get_blob(handle, STORAGE_KEY, &saved_profile, &size);
    nvs_close(handle);
    if (result == ESP_ERR_NVS_NOT_FOUND)
        return ESP_OK;
    if (result != ESP_OK)
        return result;
    if (size != sizeof(saved_profile) || !valid_credentials(saved_profile) || saved_profile.passkey > 999999 ||
            saved_profile.passkey == INITIAL_PASSKEY || (saved_profile.address[5] & 0xC0) != 0xC0)
        return ESP_ERR_INVALID_STATE;

    has_settings = true;
    return ESP_OK;
}

int provisioning_configure_address(void) {
    return has_settings ? ble_hs_id_set_rnd(saved_profile.address) : 0;
}

bool provisioning_has_settings(void) {
    return has_settings;
}

bool provisioning_accepts_connection(void) {
    const auto current = status.load();
    return current != APPLYING && current != SAVED && !broker_setup_restart_pending();
}

uint32_t provisioning_passkey(void) {
    return has_settings ? saved_profile.passkey : INITIAL_PASSKEY;
}

static void reset_wifi_frame() {
    received_size = 0;
    time_server_received_size = 0;
    memset(frame, 0, sizeof(frame));
}

void provisioning_disconnected(void) {
    reset_wifi_frame();
    broker_setup_disconnected();
}

static int access_status(uint16_t conn, uint16_t attr, struct ble_gatt_access_ctxt *context, void *arg) {
    const auto current = status.load();
    if (current == READY)
        ESP_LOGI(TAG, "BLE client read Wi-Fi setup status");

    const uint8_t data[] = {PROTOCOL_VERSION, static_cast<uint8_t>(has_settings), current};
    return os_mbuf_append(context->om, data, sizeof(data)) == 0 ? 0 : BLE_ATT_ERR_INSUFFICIENT_RES;
}

static int access_command(uint16_t conn, uint16_t attr, struct ble_gatt_access_ctxt *context, void *arg) {
    if (context->op == BLE_GATT_ACCESS_OP_READ_CHR) {
        ESP_LOGI(TAG, "BLE client passed the authenticated Wi-Fi setup read");
        const uint8_t version = PROTOCOL_VERSION;
        return os_mbuf_append(context->om, &version, sizeof(version)) == 0 ? 0 : BLE_ATT_ERR_INSUFFICIENT_RES;
    }

    if (gatt_ota_busy() || !provisioning_accepts_connection())
        return BLE_ATT_ERR_INSUFFICIENT_RES;

    uint8_t fragment[20];
    uint16_t size;
    if (ble_hs_mbuf_to_flat(context->om, fragment, sizeof(fragment), &size) != 0 || size < 2) {
        ESP_LOGW(TAG, "Rejected Wi-Fi setup fragment: invalid length");
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;
    }

    const auto offset = fragment[0];
    if (offset == 0)
        reset_wifi_frame();
    if (offset != received_size || offset + size - 1 > sizeof(frame)) {
        ESP_LOGW(TAG, "Rejected Wi-Fi setup fragment: unexpected offset");
        return BLE_ATT_ERR_INVALID_OFFSET;
    }

    memcpy(frame + offset, fragment + 1, size - 1);
    received_size += size - 1;
    memset(fragment, 0, sizeof(fragment));
    if (received_size < HEADER_SIZE)
        return 0;

    wifi_profile_t candidate = {};
    candidate.ssid_size = frame[1];
    candidate.password_size = frame[2];
    const size_t expected_size = HEADER_SIZE + candidate.ssid_size + candidate.password_size;
    if (frame[0] != PROTOCOL_VERSION || candidate.ssid_size == 0 || candidate.ssid_size > sizeof(candidate.ssid) ||
            candidate.password_size > sizeof(candidate.password) || received_size > expected_size) {
        ESP_LOGW(TAG, "Rejected Wi-Fi setup frame: invalid header");
        reset_wifi_frame();
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;
    }
    if (received_size < expected_size)
        return 0;

    uint32_t replacement = 0;
    for (size_t index = 0; index < sizeof(replacement); index++)
        replacement |= static_cast<uint32_t>(frame[3 + index]) << (8 * index);
    memcpy(candidate.ssid, frame + HEADER_SIZE, candidate.ssid_size);
    memcpy(candidate.password, frame + HEADER_SIZE + candidate.ssid_size, candidate.password_size);
    reset_wifi_frame();
    if (!valid_credentials(candidate) || (has_settings && replacement != UINT32_MAX) ||
            (!has_settings && (replacement > 999999 || replacement == INITIAL_PASSKEY))) {
        ESP_LOGW(TAG, "Rejected Wi-Fi setup frame: invalid credential or PIN format");
        return BLE_ATT_ERR_UNLIKELY;
    }

    candidate.passkey = has_settings ? saved_profile.passkey : replacement;
    status.store(APPLYING);
    if (xQueueSend(requests, &candidate, 0) != pdTRUE) {
        status.store(READY);
        return BLE_ATT_ERR_INSUFFICIENT_RES;
    }

    return 0;
}

static int access_time_server(uint16_t conn, uint16_t attr, struct ble_gatt_access_ctxt *context, void *arg) {
    if (!has_settings)
        return BLE_ATT_ERR_UNLIKELY;

    char server[time_server_capacity] = {};
    if (context->op == BLE_GATT_ACCESS_OP_READ_CHR) {
        if (clab::plugins::network_time_get_server(server) != ESP_OK)
            return BLE_ATT_ERR_UNLIKELY;
        return os_mbuf_append(context->om, server, strlen(server)) == 0 ? 0 : BLE_ATT_ERR_INSUFFICIENT_RES;
    }

    if (gatt_ota_busy() || !provisioning_accepts_connection())
        return BLE_ATT_ERR_INSUFFICIENT_RES;

    uint8_t fragment[20];
    uint16_t size;
    if (ble_hs_mbuf_to_flat(context->om, fragment, sizeof(fragment), &size) != 0 || size < 2)
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;

    const auto offset = fragment[0];
    if (offset == 0)
        time_server_received_size = 0;
    if (offset != time_server_received_size || offset + size - 1 > sizeof(time_server_frame))
        return BLE_ATT_ERR_INVALID_OFFSET;

    memcpy(time_server_frame + offset, fragment + 1, size - 1);
    time_server_received_size += size - 1;
    const auto server_size = time_server_frame[0];
    const size_t expected_size = 1 + server_size;
    if (expected_size > sizeof(time_server_frame) || time_server_received_size > expected_size)
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;
    if (time_server_received_size < expected_size)
        return 0;

    time_server_received_size = 0;
    if (!clab::plugins::network_time_server_is_valid(time_server_frame + 1, server_size))
        return BLE_ATT_ERR_UNLIKELY;

    memcpy(server, time_server_frame + 1, server_size);
    status.store(APPLYING);
    if (xQueueSend(time_server_requests, server, 0) != pdTRUE) {
        status.store(READY);
        return BLE_ATT_ERR_INSUFFICIENT_RES;
    }
    return 0;
}

static int access_broker_setup(uint16_t conn, uint16_t attr, struct ble_gatt_access_ctxt *context, void *arg) {
    if (!has_settings)
        return BLE_ATT_ERR_UNLIKELY;
    if (context->op == BLE_GATT_ACCESS_OP_WRITE_CHR && (gatt_ota_busy() || !provisioning_accepts_connection()))
        return BLE_ATT_ERR_INSUFFICIENT_RES;
    return broker_setup_access(conn, attr, context, arg);
}

int provisioning_register_gatt(void) {
    static const ble_gatt_chr_def characteristics[] = {
        {
            .uuid = &command_uuid.u,
            .access_cb = access_command,
            .flags = BLE_GATT_CHR_F_READ | BLE_GATT_CHR_F_READ_ENC | BLE_GATT_CHR_F_READ_AUTHEN |
                    BLE_GATT_CHR_F_WRITE | BLE_GATT_CHR_F_WRITE_ENC | BLE_GATT_CHR_F_WRITE_AUTHEN,
            .min_key_size = 16,
        },
        {.uuid = &status_uuid.u, .access_cb = access_status, .flags = BLE_GATT_CHR_F_READ},
        {
            .uuid = &time_server_uuid.u,
            .access_cb = access_time_server,
            .flags = BLE_GATT_CHR_F_READ | BLE_GATT_CHR_F_READ_ENC | BLE_GATT_CHR_F_READ_AUTHEN |
                    BLE_GATT_CHR_F_WRITE | BLE_GATT_CHR_F_WRITE_ENC | BLE_GATT_CHR_F_WRITE_AUTHEN,
            .min_key_size = 16,
        },
        {
            .uuid = &broker_setup_uuid.u,
            .access_cb = access_broker_setup,
            .flags = BLE_GATT_CHR_F_READ | BLE_GATT_CHR_F_READ_ENC | BLE_GATT_CHR_F_READ_AUTHEN |
                    BLE_GATT_CHR_F_WRITE | BLE_GATT_CHR_F_WRITE_ENC | BLE_GATT_CHR_F_WRITE_AUTHEN,
            .min_key_size = 16,
        },
        { .uuid = nullptr }
    };
    static const ble_gatt_svc_def services[] = {
        {.type = BLE_GATT_SVC_TYPE_PRIMARY, .uuid = &provisioning_service_uuid.u, .characteristics = characteristics},
        {.type = 0}
    };

    const auto result = ble_gatts_count_cfg(services);
    return result == 0 ? ble_gatts_add_svcs(services) : result;
}

int provisioning_gatt_ready(void) {
    uint16_t service_handle;
    uint16_t broker_handle;
    const auto service_result = ble_gatts_find_svc(&provisioning_service_uuid.u, &service_handle);
    const auto broker_result = ble_gatts_find_chr(&provisioning_service_uuid.u, &broker_setup_uuid.u, nullptr, &broker_handle);
    if (service_result != 0 || broker_result != 0) {
        ESP_LOGE(TAG, "MQTT setup characteristic is missing from GATT: service=%d characteristic=%d",
                service_result, broker_result);
        return service_result != 0 ? service_result : broker_result;
    }

    ESP_LOGI(TAG, "BLE MQTT setup characteristic ready (handle: %u)", static_cast<unsigned>(broker_handle));
    // Let bonded clients with an older service range rediscover the appended characteristic.
    ble_svc_gatt_changed(service_handle, broker_handle);
    return 0;
}

static esp_err_t start_wifi(const wifi_profile_t &profile) {
    return wifi_init(profile.ssid, profile.ssid_size, profile.password, profile.password_size);
}

esp_err_t provisioning_start_saved_wifi(void) {
    return has_settings ? start_wifi(saved_profile) : ESP_OK;
}

static esp_err_t save_profile(const wifi_profile_t &profile) {
    nvs_handle_t handle;
    auto result = nvs_open(STORAGE_NAMESPACE, NVS_READWRITE, &handle);
    if (result != ESP_OK)
        return result;

    result = nvs_set_blob(handle, STORAGE_KEY, &profile, sizeof(profile));
    if (result == ESP_OK)
        result = nvs_commit(handle);
    nvs_close(handle);
    return result;
}

esp_err_t provisioning_wait_for_request(uint32_t timeout_ms) {
    char time_server[time_server_capacity];
    if (xQueueReceive(time_server_requests, time_server, 0) == pdTRUE) {
        const auto result = clab::plugins::network_time_save_server(time_server);
        if (result != ESP_OK) {
            ESP_LOGE(TAG, "Cannot save SNTP fallback: %s", esp_err_to_name(result));
            status.store(STORAGE_FAILED);
        } else {
            ESP_LOGI(TAG, "SNTP fallback saved. Restarting after reporting success over BLE");
            status.store(SAVED);
            vTaskDelay(pdMS_TO_TICKS(3500));
            esp_restart();
        }
        return ESP_OK;
    }

    wifi_profile_t candidate;
    if (xQueueReceive(requests, &candidate, pdMS_TO_TICKS(timeout_ms)) != pdTRUE)
        return ESP_OK;

    static constexpr uint32_t wifi_timeout_ms = 25000;
    ESP_LOGI(TAG, "Received Wi-Fi settings over BLE. Testing connection for up to %lu seconds",
            static_cast<unsigned long>(wifi_timeout_ms / 1000));

    auto failure = NETWORK_FAILED;
    const auto start_result = start_wifi(candidate);
    if (start_result != ESP_OK) {
        ESP_LOGW(TAG, "Cannot start Wi-Fi provisioning attempt: %s", esp_err_to_name(start_result));
    } else if (!wifi_wait_for_ip(wifi_timeout_ms)) {
        ESP_LOGW(TAG, "Wi-Fi provisioning timed out waiting for IPv4");
    } else {
        if (has_settings) {
            memcpy(candidate.address, saved_profile.address, sizeof(candidate.address));
        } else {
            esp_fill_random(candidate.address, sizeof(candidate.address));
            candidate.address[5] |= 0xC0;
            candidate.address[0] = (candidate.address[0] & 0xFC) | 0x01;
        }

        // Remove all bonds made with the initial PIN before committing the new identity.
        const auto bond_result = has_settings ? 0 : ble_store_clear();
        if (bond_result != 0) {
            ESP_LOGE(TAG, "Cannot clear initial BLE bonds: %d", bond_result);
        } else {
            const auto save_result = save_profile(candidate);
            if (save_result == ESP_OK) {
                ESP_LOGI(TAG, "Wi-Fi profile saved. Restarting after reporting success over BLE");
                status.store(SAVED);
                // Give the app time to read the result before restarting broker discovery on the new network.
                vTaskDelay(pdMS_TO_TICKS(3500));
                esp_restart();
            }
            ESP_LOGE(TAG, "Cannot save Wi-Fi profile: %s", esp_err_to_name(save_result));
        }
        failure = STORAGE_FAILED;
    }

    const auto result = has_settings ? start_wifi(saved_profile) : wifi_deinit();
    if (result != ESP_OK) {
        ESP_LOGW(TAG, "Cannot restore previous Wi-Fi state: %s", esp_err_to_name(result));
    } else if (has_settings) {
        ESP_LOGI(TAG, "Reconnecting with the previous Wi-Fi profile. BLE provisioning remains available");
    } else {
        ESP_LOGI(TAG, "Wi-Fi stopped. Waiting for another provisioning attempt over BLE");
    }
    status.store(failure);
    return result;
}
