#pragma once

#include "esp_err.h"
#include "host/ble_hs.h"

struct broker_remote_profile_t {
    static constexpr size_t capacity = 12 + 253 + 3 * 2048 + 4;

    struct settings_t {
        uint16_t port;
        bool use_client_certificate;
        const char *host;
        const char *ca;
        const char *identity;
        const char *secret;
    } settings;
    uint8_t bytes[capacity];
};

/// @brief Read the saved local broker role and initialize BLE status before starting NimBLE.
/// @return The broker role for this boot. Defaults to client when no role is saved.
bool broker_setup_init();

/// @brief Report whether the relay has accepted a restart request.
bool broker_setup_restart_pending();

/// @brief Report whether a remote profile is saved and its in-memory change counter.
bool broker_setup_remote_enabled();
uint32_t broker_setup_remote_revision();

/// @brief Read the current profile into caller-owned storage. The settings point into that storage.
/// @return ESP_ERR_NOT_FOUND when the profile is disabled or absent.
esp_err_t broker_setup_load_remote_profile(broker_remote_profile_t &profile);

/// @brief Discard an unfinished upload when the BLE connection closes.
void broker_setup_disconnected();

/// @brief Handle authenticated broker configuration writes and return non-secret status.
int broker_setup_access(uint16_t conn, uint16_t attr, struct ble_gatt_access_ctxt *context, void *arg);
