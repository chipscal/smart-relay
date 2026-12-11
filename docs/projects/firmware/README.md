# ESP32 firmware

The firmware is an ESP-IDF project rooted at [`smart-relay-esp32/`](../../../smart-relay-esp32/). Its reference hardware is Smart Relay WiFi R1 rev. 0.1 with an ESP32-S3. The [dependency lockfile](../../../smart-relay-esp32/dependencies.lock) records ESP-IDF 5.5.4, the `esp32s3` target, and embedded Mosquitto `2.0.20~2`. See the [development guide](../../development.md#firmware) for setup.

## Board profiles

The default [`Kconfig` board choice](../../../smart-relay-esp32/components/iot_services/Kconfig) is **Smart Relay WiFi R1**. The [rev. 0.1 pinout header](../../../smart-relay-esp32/components/iot_services/include/iot_services/pinouts/rev_0_1/smart_relay_wifi_r1_rev_0_1.h) defines one relay output, three digital inputs, one voltage input, one pulse input, one temperature input, and one LED. It declares zero latch outputs and zero current inputs. The **Dev** option points to a [development pinout template](../../../smart-relay-esp32/components/iot_services/include/iot_services/pinouts/dev_board.h) that expects board-specific definitions.

In `idf.py menuconfig`, set **IoT Service → Board hardware revision** to `1` for Smart Relay WiFi R1 rev. 0.1. The [board selector](../../../smart-relay-esp32/components/iot_services/include/iot_services/pinouts/esp32_board.h) uses `CONFIG_IOT_BOARD_HREV` to select the pinout and reports an error for any other Smart Relay WiFi R1 revision. Telemetry sends the same numeric revision as its hardware revision byte.

## Startup and control

1. [`app_main`](../../../smart-relay-esp32/main/src/main.cpp) checks OTA image state. For a pending image, it waits for local board services, a valid I/O report and BLE provisioning advertising before confirming the image. A failed check rejects the candidate and requests rollback.
2. [`startup_plugin`](../../../smart-relay-esp32/main/src/startup.cpp) initializes the I²C bus, ADC, NVS, RTC, and I/O services. [`comm_plugin`](../../../smart-relay-esp32/main/src/comm.cpp) builds the device UID from the `R1` prefix and the station MAC address. The firmware starts BLE before Wi-Fi and uses the stored profile if one exists.
3. The local MQTT role saved through BLE takes effect at boot. In broker mode, the firmware starts embedded Mosquitto and the UDP discovery server. Its own MQTT client connects over loopback. In client mode, the firmware broadcasts for the main device and retries discovery on errors. After a valid reply, it starts the MQTT client with the advertised IPv4 address and TCP port.
4. [`control_plugin`](../../../smart-relay-esp32/main/src/control.cpp) loads stored settings, subscribes to MQTT commands and device telemetry, and starts the control task. [`ctrl_service.cpp`](../../../smart-relay-esp32/components/iot_services/src/ctrl_service.cpp) applies rules, programs, overrides, and port timing.
5. The network task starts SNTP when Wi-Fi has an IPv4 address and publishes telemetry periodically after starting MQTT. BLE remains available for setup while Wi-Fi connects, during broker discovery and while the board is online.

The managed MQTT `restart` command saves the physical I/O report and the latest condition results. Startup restores the saved relay and latch states, then rebuilds the rule requests from the existing enabled rules and their saved evaluations. The next telemetry from a rule's source updates its conditions normally. A power loss or `restart-hard` does not take a restart snapshot.

## Network time

Each relay uses the first NTP server offered through IPv4 DHCP option 42. If DHCP supplies no server or the server fails to respond, it uses the saved BLE fallback or the firmware default. Set the firmware default in `idf.py menuconfig` under **Main Service → Default NTP fallback server** (`CONFIG_MAIN_NTP_FALLBACK_SERVER`). The reference value is `time.windows.com`. This works for both broker and client relays. In an installation without Internet access, advertise a reachable LAN time server through DHCP or set its address as the fallback.

After synchronization, the serial log reports the Unix timestamp and identifies the responding source. For the fallback, the log includes the hostname or IPv4 address in use.

The firmware enables DHCP-based time-server discovery before connecting to Wi-Fi. For an existing local `sdkconfig`, verify that **Component config → LWIP → SNTP** enables obtaining the NTP server from DHCP, allows at least two SNTP server slots and accepts one DHCP server. The checked-in defaults provide this configuration for new builds.

Scheduled programs remain paused until the first successful SNTP synchronization of each boot. Telemetry and, when MQTT is available, rules and overrides continue to work. A later refresh failure preserves the running clock and SNTP keeps retrying. Programs evaluate UTC and relay or latch delays use monotonic uptime, so adjusting the clock leaves elapsed output delays intact.

## OTA first boot

Both broker and client roles use the same local checks. The bootloader must have application rollback enabled. On a pending boot, NVS initialization leaves the partition intact if recovery would require erasing it. Board initialization covers I²C, ADC, RTC and GPIO. The image must also produce a valid I/O report and start BLE provisioning advertising within five seconds of the check. Network setup, broker availability and time synchronization are outside these criteria. See [the OTA bench procedure](../../development.md#ota-first-boot-verification).

## Wi-Fi provisioning

A board without a saved profile leaves Wi-Fi and MQTT off. The provisioning service accepts credentials on an authenticated LE Secure Connections link. It tests the candidate in RAM and commits one NVS profile after it obtains IPv4. A failure restores the last saved Wi-Fi settings or stops the station. A successful update restarts the board so it starts its broker role or discovers its broker on the new network.

The first successful profile includes a new Bluetooth PIN and a new BLE identity address. The advertised UID stays the same. The firmware removes the bonds made before the first profile is saved. Subsequent clients can pair using the new PIN. BLE OTA writes also require authenticated encryption.

## MQTT setup over BLE

After Wi-Fi provisioning, use the device-specific PIN and the [MQTT setup characteristic](../../protocol.md#mqtt-setup-over-ble) to save the local role. Devices with no saved role start as clients, including devices upgraded from DIP-switch-based firmware. Save broker mode on the designated main device and restart it. The saved role and the role selected at boot are both visible in BLE status.

The same characteristic accepts a remote TLS profile with a CA certificate and either MQTT credentials or a client certificate and key. Changing the local role preserves the saved remote profile. In the active broker role, saving a replacement or disabling the profile changes just the bridge without restarting the relay. The embedded broker, discovery responder and relay control run independently of the remote connection. Configure both settings in the [MAUI app](../app/README.md#mqtt-setup-over-ble).

Use an owner-managed Mosquitto MQTT 5 TLS listener with a server certificate for the configured hostname or address. On the remote broker, scope the bridge account to the installation and allow it to publish the upstream filters and subscribe to the downstream filters. Give the app account the corresponding opposite access. Use a dedicated namespace for the installation that preserves the Smart Relay topic names. See the [directions and topic filters](../../protocol.md#remote-mqtt-forwarding).

| GATT attribute | Version 1 format |
| --- | --- |
| Service | `fc5820b0-0d4a-4873-9022-1de995f67110` |
| Command | `fc5820b0-0d4a-4873-9022-1de995f67111`. An authenticated read returns version byte `1`. Each write has a one-byte offset followed by 1–19 bytes of the frame. Offset zero starts a new frame. |
| Status | `fc5820b0-0d4a-4873-9022-1de995f67112`. Three bytes carry version, configured flag and result. Result values are `0` ready, `1` applying, `2` saved, `3` Wi-Fi failed and `4` storage failed. |
| Fallback time server | `fc5820b0-0d4a-4873-9022-1de995f67113`. Available on a configured relay over an authenticated encrypted link. A read returns the current ASCII hostname or IPv4 address. A write uses the command characteristic's offset framing with a one-byte server length followed by 0–253 ASCII bytes. Zero length restores the default. |

The command frame contains the version byte, SSID byte length, password byte length, four-byte little-endian replacement PIN, then the SSID and password in UTF-8. Send 1–32 SSID bytes, and either zero password bytes for an open network, 8–63 password bytes, or 64 hexadecimal digits. Send `0xffffffff` as the replacement PIN when updating an already configured board. Read the status characteristic for the result of the Wi-Fi attempt.

A fallback-server write uses the same status characteristic for confirmation. The relay saves the override separately from the Wi-Fi profile and restarts after reporting success. An empty value deletes the override so the relay uses the default from its current firmware.

## Source map

| Source | Responsibility |
| --- | --- |
| [`main/src/`](../../../smart-relay-esp32/main/src/) | Startup, broker selection, UDP discovery, MQTT routing, and the control task. |
| [`components/iot_services/`](../../../smart-relay-esp32/components/iot_services/) | Pinouts, board I/O, ADC, I²C, Wi-Fi, RTC, NVS storage, and binary data formats. |
| [`main/src/ble/`](../../../smart-relay-esp32/main/src/ble/) | NimBLE advertising and GATT services for device information and firmware updates. |
| [`partitions.csv`](../../../smart-relay-esp32/partitions.csv) | Custom layout with NVS, a factory app, and two OTA slots. Match the partition table, flash size, and board settings before flashing. |
| [`test/`](../../../smart-relay-esp32/test/) and [`iot_services/test/`](../../../smart-relay-esp32/components/iot_services/test/) | ESP-IDF Unity test application and device-side component cases. |
