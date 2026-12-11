#include "ble/gap.h"
#include "ble/provisioning.h"
#include "host/ble_sm.h"
#include "host/ble_store.h"
#include "host/util/util.h"

#define GAP_ADV_INTERVAL_MS 250

uint8_t gap_addr_type;

char gap_device_name[GAP_DEVICE_NAME_MAX_SIZE];
bool gap_is_connected = false;

int gap_event_handler(struct ble_gap_event *event, void *arg);

void gap_advertise() {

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
        return;
    }

    struct ble_hs_adv_fields response = {0};
    response.uuids128 = &provisioning_service_uuid;
    response.num_uuids128 = 1;
    response.uuids128_is_complete = 1;
    rc = ble_gap_adv_rsp_set_fields(&response);
    if (rc != 0) {
        ESP_LOGE(LOG_TAG_GAP, "Cannot set scan response: %d", rc);
        return;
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
        return;
    }
    ESP_LOGI(LOG_TAG_GAP, "BLE Wi-Fi setup advertising started (interval: %d ms)", GAP_ADV_INTERVAL_MS);
}

void gap_reset_cb(int reason) {
    ESP_LOGE(LOG_TAG_GAP, "BLE reset: reason = %d", reason);
}

void gap_sync_cb(void) {
    int rc = provisioning_configure_address();
    if (rc == 0)
        rc = ble_hs_util_ensure_addr(provisioning_has_settings());
    if (rc != 0) {
        ESP_LOGE(LOG_TAG_GAP, "Cannot configure BLE identity: %d", rc);
        return;
    }
    gap_addr_type = provisioning_has_settings() ? BLE_OWN_ADDR_RANDOM : BLE_OWN_ADDR_PUBLIC;

    provisioning_gatt_ready();
    gap_advertise();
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
