#include "ble/gatt_svr.h"

#include "ble/gatt_ota.h"

static uint16_t gatt_svr_notification_handle;
static const char *manuf_name = CONFIG_MANUFACTURE_NAME;
static const char *model_num = CONFIG_MODEL_NAME;

int gatt_svr_chr_access_device_info(uint16_t conn_handle,
                                    uint16_t attr_handle,
                                    struct ble_gatt_access_ctxt *ctxt,
                                    void *arg);

int gatt_device_write(uint16_t conn_handle,
                      uint16_t attr_handle,
                      struct ble_gatt_access_ctxt *ctxt,
                      void *arg);

int gatt_device_read(uint16_t conn_handle,
                     uint16_t attr_handle,
                     struct ble_gatt_access_ctxt *ctxt,
                     void *arg);

static const struct ble_gatt_svc_def device_info_services[] = {
    {// Service: Device Information
     .type = BLE_GATT_SVC_TYPE_PRIMARY,
     .uuid = BLE_UUID16_DECLARE(GATT_DEVICE_INFO_UUID),
     .characteristics =
         (struct ble_gatt_chr_def[]){
             {
                 // Characteristic: Manufacturer Name
                 .uuid = BLE_UUID16_DECLARE(GATT_MANUFACTURER_NAME_UUID),
                 .access_cb = gatt_svr_chr_access_device_info,
                 .flags = BLE_GATT_CHR_F_READ,
             },
             {
                 // Characteristic: Model Number
                 .uuid = BLE_UUID16_DECLARE(GATT_MODEL_NUMBER_UUID),
                 .access_cb = gatt_svr_chr_access_device_info,
                 .flags = BLE_GATT_CHR_F_READ,
             },
             {
                 0,
             },
         }},

    {0},
};

static const struct ble_gatt_svc_def client_services[] = {
    {
        // Service: Client Read/Write
        .type = BLE_GATT_SVC_TYPE_PRIMARY, // primary service
        .uuid = BLE_UUID16_DECLARE(0x007),
        .characteristics =
            (struct ble_gatt_chr_def[]){
                {
                    // Characteristic: Client write into esp
                    .uuid = BLE_UUID16_DECLARE(0xABCD),
                    .flags = BLE_GATT_CHR_F_WRITE,
                    .access_cb = gatt_device_write,
                },
                {
                    // Characteristic: Client read from esp
                    .uuid = BLE_UUID16_DECLARE(0xEACD),
                    .flags = BLE_GATT_CHR_F_READ | BLE_GATT_CHR_F_NOTIFY,
                    .val_handle = &gatt_svr_notification_handle,
                    .access_cb = gatt_device_read,
                },
                {0}, // End of characteristics} ,
            },
    },
    {
        0,
    }, // End of services
};

// Write data to ESP32 defined as server
int gatt_device_write(uint16_t conn_handle, uint16_t attr_handle, struct ble_gatt_access_ctxt *ctxt, void *arg) {
    printf("Data from the client: %.*s\n", ctxt->om->om_len, ctxt->om->om_data);
    return 0;
}

// Read data from ESP32 defined as server
int gatt_device_read(uint16_t conn_handle, uint16_t attr_handle, struct ble_gatt_access_ctxt *ctxt, void *arg) {
    os_mbuf_append(ctxt->om, "test send/read from server", strlen("send/read test server"));
    return 0;
}

int gatt_svr_chr_access_device_info(uint16_t conn_handle,
                                    uint16_t attr_handle,
                                    struct ble_gatt_access_ctxt *ctxt,
                                    void *arg) {
    uint16_t uuid;
    int rc;

    uuid = ble_uuid_u16(ctxt->chr->uuid);

    if (uuid == GATT_MODEL_NUMBER_UUID)
    {
        rc = os_mbuf_append(ctxt->om, model_num, strlen(model_num));
        return rc == 0 ? 0 : BLE_ATT_ERR_INSUFFICIENT_RES;
    }

    if (uuid == GATT_MANUFACTURER_NAME_UUID)
    {
        rc = os_mbuf_append(ctxt->om, manuf_name, strlen(manuf_name));
        return rc == 0 ? 0 : BLE_ATT_ERR_INSUFFICIENT_RES;
    }

    assert(0);
    return BLE_ATT_ERR_UNLIKELY;
}

int gatt_svr_init(void) {

    ble_svc_gap_init();
    ble_svc_gatt_init();

    // Keep service order and attribute counts stable for bonded GATT clients.
    int result = ble_gatts_count_cfg(device_info_services);
    if (result == 0)
        result = ble_gatts_add_svcs(device_info_services);
    if (result == 0)
        result = gatt_ota_register();
    if (result == 0)
        result = ble_gatts_count_cfg(client_services);
    return result == 0 ? ble_gatts_add_svcs(client_services) : result;
}
