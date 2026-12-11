#include "ble/gatt_ota.h"
#include "ble/provisioning.h"
#include "esp_app_desc.h"
#include "esp_log.h"
#include "esp_ota_ops.h"
#include "esp_system.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "host/ble_hs.h"
#include "os/endian.h"

enum {
    OTA_PROTOCOL_VERSION = 3,
    OTA_MAX_BLOCK = 244,
    OTA_OFFSET_SIZE = 4,
    OTA_FINGERPRINT_SIZE = 8,
    OTA_RESULT_ENTRY_SIZE = 2 + OTA_FINGERPRINT_SIZE,
    OTA_MIN_IMAGE_SIZE = 288,
    OTA_RESTART_DELAY_MS = 4000,
    OTA_BEGIN = 1,
    OTA_FINISH = 2,
    OTA_CANCEL = 3,
    OTA_IDLE = 0,
    OTA_RECEIVING = 1,
    OTA_RESTARTING = 2,
};

static const char *TAG = "ble_ota";

// The NimBLE host serializes these callbacks with GAP disconnect and reset.
static const esp_partition_t *ota_partition;
static esp_ota_handle_t ota_handle;
static uint32_t ota_size;
static uint32_t ota_offset;
static uint16_t ota_connection;
static uint8_t ota_state;

static uint16_t ota_max_block(uint16_t conn) {
    const uint16_t mtu = ble_att_mtu(conn);
    const uint16_t overhead = 3 + OTA_OFFSET_SIZE;
    if (mtu <= overhead)
        return 0;
    return mtu - overhead < OTA_MAX_BLOCK ? mtu - overhead : OTA_MAX_BLOCK;
}

static int ota_reply(struct os_mbuf *buffer, const uint8_t *value, size_t size) {
    return os_mbuf_append(buffer, value, size) == 0 ? 0 : BLE_ATT_ERR_INSUFFICIENT_RES;
}

bool gatt_ota_busy(void) {
    return ota_state != OTA_IDLE;
}

void gatt_ota_abort(void) {
    if (ota_state == OTA_RECEIVING) {
        esp_ota_abort(ota_handle);
        ota_state = OTA_IDLE;
        ESP_LOGI(TAG, "OTA cancelled after %lu of %lu bytes", (unsigned long)ota_offset, (unsigned long)ota_size);
    }
}

static void ota_restart_task(void *arg) {
    uint32_t commit = 0;
    xTaskNotifyWait(0, 0, &commit, portMAX_DELAY);
    if (commit != 0) {
        vTaskDelay(pdMS_TO_TICKS(OTA_RESTART_DELAY_MS));
        esp_restart();
    }
    vTaskDelete(NULL);
}

static int ota_begin(uint16_t conn, uint32_t size) {
    if (gatt_ota_busy() || !provisioning_accepts_connection())
        return BLE_ATT_ERR_INSUFFICIENT_RES;

    ota_partition = esp_ota_get_next_update_partition(NULL);
    if (ota_partition == NULL || size < OTA_MIN_IMAGE_SIZE || size > ota_partition->size)
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;

    const esp_err_t result = esp_ota_begin(ota_partition, OTA_WITH_SEQUENTIAL_WRITES, &ota_handle);
    if (result != ESP_OK) {
        ESP_LOGE(TAG, "OTA begin failed: %s", esp_err_to_name(result));
        return BLE_ATT_ERR_UNLIKELY;
    }

    ota_connection = conn;
    ota_size = size;
    ota_offset = 0;
    ota_state = OTA_RECEIVING;
    ESP_LOGI(TAG, "OTA receiving %lu bytes into %s", (unsigned long)size, ota_partition->label);
    return 0;
}

static int ota_finish(void) {
    if (ota_offset != ota_size) {
        gatt_ota_abort();
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;
    }

    // esp_ota_end consumes the handle on success and failure.
    esp_err_t result = esp_ota_end(ota_handle);
    ota_state = OTA_IDLE;
    if (result != ESP_OK) {
        ESP_LOGE(TAG, "OTA image validation failed: %s", esp_err_to_name(result));
        return BLE_ATT_ERR_UNLIKELY;
    }

    esp_app_desc_t candidate;
    result = esp_ota_get_partition_description(ota_partition, &candidate);
    if (result != ESP_OK || strncmp(candidate.project_name, esp_app_get_description()->project_name,
                                    sizeof(candidate.project_name)) != 0) {
        ESP_LOGW(TAG, "OTA rejected an image for a different application");
        return BLE_ATT_ERR_UNLIKELY;
    }

    TaskHandle_t restart_task;
    if (xTaskCreate(ota_restart_task, "ble_ota_restart", 2048, NULL, tskIDLE_PRIORITY, &restart_task) != pdPASS)
        return BLE_ATT_ERR_INSUFFICIENT_RES;

    result = esp_ota_set_boot_partition(ota_partition);
    if (result != ESP_OK) {
        xTaskNotify(restart_task, 0, eSetValueWithOverwrite);
        ESP_LOGE(TAG, "OTA could not select the new boot partition: %s", esp_err_to_name(result));
        return BLE_ATT_ERR_UNLIKELY;
    }

    ota_state = OTA_RESTARTING;
    ESP_LOGI(TAG, "OTA image staged in %s, restarting", ota_partition->label);
    xTaskNotify(restart_task, 1, eSetValueWithOverwrite);
    return 0;
}

static int ota_control_access(uint16_t conn, uint16_t attr, struct ble_gatt_access_ctxt *context, void *arg) {
    if (!provisioning_has_settings())
        return BLE_ATT_ERR_INSUFFICIENT_AUTHOR;

    if (context->op == BLE_GATT_ACCESS_OP_READ_CHR) {
        const esp_partition_t *slot = esp_ota_get_next_update_partition(NULL);
        uint8_t value[11] = {OTA_PROTOCOL_VERSION, ota_state, slot == NULL ? 0xff : slot->subtype};
        put_le16(value + 3, ota_max_block(conn));
        put_le32(value + 5, slot == NULL ? 0 : slot->size);
        put_le16(value + 9, CONFIG_IDF_FIRMWARE_CHIP_ID);
        return ota_reply(context->om, value, sizeof(value));
    }

    uint8_t command[5];
    const uint16_t size = OS_MBUF_PKTLEN(context->om);
    if (size == 0 || size > sizeof(command) ||
            ble_hs_mbuf_to_flat(context->om, command, sizeof(command), NULL) != 0)
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;

    if (command[0] == OTA_BEGIN)
        return size == sizeof(command) ? ota_begin(conn, get_le32(command + 1)) : BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;

    if (size != 1)
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;
    if (ota_state != OTA_RECEIVING || conn != ota_connection)
        return BLE_ATT_ERR_UNLIKELY;

    if (command[0] == OTA_FINISH)
        return ota_finish();
    if (command[0] == OTA_CANCEL) {
        gatt_ota_abort();
        return 0;
    }
    return BLE_ATT_ERR_UNLIKELY;
}

static int ota_data_access(uint16_t conn, uint16_t attr, struct ble_gatt_access_ctxt *context, void *arg) {
    if (ota_state != OTA_RECEIVING || conn != ota_connection)
        return BLE_ATT_ERR_UNLIKELY;

    uint8_t packet[OTA_OFFSET_SIZE + OTA_MAX_BLOCK];
    const uint16_t size = OS_MBUF_PKTLEN(context->om);
    if (size <= OTA_OFFSET_SIZE || (uint32_t)(size - OTA_OFFSET_SIZE) > ota_max_block(conn) ||
            (uint32_t)(size - OTA_OFFSET_SIZE) > ota_size - ota_offset ||
            ble_hs_mbuf_to_flat(context->om, packet, sizeof(packet), NULL) != 0) {
        gatt_ota_abort();
        return BLE_ATT_ERR_INVALID_ATTR_VALUE_LEN;
    }
    if (get_le32(packet) != ota_offset) {
        gatt_ota_abort();
        return BLE_ATT_ERR_INVALID_OFFSET;
    }

    const uint16_t length = size - OTA_OFFSET_SIZE;
    const esp_err_t result = esp_ota_write(ota_handle, packet + OTA_OFFSET_SIZE, length);
    if (result != ESP_OK) {
        ESP_LOGE(TAG, "OTA write failed: %s", esp_err_to_name(result));
        gatt_ota_abort();
        return BLE_ATT_ERR_UNLIKELY;
    }

    ota_offset += length;
    return 0;
}

static void ota_result_entry(uint8_t *entry, const esp_partition_t *slot, bool running) {
    entry[0] = 0xff;
    if (slot == NULL)
        return;

    esp_app_desc_t description;
    esp_ota_img_states_t state;
    if (esp_ota_get_state_partition(slot, &state) != ESP_OK ||
            esp_ota_get_partition_description(slot, &description) != ESP_OK)
        return;

    if (running && state == ESP_OTA_IMG_VALID)
        entry[1] = 1;
    else if (!running && (state == ESP_OTA_IMG_INVALID || state == ESP_OTA_IMG_ABORTED))
        entry[1] = 2;
    else
        return;

    entry[0] = slot->subtype;
    memcpy(entry + 2, description.app_elf_sha256, OTA_FINGERPRINT_SIZE);
}

static int ota_read_result(struct os_mbuf *buffer) {
    if (!provisioning_has_settings())
        return BLE_ATT_ERR_INSUFFICIENT_AUTHOR;

    uint8_t value[1 + 2 * OTA_RESULT_ENTRY_SIZE] = {OTA_PROTOCOL_VERSION};
    ota_result_entry(value + 1, esp_ota_get_running_partition(), true);
    ota_result_entry(value + 1 + OTA_RESULT_ENTRY_SIZE, esp_ota_get_last_invalid_partition(), false);
    return ota_reply(buffer, value, sizeof(value));
}

static int ota_image_access(uint16_t conn, uint16_t attr, struct ble_gatt_access_ctxt *context, void *arg) {
    if (context->op == BLE_GATT_ACCESS_OP_READ_CHR)
        return ota_read_result(context->om);
    return ota_data_access(conn, attr, context, arg);
}

static const struct ble_gatt_svc_def ota_services[] = {
    {
        .type = BLE_GATT_SVC_TYPE_PRIMARY,
        .uuid = BLE_UUID128_DECLARE(0xd8, 0xe6, 0xfd, 0x1d, 0x4a, 0x14, 0xc6, 0xb1, 0x53, 0x4c,
                                   0x4c, 0x59, 0x6d, 0xd9, 0xf1, 0xd6),
        .characteristics = (struct ble_gatt_chr_def[]) {
            {
                .uuid = BLE_UUID128_DECLARE(0x30, 0xd8, 0xe3, 0x3a, 0x0e, 0x27, 0x22, 0xb7, 0xa4, 0x46,
                                           0xc0, 0x21, 0xaa, 0x71, 0xd6, 0x7a),
                .access_cb = ota_control_access,
                // Preserve the legacy control CCCD so later GATT handles stay stable.
                .flags = BLE_GATT_CHR_F_READ | BLE_GATT_CHR_F_READ_ENC | BLE_GATT_CHR_F_READ_AUTHEN | BLE_GATT_CHR_F_NOTIFY |
                         BLE_GATT_CHR_F_WRITE | BLE_GATT_CHR_F_WRITE_ENC | BLE_GATT_CHR_F_WRITE_AUTHEN,
                .min_key_size = 16,
            },
            {
                .uuid = BLE_UUID128_DECLARE(0xb0, 0xa5, 0xf8, 0x45, 0x8d, 0xca, 0x89, 0x9b, 0xd8, 0x4c,
                                           0x40, 0x1f, 0x88, 0x88, 0x40, 0x23),
                .access_cb = ota_image_access,
                .flags = BLE_GATT_CHR_F_READ | BLE_GATT_CHR_F_READ_ENC | BLE_GATT_CHR_F_READ_AUTHEN |
                         BLE_GATT_CHR_F_WRITE | BLE_GATT_CHR_F_WRITE_ENC | BLE_GATT_CHR_F_WRITE_AUTHEN,
                .min_key_size = 16,
            },
            {0},
        },
    },
    {0},
};

int gatt_ota_register(void) {
    const int result = ble_gatts_count_cfg(ota_services);
    return result == 0 ? ble_gatts_add_svcs(ota_services) : result;
}
