#pragma once

#include "esp_err.h"

namespace clab::plugins {
    /// @brief Start the independent bridge supervisor on the local broker device.
    esp_err_t mqtt_bridge_start();
}
