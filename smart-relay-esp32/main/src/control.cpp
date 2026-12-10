#include "plugin/control.h"

#include "esp_log.h"
#include "esp_system.h"
#include "esp_timer.h"
#include "mbedtls/base64.h"
#include "nvs.h"
#include "freertos/FreeRTOS.h"
#include "freertos/semphr.h"
#include "freertos/task.h"

#include "string.h"
#include <string>
#include <string_view>
#include <array>
#include <algorithm>
#include <charconv>

#include "iot_services/iot_services.h"
#include "iot_services/rtc_service.h"
#include "iot_services/io_service.h"
#include "iot_services/storage_service.h"
#include "iot_services/comm_api.h"
#include "iot_services/ctrl_service.h"
#include "iot_services/board.h"
#include "plugin/comm.h"
#include "plugin/network_time.h"
#include <cmath>

static const char *TAG = "plugins::control";

// Defined in ctrl_service.cpp
namespace clab::iot_services {
    extern void ctrl_copy_des_status(des_status_t &from, des_status_t &to);
}

namespace clab::plugins {

    static constexpr std::string_view rule_prefix = "rule";
    static constexpr std::string_view rule_limits_alias = "rule_limits";
    static constexpr std::string_view program_prefix = "prog";
    static constexpr std::string_view program_limits_alias = "program_limits";
    static constexpr size_t program_max_slots = 32;

    static_assert(CONFIG_IOT_CRULE_MAX > 0 && CONFIG_IOT_CRULE_MAX <= clab::iot_services::RULE_MAX_SLOTS);
    static_assert(CONFIG_IOT_CRULE_SIZE > 0 && CONFIG_IOT_CRULE_SIZE <= clab::iot_services::RULE_MAX_CONDITIONS);
    static_assert(CONFIG_IOT_PROGRAM_MAX >= 0 && CONFIG_IOT_PROGRAM_MAX <= program_max_slots);

    static bool try_get_slot(std::string_view suffix, size_t slot_count, size_t &slot) {
        if (suffix.empty() || (suffix.size() > 1 && suffix.front() == '0'))
            return false;

        const auto end = suffix.data() + suffix.size();
        const auto parsed = std::from_chars(suffix.data(), end, slot);
        return parsed.ec == std::errc{} && parsed.ptr == end && slot < slot_count;
    }

    TaskHandle_t    control_task_handle             = NULL;
    uint32_t        control_task_loop_cnt           = 0;
    uint32_t        control_latest_telem_loop_cnt   = 0;


    // clab::iot_services::dev_status_t                                       status;

    clab::iot_services::des_status_t                                       overrides;

    
    clab::iot_services::des_status_t                                       latest_o;
    
    SemaphoreHandle_t                                                      control_mutex = NULL;
    
    
    static void on_property_update(const char *topic, const char *payload, size_t payload_size);
    static void on_cmd_received(const char *topic, const char *payload, size_t payload_size);
    static void on_telem_received(const char *topic, const char *payload, size_t payload_size);
    
    


    void control_task(void *params) {

        uint8_t buffer[clab::iot_services::alligned_big_enough(clab::iot_services::io_buffer_report_size + 2)];
        memset(&latest_o, 0, sizeof(clab::iot_services::des_status_t));
        clab::iot_services::dev_status_t actual_status(buffer, sizeof(buffer));

        while (true) {
            vTaskDelay(pdMS_TO_TICKS(CONFIG_CONTROL_LOOP_INTERVAL_MILLIS));

            esp_err_t result;
            const uint32_t program_ts = network_time_is_synchronized() ? clab::iot_services::rtc_get_utc() : 0;
            const auto uptime = static_cast<uint32_t>(esp_timer_get_time() / 1000000);

            // status update
            control_task_loop_cnt++;
            result = clab::iot_services::io_buffer_report(buffer, sizeof(buffer), true);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Error during full status report!");
                //TODO: what to do?
            }


            clab::iot_services::des_status_t tmp_latest_o;
            clab::iot_services::ctrl_copy_des_status(latest_o, tmp_latest_o);


            result = clab::iot_services::ctrl_loop(program_ts, uptime, actual_status, overrides, &tmp_latest_o);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Error during ctrl loop!");
                //TODO: what to do?
            }

            if (control_task_loop_cnt - control_latest_telem_loop_cnt > CONFIG_CONTROL_SEND_STATUS_MAX_EVERY_LOOPS &&
                    (tmp_latest_o.latch_mask != latest_o.latch_mask || tmp_latest_o.relay_mask != latest_o.relay_mask)) {

                ESP_LOGI(TAG, "Sending telemetry after an output change");
                result = clab::plugins::comm_pub_telemetry();
                if (result != ESP_OK) {
                    ESP_LOGE(TAG, "Cannot publish output-change telemetry: %s", esp_err_to_name(result));
                }
                control_latest_telem_loop_cnt = control_task_loop_cnt;
            }

            clab::iot_services::ctrl_copy_des_status(tmp_latest_o, latest_o);
            
            ESP_LOGD(TAG, "Control loop done...");
        }
    }
    
    esp_err_t control_plugin() {
        constexpr unsigned int buffer_needs[] = {
                clab::iot_services::io_buffer_report_size,
                2 * sizeof(uint32_t), 
                32 + 1,
                255
        };

        if (control_mutex == NULL) {
            control_mutex = xSemaphoreCreateMutex(); //In tests may have been already allocated
            ESP_LOGI(TAG, "Control plugin mutex created...");
        }

        uint8_t buffer[clab::iot_services::alligned_big_enough(clab::iot_services::array_max(buffer_needs))];
        size_t  out_size = 0;
        uint8_t prop_value_buffer[clab::iot_services::alligned_big_enough(clab::iot_services::array_max(buffer_needs))];
        size_t  prop_size = 0;

        memset(&overrides, 0, sizeof(clab::iot_services::des_status_t));

        ESP_ERROR_CHECK(clab::iot_services::ctrl_init(true));
        ESP_LOGI(TAG, "Control service intialized...");

        char topic_buffer[64];
        sprintf(topic_buffer, "/dev/%s/prop/+/desired", clab::plugins::comm_get_device_uid());
        ESP_ERROR_CHECK(comm_sub_message(topic_buffer, on_property_update));

        sprintf(topic_buffer, "/dev/%s/cmd/+/exec", clab::plugins::comm_get_device_uid());
        ESP_ERROR_CHECK(comm_sub_message(topic_buffer, on_cmd_received));

        ESP_ERROR_CHECK(comm_sub_message("/dev/+/telem", on_telem_received));

        if (clab::iot_services::storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, "over", (char *)buffer, sizeof(buffer), &out_size) == ESP_OK) {
            ESP_LOGI(TAG, "Founded setting \"over\":%.*s - size: %u", out_size, buffer, out_size);
            
            if (mbedtls_base64_decode(prop_value_buffer, sizeof(prop_value_buffer), &prop_size, buffer, out_size) == 0) {
                
                clab::iot_services::sprint_array_hex((char *)buffer, prop_value_buffer, prop_size);
                ESP_LOGI(TAG, "Property: %s, Decoded size: %u", buffer, prop_size);

                uint32_t mask = 0;
                memcpy((uint8_t *)&(mask), prop_value_buffer, sizeof(uint32_t));
                if (!clab::iot_services::is_little_endian()) {
                    mask = clab::iot_services::swap_uint32(mask);
                }
                overrides.latch_mask = mask;

                memcpy((uint8_t *)&(overrides.relay_mask), prop_value_buffer + sizeof(uint32_t), sizeof(uint32_t));
                if (!clab::iot_services::is_little_endian()) {
                    overrides.relay_mask = clab::iot_services::swap_uint32(overrides.relay_mask);
                }
            } 
            
            clab::iot_services::sprint_uint32_binary((char *)buffer, overrides.latch_mask);
            ESP_LOGI(TAG, "Latch override: %s", buffer);

            clab::iot_services::sprint_uint32_binary((char *)buffer, overrides.relay_mask);
            ESP_LOGI(TAG, "Relay override: %s", buffer);
        }
        else {
            memcpy(prop_value_buffer, &(overrides.latch_mask), sizeof(uint32_t));
            memcpy(prop_value_buffer + sizeof(uint32_t), &(overrides.latch_mask), sizeof(uint32_t));
            
            size_t encoded_size;

            if (mbedtls_base64_encode((unsigned char *)buffer, sizeof(buffer), 
                    &encoded_size, (const unsigned char *)prop_value_buffer, 2 * sizeof(uint32_t)) < 0) {
                ESP_LOGE(TAG, "Unable to byte64 encode overrides, too big!");
                return ESP_FAIL;
            }

            ESP_LOGI(TAG, "Saving <over>: %.*s, (%d bytes)", encoded_size, (unsigned char *)buffer, encoded_size);
            esp_err_t result = clab::iot_services::storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE, 
                    "over", (char *)buffer, encoded_size); 
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Unable to save property!");
                return ESP_FAIL;
            }
            
        }

        control_task_loop_cnt = 0;
        auto task_result = xTaskCreate(control_task, "control", 4096, NULL, tskIDLE_PRIORITY, &control_task_handle); 
        if (task_result != pdPASS ) {
            ESP_LOGE(TAG, "Error occurred during send task creation...");
            return ESP_FAIL;
        }
        ESP_LOGI(TAG, "Control task launched...");

        return ESP_OK;
    }

    // ----------------------------private implementations:

    static std::string extract_from_topic(std::string topic, int position) {

        auto topic_iter = topic.begin();

        while (topic_iter < topic.end()) {
            
            auto topic_delim = std::find(topic_iter, topic.end(), '/');
            auto topic_sub = std::string_view(topic_iter, topic_delim);
            topic_iter = topic_delim + 1;

            if (position == 0)
                return std::string(topic_sub);
            
            position--;
        }

        return "";
    }

    static void on_property_update(const char *topic, const char *payload, size_t payload_size) {
        esp_err_t result;
        uint8_t decoded_buffer[256];
        size_t  decoded_size;
        char topic_buffer[64];

        auto alias_string = extract_from_topic(topic, 4);
        if (alias_string.empty()) {
            ESP_LOGE(TAG, "Invalid empty property! Ignoring...");
            return;
        }
        
        ESP_LOGI(TAG, "Received property: %s", alias_string.c_str());
        bool prop_is_ok = false;


        if (alias_string.starts_with("rd")) {
            if (mbedtls_base64_decode(decoded_buffer, sizeof(decoded_buffer), &decoded_size, 
                    (const unsigned char *)payload, payload_size) != 0) {
                ESP_LOGE(TAG, "Malformed or too big message!");
                return;
            }

            auto suffix = alias_string.substr(2);
            auto idx = static_cast<uint8_t>(std::stod(suffix));

            clab::iot_services::port_conf_t received_port_conf;
            
            if (received_port_conf.from_buffer(decoded_buffer, decoded_size) == ESP_OK) {

                esp_err_t result = clab::iot_services::ctrl_relay_set_port(idx, received_port_conf);
                if (result != ESP_OK) {
                    ESP_LOGE(TAG, "Unable to set port!");
                    return;
                }
                prop_is_ok = true;
            }

        }

        if (alias_string.starts_with("ld")) {
            if (mbedtls_base64_decode(decoded_buffer, sizeof(decoded_buffer), &decoded_size, 
                    (const unsigned char *)payload, payload_size) != 0) {
                ESP_LOGE(TAG, "Malformed or too big message!");
                return;
            }

            auto suffix = alias_string.substr(2);
            auto idx = static_cast<uint8_t>(std::stod(suffix));

            clab::iot_services::port_conf_t received_port_conf;
            
            if (received_port_conf.from_buffer(decoded_buffer, decoded_size) == ESP_OK) {

                esp_err_t result = clab::iot_services::ctrl_latch_set_port(idx, received_port_conf);
                if (result != ESP_OK) {
                    ESP_LOGE(TAG, "Unable to set port!");
                    return;
                }
                prop_is_ok = true;
            }

        }

        if (alias_string.compare("over") == 0) {
            if (mbedtls_base64_decode(decoded_buffer, sizeof(decoded_buffer), &decoded_size, 
                    (const unsigned char *)payload, payload_size) != 0) {
                ESP_LOGE(TAG, "Malformed or too big message!");
                return;
            }

            memcpy(&(overrides.latch_mask), decoded_buffer, sizeof(uint32_t));
            if (!clab::iot_services::is_little_endian()) {
                overrides.latch_mask = clab::iot_services::swap_uint32(overrides.latch_mask);
            }

            memcpy(&(overrides.relay_mask), decoded_buffer + sizeof(uint32_t), sizeof(uint32_t));
            if (!clab::iot_services::is_little_endian()) {
                overrides.relay_mask = clab::iot_services::swap_uint32(overrides.relay_mask);
            }

            prop_is_ok = true;
        }

        if (alias_string.starts_with("pf")) {
            if (mbedtls_base64_decode(decoded_buffer, sizeof(decoded_buffer), &decoded_size, 
                    (const unsigned char *)payload, payload_size) != 0) {
                ESP_LOGE(TAG, "Malformed or too big message!");
                return;
            }

            auto suffix = alias_string.substr(2);
            auto idx = static_cast<uint8_t>(std::stod(suffix));

            if (decoded_size == sizeof(uint16_t)) {

                uint16_t value = 0;
                memcpy((uint8_t *)&value, decoded_buffer, sizeof(uint16_t));

                if (!clab::iot_services::is_little_endian()) {
                    value = clab::iot_services::swap_uint16(value);
                }

                esp_err_t result = clab::iot_services::io_pulse_filter_set(idx, value);
                if (result != ESP_OK) {
                    ESP_LOGE(TAG, "Unable to set pulse filter!");
                    return;
                }
                prop_is_ok = true;
            }

        }

        if (alias_string.starts_with(rule_prefix)) {
            size_t idx = 0;
            if (!try_get_slot(std::string_view(alias_string).substr(rule_prefix.size()), CONFIG_IOT_CRULE_MAX, idx)) {
                ESP_LOGW(TAG, "Ignoring property write for an invalid rule slot");
                return;
            }

            if (mbedtls_base64_decode(decoded_buffer, clab::iot_services::RULE_TEXT_MAX_SIZE, &decoded_size,
                    (const unsigned char *)payload, payload_size) != 0) {
                ESP_LOGE(TAG, "Malformed or too big message!");
                return;
            }
            clab::iot_services::combined_rule_t<CONFIG_IOT_CRULE_SIZE, CONFIG_IOT_DEVICEUID_MAX_SIZE> received_rule;
            result = received_rule.parse_from(std::string_view(reinterpret_cast<const char *>(decoded_buffer), decoded_size));
            if (result != ESP_OK) {
                ESP_LOGW(TAG, "Invalid rule payload: %s", esp_err_to_name(result));
                return;
            }

            // Validate and persist the replacement before changing the active rule.
            result = clab::iot_services::storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE,
                    alias_string.c_str(), payload, payload_size);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Unable to save rule: %s", esp_err_to_name(result));
                return;
            }

            result = clab::iot_services::ctrl_rule_set(idx, received_rule);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Unable to apply stored rule: %s", esp_err_to_name(result));
                return;
            }
            ESP_LOGI(TAG, "Rule %u saved and applied", static_cast<unsigned int>(idx));
            prop_is_ok = true;
        } else if (alias_string.starts_with(program_prefix)) {
            size_t idx = 0;
            if (!try_get_slot(std::string_view(alias_string).substr(program_prefix.size()), CONFIG_IOT_PROGRAM_MAX, idx)) {
                ESP_LOGW(TAG, "Ignoring property write for an invalid program slot");
                return;
            }

            uint8_t decoded_program[clab::iot_services::PROGRAM_TEXT_MAX_SIZE];
            clab::iot_services::dev_program_t program = {};
            if (mbedtls_base64_decode(decoded_program, sizeof(decoded_program), &decoded_size,
                        reinterpret_cast<const unsigned char *>(payload), payload_size) != 0 ||
                    program.parse_from(std::string_view(reinterpret_cast<const char *>(decoded_program), decoded_size)) != ESP_OK ||
                    program.start_ts >= program.end_ts || program.duration == 0 || program.is_empty() ||
                    (static_cast<uint64_t>(program.relay_mask) >> clab::iot_services::io_n_relay) != 0 ||
                    (static_cast<uint64_t>(program.latch_mask) >> clab::iot_services::io_n_latch) != 0) {
                ESP_LOGW(TAG, "Invalid program schedule or outputs");
                return;
            }

            result = clab::iot_services::storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE,
                    alias_string.c_str(), payload, payload_size);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Unable to save program: %s", esp_err_to_name(result));
                return;
            }

            result = clab::iot_services::ctrl_program_set(idx, program);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Unable to apply stored program: %s", esp_err_to_name(result));
                return;
            }
            ESP_LOGI(TAG, "Program %u saved and applied", static_cast<unsigned int>(idx));
            prop_is_ok = true;
        } else if (prop_is_ok) {
            // Save on storage...
            ESP_LOGI(TAG, "Saving data: %.*s, (%d bytes)", payload_size, payload, payload_size);
            result = clab::iot_services::storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE, 
                    alias_string.c_str(), payload, payload_size); 
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Unable to save property!");
                return;
            }
        }

        if (prop_is_ok) {
            // Send notify
            sprintf(topic_buffer, "/dev/%s/prop/%s/value", clab::plugins::comm_get_device_uid(), alias_string.c_str());
            result = comm_pub_message(topic_buffer, (const uint8_t *)payload, payload_size);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Cannot pub telemetry!");
                return;
            }
        }
    }

    static void on_cmd_received(const char *topic, const char *payload, size_t payload_size) {
        esp_err_t result;
        uint8_t decode_encode_buffer[256];
        size_t  decoded_encoded_size;
        char topic_buffer[64];
        char key_buffer[32];

        auto cmd_string = extract_from_topic(topic, 4);
        if (cmd_string.empty())
            return;

        ESP_LOGI(TAG, "Received cmd: %s", cmd_string.c_str());
        

        if (mbedtls_base64_decode(decode_encode_buffer, sizeof(decode_encode_buffer), &decoded_encoded_size, 
                (const unsigned char *)payload, payload_size) != 0) {
            ESP_LOGE(TAG, "Malformed or too big message!");
            return;
        }

        bool do_ack = true;
        bool ack    = true;

        // Message format:
        // TIME0|TIME1|TIME2|TIME3|PAYLOAD...
        if (decoded_encoded_size < 4) {
            ESP_LOGE(TAG, "Malformed message!");
            return;
        }

        uint32_t ts = 0;
        memcpy(&ts, decode_encode_buffer, sizeof(uint32_t));
        if (!clab::iot_services::is_little_endian())
            ts = clab::iot_services::swap_uint32(ts);

        if (cmd_string.compare("restart") == 0) {
            ESP_LOGI(TAG, "Board is going to be restarted...");
            clab::iot_services::board_clean_restart();
        }
        else if (cmd_string.compare("restart-hard") == 0) {
            ESP_LOGI(TAG, "Board is going to be restarted...");
            esp_restart();
        }
        else if (cmd_string.compare("refresh") == 0) {
            ESP_LOGI(TAG, "Starting latch refresh sequence...");
            result = clab::iot_services::io_latch_refresh();
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Error during latch refresh: %s", esp_err_to_name(result));
                return;
            }
        }
        else if (cmd_string.compare("query") == 0) {
            do_ack = false;
            size_t out_size = 0;
            uint8_t property_buffer[std::max(clab::iot_services::RULE_BASE64_MAX_SIZE,
                    clab::iot_services::PROGRAM_BASE64_MAX_SIZE) + 1];

            bool property_valid = true;
            if (decoded_encoded_size - sizeof(uint32_t) + 1 > sizeof(key_buffer)) {
                ESP_LOGE(TAG, "Property alias too big!");
                property_valid = false;
            }
            else {

                sprintf(key_buffer, "%.*s", decoded_encoded_size - sizeof(uint32_t), decode_encode_buffer + sizeof(uint32_t));
                sprintf(topic_buffer, "/dev/%s/prop/%.*s/value", clab::plugins::comm_get_device_uid(), decoded_encoded_size - sizeof(uint32_t), decode_encode_buffer + sizeof(uint32_t));
                ESP_LOGI(TAG, "Requested property: %s", key_buffer);
            } 

            bool property_found = false;
            if (property_valid) {
                const std::string_view alias(key_buffer);
                size_t slot = 0;
                if (alias == rule_limits_alias) {
                    const uint8_t limits[] = {CONFIG_IOT_CRULE_MAX, CONFIG_IOT_CRULE_SIZE};
                    property_found = mbedtls_base64_encode(property_buffer, sizeof(property_buffer),
                            &out_size, limits, sizeof(limits)) == 0;
                } else if (alias == program_limits_alias) {
                    const uint8_t limits[] = {CONFIG_IOT_PROGRAM_MAX};
                    property_found = mbedtls_base64_encode(property_buffer, sizeof(property_buffer),
                            &out_size, limits, sizeof(limits)) == 0;
                } else if ((!alias.starts_with(rule_prefix) ||
                            try_get_slot(alias.substr(rule_prefix.size()), CONFIG_IOT_CRULE_MAX, slot)) &&
                           (!alias.starts_with(program_prefix) ||
                            try_get_slot(alias.substr(program_prefix.size()), CONFIG_IOT_PROGRAM_MAX, slot))) {
                    result = clab::iot_services::storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE,
                            key_buffer, reinterpret_cast<char *>(property_buffer), sizeof(property_buffer), &out_size);
                    if ((alias.starts_with(rule_prefix) || alias.starts_with(program_prefix)) &&
                            result != ESP_OK && result != ESP_ERR_NVS_NOT_FOUND) {
                        // The editors treat a negative acknowledgment for a supported slot as vacant.
                        ESP_LOGW(TAG, "Unable to read stored slot: %s", esp_err_to_name(result));
                        return;
                    }
                    property_found = result == ESP_OK;
                }
            }

            if (property_found) {
                result = comm_pub_message(topic_buffer, property_buffer, out_size);
                if (result != ESP_OK) {
                    ESP_LOGE(TAG, "Cannot pub telemetry!");
                    return;
                }
            }
            else {
                do_ack = true;
                ack = false;
            }
        }

        if (do_ack) {
            if (mbedtls_base64_encode((unsigned char *)decode_encode_buffer, sizeof(decode_encode_buffer), 
                    &decoded_encoded_size, (unsigned char *)&ts, sizeof(uint32_t)) < 0) {
                ESP_LOGE(TAG, "Unable to byte64 encode command ack, too big!");
                return;
            }

            sprintf(topic_buffer, "/dev/%s/cmd/%s/%s", clab::plugins::comm_get_device_uid(), cmd_string.c_str(), ack ? "ack" : "nack");
            result = comm_pub_message(topic_buffer, decode_encode_buffer, decoded_encoded_size);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Cannot pub telemetry!");
                return;
            }
        }
    }

    static void on_telem_received(const char *topic, const char *payload, size_t payload_size) {
        uint8_t decoded_buffer[256];
        size_t  decoded_size;
        
        ESP_LOGI(TAG, "Message: %.*s", payload_size, payload);

        auto sender = extract_from_topic(topic, 2);
        ESP_LOGI(TAG, "Received telemetry from: %s", sender.c_str());
        
        if (mbedtls_base64_decode(decoded_buffer, sizeof(decoded_buffer), &decoded_size, 
                (const unsigned char *)payload, payload_size) != 0) {
            ESP_LOGE(TAG, "Malformed or too big message!");
            return;
        }

        esp_err_t result = clab::iot_services::ctrl_rules_eval(sender.c_str(), 
                decoded_buffer + sizeof(uint32_t), decoded_size - sizeof(uint32_t));
        if (result != ESP_OK) {
            ESP_LOGE(TAG, "Unable to evaluate rules using provided payload!");
            return;
        }

    }
}
