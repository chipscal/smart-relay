#pragma once

#include "esp_err.h"
#include <cstddef>
#include <cstdint>
#include <string_view>

namespace clab::plugins {
    /// @brief Validates and stores a custom output definition from a desired property.
    esp_err_t custom_command_save(std::string_view alias, std::string_view payload);

    /// @brief Remove a definition if it still matches the expected encoded value.
    /// @return ESP_ERR_INVALID_STATE if the stored definition differs.
    esp_err_t custom_command_delete(std::string_view alias, std::string_view expected);

    /// @brief Reads a validated definition or capability encoded in Base64.
    esp_err_t custom_command_read(std::string_view alias, uint8_t *buffer, size_t capacity, size_t &size);

    /// @brief Processes a complete non-retained invocation and submits the request to the output service.
    void custom_command_execute(std::string_view payload);

    /// @brief Dispatch a Reaction action locally or to the specified MQTT target.
    esp_err_t custom_command_dispatch(size_t reaction_slot, std::string_view target, std::string_view alias,
            int64_t observed_us);
}
