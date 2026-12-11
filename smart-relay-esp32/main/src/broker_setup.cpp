#include "ble/broker_setup.h"

#include <atomic>
#include <cstring>
#include <new>

#include "esp_log.h"
#include "esp_random.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "iot_services/board.h"
#include "lwip/ip_addr.h"
#include "mbedtls/pk.h"
#include "mbedtls/platform_util.h"
#include "mbedtls/x509_crt.h"
#include "nvs.h"

static constexpr char STORAGE_NAMESPACE[] = "mqtt_setup";
static constexpr char ROLE_KEY[] = "local_role";
static constexpr char PROFILE_KEY[] = "remote_v1";
static constexpr uint8_t VERSION = 1;
static constexpr size_t HEADER_SIZE = 12;
static constexpr size_t HOST_MAX = 253;
static constexpr size_t PEM_MAX = 2048;
static constexpr size_t LOGIN_MAX = 255;
static constexpr size_t FRAME_MAX = HEADER_SIZE + HOST_MAX + 3 * PEM_MAX + 4;
static_assert(FRAME_MAX == broker_remote_profile_t::capacity);
static const char *TAG = "mqtt_setup";

enum operation_t : uint8_t {
    DISABLE_REMOTE,
    REMOTE_LOGIN,
    REMOTE_CERTIFICATE,
    LOCAL_CLIENT,
    LOCAL_BROKER,
    RESTART_RELAY
};

enum setup_status_t : uint8_t {
    READY,
    RECEIVING,
    APPLYING,
    SAVED,
    INVALID,
    STORAGE_FAILED,
    RESTARTING
};

struct setup_frame_t {
    uint8_t bytes[FRAME_MAX];
    size_t size;
};

static std::atomic<setup_status_t> status {READY};
static std::atomic<bool> selected_broker {false};
static std::atomic<uint8_t> remote_mode {DISABLE_REMOTE};
static std::atomic<uint32_t> remote_revision {0};
static bool boot_broker;
static setup_frame_t *incoming;

static size_t expected_size(const uint8_t *bytes, size_t size);

bool broker_setup_restart_pending() {
    return status.load() == RESTARTING;
}

bool broker_setup_remote_enabled() {
    return remote_mode.load() != DISABLE_REMOTE;
}

uint32_t broker_setup_remote_revision() {
    return remote_revision.load();
}

static uint16_t read_u16(const uint8_t *bytes) {
    return bytes[0] | (static_cast<uint16_t>(bytes[1]) << 8);
}

static void release_frame(setup_frame_t *frame) {
    if (frame) {
        mbedtls_platform_zeroize(frame, sizeof(*frame));
        delete frame;
    }
}

static esp_err_t read_remote_mode(nvs_handle_t handle) {
    size_t size = 0;
    auto result = nvs_get_blob(handle, PROFILE_KEY, nullptr, &size);
    if (result != ESP_OK)
        return result;
    if (size < 2 || size > FRAME_MAX)
        return ESP_ERR_INVALID_SIZE;

    auto *frame = new (std::nothrow) setup_frame_t;
    if (!frame)
        return ESP_ERR_NO_MEM;
    result = nvs_get_blob(handle, PROFILE_KEY, frame->bytes, &size);
    if (result == ESP_OK) {
        const auto mode = frame->bytes[1];
        if (mode <= REMOTE_CERTIFICATE && expected_size(frame->bytes, size) == size)
            remote_mode.store(mode);
        else
            result = ESP_ERR_INVALID_STATE;
    }
    release_frame(frame);
    return result;
}

void broker_setup_disconnected() {
    release_frame(incoming);
    incoming = nullptr;
    if (status.load() == RECEIVING)
        status.store(READY);
}

bool broker_setup_init() {
    nvs_handle_t handle;
    auto result = nvs_open(STORAGE_NAMESPACE, NVS_READONLY, &handle);
    if (result == ESP_OK) {
        uint8_t saved_role = 0;
        result = nvs_get_u8(handle, ROLE_KEY, &saved_role);
        boot_broker = result == ESP_OK && saved_role == 1;
        selected_broker.store(boot_broker);
        if (result == ESP_OK && saved_role > 1)
            result = ESP_ERR_INVALID_STATE;
        if (result == ESP_OK || result == ESP_ERR_NVS_NOT_FOUND)
            result = read_remote_mode(handle);
        nvs_close(handle);
    }
    if (result != ESP_OK && result != ESP_ERR_NVS_NOT_FOUND) {
        ESP_LOGW(TAG, "Cannot read MQTT setup: %s", esp_err_to_name(result));
        status.store(STORAGE_FAILED);
    }
    return boot_broker;
}

static bool host_is_valid(const char *host, size_t size) {
    ip_addr_t address;
    if (ipaddr_aton(host, &address))
        return true;

    size_t label_size = 0;
    for (size_t index = 0; index < size; index++) {
        const char ch = host[index];
        if (ch == '.') {
            if (label_size == 0 || host[index - 1] == '-')
                return false;
            label_size = 0;
            continue;
        }
        const bool alphanumeric = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                (ch >= '0' && ch <= '9');
        if ((!alphanumeric && (ch != '-' || label_size == 0)) || ++label_size > 63)
            return false;
    }
    return label_size != 0 && host[size - 1] != '-';
}

static int fill_random(void *, unsigned char *buffer, size_t size) {
    esp_fill_random(buffer, size);
    return 0;
}

static bool credentials_are_valid(uint8_t operation, const uint8_t *ca, size_t ca_size,
        const uint8_t *identity, size_t identity_size, const uint8_t *secret, size_t secret_size) {
    mbedtls_x509_crt root;
    mbedtls_x509_crt_init(&root);
    const bool valid_ca = mbedtls_x509_crt_parse(&root, ca, ca_size + 1) == 0 &&
            root.MBEDTLS_PRIVATE(ca_istrue) && !root.next;
    mbedtls_x509_crt_free(&root);
    if (!valid_ca || operation == REMOTE_LOGIN)
        return valid_ca;

    mbedtls_x509_crt certificate;
    mbedtls_pk_context key;
    mbedtls_x509_crt_init(&certificate);
    mbedtls_pk_init(&key);
    const bool valid_pair = mbedtls_x509_crt_parse(&certificate, identity, identity_size + 1) == 0 &&
            !certificate.MBEDTLS_PRIVATE(ca_istrue) && !certificate.next &&
            mbedtls_pk_parse_key(&key, secret, secret_size + 1, nullptr, 0, fill_random, nullptr) == 0 &&
            mbedtls_pk_check_pair(&certificate.pk, &key, fill_random, nullptr) == 0;
    mbedtls_pk_free(&key);
    mbedtls_x509_crt_free(&certificate);
    return valid_pair;
}

static size_t expected_size(const uint8_t *bytes, size_t size) {
    if (size == 0 || bytes[0] != VERSION)
        return 0;
    if (size < 2)
        return 2;
    const auto operation = bytes[1];
    if (operation == DISABLE_REMOTE || operation == LOCAL_CLIENT || operation == LOCAL_BROKER ||
            operation == RESTART_RELAY)
        return 2;
    if (operation != REMOTE_LOGIN && operation != REMOTE_CERTIFICATE)
        return 0;
    if (size < HEADER_SIZE)
        return HEADER_SIZE;

    const auto port = read_u16(bytes + 2);
    const auto host_size = read_u16(bytes + 4);
    const auto ca_size = read_u16(bytes + 6);
    const auto identity_size = read_u16(bytes + 8);
    const auto secret_size = read_u16(bytes + 10);
    const auto credential_limit = operation == REMOTE_LOGIN ? LOGIN_MAX : PEM_MAX;
    if (port == 0 || host_size == 0 || host_size > HOST_MAX || ca_size == 0 || ca_size > PEM_MAX ||
            identity_size == 0 || identity_size > credential_limit || secret_size == 0 ||
            secret_size > credential_limit)
        return 0;
    return HEADER_SIZE + host_size + ca_size + identity_size + secret_size + 4;
}

static bool decode_profile(const uint8_t *bytes, size_t size, broker_remote_profile_t::settings_t &settings) {
    if (size <= HEADER_SIZE || expected_size(bytes, size) != size)
        return false;

    const auto host_size = read_u16(bytes + 4);
    const auto ca_size = read_u16(bytes + 6);
    const auto identity_size = read_u16(bytes + 8);
    const auto secret_size = read_u16(bytes + 10);
    const auto *host = bytes + HEADER_SIZE;
    const auto *ca = host + host_size + 1;
    const auto *identity = ca + ca_size + 1;
    const auto *secret = identity + identity_size + 1;
    if (host[host_size] || ca[ca_size] || identity[identity_size] || secret[secret_size] ||
            memchr(host, 0, host_size) || memchr(ca, 0, ca_size) ||
            memchr(identity, 0, identity_size) || memchr(secret, 0, secret_size))
        return false;
    settings = {read_u16(bytes + 2), bytes[1] == REMOTE_CERTIFICATE, reinterpret_cast<const char *>(host),
            reinterpret_cast<const char *>(ca), reinterpret_cast<const char *>(identity), reinterpret_cast<const char *>(secret)};
    return host_is_valid(settings.host, host_size);
}

static bool frame_is_valid(const setup_frame_t &frame) {
    if (frame.size == 2)
        return true;

    broker_remote_profile_t::settings_t settings;
    return decode_profile(frame.bytes, frame.size, settings) &&
            credentials_are_valid(frame.bytes[1], reinterpret_cast<const uint8_t *>(settings.ca), strlen(settings.ca),
                    reinterpret_cast<const uint8_t *>(settings.identity), strlen(settings.identity),
                    reinterpret_cast<const uint8_t *>(settings.secret), strlen(settings.secret));
}

esp_err_t broker_setup_load_remote_profile(broker_remote_profile_t &profile) {
    nvs_handle_t handle;
    auto result = nvs_open(STORAGE_NAMESPACE, NVS_READONLY, &handle);
    if (result != ESP_OK)
        return result;

    size_t size = sizeof(profile.bytes);
    result = nvs_get_blob(handle, PROFILE_KEY, profile.bytes, &size);
    nvs_close(handle);
    if (result != ESP_OK)
        return result;
    if (size == 2 && profile.bytes[0] == VERSION && profile.bytes[1] == DISABLE_REMOTE)
        return ESP_ERR_NOT_FOUND;
    return decode_profile(profile.bytes, size, profile.settings) ? ESP_OK : ESP_ERR_INVALID_STATE;
}

static esp_err_t save_frame(const setup_frame_t &frame) {
    nvs_handle_t handle;
    auto result = nvs_open(STORAGE_NAMESPACE, NVS_READWRITE, &handle);
    if (result != ESP_OK)
        return result;

    const auto operation = frame.bytes[1];
    if (operation == LOCAL_CLIENT || operation == LOCAL_BROKER) {
        result = nvs_set_u8(handle, ROLE_KEY, operation == LOCAL_BROKER);
    } else {
        result = nvs_set_blob(handle, PROFILE_KEY, frame.bytes, frame.size);
    }
    if (result == ESP_OK)
        result = nvs_commit(handle);
    nvs_close(handle);
    return result;
}

static void apply_frame(void *arg) {
    auto *frame = static_cast<setup_frame_t *>(arg);
    if (frame->bytes[1] == RESTART_RELAY) {
        release_frame(frame);
        status.store(RESTARTING);
        ESP_LOGI(TAG, "Managed restart requested over BLE");
        // Let the client read the acknowledgement before the connection closes.
        vTaskDelay(pdMS_TO_TICKS(3500));
        clab::iot_services::board_clean_restart();
        vTaskDelete(nullptr);
        return;
    }

    auto outcome = INVALID;
    if (frame_is_valid(*frame)) {
        const auto result = save_frame(*frame);
        if (result != ESP_OK) {
            ESP_LOGW(TAG, "Cannot save MQTT setup: %s", esp_err_to_name(result));
            outcome = STORAGE_FAILED;
        } else {
            const auto operation = frame->bytes[1];
            if (operation == LOCAL_CLIENT || operation == LOCAL_BROKER)
                selected_broker.store(operation == LOCAL_BROKER);
            else {
                remote_mode.store(operation);
                remote_revision.fetch_add(1);
            }
            ESP_LOGI(TAG, "MQTT setup saved over BLE");
            outcome = SAVED;
        }
    }
    release_frame(frame);
    status.store(outcome);
    vTaskDelete(nullptr);
}

int broker_setup_access(uint16_t conn, uint16_t attr, struct ble_gatt_access_ctxt *context, void *arg) {
    if (context->op == BLE_GATT_ACCESS_OP_READ_CHR) {
        const uint8_t data[] = {VERSION, status.load(), static_cast<uint8_t>(selected_broker.load()),
                static_cast<uint8_t>(boot_broker), remote_mode.load()};
        return os_mbuf_append(context->om, data, sizeof(data)) == 0 ? 0 : BLE_ATT_ERR_INSUFFICIENT_RES;
    }
    if (status.load() == APPLYING || broker_setup_restart_pending())
        return BLE_ATT_ERR_INSUFFICIENT_RES;

    uint8_t fragment[20] = {};
    uint16_t size;
    if (ble_hs_mbuf_to_flat(context->om, fragment, sizeof(fragment), &size) != 0 || size < 3) {
        mbedtls_platform_zeroize(fragment, sizeof(fragment));
        broker_setup_disconnected();
        status.store(INVALID);
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;
    }

    const auto offset = read_u16(fragment);
    if (offset == 0) {
        broker_setup_disconnected();
        incoming = new (std::nothrow) setup_frame_t;
        if (!incoming) {
            mbedtls_platform_zeroize(fragment, sizeof(fragment));
            status.store(STORAGE_FAILED);
            return BLE_ATT_ERR_INSUFFICIENT_RES;
        }
        incoming->size = 0;
    }
    if (!incoming || offset != incoming->size || offset + size - 2 > FRAME_MAX) {
        mbedtls_platform_zeroize(fragment, sizeof(fragment));
        broker_setup_disconnected();
        status.store(INVALID);
        return BLE_ATT_ERR_INVALID_OFFSET;
    }

    memcpy(incoming->bytes + offset, fragment + 2, size - 2);
    incoming->size += size - 2;
    mbedtls_platform_zeroize(fragment, sizeof(fragment));
    const auto total = expected_size(incoming->bytes, incoming->size);
    const bool remote_requires_broker = incoming->size >= 2 &&
            (incoming->bytes[1] == REMOTE_LOGIN || incoming->bytes[1] == REMOTE_CERTIFICATE) &&
            !selected_broker.load();
    if (total == 0 || incoming->size > total || remote_requires_broker) {
        broker_setup_disconnected();
        status.store(INVALID);
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;
    }

    if (incoming->size < total) {
        status.store(RECEIVING);
        return 0;
    }

    auto *request = incoming;
    incoming = nullptr;
    status.store(APPLYING);
    if (xTaskCreate(apply_frame, "mqtt_setup", 8192, request, tskIDLE_PRIORITY + 1, nullptr) != pdPASS) {
        release_frame(request);
        status.store(STORAGE_FAILED);
        return BLE_ATT_ERR_INSUFFICIENT_RES;
    }
    return 0;
}
