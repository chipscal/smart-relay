#include "plugin/startup.h"
#include "plugin/custom_commands.h"

#include "esp_check.h"
#include "esp_log.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"

#include "iot_services/i2c_bus_service.h"

#if defined(IOT_BOARD_USES_I2C_ADC)
    #include "iot_services/adc_i2c_service.h"
#else
    #include "iot_services/adc_service.h"
#endif

#include "iot_services/rtc_service.h"
#include "iot_services/storage_service.h"
#include "iot_services/io_service.h"
#include "iot_services/ctrl_service.h"
#include "iot_services/reaction_service.h"

static const char *TAG = "plugins::startup";


namespace clab::plugins {

    TaskHandle_t power_opt_task_handle = NULL;
    
    esp_err_t startup_plugin(bool allow_storage_erase) {
        ESP_RETURN_ON_ERROR(clab::iot_services::i2c_bus_init(), TAG, "I2C initialization failed");

        #if defined(IOT_BOARD_USES_I2C_ADC)
            ESP_RETURN_ON_ERROR(clab::iot_services::adc_i2c_service_init(), TAG, "I2C ADC initialization failed");
        #else
            ESP_RETURN_ON_ERROR(adc_service_init(), TAG, "ADC initialization failed");
        #endif
        ESP_LOGI(TAG, "ADC service intialized...");
        
        ESP_RETURN_ON_ERROR(clab::iot_services::storage_init(allow_storage_erase), TAG, "NVS initialization failed");
        ESP_LOGI(TAG, "Storage service intialized...");
        ESP_RETURN_ON_ERROR(clab::iot_services::rtc_init(), TAG, "RTC initialization failed");
        ESP_LOGI(TAG, "RTC service intialized...");
        clab::iot_services::des_status_t restored_outputs {};
        ESP_RETURN_ON_ERROR(clab::iot_services::io_init(&restored_outputs), TAG, "I/O initialization failed");
        ESP_RETURN_ON_ERROR(clab::iot_services::ctrl_init(true), TAG, "Control initialization failed");
        ESP_RETURN_ON_ERROR(clab::iot_services::ctrl_start_outputs(restored_outputs), TAG, "Output restoration failed");
        ESP_RETURN_ON_ERROR(clab::iot_services::reaction_init(custom_command_dispatch), TAG, "Reaction initialization failed");
        ESP_LOGI(TAG, "I/O service intialized...");

        return ESP_OK;
    }
}
