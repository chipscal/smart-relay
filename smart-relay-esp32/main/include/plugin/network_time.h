#pragma once

#include <stddef.h>
#include <stdint.h>

#include "esp_err.h"

namespace clab::plugins {
    constexpr size_t time_server_capacity = 254;

    /// @brief Enables DHCP time server discovery before Wi-Fi requests a lease.
    esp_err_t network_time_init();

    /// @brief Starts synchronization once Wi-Fi has an IPv4 address.
    esp_err_t network_time_start();

    /// @brief Returns true once SNTP has set the UTC clock during this boot.
    bool network_time_is_synchronized();

    /// @brief Reads the saved fallback or copies the default into a time_server_capacity-byte buffer.
    esp_err_t network_time_get_server(char (&server)[time_server_capacity]);

    /// @brief Checks an ASCII hostname or IPv4 address. An empty value selects the default.
    bool network_time_server_is_valid(const uint8_t *server, size_t size);

    /// @brief Persists a validated fallback or clears it for an empty value. Takes effect after reboot.
    esp_err_t network_time_save_server(const char *server);
}
