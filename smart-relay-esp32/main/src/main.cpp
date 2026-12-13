#include <stdio.h>

#include "esp_check.h"
#include "esp_log.h"
#include "esp_err.h"
#include "esp_system.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"

#include "iot_services/iot_services.h"
#include "iot_services/comm_api.h"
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

#if !CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE
#error "OTA first-boot verification requires CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE"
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

    ESP_ERROR_CHECK(clab::plugins::control_plugin());
    ESP_ERROR_CHECK(clab::plugins::comm_mqtt_client_start(broker_address, broker_port));
    clab::iot_services::io_set_input_listener(xTaskGetCurrentTaskHandle(), clab::plugins::comm_telemetry_ready);

    if (is_local_broker) {
        const auto result = clab::plugins::mqtt_bridge_start();
        if (result != ESP_OK)
            ESP_LOGW(MAIN_APP_TAG, "Cannot start the remote MQTT bridge: %s", esp_err_to_name(result));
    }

    const TickType_t periodic_ticks = pdMS_TO_TICKS(CONFIG_MAIN_LOOP_INTERVAL_MILLIS);
    const TickType_t retry_ticks = pdMS_TO_TICKS(CONFIG_CONTROL_LOOP_INTERVAL_MILLIS);
    auto last_periodic = xTaskGetTickCount();
    auto last_pulse_save = last_periodic;
    bool pending = false;
    while (true) {
        const auto before_wait = xTaskGetTickCount();
        const auto elapsed = before_wait - last_periodic;
        const auto until_periodic = elapsed < periodic_ticks ? periodic_ticks - elapsed : 0;
        const auto pulse_elapsed = before_wait - last_pulse_save;
        const auto until_pulse_save = pulse_elapsed < retry_ticks ? retry_ticks - pulse_elapsed : 0;
        const auto wait = until_pulse_save < until_periodic ? until_pulse_save : until_periodic;
        uint32_t notifications = 0;
        xTaskNotifyWait(0, UINT32_MAX, &notifications, wait);
        pending |= (notifications & clab::plugins::comm_telemetry_ready) != 0;
        clab::plugins::comm_service_reaction_commands();
        const auto now = xTaskGetTickCount();
        const bool periodic_due = now - last_periodic >= periodic_ticks;
        const bool save_pulses = now - last_pulse_save >= retry_ticks;
        if (periodic_due)
            last_periodic = now;
        if (save_pulses)
            last_pulse_save = now;
        if (!pending && !periodic_due) {
            if (save_pulses)
                clab::iot_services::io_save_pulse_counts();
            continue;
        }
        const auto result = clab::plugins::comm_pub_telemetry(save_pulses);
        if (result != ESP_OK) {
            ESP_LOGE(MAIN_APP_TAG, "Cannot publish telemetry: %s", esp_err_to_name(result));
        } else if (pending) {
            ESP_LOGI(MAIN_APP_TAG, "Published telemetry after an I/O change");
            pending = false;
        }
    }
}

static void check_startup(bool ota_pending, const char *stage, esp_err_t result) {
    if (result == ESP_OK)
        return;

    ESP_LOGE(ota_pending ? OTA_APP_TAG : MAIN_APP_TAG, "%s failed: %s", stage, esp_err_to_name(result));
    if (ota_pending) {
        ESP_LOGE(OTA_APP_TAG, "OTA image rejected. Rolling back");
        const auto rollback_result = esp_ota_mark_app_invalid_rollback_and_reboot();
        ESP_LOGE(OTA_APP_TAG, "Rollback request returned %s. Restarting with the image unconfirmed",
                esp_err_to_name(rollback_result));
        esp_restart();
    }

    ESP_ERROR_CHECK(result);
}

static esp_err_t check_local_io() {
    using namespace clab::iot_services;
    uint8_t sample[io_buffer_report_size] {};
    const auto result = io_buffer_report(sample, sizeof(sample), false);
    if (result != ESP_OK)
        return result;

    dev_status_t status(sample, sizeof(sample));
    return status.is_valid() && status.n_relay() == io_n_relay && status.n_latch() == io_n_latch
            ? ESP_OK : ESP_ERR_INVALID_RESPONSE;
}

extern "C" void app_main(void)
{
    const esp_partition_t *partition = esp_ota_get_running_partition();
    ESP_ERROR_CHECK(partition ? ESP_OK : ESP_ERR_NOT_FOUND);
    ESP_LOGI(OTA_APP_TAG, "Running partition: %s", partition->label);

    esp_ota_img_states_t ota_state {};
    const auto state_result = esp_ota_get_state_partition(partition, &ota_state);
    const bool ota_pending = state_result == ESP_OK && ota_state == ESP_OTA_IMG_PENDING_VERIFY;
    if (ota_pending) {
        ESP_LOGI(OTA_APP_TAG, "OTA image pending verification. Checking local startup");
    } else if (state_result != ESP_OK && partition->subtype != ESP_PARTITION_SUBTYPE_APP_FACTORY) {
        ESP_LOGW(OTA_APP_TAG, "Cannot read OTA image state: %s", esp_err_to_name(state_result));
    }

    // Initialize NVS
    auto value = clab::iot_services::is_little_endian();
    ESP_LOGI(MAIN_APP_TAG, "The system is little endian: %s", value ? "true" : "false");

    check_startup(ota_pending, "Board services", clab::plugins::startup_plugin(!ota_pending));
    if (ota_pending)
        check_startup(ota_pending, "Local I/O report", check_local_io());
    check_startup(ota_pending, "Startup LED", clab::iot_services::io_led_cmd(0, true));
    check_startup(ota_pending, "Device identity", clab::plugins::comm_plugin());
    check_startup(ota_pending, "Provisioning initialization", provisioning_init());

    // Load the settings before BLE readers can access them. Network readiness is not an OTA check.
    const auto time_result = clab::plugins::network_time_init();
    if (time_result != ESP_OK)
        ESP_LOGE(MAIN_APP_TAG, "Cannot initialize network time: %s", esp_err_to_name(time_result));
    is_local_broker = broker_setup_init();
    ESP_LOGI(MAIN_APP_TAG, "Local MQTT role: %s", is_local_broker ? "broker" : "client");

    // ESP-IDF 5.5 initializes the controller from nimble_port_init().
    check_startup(ota_pending, "NimBLE initialization", nimble_port_init());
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

    check_startup(ota_pending, "GATT service registration", gatt_svr_init() == 0 ? ESP_OK : ESP_FAIL);
    check_startup(ota_pending, "Provisioning service registration", provisioning_register_gatt() == 0 ? ESP_OK : ESP_FAIL);
    snprintf(gap_device_name, sizeof(gap_device_name), "%s", clab::plugins::comm_get_device_uid());
    check_startup(ota_pending, "BLE device name", ble_svc_gap_device_name_set(gap_device_name) == 0 ? ESP_OK : ESP_FAIL);
    nimble_port_freertos_init(gap_host_task);

    if (ota_pending) {
        check_startup(ota_pending, "BLE provisioning advertising", gap_wait_for_startup(5000));
        check_startup(ota_pending, "OTA image confirmation", esp_ota_mark_app_valid_cancel_rollback());
        ESP_LOGI(OTA_APP_TAG, "OTA image accepted: %s", partition->label);
    }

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
