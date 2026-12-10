#pragma once

#include <stddef.h>
#include <stdint.h>
#include "esp_err.h"

#include "pinout.h"



namespace clab::iot_services { 

    /// @brief Start the station with the supplied credentials in RAM.
    /// @note Call from the task that owns Wi-Fi configuration. Use wifi_wait_for_ip to await DHCP.
    esp_err_t   wifi_init(const uint8_t *ssid, size_t ssid_size, const uint8_t *password, size_t password_size);

    /// @brief Stop the station. Call from the task that owns Wi-Fi configuration.
    esp_err_t   wifi_deinit();

    /// @brief Wait up to timeout_ms for a station IPv4 address. Zero reads the current state.
    bool        wifi_wait_for_ip(uint32_t timeout_ms);

    /// @brief Get wifi ip.
    /// @param[out] address where to store address.
    /// @return ESP_OK on success.
    esp_err_t   wifi_get_ip(uint32_t *address, uint32_t *netmask = NULL, uint32_t *gw = NULL);
}
