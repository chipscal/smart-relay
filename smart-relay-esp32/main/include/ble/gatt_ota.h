#pragma once

#include <stdbool.h>

#ifdef __cplusplus
extern "C" {
#endif

/// @brief Registers the authenticated BLE OTA service during GATT initialization.
int gatt_ota_register(void);

/// @brief Reports whether an upload is active or awaiting reboot. Call on the NimBLE host.
bool gatt_ota_busy(void);

/// @brief Aborts an uncommitted upload when its connection is lost. Call on the NimBLE host.
void gatt_ota_abort(void);

#ifdef __cplusplus
}
#endif
