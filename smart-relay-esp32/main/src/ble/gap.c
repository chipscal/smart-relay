#include "ble/gap.h"
#include "ble/gatt_ota.h"
#include "ble/provisioning.h"
#include <stdatomic.h>
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "host/ble_sm.h"
#include "host/ble_store.h"
#include "host/util/util.h"

#define GAP_ADV_INTERVAL_MS 250

enum { GAP_STARTUP_PENDING = -1 };
static atomic_int gap_startup_result = GAP_STARTUP_PENDING;

uint8_t gap_addr_type;

char gap_device_name[GAP_DEVICE_NAME_MAX_SIZE];
bool gap_is_connected = false;

int gap_event_handler(struct ble_gap_event *event, void *arg);

static int gap_advertise(void) {

    struct ble_gap_adv_params adv_params;
    struct ble_hs_adv_fields fields;
    int rc;

    memset(&fields, 0, sizeof(fields));

    // flags: discoverability + BLE only
    fields.flags = BLE_HS_ADV_F_DISC_GEN | BLE_HS_ADV_F_BREDR_UNSUP;

    fields.name = (const uint8_t *)gap_device_name;
    fields.name_len = strlen(gap_device_name);
    fields.name_is_complete = 1;

    rc = ble_gap_adv_set_fields(&fields);
    if (rc != 0)
    {
        ESP_LOGE(LOG_TAG_GAP, "Cannot set BLE advertising data: %d", rc);
        return rc;
    }

    struct ble_hs_adv_fields response = {0};
    response.uuids128 = &provisioning_service_uuid;
    response.num_uuids128 = 1;
    response.uuids128_is_complete = 1;
    rc = ble_gap_adv_rsp_set_fields(&response);
    if (rc != 0) {
        ESP_LOGE(LOG_TAG_GAP, "Cannot set scan response: %d", rc);
        return rc;
    }

    // start advertising
    memset(&adv_params, 0, sizeof(adv_params));
    adv_params.conn_mode = BLE_GAP_CONN_MODE_UND;
    adv_params.disc_mode = BLE_GAP_DISC_MODE_GEN;
    adv_params.itvl_min = BLE_GAP_ADV_ITVL_MS(GAP_ADV_INTERVAL_MS);
    adv_params.itvl_max = adv_params.itvl_min;
    rc = ble_gap_adv_start(gap_addr_type, NULL, BLE_HS_FOREVER, &adv_params,
                           gap_event_handler, NULL);
    if (rc != 0)
    {
        ESP_LOGE(LOG_TAG_GAP, "Cannot start BLE advertising: %d", rc);
        return rc;
    }
    ESP_LOGI(LOG_TAG_GAP, "BLE Wi-Fi setup advertising started (interval: %d ms)", GAP_ADV_INTERVAL_MS);
    return 0;
}

esp_err_t gap_wait_for_startup(uint32_t timeout_ms) {
    const TickType_t started = xTaskGetTickCount();
    const TickType_t timeout = pdMS_TO_TICKS(timeout_ms);
    int result;
    while ((result = atomic_load(&gap_startup_result)) == GAP_STARTUP_PENDING) {
        if (xTaskGetTickCount() - started >= timeout)
            return ESP_ERR_TIMEOUT;
        vTaskDelay(1);
    }

    return result == 0 ? ESP_OK : ESP_FAIL;
}

void gap_reset_cb(int reason) {
    gatt_ota_abort();
    ESP_LOGE(LOG_TAG_GAP, "BLE reset: reason = %d", reason);
}

void gap_sync_cb(void) {
    int rc = provisioning_configure_address();
    if (rc == 0)
        rc = ble_hs_util_ensure_addr(provisioning_has_settings());
    if (rc != 0) {
        ESP_LOGE(LOG_TAG_GAP, "Cannot configure BLE identity: %d", rc);
        atomic_store(&gap_startup_result, rc);
        return;
    }
    gap_addr_type = provisioning_has_settings() ? BLE_OWN_ADDR_RANDOM : BLE_OWN_ADDR_PUBLIC;

    const int gatt_result = provisioning_gatt_ready();
    const int advertise_result = gap_advertise();
    atomic_store(&gap_startup_result, gatt_result != 0 ? gatt_result : advertise_result);
}

int gap_event_handler(struct ble_gap_event *event, void *arg) {
    switch (event->type)
    {
    case BLE_GAP_EVENT_CONNECT:
        // A new connection was established or a connection attempt failed
        ESP_LOGI(LOG_TAG_GAP, "GAP: Connection %s: status=%d",
                 event->connect.status == 0 ? "established" : "failed",
                 event->connect.status);
        gap_is_connected = event->connect.status == 0;
        if (gap_is_connected && !provisioning_accepts_connection())
            ble_gap_terminate(event->connect.conn_handle, BLE_ERR_REM_USER_CONN_TERM);
        else if (!gap_is_connected)
            gap_advertise();
        break;

    case BLE_GAP_EVENT_DISCONNECT:
        ESP_LOGI(LOG_TAG_GAP, "GAP: Disconnect: reason=%d\n",
                 event->disconnect.reason);

        // Connection terminated; resume advertising
        gatt_ota_abort();
        provisioning_disconnected();
        gap_advertise();
        gap_is_connected = false;
        break;

    case BLE_GAP_EVENT_ADV_COMPLETE:
        ESP_LOGI(LOG_TAG_GAP, "GAP: adv complete");
        gap_advertise();
        break;

    case BLE_GAP_EVENT_SUBSCRIBE:
        ESP_LOGD(LOG_TAG_GAP, "GAP: Subscribe: conn_handle=%u, attr_handle=%u",
                 (unsigned int)event->subscribe.conn_handle, (unsigned int)event->subscribe.attr_handle);
        break;

    case BLE_GAP_EVENT_MTU:
        ESP_LOGI(LOG_TAG_GAP, "GAP: MTU update: conn_handle=%d, mtu=%d",
                 event->mtu.conn_handle, event->mtu.value);
        break;

    case BLE_GAP_EVENT_PASSKEY_ACTION: {
        if (event->passkey.params.action != BLE_SM_IOACT_DISP || !provisioning_accepts_connection()) {
            ESP_LOGW(LOG_TAG_GAP, "BLE pairing action rejected: action=%d", event->passkey.params.action);
            return BLE_HS_EINVAL;
        }

        struct ble_sm_io io = {
            .action = BLE_SM_IOACT_DISP,
            .passkey = provisioning_passkey(),
        };
        const int rc = ble_sm_inject_io(event->passkey.conn_handle, &io);
        if (rc == 0)
            ESP_LOGI(LOG_TAG_GAP, "BLE pairing passkey supplied");
        else
            ESP_LOGW(LOG_TAG_GAP, "Cannot supply the BLE pairing passkey: %d", rc);
        return rc;
    }

    case BLE_GAP_EVENT_ENC_CHANGE: {
        struct ble_gap_conn_desc connection;
        const int status = event->enc_change.status;
        if (status == 0 && ble_gap_conn_find(event->enc_change.conn_handle, &connection) == 0) {
            ESP_LOGI(LOG_TAG_GAP, "BLE link security: encrypted=%d authenticated=%d bonded=%d",
                     connection.sec_state.encrypted, connection.sec_state.authenticated, connection.sec_state.bonded);
        } else {
            ESP_LOGW(LOG_TAG_GAP, "BLE link security did not update: status=%d", status);
        }
        break;
    }

    case BLE_GAP_EVENT_REPEAT_PAIRING: {
        struct ble_gap_conn_desc connection;
        if (!provisioning_accepts_connection() ||
                ble_gap_conn_find(event->repeat_pairing.conn_handle, &connection) != 0 ||
                ble_store_util_delete_peer(&connection.peer_id_addr) != 0)
            return BLE_GAP_REPEAT_PAIRING_IGNORE;

        return BLE_GAP_REPEAT_PAIRING_RETRY;
    }
    }

    return 0;
}

void gap_host_task(void *param) {
    // returns only when nimble_port_stop() is executed
    nimble_port_run();
    nimble_port_freertos_deinit();
}
