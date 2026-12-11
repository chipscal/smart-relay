#include <stdio.h>

#include "esp_check.h"
#include "esp_log.h"
#include "esp_err.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"

#include "iot_services/iot_services.h"
#include "iot_services/io_service.h"

#include "plugin/startup.h"
#include "plugin/comm.h"
#include "plugin/control.h"
#include "plugin/mqtt_bridge.h"
#include "plugin/network_time.h"


#include "ble/broker_setup.h"
#include "ble/gap.h"
#include "ble/gatt_svr.h"
#include "esp_ota_ops.h"
#include "ble/provisioning.h"
#include "host/ble_sm.h"
#include "host/ble_store.h"
#include "iot_services/wifi_service.h"

#if !CONFIG_BT_NIMBLE_SM_SC || CONFIG_BT_NIMBLE_SM_LEGACY || CONFIG_BT_NIMBLE_SM_SC_DEBUG_KEYS || !CONFIG_BT_NIMBLE_NVS_PERSIST
#error "Wi-Fi setup requires NimBLE Secure Connections and persistent bonding, with legacy pairing and debug keys disabled"
#endif

extern "C" void ble_store_config_init(void);


const char *MAIN_APP_TAG    = "MAIN";
const char *OTA_APP_TAG     = "MAIN_OTA";

static bool is_local_broker;

static void run_network(void *arg) {
    const auto time_result = clab::plugins::network_time_start();
    if (time_result != ESP_OK)
        ESP_LOGE(MAIN_APP_TAG, "Cannot start network time: %s", esp_err_to_name(time_result));

    ESP_LOGI(MAIN_APP_TAG, "Wi-Fi is ready. Starting MQTT and broker discovery");
    if (is_local_broker) {
        ESP_ERROR_CHECK(clab::plugins::comm_discovery_server_start());
        ESP_ERROR_CHECK(clab::plugins::comm_mqtt_broker_start());
        vTaskDelay(pdMS_TO_TICKS(10000));
    }
    char        broker_address[16] = "127.0.0.1";
    uint32_t    broker_port = CONFIG_MAIN_MQTT_BROKER_LISTEN_PORT;
    if (!is_local_broker) {

        while (clab::plugins::comm_discovery_request_server_info(broker_address,
                sizeof(broker_address), &broker_port) != ESP_OK) {
            vTaskDelay(pdMS_TO_TICKS(30000));
        }
    }

    clab::plugins::comm_mqtt_client_start(broker_address, broker_port);
    vTaskDelay(pdMS_TO_TICKS(5000));

    ESP_ERROR_CHECK(clab::plugins::control_plugin());

    if (is_local_broker) {
        const auto result = clab::plugins::mqtt_bridge_start();
        if (result != ESP_OK)
            ESP_LOGW(MAIN_APP_TAG, "Cannot start the remote MQTT bridge: %s", esp_err_to_name(result));
    }

    while (true) {
        vTaskDelay(pdMS_TO_TICKS(CONFIG_MAIN_LOOP_INTERVAL_MILLIS));

        const auto result = clab::plugins::comm_pub_telemetry();
        if (result != ESP_OK) {
            ESP_LOGE(MAIN_APP_TAG, "Cannot publish periodic telemetry: %s", esp_err_to_name(result));
        }
    }
}

bool run_diagnostics() {
  // do some diagnostics
  return true;
}
extern "C" void app_main(void)
{
    
    const esp_partition_t *partition = esp_ota_get_running_partition();

    switch (partition->address) {
        
        case 0x00010000:
        ESP_LOGI(OTA_APP_TAG, "Running partition: factory");
        break;
        case 0x00110000:
        ESP_LOGI(OTA_APP_TAG, "Running partition: ota_0");
        break;
        case 0x00210000:
        ESP_LOGI(OTA_APP_TAG, "Running partition: ota_1");
        break;

        default:
        ESP_LOGE(OTA_APP_TAG, "Running partition: unknown");
        break;
    }

    // check if an OTA has been done, if so run diagnostics
    esp_ota_img_states_t ota_state;


    if (esp_ota_get_state_partition(partition, &ota_state) == ESP_OK) {

        if (ota_state == ESP_OTA_IMG_PENDING_VERIFY) {
        ESP_LOGI(OTA_APP_TAG, "An OTA update has been detected.");
        if (run_diagnostics()) {
            ESP_LOGI(OTA_APP_TAG,
                    "Diagnostics completed successfully! Continuing execution.");
            esp_ota_mark_app_valid_cancel_rollback();
        } else {
            ESP_LOGE(OTA_APP_TAG,
                    "Diagnostics failed! Start rollback to the previous version.");
            esp_ota_mark_app_invalid_rollback_and_reboot();
        }
        }
    }

    // Initialize NVS
    auto value = clab::iot_services::is_little_endian();
    ESP_LOGI(MAIN_APP_TAG, "The system is little endian: %s", value ? "true" : "false");

    ESP_ERROR_CHECK(clab::plugins::startup_plugin());

    ESP_ERROR_CHECK(clab::iot_services::io_led_cmd(0, true));
    
    ESP_ERROR_CHECK(clab::plugins::comm_plugin());
    const auto time_result = clab::plugins::network_time_init();
    if (time_result != ESP_OK)
        ESP_LOGE(MAIN_APP_TAG, "Cannot initialize network time: %s", esp_err_to_name(time_result));
    ESP_ERROR_CHECK(provisioning_init());
    is_local_broker = broker_setup_init();
    ESP_LOGI(MAIN_APP_TAG, "Local MQTT role: %s", is_local_broker ? "broker" : "client");

    // ESP-IDF 5.5 initializes the controller from nimble_port_init().
    ESP_ERROR_CHECK(nimble_port_init());
    ble_hs_cfg.sync_cb = gap_sync_cb;
    ble_hs_cfg.reset_cb = gap_reset_cb;
    ble_hs_cfg.store_status_cb = ble_store_util_status_rr;
    ble_hs_cfg.sm_io_cap = BLE_HS_IO_DISPLAY_ONLY;
    ble_hs_cfg.sm_mitm = 1;
    ble_hs_cfg.sm_sc = 1;
    ble_hs_cfg.sm_bonding = 1;
    ble_hs_cfg.sm_our_key_dist = BLE_SM_PAIR_KEY_DIST_ENC | BLE_SM_PAIR_KEY_DIST_ID;
    ble_hs_cfg.sm_their_key_dist = BLE_SM_PAIR_KEY_DIST_ENC | BLE_SM_PAIR_KEY_DIST_ID;
    ble_store_config_init();

    gatt_svr_init();
    ESP_ERROR_CHECK(provisioning_register_gatt() == 0 ? ESP_OK : ESP_FAIL);
    snprintf(gap_device_name, sizeof(gap_device_name), "%s", clab::plugins::comm_get_device_uid());
    ESP_ERROR_CHECK(ble_svc_gap_device_name_set(gap_device_name) == 0 ? ESP_OK : ESP_FAIL);
    nimble_port_freertos_init(gap_host_task);

    vTaskDelay(pdMS_TO_TICKS(CONFIG_STARTUP_LED_TIME_ON_MILLIS));
    ESP_ERROR_CHECK(clab::iot_services::io_led_cmd(0, false));

    if (provisioning_has_settings()) {
        ESP_LOGI(MAIN_APP_TAG, "Connecting with saved Wi-Fi settings. Wi-Fi setup remains available over BLE");
    } else {
        ESP_LOGI(MAIN_APP_TAG, "No Wi-Fi profile saved. Waiting for provisioning over BLE with Wi-Fi and MQTT off");
    }

    auto wifi_result = provisioning_start_saved_wifi();
    bool network_started = false;
    while (true) {
        if (wifi_result != ESP_OK) {
            wifi_result = provisioning_has_settings() ? provisioning_start_saved_wifi() :
                    clab::iot_services::wifi_deinit();
        }

        if (provisioning_has_settings() && !network_started && wifi_result == ESP_OK &&
                clab::iot_services::wifi_wait_for_ip(0)) {
            network_started = xTaskCreate(run_network, "network", 8192, nullptr,
                    tskIDLE_PRIORITY + 1, nullptr) == pdPASS;
        }

        const auto restore_result = provisioning_wait_for_request(1000);
        if (restore_result != ESP_OK)
            wifi_result = restore_result;
    }
}
