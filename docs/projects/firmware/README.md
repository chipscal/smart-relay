# ESP32 firmware

The firmware is an ESP-IDF project rooted at [`smart-relay-esp32/`](../../../smart-relay-esp32/). Its reference hardware is Smart Relay WiFi R1 rev. 0.1 with an ESP32-S3. The [dependency lockfile](../../../smart-relay-esp32/dependencies.lock) records ESP-IDF 5.5.4, the `esp32s3` target, and embedded Mosquitto `2.0.20~2`. See the [development guide](../../development.md#firmware) for setup.

## Board profiles

The default [`Kconfig` board choice](../../../smart-relay-esp32/components/iot_services/Kconfig) is **Smart Relay WiFi R1**. The [rev. 0.1 pinout header](../../../smart-relay-esp32/components/iot_services/include/iot_services/pinouts/rev_0_1/smart_relay_wifi_r1_rev_0_1.h) defines one relay output, three digital inputs, one voltage input, one pulse input, one temperature input, and one LED. It declares zero latch outputs and zero current inputs. The **Dev** option points to a [development pinout template](../../../smart-relay-esp32/components/iot_services/include/iot_services/pinouts/dev_board.h) that expects board-specific definitions.

Use the [board selector](../../../smart-relay-esp32/components/iot_services/include/iot_services/pinouts/esp32_board.h) and the selected pinout header to verify the mapping for a build. The hardware revision published by telemetry comes from `CONFIG_IOT_BOARD_HREV`.

## Startup and control

1. [`app_main`](../../../smart-relay-esp32/main/src/main.cpp) checks OTA image state. The diagnostic hook currently returns success without exercising the hardware.
2. [`startup_plugin`](../../../smart-relay-esp32/main/src/startup.cpp) initializes the I²C bus, ADC, NVS, RTC, and I/O services. [`comm_plugin`](../../../smart-relay-esp32/main/src/comm.cpp) builds the device UID from the `R1` prefix and the station MAC address. The firmware starts BLE before Wi-Fi and uses the stored profile if one exists.
3. The DIP switch selects the device's role. If the logical digital input specified by `CONFIG_MAIN_MQTT_BROKER_DIN_CONF_CHANNEL` reads high, `app_main` starts embedded Mosquitto and the UDP discovery server. The device uses its local broker. Otherwise, `app_main` broadcasts for the main device and retries discovery on errors. After a valid reply, it starts the MQTT client with the advertised IPv4 address and TCP port.
4. [`control_plugin`](../../../smart-relay-esp32/main/src/control.cpp) loads stored settings, subscribes to MQTT commands and device telemetry, and starts the control task. [`ctrl_service.cpp`](../../../smart-relay-esp32/components/iot_services/src/ctrl_service.cpp) applies rules, programs, overrides, and port timing.
5. The network task runs the periodic telemetry loop. The RTC refresh hook exists, but network time synchronization is still a stub. BLE remains available for setup while Wi-Fi connects, during broker discovery and while the board is online.

## Wi-Fi provisioning

A board without a saved profile leaves Wi-Fi and MQTT off. The provisioning service accepts credentials on an authenticated LE Secure Connections link. It tests the candidate in RAM and commits one NVS profile after it obtains IPv4. A failure restores the last saved Wi-Fi settings or stops the station. A successful update restarts the board so it starts its broker role or discovers its broker on the new network.

The first successful profile includes a new Bluetooth PIN and a new BLE identity address. The advertised UID stays the same. The firmware removes the bonds made before the first profile is saved. Subsequent clients can pair using the new PIN. BLE OTA writes also require authenticated encryption.

| GATT attribute | Version 1 format |
| --- | --- |
| Service | `fc5820b0-0d4a-4873-9022-1de995f67110` |
| Command | `fc5820b0-0d4a-4873-9022-1de995f67111`. An authenticated read returns version byte `1`. Each write has a one-byte offset followed by 1–19 bytes of the frame. Offset zero starts a new frame. |
| Status | `fc5820b0-0d4a-4873-9022-1de995f67112`. Three bytes carry version, configured flag and result. Result values are `0` ready, `1` applying, `2` saved, `3` Wi-Fi failed and `4` storage failed. |

The command frame contains the version byte, SSID byte length, password byte length, four-byte little-endian replacement PIN, then the SSID and password in UTF-8. Send 1–32 SSID bytes, and either zero password bytes for an open network, 8–63 password bytes, or 64 hexadecimal digits. Send `0xffffffff` as the replacement PIN when updating an already configured board. Read the status characteristic for the result of the Wi-Fi attempt.

## Source map

| Source | Responsibility |
| --- | --- |
| [`main/src/`](../../../smart-relay-esp32/main/src/) | Startup, broker selection, UDP discovery, MQTT routing, and the control task. |
| [`components/iot_services/`](../../../smart-relay-esp32/components/iot_services/) | Pinouts, board I/O, ADC, I²C, Wi-Fi, RTC, NVS storage, and binary data formats. |
| [`main/src/ble/`](../../../smart-relay-esp32/main/src/ble/) | NimBLE advertising and GATT services for device information and firmware updates. |
| [`partitions.csv`](../../../smart-relay-esp32/partitions.csv) | Custom layout with NVS, a factory app, and two OTA slots. Match the partition table, flash size, and board settings before flashing. |
| [`test/`](../../../smart-relay-esp32/test/) and [`iot_services/test/`](../../../smart-relay-esp32/components/iot_services/test/) | ESP-IDF Unity test application and device-side component cases. |
