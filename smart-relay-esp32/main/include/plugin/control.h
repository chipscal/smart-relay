#pragma once
#include "esp_err.h"

namespace clab::plugins {

    /// @brief Starts control and registers subscriptions before MQTT startup.
    /// @note Notifies the calling network task when output telemetry is due.
    /// @return ESP_OK if success.
    esp_err_t control_plugin();

}
