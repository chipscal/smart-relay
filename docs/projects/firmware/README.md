# ESP32 firmware

The firmware is an ESP-IDF project rooted at [`smart-relay-esp32/`](../../../smart-relay-esp32/). Its reference hardware is Smart Relay WiFi R1 rev. 0.1 with an ESP32-S3. The [dependency lockfile](../../../smart-relay-esp32/dependencies.lock) records ESP-IDF 5.4.1, the `esp32s3` target, and embedded Mosquitto `2.0.20~2`. See the [development guide](../../development.md#firmware) for setup.

## Board profiles

The default [`Kconfig` board choice](../../../smart-relay-esp32/components/iot_services/Kconfig) is **Smart Relay WiFi R1**. The [rev. 0.1 pinout header](../../../smart-relay-esp32/components/iot_services/include/iot_services/pinouts/rev_0_1/smart_relay_wifi_r1_rev_0_1.h) defines one relay output, three digital inputs, one voltage input, one pulse input, one temperature input, and one LED. It declares zero latch outputs and zero current inputs. The **Dev** option points to a [development pinout template](../../../smart-relay-esp32/components/iot_services/include/iot_services/pinouts/dev_board.h) that expects board-specific definitions.

Use the [board selector](../../../smart-relay-esp32/components/iot_services/include/iot_services/pinouts/esp32_board.h) and the selected pinout header to verify the mapping for a build. The hardware revision published by telemetry comes from `CONFIG_IOT_BOARD_HREV`.

## Startup and control

1. [`app_main`](../../../smart-relay-esp32/main/src/main.cpp) checks OTA image state. The diagnostic hook currently returns success without exercising the hardware.
2. [`startup_plugin`](../../../smart-relay-esp32/main/src/startup.cpp) initializes the I²C bus, ADC, NVS, RTC, and I/O services. [`comm_plugin`](../../../smart-relay-esp32/main/src/comm.cpp) starts Wi-Fi and builds the device UID from the `R1` prefix and the station MAC address.
3. The DIP switch selects the device's role. If the logical digital input specified by `CONFIG_MAIN_MQTT_BROKER_DIN_CONF_CHANNEL` reads high, `app_main` starts embedded Mosquitto and the UDP discovery server. The device uses its local broker. Otherwise, `app_main` broadcasts for the main device and retries discovery on errors. The current discovery client logs a received datagram and returns success without copying its address and port into the output arguments.
4. [`control_plugin`](../../../smart-relay-esp32/main/src/control.cpp) loads stored settings, subscribes to MQTT commands and device telemetry, and starts the control task. [`ctrl_service.cpp`](../../../smart-relay-esp32/components/iot_services/src/ctrl_service.cpp) applies rules, programs, overrides, and port timing.
5. `app_main` initializes the NimBLE peripheral and runs the periodic telemetry loop. The RTC refresh hook exists, but network time synchronization is still a stub.

## Source map

| Source | Responsibility |
| --- | --- |
| [`main/src/`](../../../smart-relay-esp32/main/src/) | Startup, broker selection, UDP discovery, MQTT routing, and the control task. |
| [`components/iot_services/`](../../../smart-relay-esp32/components/iot_services/) | Pinouts, board I/O, ADC, I²C, Wi-Fi, RTC, NVS storage, and binary data formats. |
| [`main/src/ble/`](../../../smart-relay-esp32/main/src/ble/) | NimBLE advertising and GATT services for device information and firmware updates. |
| [`partitions.csv`](../../../smart-relay-esp32/partitions.csv) | Custom layout with NVS, a factory app, and two OTA slots. Match the partition table, flash size, and board settings before flashing. |
| [`test/`](../../../smart-relay-esp32/test/) and [`iot_services/test/`](../../../smart-relay-esp32/components/iot_services/test/) | ESP-IDF Unity test application and device-side component cases. |
