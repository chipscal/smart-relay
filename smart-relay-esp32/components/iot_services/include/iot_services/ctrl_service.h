#pragma once

#include "iot_services/comm_api.h"
#include "iot_services/io_service.h"

#include "esp_err.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"

namespace clab::iot_services {
    // Paused entries use one non-Base64 storage prefix. Legacy records are enabled.
    inline constexpr char automation_paused_prefix = '!';

    struct automation_state_t {
        uint32_t occupied_rules;
        uint32_t occupied_programs;
        uint32_t paused_rules;
        uint32_t paused_programs;
    };
    
    /// @brief Initialize control service and loads last saved programs and controllers from flash.
    /// @return ESP_OK on success.
    /// @note this function is NOT thread safe and must me called only one time during deinitialization!
    esp_err_t        ctrl_init(bool init_from_storage = true);
    
    /// @brief Cleans up resources.
    /// @return ESP_OK on success.
    /// @note this function is NOT thread safe and must me called only one time during deinitialization!
    esp_err_t        ctrl_deinit();
    
    /// @brief Set port configuration.
    /// @param ports ports to copy
    /// @return ESP_OK on success
    /// @note this function is thread safe.
    esp_err_t        ctrl_set_ports(ports_conf_t<io_n_latch, io_n_relay> &port_conf);

    /// @brief Set latch port configuration.
    /// @param idx of the port
    /// @param port_conf configuration 
    /// @return ESP_OK on success.
    /// @note port_conf values are copied internally, it can be destroyed after.
    esp_err_t        ctrl_latch_set_port(size_t idx, port_conf_t &port_conf);

    /// @brief Set relay port configuration.
    /// @param idx of the port
    /// @param port_conf configuration 
    /// @return ESP_OK on success.
    /// @note port_conf values are copied internally, it can be destroyed after.
    esp_err_t        ctrl_relay_set_port(size_t idx, port_conf_t &port_conf);


    /// @brief Copies rule configuration to given idx slot
    /// @param idx of the rule
    /// @param rule from where to copy
    /// @return ESP_OK on success
    /// @note this function is thread safe.
    esp_err_t        ctrl_rule_set(size_t idx, clab::iot_services::combined_rule_t
            <CONFIG_IOT_CRULE_SIZE, CONFIG_IOT_DEVICEUID_MAX_SIZE> &rule, bool enabled = true);

    /// @brief Replace the active program in the given slot while holding the control lock.
    esp_err_t        ctrl_program_set(size_t idx, const dev_program_t &program, bool enabled = true);

    /// @brief Set the enabled state of an occupied slot. A resumed rule starts with fresh evaluations.
    void             ctrl_set_automation_enabled(bool is_rule, size_t slot, bool enabled);

    /// @brief Obtain occupied and paused slot masks under the control lock.
    automation_state_t ctrl_get_automation_state();

    /// @brief Merge automation requests with overrides at the given UTC time.
    des_status_t     ctrl_get_output_requests(uint32_t program_ts, des_status_t overrides);

    /// @brief Start the output task and wait for it to restore the initial board state.
    esp_err_t ctrl_start_outputs(des_status_t restored);

    /// @brief Notify the network task when the physical output masks change.
    void ctrl_set_output_listener(TaskHandle_t listener, uint32_t notification);

    /// @brief Queue a transient local output request with the output task.
    /// @return ESP_ERR_INVALID_STATE while the output already has a timed request.
    esp_err_t ctrl_start_timed_output(port_def_t output, uint32_t duration_ms);

    /// @brief Ask the output task to re-emit the current latch states and wait for the strobes.
    esp_err_t ctrl_refresh_latches();

    /// @brief Evaluates rules using provided payload
    /// @param sender of the device status
    /// @param payload device status payload
    /// @param payload_size size of the payload
    /// @return ESP_OK on success.
    /// @note this function is thread safe.
    /// @note If a rule uses multiple targets last received status from such targets is used.
    /// @note This function does not store device statuses internally - no need!
    esp_err_t ctrl_rules_eval(const char *sender, const uint8_t *payload, size_t payload_size);

    /// @brief Evaluate fixed requests and submit their aggregate to the output task.
    /// @param program_ts UTC Unix seconds, or zero to suspend timed programs
    /// @param desired initial output requests, including overrides
    void ctrl_loop(uint32_t program_ts, des_status_t desired);

    
    /// @brief Saves the control state and I/O report for a managed restart, excluding timed output requests.
    /// @return ESP_OK on success.
    /// @note Takes the control lock. Call once just before restarting.
    esp_err_t       ctrl_save_status();
}
