#include "iot_services/ctrl_service.h"

#include "iot_services/iot_services.h"
#include "iot_services/io_service.h"
#include "iot_services/rtc_service.h"
#include "iot_services/storage_service.h"

#include "esp_log.h"
#include "esp_timer.h"
#include "mbedtls/base64.h"
#include "nvs.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "freertos/semphr.h"

#include <algorithm>
#include <array>
#include <map>
#include <cmath>
#include <memory>
#include "string.h"

static const char *TAG = "iot_services::ctrl_service";


namespace clab::iot_services {

    ports_conf_t<io_n_latch, io_n_relay>                ports;
    std::array<bool, 32>                                latch_logic_status;
    std::array<bool, 32>                                relay_logic_status;

    std::array<dev_program_t, CONFIG_IOT_PROGRAM_MAX>                   programs;
    static std::array<bool, CONFIG_IOT_PROGRAM_MAX>                    paused_programs;
    static std::array<bool, CONFIG_IOT_CRULE_MAX>                      paused_rules;

    struct timed_output_t {
        uint32_t duration_ms;
        int64_t  deadline_us;
        int64_t  changed_us;
    };

    static std::array<timed_output_t, io_n_relay> timed_relays;
    static std::array<timed_output_t, io_n_latch> timed_latches;
    static des_status_t transient_outputs;
    static des_status_t fixed_outputs;
    static TaskHandle_t output_task_handle;
    static TaskHandle_t output_listener;
    static uint32_t output_notification;
    static SemaphoreHandle_t refresh_done;
    static uint32_t refresh_latches;
    static uint32_t latch_faults;
    static bool refresh_busy;
    static bool refresh_pending;
    static bool restore_relays;
    static bool outputs_frozen;
    static esp_err_t refresh_result;
    static constexpr uint32_t all_latches = static_cast<uint32_t>((uint64_t{1} << io_n_latch) - 1);

    struct latch_strobe_t {
        int64_t deadline_us;
        uint8_t index;
        bool    high;
        bool    active;
        uint8_t end_attempts;
    };

    // Board access remains serialized for the latch coils. Relay work can proceed during a strobe.
    static latch_strobe_t strobe;

    clab::iot_services::des_status_t                                    rules_action;
    std::array<clab::iot_services::combined_rule_t
            <CONFIG_IOT_CRULE_SIZE, CONFIG_IOT_DEVICEUID_MAX_SIZE>, CONFIG_IOT_CRULE_MAX>              
                                                                        control_rules;
    std::array<bool, CONFIG_IOT_CRULE_SIZE * CONFIG_IOT_CRULE_MAX>      control_inner_eval;
    std::array<float, CONFIG_IOT_CRULE_SIZE * CONFIG_IOT_CRULE_MAX>     control_inner_last_measure;


    SemaphoreHandle_t               ctrl_mutex = NULL;

    static void ctrl_refresh_rule_actions();

    static constexpr size_t restart_encoded_capacity(size_t size) {
        return 4 * ((size + 2) / 3) + 1;
    }

    template <typename T, size_t count>
    static void restore_restart_snapshot(const char *key, std::array<T, count> &snapshot, size_t legacy_size = 0) {
        constexpr size_t capacity = restart_encoded_capacity(sizeof(T) * count);
        const auto encoded = std::unique_ptr<uint8_t[]>(new (std::nothrow) uint8_t[capacity]);
        const auto decoded = std::unique_ptr<uint8_t[]>(new (std::nothrow) uint8_t[sizeof(T) * count]);
        if (!encoded || !decoded) {
            ESP_LOGE(TAG, "Cannot allocate restart snapshot buffers for %s", key);
            return;
        }

        size_t encoded_size = 0;
        auto result = storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, key,
                reinterpret_cast<char *>(encoded.get()), capacity, &encoded_size);
        if (result == ESP_ERR_NVS_NOT_FOUND)
            return;

        size_t decoded_size = 0;
        if (result == ESP_OK &&
                mbedtls_base64_decode(decoded.get(), sizeof(T) * count, &decoded_size, encoded.get(), encoded_size) == 0 &&
                (decoded_size == sizeof(T) * count || (legacy_size != 0 && decoded_size == legacy_size))) {
            // Legacy measurement snapshots can contain a partial final float.
            memcpy(snapshot.data(), decoded.get(), decoded_size - decoded_size % sizeof(T));
            ESP_LOGI(TAG, "Restored restart snapshot %s", key);
        } else {
            ESP_LOGW(TAG, "Cannot restore restart snapshot %s", key);
        }

        result = storage_db_remove(CONFIG_IOT_IO_STORAGE_NAMESPACE, key);
        if (result != ESP_OK && result != ESP_ERR_NVS_NOT_FOUND)
            ESP_LOGW(TAG, "Cannot remove restart snapshot %s: %s", key, esp_err_to_name(result));
    }

    template <typename T, size_t count>
    static esp_err_t save_restart_snapshot(const char *key, const std::array<T, count> &snapshot,
            uint8_t *encoded, size_t capacity) {
        size_t size = 0;
        if (mbedtls_base64_encode(encoded, capacity, &size, reinterpret_cast<const uint8_t *>(snapshot.data()),
                    sizeof(T) * count) != 0) {
            ESP_LOGE(TAG, "Cannot encode restart snapshot %s", key);
            return ESP_FAIL;
        }
        return storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE, key, reinterpret_cast<const char *>(encoded), size);
    }

    esp_err_t ctrl_init(bool init_from_storage) {
        constexpr unsigned int prop_needs[] = {
                sizeof(port_conf_t) * (io_n_latch + io_n_relay), 
                clab::iot_services::io_buffer_report_size,
                256
        };

        
        if (ctrl_mutex == NULL) {
            ctrl_mutex = xSemaphoreCreateMutex(); //In tests may have been already allocated
            if (!ctrl_mutex)
                return ESP_ERR_NO_MEM;
            ESP_LOGI(TAG, "Control service mutex created...");
        }
        timed_latches.fill({});
        timed_relays.fill({});
        transient_outputs = {};

        uint8_t buffer[256];
        size_t  out_size = 0;
        uint8_t prop_value_buffer[clab::iot_services::alligned_big_enough(clab::iot_services::array_max(prop_needs))];
        size_t  prop_size = 0;

        //try to restore last settings...
        //------------------------ ports:
        ports = clab::iot_services::ports_conf_t<io_n_latch, io_n_relay>();

        for (int k = 0; k < io_n_relay; k++) {
            char key_buf[8];
            snprintf(key_buf, 8, "rd%d", k);
           
            if (init_from_storage && clab::iot_services::storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, key_buf, (char *)buffer, sizeof(buffer), &out_size) == ESP_OK) {
                ESP_LOGI(TAG, "Founded setting \"%s\":%.*s - size: %u", key_buf, out_size, buffer, out_size);

                if (mbedtls_base64_decode(prop_value_buffer, sizeof(prop_value_buffer), &prop_size, buffer, out_size) == 0) {
                    
                    auto port_conf = clab::iot_services::port_conf_t();
                    if (port_conf.from_buffer(prop_value_buffer, prop_size) != ESP_OK) {
                        ESP_LOGE(TAG, "Deserialization error! Ignoring...");
                        continue;
                    }

                    ports.set_relay_port(k, port_conf);                 
                }
            }
            else {
                auto port_conf = clab::iot_services::port_conf_t();
                if (port_conf.to_buffer(prop_value_buffer, sizeof(prop_value_buffer)) != ESP_OK) {
                    ESP_LOGE(TAG, "Serialization error! Ignoring...");
                    continue;
                }

                size_t encoded_size;

                if (mbedtls_base64_encode((unsigned char *)buffer, sizeof(buffer), 
                        &encoded_size, (const unsigned char *)prop_value_buffer, port_conf.buffered_size()) < 0) {
                    ESP_LOGE(TAG, "Unable to byte64 encode overrides, too big!");
                    return ESP_FAIL;
                }

                ESP_LOGI(TAG, "Saving <%s>: %.*s, (%d bytes)", key_buf, encoded_size, (unsigned char *)buffer, encoded_size);
                esp_err_t result = clab::iot_services::storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE, 
                        key_buf, (char *)buffer, encoded_size); 
                if (result != ESP_OK) {
                    ESP_LOGE(TAG, "Unable to save property!");
                    return ESP_FAIL;
                }
            }
        }

        for (int k = 0; k < io_n_latch; k++) {
            char key_buf[8];
            snprintf(key_buf, 8, "ld%d", k);
           
            if (init_from_storage && clab::iot_services::storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, key_buf, (char *)buffer, sizeof(buffer), &out_size) == ESP_OK) {
                ESP_LOGI(TAG, "Founded setting \"%s\":%.*s - size: %u", key_buf, out_size, buffer, out_size);

                if (mbedtls_base64_decode(prop_value_buffer, sizeof(prop_value_buffer), &prop_size, buffer, out_size) == 0) {
                    
                    auto port_conf = clab::iot_services::port_conf_t();
                    if (port_conf.from_buffer(prop_value_buffer, prop_size) != ESP_OK) {
                        ESP_LOGE(TAG, "Deserialization error! Ignoring...");
                        continue;
                    }

                    ports.set_latch_port(k, port_conf);
                     
                }
            }
            else {
                auto port_conf = clab::iot_services::port_conf_t();
                if (port_conf.to_buffer(prop_value_buffer, sizeof(prop_value_buffer)) != ESP_OK) {
                    ESP_LOGE(TAG, "Serialization error! Ignoring...");
                    continue;
                }

                size_t encoded_size;

                if (mbedtls_base64_encode((unsigned char *)buffer, sizeof(buffer), 
                        &encoded_size, (const unsigned char *)prop_value_buffer, port_conf.buffered_size()) < 0) {
                    ESP_LOGE(TAG, "Unable to byte64 encode overrides, too big!");
                    return ESP_FAIL;
                }

                ESP_LOGI(TAG, "Saving <%s>: %.*s, (%d bytes)", key_buf, encoded_size, (unsigned char *)buffer, encoded_size);
                esp_err_t result = clab::iot_services::storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE, 
                        key_buf, (char *)buffer, encoded_size); 
                if (result != ESP_OK) {
                    ESP_LOGE(TAG, "Unable to save property!");
                    return ESP_FAIL;
                }
            }
        }

        // --------------------- programs:
        paused_programs.fill(false);
        uint8_t encoded_program[PROGRAM_BASE64_MAX_SIZE + 1];
        for (int k = 0; k < programs.size(); k++) {
            char key_buf[8];
            snprintf(key_buf, 8, "prog%d", k);

            programs[k] = clab::iot_services::dev_program_t();
           
            if (init_from_storage && storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, key_buf,
                    reinterpret_cast<char *>(encoded_program), sizeof(encoded_program), &out_size) == ESP_OK) {
                const size_t prefix_size = out_size > 0 && encoded_program[0] == automation_paused_prefix;
                const std::string_view record(reinterpret_cast<const char *>(encoded_program + prefix_size), out_size - prefix_size);
                if (programs[k].decode_record(record, io_n_latch, io_n_relay) != ESP_OK)
                    ESP_LOGW(TAG, "Ignoring invalid stored program %d", k);
                else
                    paused_programs[k] = prefix_size != 0;
            }
        }

        // --------------------- control_rules:
        paused_rules.fill(false);
        uint8_t encoded_rule[RULE_BASE64_MAX_SIZE + 1];
        for (int k = 0; k < control_rules.size(); k++) {
            char key_buf[8];
            snprintf(key_buf, 8, "rule%d", k);

            control_rules[k] = clab::iot_services::combined_rule_t<CONFIG_IOT_CRULE_SIZE, CONFIG_IOT_DEVICEUID_MAX_SIZE>();
           
            if (init_from_storage && clab::iot_services::storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, key_buf,
                    reinterpret_cast<char *>(encoded_rule), sizeof(encoded_rule), &out_size) == ESP_OK) {
                ESP_LOGI(TAG, "Loading stored rule %d (%u bytes)", k, static_cast<unsigned int>(out_size));

                const size_t prefix_size = out_size > 0 && encoded_rule[0] == automation_paused_prefix;
                if (mbedtls_base64_decode(prop_value_buffer, RULE_TEXT_MAX_SIZE, &prop_size,
                            encoded_rule + prefix_size, out_size - prefix_size) == 0) {
                    if (control_rules[k].parse_from(std::string_view(
                            reinterpret_cast<const char *>(prop_value_buffer), prop_size)) != ESP_OK) {
                        ESP_LOGE(TAG, "Deserialization error! Ignoring...");
                        memset(&(control_rules[k]), 0, sizeof(clab::iot_services::combined_rule_t<CONFIG_IOT_CRULE_SIZE, CONFIG_IOT_DEVICEUID_MAX_SIZE>));
                    } else
                        paused_rules[k] = prefix_size != 0;
                }
            }
        }

        control_inner_eval.fill(false);
        control_inner_last_measure.fill(NAN);
        latch_logic_status.fill(false);
        relay_logic_status.fill(false);
        if (init_from_storage) {
            restore_restart_snapshot("last_r_eval", control_inner_eval);
            restore_restart_snapshot("last_r_measure", control_inner_last_measure, control_inner_last_measure.size());
            restore_restart_snapshot("last_l_status", latch_logic_status);
            restore_restart_snapshot("last_r_status", relay_logic_status);
        }

        // Derive requests from the current slots. An old aggregate can include a removed rule.
        ctrl_refresh_rule_actions();
        ESP_LOGI(TAG, "Port configuration... Ok...");

        return ESP_OK;
    }

    esp_err_t ctrl_deinit() {
        //ports
        memset(&ports, 0, ports.size());
        
        ESP_LOGI(TAG, "Control service down...");
        return ESP_OK;
    }

    void ctrl_copy_ports(ports_conf_t<io_n_latch, io_n_relay> &from, ports_conf_t<io_n_latch, io_n_relay> &to) {
        for (int k = 0; k < io_n_latch; k++) {
            to.latch_conf[k].init_d = from.latch_conf[k].init_d;
            to.latch_conf[k].stop_d = from.latch_conf[k].stop_d;
        }

        for (int k = 0; k < io_n_relay; k++) {
            to.relay_conf[k].init_d = from.relay_conf[k].init_d;
            to.relay_conf[k].stop_d = from.relay_conf[k].stop_d;
        }
    }

    esp_err_t ctrl_set_ports(ports_conf_t<io_n_latch, io_n_relay> &port_conf) {
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        ctrl_copy_ports(port_conf, ports);
        xSemaphoreGive(ctrl_mutex);
        if (output_task_handle)
            xTaskNotifyGive(output_task_handle);

        return ESP_OK;
    }

    esp_err_t ctrl_latch_set_port(size_t idx, port_conf_t &port_conf) {
        
        esp_err_t result;
        
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        result = ports.set_latch_port(idx, port_conf);
        xSemaphoreGive(ctrl_mutex);
        if (result == ESP_OK && output_task_handle)
            xTaskNotifyGive(output_task_handle);

        return result;
    }

    
    esp_err_t ctrl_relay_set_port(size_t idx, port_conf_t &port_conf) {
        
        esp_err_t result;
        
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        result = ports.set_relay_port(idx, port_conf);
        xSemaphoreGive(ctrl_mutex);
        if (result == ESP_OK && output_task_handle)
            xTaskNotifyGive(output_task_handle);

        return result;
    }

    // Called with ctrl_mutex held. Any active rule can request its output.
    static void ctrl_refresh_rule_actions() {
        rules_action = {};
        for (size_t rule_idx = 0; rule_idx < control_rules.size(); rule_idx++) {
            if (paused_rules[rule_idx])
                continue;

            const auto &action = control_rules[rule_idx].action;
            bool active = true;
            for (size_t inner_idx = 0; inner_idx < CONFIG_IOT_CRULE_SIZE; inner_idx++)
                active &= control_inner_eval[rule_idx * CONFIG_IOT_CRULE_SIZE + inner_idx];

            if (!active)
                continue;

            if (action.type == port_type_t::RELAY)
                rules_action.relay_status(action.index, true);
            else if (action.type == port_type_t::LATCH)
                rules_action.latch_status(action.index, true);
        }
    }

    static void reset_rule_evaluation(size_t slot) {
        const auto first_condition = slot * CONFIG_IOT_CRULE_SIZE;
        for (size_t k = 0; k < CONFIG_IOT_CRULE_SIZE; k++) {
            control_inner_eval[first_condition + k] = false;
            control_inner_last_measure[first_condition + k] = NAN;
        }
    }

    esp_err_t ctrl_rule_set(size_t idx, clab::iot_services::combined_rule_t<CONFIG_IOT_CRULE_SIZE, CONFIG_IOT_DEVICEUID_MAX_SIZE> &rule,
            bool enabled) {
        if (idx >= control_rules.size()) {
            ESP_LOGW(TAG, "Rule[%u] outside of bounds", static_cast<unsigned int>(idx));
            return ESP_ERR_INVALID_ARG;
        }
        
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);

        control_rules[idx] = rule;
        paused_rules[idx] = !enabled;
        reset_rule_evaluation(idx);
        ctrl_refresh_rule_actions();

        xSemaphoreGive(ctrl_mutex);

        return ESP_OK;
    }


    esp_err_t ctrl_program_set(size_t idx, const dev_program_t &program, bool enabled) {
        if (idx >= programs.size())
            return ESP_ERR_INVALID_ARG;

        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        programs[idx] = program;
        paused_programs[idx] = !enabled;
        xSemaphoreGive(ctrl_mutex);
        return ESP_OK;
    }

    void ctrl_set_automation_enabled(bool is_rule, size_t slot, bool enabled) {
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        if (is_rule && slot < paused_rules.size() && paused_rules[slot] == enabled) {
            paused_rules[slot] = !enabled;
            reset_rule_evaluation(slot);
            ctrl_refresh_rule_actions();
        } else if (!is_rule && slot < paused_programs.size()) {
            paused_programs[slot] = !enabled;
        }
        xSemaphoreGive(ctrl_mutex);
    }

    automation_state_t ctrl_get_automation_state() {
        automation_state_t state = {};
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        for (size_t k = 0; k < control_rules.size(); k++) {
            if (control_rules[k].action.type != port_type_t::EMPTY) {
                state.occupied_rules |= uint32_t{1} << k;
                if (paused_rules[k])
                    state.paused_rules |= uint32_t{1} << k;
            }
        }
        for (size_t k = 0; k < programs.size(); k++) {
            if (!programs[k].is_empty()) {
                state.occupied_programs |= uint32_t{1} << k;
                if (paused_programs[k])
                    state.paused_programs |= uint32_t{1} << k;
            }
        }
        xSemaphoreGive(ctrl_mutex);
        return state;
    }

    esp_err_t ctrl_rules_eval(const char *sender, const uint8_t *payload, size_t payload_size) {

        clab::iot_services::dev_status_t received_status(payload, payload_size);
        if (!received_status.is_valid()) {
            ESP_LOGE(TAG, "Received device status is not valid!");
            return ESP_ERR_INVALID_ARG;
        }

        esp_err_t to_ret = ESP_OK;
        
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        for (size_t rule_idx = 0; rule_idx < control_rules.size(); rule_idx++) {
            if (paused_rules[rule_idx] || control_rules[rule_idx].action.type == port_type_t::EMPTY)
                continue;

            ESP_LOGI(TAG, "Rule[%d]  starting comparison...", rule_idx);
            
            for (size_t inner_idx = 0; inner_idx < control_rules[rule_idx].n_rules(); inner_idx++) {
                
                auto& inner = control_rules[rule_idx].rules[inner_idx];

                if (inner.op == clab::iot_services::unary_op_t::NOPE) {
                    ESP_LOGI(TAG, "Rule[%d, %d] is empty! ...so is good!", rule_idx, inner_idx);
                    control_inner_eval[rule_idx * control_rules[rule_idx].n_rules() + inner_idx] = true;
                    control_inner_last_measure[rule_idx * control_rules[rule_idx].n_rules() + inner_idx] = NAN;
                    continue;
                }

                ESP_LOGI(TAG, "Rule[%d, %d] target: %s - sender: %s", rule_idx, inner_idx, inner.target, sender);
                
                if (strcmp(inner.target, sender) == 0) {
                    float measure = NAN;
                    ESP_LOGI(TAG, "Rule[%d, %d] target match: %s", rule_idx, inner_idx, inner.target);

                    
                    if (inner.port.type == clab::iot_services::port_type_t::RELAY) {
                        measure = received_status.relay_status(inner.port.index) ? 1 : 0;
                    }
                    else if (inner.port.type == clab::iot_services::port_type_t::LATCH) {
                        measure = received_status.latch_status(inner.port.index) ? 1 : 0;
                    }
                    else if (inner.port.type == clab::iot_services::port_type_t::DIGITAL) {
                        measure = received_status.digital_status(inner.port.index) ? 1 : 0;
                    }
                    else if (inner.port.type == clab::iot_services::port_type_t::PULSE) {
                        if (inner.port.index > received_status.n_pulse()) {
                            ESP_LOGE(TAG, "Rule<%d> is malformed! Requested P[%d, %s] (max: P[%d])", rule_idx, inner.port.index, inner.target, received_status.n_pulse());
                            to_ret = ESP_ERR_INVALID_STATE;
                        }
                        else {
                            measure = received_status.pulse_value(inner.port.index);
                        }
                    }
                    else if (inner.port.type == clab::iot_services::port_type_t::CURRENT) {
                        if (inner.port.index > received_status.n_curr()) {
                            ESP_LOGE(TAG, "Rule<%d> is malformed! Requested C[%d, %s] (max: C[%d])", rule_idx, inner.port.index, inner.target, received_status.n_curr());
                            to_ret = ESP_ERR_INVALID_STATE;
                        }
                        else {
                            measure = received_status.current_value(inner.port.index);
                        }
                    }
                    else if (inner.port.type == clab::iot_services::port_type_t::VOLTAGE) {
                        if (inner.port.index > received_status.n_volt()) {
                            ESP_LOGE(TAG, "Rule<%d> is malformed! Requested V[%d, %s] (max: V[%d])", rule_idx, inner.port.index, inner.target, received_status.n_volt());
                            to_ret = ESP_ERR_INVALID_STATE;
                        }
                        else {
                            measure = received_status.voltage_value(inner.port.index);
                        }
                    }
                    else if (inner.port.type == clab::iot_services::port_type_t::TEMPERATURE) {
                        if (inner.port.index > received_status.n_temperature()) {
                            ESP_LOGE(TAG, "Rule<%d> is malformed! Requested T[%d, %s] (max: T[%d])", rule_idx, inner.port.index, inner.target, received_status.n_temperature());
                            to_ret = ESP_ERR_INVALID_STATE;
                        }
                        else {
                            measure = received_status.temperature_value(inner.port.index);
                        }
                    }

                    ESP_LOGI(TAG, "Rule[%d, %d] measure: %f", rule_idx, inner_idx, measure);

                    if (!std::isnan(measure)) {

                        if (inner.op == clab::iot_services::unary_op_t::EQ) {
                            control_inner_eval[rule_idx * control_rules[rule_idx].n_rules() + inner_idx]  = (measure == inner.value);
                        }
                        else if (inner.op == clab::iot_services::unary_op_t::NEQ) {
                            control_inner_eval[rule_idx * control_rules[rule_idx].n_rules() + inner_idx]  = (measure != inner.value);
                        }
                        else if (inner.op == clab::iot_services::unary_op_t::GT) {
                            control_inner_eval[rule_idx * control_rules[rule_idx].n_rules() + inner_idx]  = (measure > inner.value);
                        }
                        else if (inner.op == clab::iot_services::unary_op_t::GTE) {
                            control_inner_eval[rule_idx * control_rules[rule_idx].n_rules() + inner_idx]  = (measure >= inner.value);
                        }
                        else if (inner.op == clab::iot_services::unary_op_t::LT) {
                            control_inner_eval[rule_idx * control_rules[rule_idx].n_rules() + inner_idx]  = (measure < inner.value);
                        }
                        else if (inner.op == clab::iot_services::unary_op_t::LTE) {
                            control_inner_eval[rule_idx * control_rules[rule_idx].n_rules() + inner_idx]  = (measure <= inner.value);
                        }
                        else if (inner.op == clab::iot_services::unary_op_t::CHANGE) {
                            auto last_measure = control_inner_last_measure[rule_idx * control_rules[rule_idx].n_rules() + inner_idx];
                            if (!std::isnan(last_measure)) {
                                control_inner_eval[rule_idx * control_rules[rule_idx].n_rules() + inner_idx]  = (std::abs(measure - last_measure) >= inner.value);
                            }
                        }
                    }

                    ESP_LOGI(TAG, "Rule[%d, %d] evaluated: %d", rule_idx, inner_idx, control_inner_eval[rule_idx * control_rules[rule_idx].n_rules() + inner_idx] ? 1 : 0);

                    control_inner_last_measure[rule_idx * control_rules[rule_idx].n_rules() + inner_idx] = measure;

                }
            }

        }
        ctrl_refresh_rule_actions();
        xSemaphoreGive(ctrl_mutex);

        return to_ret;
    }

    // Called with ctrl_mutex held.
    static void merge_automation_requests(uint32_t program_ts, des_status_t &desired) {
        desired.latch_mask  |= rules_action.latch_mask;
        desired.relay_mask  |= rules_action.relay_mask;

        for (size_t k = 0; k < programs.size(); k++) {
            const auto &program = programs[k];
            if (!paused_programs[k] && program_ts != 0 && program.is_active_at(program_ts)) {
                ESP_LOGI(TAG, "Prog[%u] active!", static_cast<unsigned int>(k));
                desired.latch_mask |= program.latch_mask;
                desired.relay_mask |= program.relay_mask;
            }
        }
    }

    des_status_t ctrl_get_output_requests(uint32_t program_ts, des_status_t overrides) {
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        merge_automation_requests(program_ts, overrides);
        for (size_t k = 0; k < timed_relays.size(); ++k)
            if (timed_relays[k].duration_ms != 0)
                overrides.relay_status(k, true);
        for (size_t k = 0; k < timed_latches.size(); ++k)
            if (timed_latches[k].duration_ms != 0)
                overrides.latch_status(k, true);
        xSemaphoreGive(ctrl_mutex);
        return overrides;
    }

    esp_err_t ctrl_start_timed_output(port_def_t output, uint32_t duration_ms) {
        timed_output_t *request = nullptr;
        if (output.type == RELAY && output.index < timed_relays.size())
            request = &timed_relays[output.index];
        else if (output.type == LATCH && output.index < timed_latches.size())
            request = &timed_latches[output.index];

        if (!request || duration_ms == 0)
            return ESP_ERR_INVALID_ARG;
        if (!output_task_handle)
            return ESP_ERR_INVALID_STATE;

        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        const bool latch_unavailable = output.type == LATCH &&
                (refresh_busy || (latch_faults & (uint32_t{1} << output.index)) != 0);
        const bool busy = outputs_frozen || request->duration_ms != 0 || latch_unavailable;
        if (!busy) {
            request->duration_ms = duration_ms;
            request->deadline_us = 0;
        }
        xSemaphoreGive(ctrl_mutex);
        if (!busy)
            xTaskNotifyGive(output_task_handle);
        return busy ? ESP_ERR_INVALID_STATE : ESP_OK;
    }

    static void start_hold(timed_output_t &request, int64_t now) {
        if (request.duration_ms != 0 && request.deadline_us == 0)
            request.deadline_us = now + static_cast<int64_t>(request.duration_ms) * 1000;
    }

    static bool update_request(timed_output_t &request, bool fixed, bool high, bool strobing,
            bool &previous, int64_t now, int64_t &next) {
        if (high && !strobing)
            start_hold(request, now);
        if (request.deadline_us != 0 && now >= request.deadline_us) {
            request.duration_ms = 0;
            request.deadline_us = 0;
        }
        if (request.deadline_us != 0)
            next = std::min(next, request.deadline_us);

        const bool desired = fixed || request.duration_ms != 0;
        if (desired != previous) {
            previous = desired;
            request.changed_us = now;
        }
        return desired;
    }

    static bool transition_due(const timed_output_t &request, const port_conf_t &port,
            bool desired, int64_t now, int64_t &next) {
        const auto delay = desired ? port.init_d : port.stop_d;
        const auto deadline = request.changed_us + static_cast<int64_t>(delay) * 1000000;
        if (deadline <= now)
            return true;
        next = std::min(next, deadline);
        return false;
    }

    static void update_transient(uint32_t &transient, uint32_t bit, bool timed, bool high, bool fixed) {
        if (fixed || (!high && !timed))
            transient &= ~bit;
        else if (timed)
            transient |= bit;
    }

    static void drive_relays(des_status_t &physical, int64_t now, int64_t &next) {
        for (size_t k = 0; k < timed_relays.size(); ++k) {
            const auto bit = uint32_t{1} << k;
            const bool fixed = fixed_outputs.relay_status(k);
            const bool high = physical.relay_status(k);
            auto &request = timed_relays[k];
            const bool desired = update_request(request, fixed, high, false, relay_logic_status[k], now, next);
            update_transient(transient_outputs.relay_mask, bit, request.duration_ms != 0, high, fixed);
            if (!restore_relays && (high == desired || !transition_due(request, ports.relay_conf[k], desired, now, next)))
                continue;

            const auto result = io_relay_cmd(k, desired);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Cannot set relay %u: %s", static_cast<unsigned>(k), esp_err_to_name(result));
                if (restore_relays)
                    refresh_result = result;
                next = std::min(next, now + 100000);
                continue;
            }

            physical.relay_status(k, desired);
            if (desired) {
                start_hold(request, esp_timer_get_time());
                if (request.deadline_us != 0)
                    next = std::min(next, request.deadline_us);
            }
        }
        restore_relays = false;
    }

    static void finish_strobe(int64_t now, int64_t &next) {
        if (!strobe.active)
            return;

        if (now >= strobe.deadline_us) {
            const auto result = io_latch_strobe_end(strobe.index, strobe.high);
            if (result == ESP_OK) {
                strobe.active = false;
                if (strobe.high)
                    start_hold(timed_latches[strobe.index], esp_timer_get_time());
                return;
            }
            ESP_LOGE(TAG, "Cannot end latch strobe: %s", esp_err_to_name(result));
            if (++strobe.end_attempts == 3) {
                latch_faults |= uint32_t{1} << strobe.index;
                strobe.active = false;
                timed_latches[strobe.index].duration_ms = 0;
                timed_latches[strobe.index].deadline_us = 0;
                if (refresh_pending)
                    refresh_result = result;
                return;
            }
            strobe.deadline_us = now + 100000;
        }
        next = std::min(next, strobe.deadline_us);
    }

    static void drive_latches(des_status_t &physical, int64_t now, int64_t &next) {
        for (size_t k = 0; k < timed_latches.size(); ++k) {
            const auto bit = uint32_t{1} << k;
            if ((latch_faults & bit) != 0)
                continue;
            const bool fixed = fixed_outputs.latch_status(k);
            const bool high = physical.latch_status(k);
            auto &request = timed_latches[k];
            const bool desired = update_request(request, fixed, high, strobe.active && strobe.index == k,
                    latch_logic_status[k], now, next);
            update_transient(transient_outputs.latch_mask, bit, request.duration_ms != 0, high, fixed);
            if (strobe.active)
                continue;

            const bool refreshing = (refresh_latches & bit) != 0;
            if (!refreshing && (high == desired || !transition_due(request, ports.latch_conf[k], desired, now, next)))
                continue;

            const bool target = refreshing ? high : desired;
            const auto result = io_latch_strobe_begin(k, target);
            refresh_latches &= ~bit;
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Cannot begin latch strobe: %s", esp_err_to_name(result));
                if (refreshing)
                    refresh_result = result;
                else
                    next = std::min(next, now + 100000);
                continue;
            }

            strobe = {esp_timer_get_time() + static_cast<int64_t>(IOT_BOARD_STROBE_DURATION) * 1000,
                    static_cast<uint8_t>(k), target, true, 0};
            next = std::min(next, strobe.deadline_us);
        }
    }

    static void output_task(void *) {
        des_status_t previous;
        io_get_output_masks(previous.latch_mask, previous.relay_mask);
        while (true) {
            xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
            auto next = int64_t{INT64_MAX};
            finish_strobe(esp_timer_get_time(), next);

            des_status_t physical;
            io_get_output_masks(physical.latch_mask, physical.relay_mask);
            if (!outputs_frozen) {
                const auto now = esp_timer_get_time();
                drive_relays(physical, now, next);
                drive_latches(physical, now, next);
            }

            if (refresh_pending && refresh_latches == 0 && !strobe.active) {
                refresh_pending = false;
                xSemaphoreGive(refresh_done);
            }
            if (output_listener && (physical.relay_mask != previous.relay_mask || physical.latch_mask != previous.latch_mask))
                xTaskNotify(output_listener, output_notification, eSetBits);
            previous = physical;
            xSemaphoreGive(ctrl_mutex);

            TickType_t wait = portMAX_DELAY;
            if (next != INT64_MAX) {
                const auto remaining = std::max<int64_t>(0, next - esp_timer_get_time());
                wait = static_cast<TickType_t>(std::max<int64_t>(1, (remaining * configTICK_RATE_HZ + 999999) / 1000000));
            }
            ulTaskNotifyTake(pdTRUE, wait);
        }
    }

    static esp_err_t wait_for_refresh() {
        xSemaphoreTake(refresh_done, portMAX_DELAY);
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        refresh_busy = false;
        const auto result = refresh_result;
        xSemaphoreGive(ctrl_mutex);
        return result;
    }

    esp_err_t ctrl_start_outputs(des_status_t restored) {
        if (!ctrl_mutex || output_task_handle)
            return ESP_ERR_INVALID_STATE;
        refresh_done = xSemaphoreCreateBinary();
        if (!refresh_done)
            return ESP_ERR_NO_MEM;

        fixed_outputs = restored;
        refresh_latches = all_latches;
        restore_relays = refresh_busy = refresh_pending = true;
        if (xTaskCreate(output_task, "ctrl_outputs", 4096, nullptr, tskIDLE_PRIORITY + 2, &output_task_handle) != pdPASS) {
            vSemaphoreDelete(refresh_done);
            return ESP_ERR_NO_MEM;
        }
        return wait_for_refresh();
    }

    void ctrl_set_output_listener(TaskHandle_t listener, uint32_t notification) {
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        output_listener = listener;
        output_notification = notification;
        xSemaphoreGive(ctrl_mutex);
    }

    esp_err_t ctrl_refresh_latches() {
        if (!output_task_handle)
            return ESP_ERR_INVALID_STATE;
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        const bool busy = refresh_busy || outputs_frozen || strobe.active ||
                std::any_of(timed_latches.begin(), timed_latches.end(),
                        [](const auto &request) { return request.duration_ms != 0; });
        if (!busy) {
            refresh_latches = all_latches & ~latch_faults;
            refresh_result = latch_faults == 0 ? ESP_OK : ESP_FAIL;
            refresh_pending = refresh_busy = true;
        }
        xSemaphoreGive(ctrl_mutex);
        if (busy)
            return ESP_ERR_INVALID_STATE;

        xTaskNotifyGive(output_task_handle);
        return wait_for_refresh();
    }

    void ctrl_loop(uint32_t program_ts, des_status_t desired) {
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        merge_automation_requests(program_ts, desired);
        const bool changed = desired.latch_mask != fixed_outputs.latch_mask || desired.relay_mask != fixed_outputs.relay_mask;
        fixed_outputs = desired;
        xSemaphoreGive(ctrl_mutex);
        if (changed && output_task_handle)
            xTaskNotifyGive(output_task_handle);
    }

    esp_err_t ctrl_save_status() {
        if (ctrl_mutex == nullptr)
            return ESP_ERR_INVALID_STATE;

        constexpr auto capacity = restart_encoded_capacity(std::max({
                sizeof(control_inner_eval), sizeof(control_inner_last_measure),
                sizeof(latch_logic_status), sizeof(relay_logic_status)}));
        const auto encoded = std::unique_ptr<uint8_t[]>(new (std::nothrow) uint8_t[capacity]);
        if (!encoded)
            return ESP_ERR_NO_MEM;

        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        outputs_frozen = true;
        const auto limit = esp_timer_get_time() + (static_cast<int64_t>(IOT_BOARD_STROBE_DURATION) + 500) * 1000;
        while (strobe.active && esp_timer_get_time() < limit) {
            xSemaphoreGive(ctrl_mutex);
            vTaskDelay(1);
            xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        }
        xSemaphoreGive(ctrl_mutex);

        uint8_t report[io_buffer_report_size];
        auto result = io_buffer_report(report, sizeof(report), true);

        // Freeze rule evaluation and output control for a coherent managed-restart snapshot.
        xSemaphoreTake(ctrl_mutex, portMAX_DELAY);
        des_status_t transient {
            transient_outputs.latch_mask & ~fixed_outputs.latch_mask,
            transient_outputs.relay_mask & ~fixed_outputs.relay_mask,
        };
        if (result == ESP_OK) {
            des_status_t physical;
            io_get_output_masks(physical.latch_mask, physical.relay_mask);
            physical.latch_mask &= ~transient.latch_mask;
            physical.relay_mask &= ~transient.relay_mask;
            // Output masks are little-endian at offsets 8 (latches) and 12 (relays).
            for (size_t k = 0; k < sizeof(uint32_t); ++k) {
                report[8 + k]  = static_cast<uint8_t>(physical.latch_mask >> (8 * k));
                report[12 + k] = static_cast<uint8_t>(physical.relay_mask >> (8 * k));
            }
            result = storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE, "last_report",
                    reinterpret_cast<const char *>(report), sizeof(report));
        }
        if (result != ESP_OK)
            ESP_LOGE(TAG, "Unable to save restart I/O report: %s", esp_err_to_name(result));

        auto saved_latch_logic = latch_logic_status;
        auto saved_relay_logic = relay_logic_status;
        for (size_t k = 0; k < io_n_latch; ++k)
            if (transient.latch_status(k))
                saved_latch_logic[k] = false;
        for (size_t k = 0; k < io_n_relay; ++k)
            if (transient.relay_status(k))
                saved_relay_logic[k] = false;

        result = save_restart_snapshot("last_r_eval", control_inner_eval, encoded.get(), capacity);
        if (result == ESP_OK)
            result = save_restart_snapshot("last_r_measure", control_inner_last_measure, encoded.get(), capacity);
        if (result == ESP_OK)
            result = save_restart_snapshot("last_l_status", saved_latch_logic, encoded.get(), capacity);
        if (result == ESP_OK)
            result = save_restart_snapshot("last_r_status", saved_relay_logic, encoded.get(), capacity);
        xSemaphoreGive(ctrl_mutex);
        return result;
    }

}
