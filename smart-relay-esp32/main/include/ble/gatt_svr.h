#pragma once

#include "host/ble_hs.h"
#include "host/ble_uuid.h"
#include "services/gap/ble_svc_gap.h"
#include "services/gatt/ble_svc_gatt.h"

#define LOG_TAG_GATT_SVR "gatt_svr"
#define GATT_DEVICE_INFO_UUID 0x180A
#define GATT_MANUFACTURER_NAME_UUID 0x2A29
#define GATT_MODEL_NUMBER_UUID 0x2A24

#if __cplusplus
extern "C" {
#endif
  /// @brief Starts the services, Adjusts a host configuration object's settings to accommodate the specified service definition array, queues the svrs.
  int gatt_svr_init(void);
#if __cplusplus
}
#endif



