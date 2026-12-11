#pragma once
#include "esp_err.h"

namespace clab::plugins {

    /// @brief Starts up base iot board services.
    /// @param allow_storage_erase Whether to allow erasing NVS during recovery.
    /// @return ESP_OK if success.
    esp_err_t startup_plugin(bool allow_storage_erase);

}
