#pragma once

#include "esp_err.h"
#include "host/ble_hs.h"

#ifdef __cplusplus
extern "C" {
#endif

extern const ble_uuid128_t provisioning_service_uuid;

esp_err_t provisioning_init(void);
int provisioning_register_gatt(void);
/// @brief Report the MQTT characteristic and notify bonded clients of the provisioning service layout.
void provisioning_gatt_ready(void);
int provisioning_configure_address(void);
void provisioning_disconnected(void);
bool provisioning_has_settings(void);
bool provisioning_accepts_connection(void);
uint32_t provisioning_passkey(void);
esp_err_t provisioning_start_saved_wifi(void);
esp_err_t provisioning_wait_for_request(uint32_t timeout_ms);

#ifdef __cplusplus
}
#endif
