#pragma once

#include "iot_services/comm_api.h"
#include "iot_services/io_service.h"

#include "esp_err.h"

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

    /// @brief Evaluates rules using provided payload
    /// @param sender of the device status
    /// @param payload device status payload
    /// @param payload_size size of the payload
    /// @return ESP_OK on success.
    /// @note this function is thread safe.
    /// @note If a rule uses multiple targets last received status from such targets is used.
    /// @note This function does not store device statuses internally - no need!
    esp_err_t ctrl_rules_eval(const char *sender, const uint8_t *payload, size_t payload_size);

    /// @brief Executes control loop logic.
    /// @param program_ts UTC Unix seconds, or zero to suspend timed programs
    /// @param uptime Monotonic uptime in seconds for output delays
    /// @param status device status report
    /// @param overrides used to force outputs
    /// @param out_logic if not NULL the output actual status is reported here (usefull for test)
    /// @param output_enabled if true enebles hardware output control
    /// @return ESP_OK on success.
    /// @note this function is MILDLY thread safe, i.e. programs or control parameters can be modified or used from control logic
    /// one task at time, but ONLY one task should call periodically this function as the usage of an internal status is involved.
    esp_err_t        ctrl_loop(uint32_t program_ts, uint32_t uptime, dev_status_t &status, des_status_t &overrides,
            des_status_t *out_logic = NULL, bool output_enabled = true);

    
    /// @brief Saves the condition evaluations, measurements, and output logic for a managed restart.
    /// @return ESP_OK on success.
    /// @note Takes the control lock. Call once just before restarting.
    esp_err_t       ctrl_save_status();
}
