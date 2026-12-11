# Development and verification

Run the commands below from the repository root unless a step changes the working directory. Commands use PowerShell syntax. Review the board and local settings before running firmware on a device.

## Firmware

The reference setup is **ESP-IDF 5.5.4**, target **ESP32-S3**, and **Smart Relay WiFi R1 rev. 0.1**. Open an ESP-IDF shell and confirm the installed version. For a fresh build directory, select the target and open the configuration menu.

```powershell
Set-Location .\smart-relay-esp32
idf.py --version
idf.py set-target esp32s3
idf.py menuconfig
```

`set-target` can regenerate `sdkconfig`. For an existing correctly configured checkout, start with `menuconfig` or `build`.

| Area | Verify in `menuconfig` |
| --- | --- |
| **IoT Service** | Select **Smart Relay WiFi R1** and set **Board hardware revision** to `1` for rev. 0.1. Enter the network name and password on the app's **Wi-Fi setup** page after flashing. |
| **Main Service** | Confirm the broker listen port, discovery port, and digital input used by the DIP switch. Kconfig defaults are TCP `1883` and UDP `46789`. The app uses that UDP port directly. |
| **Bluetooth** | Enable NimBLE, Secure Connections and persistent bonding. Disable legacy pairing and Secure Connections debug keys. Fresh configurations use [sdkconfig.defaults](../smart-relay-esp32/sdkconfig.defaults). Verify these options in existing configurations before building. |
| **Partition Table** | Verify whether the build uses the repository's custom `partitions.csv` and confirm that the selected flash size fits the intended layout. The custom layout contains a factory application and two OTA slots. |

The menu is backed by [main/Kconfig](../smart-relay-esp32/main/Kconfig) and [components/iot_services/Kconfig](../smart-relay-esp32/components/iot_services/Kconfig). The [board profile](projects/firmware/README.md#board-profiles) identifies the selected pinout.

```powershell
idf.py build
```

A successful build produces the firmware image in `smart-relay-esp32/build/`. To flash and inspect boot logs on the bench, substitute the board's serial port for `COMx`.

```powershell
idf.py -p COMx flash monitor
```

## App

Open [`smart-relay-app/Clab.Smart.Relay.sln`](../smart-relay-app/Clab.Smart.Relay.sln) with the .NET 10 SDK and the .NET MAUI 10 workloads for your targets. The reference Windows environment uses .NET SDK `10.0.404` and MAUI workload manifest `10.0.110`. For Android, configure Android SDK Platform 36 and an emulator or device. Use a Mac with a compatible Apple toolchain for iOS and Mac Catalyst. Windows and Android are the primary development and planned sideload targets. See the [MAUI installation guide](https://learn.microsoft.com/en-us/dotnet/maui/get-started/installation?view=net-maui-10.0).

Build either primary target from the repository root.

```powershell
dotnet --version
dotnet workload list
dotnet build .\smart-relay-app\Clab.Smart.Relay.App\Clab.Smart.Relay.App.csproj -f net10.0-windows10.0.19041.0
dotnet build .\smart-relay-app\Clab.Smart.Relay.App\Clab.Smart.Relay.App.csproj -f net10.0-android
```

To run it, select **Windows Machine** or the relevant Android device or emulator in your MAUI development environment. The app needs IPv4 connectivity to the main device for UDP discovery and TCP connectivity to its advertised broker. Use a target on the same local network to validate discovery.

In VS Code, open the `smart-relay-app` folder and choose **Smart Relay (Windows)** in **Run and Debug** to launch on Windows. For Android, choose a phone or emulator with **.NET MAUI: Select Startup Device**, then use **Smart Relay (Selected Device)**. Press F5 to start the selected configuration.

For a migration smoke check, launch the app on both platforms, confirm the Shell and **Scan** page render, and check that the known broker appears in the scan results. If a sideloaded package is available, check whether you can install the new package over it using the same signing identity.

## Bench checks

| Check | Expected observation |
| --- | --- |
| Boot a board without a saved Wi-Fi profile | **Wi-Fi setup** finds its BLE advertisement. Wi-Fi station mode, UDP discovery and MQTT stay inactive. |
| Provision the board from **Wi-Fi setup** using a test network | Bluetooth authenticates with the initial PIN. The app confirms that the settings were saved, then the board restarts and joins the network. Test separately on Windows and Android. Android may show the system pairing prompt. |
| Scan again after the first setup | The same UID appears and the app can show the device PIN it saved. A second client needs that PIN. Test that the initial PIN and the initial bond no longer grant Wi-Fi or OTA writes. |
| Submit an unavailable network or incorrect password | The board reports connection failure and keeps the previous profile. A board without a saved profile returns to BLE-only mode. Repeat after reboot. |
| Submit a different working network while the board is online | The board confirms the save, restarts and uses the new network. The same saved Bluetooth PIN continues to work. |
| Boot the main device with its DIP switch in broker mode | Serial logs show Wi-Fi startup, the discovery responder, and the embedded broker. |
| Scan from the app on the same network | The main device appears with an advertised address and port. |
| Select the broker and open **Devices** | The device list receives the main device UID after the app sees its MQTT traffic. By default periodic telemetry uses a 60-second interval. |
| Open the device and inspect its status | The app has an incoming telemetry sample to display. Compare the reported inputs, output state, and revisions with the bench device. |
| Restart the app and reconnect to the same broker | Previously observed devices and their last known telemetry appear immediately. Device controls become available after a fresh frame, and the device becomes **Active**. |
| Connect to a different broker, then return to the original broker | Each broker displays its own device history. If the original broker's IP changes, its advertised UID still identifies its history. |
| Boot a second ESP32 in client mode | The client logs the main device's advertised broker address and port, then connects. Its UID appears in the app after it publishes telemetry. |
| Boot the client with the main device offline, then bring the main device online | The client retries discovery and connects once it receives a valid reply. |

To verify that the client uses the advertised port, set `MAIN_MQTT_BROKER_LISTEN_PORT` to a non-default port in the main device's build and keep the client build at its default. Compare the client's `Discovered MQTT broker` log with the endpoint shown in the app's scan results.

To verify the telemetry format, capture a periodic message on `/dev/{uid}/telem`. After the control-loop rate limit allows another output-change report, change an output on the bench and capture the message logged as `Sending telemetry after an output change`. Base64-decode both payloads and compare the timestamp, I/O fields, and NUL-terminated model name using the [telemetry layout](protocol.md#telemetry-payload). Confirm that the app shows the new output state. When a second board is available, check that it can evaluate a rule against either frame.

If the app sees the broker but lists no devices, check the device's MQTT connection and telemetry log. If it sees no brokers, check the DIP switch role, IPv4 broadcast reachability, and UDP port agreement. See the [device protocol](protocol.md) for what the app expects on the network.

## Firmware boot smoke test

[`pytest_smart_relay.py`](../smart-relay-esp32/pytest_smart_relay.py) observes the normal Smart Relay firmware over serial. Use one Smart Relay WiFi R1 rev. 0.1 with an ESP32-S3, its programmable serial connection, normal info-level boot logs, and disconnected output loads. Close any serial monitor that has the port open. The test works with or without a saved Wi-Fi profile and needs no broker, BLE scanner, or second board.

From the repository root in an ESP-IDF 5.5.4 shell, build and flash the firmware. Replace `COMx` with the board's serial port. Set up the Python environment once, then use [`test_boot.ps1`](../smart-relay-esp32/test_boot.ps1) to rerun the smoke test against the flashed image.

```powershell
Set-Location .\smart-relay-esp32
idf.py build
idf.py -p COMx flash
python -m venv ..\local\firmware-smoke-venv
& ..\local\firmware-smoke-venv\Scripts\python.exe -m pip install pytest-embedded-serial-esp
.\test_boot.ps1 -Port COMx
```

The [ESP serial fixture](https://docs.espressif.com/projects/pytest-embedded/en/latest/concepts/services.html) resets the board. Expect pytest to report one passing test after it sees the application start, the I/O service finish initialization, and `BLE Wi-Fi setup advertising started` in the same boot. That last line confirms that the BLE stack accepted the advertising request. Use the app's BLE scan when you need to verify reception over the air.

A panic, restart, or BLE initialization error before advertising fails the test. A missing checkpoint times out after the 15-second boot budget. To verify the failure path, use a temporary bench-only build with `ESP_ERROR_CHECK(ESP_FAIL);` inserted immediately before the `nimble_port_init()` call in `main/src/main.cpp`. Flash that build, run the same pytest command, and expect `FAILED` with `ESP_ERROR_CHECK failed`. Remove the injected failure and rebuild and flash the normal image after the check.

## Firmware component tests

[`smart-relay-esp32/test/`](../smart-relay-esp32/test/) is a separate ESP-IDF Unity test application. Its interactive menu runs tests from [`components/iot_services/test/`](../smart-relay-esp32/components/iot_services/test/), covering ADC, RTC, I/O, storage, Wi-Fi, and the firmware communication API. Some tests exercise real hardware or Wi-Fi. Select only the cases for your bench setup.

From the repository root, configure the test project independently and select the `iot_services` component. Open the test project's `menuconfig` to set the board. The Wi-Fi component test checks that the station rejects an empty SSID and can start and stop. Use the BLE bench checks for real network association.

```powershell
Set-Location .\smart-relay-esp32\test
idf.py -T iot_services set-target esp32s3
idf.py -T iot_services menuconfig
idf.py -T iot_services build
```

Flashing the test project installs the Unity test application. On a board reserved for these tests, use `idf.py -T iot_services -p COMx flash monitor` and select the required cases from the UART menu. The MAUI solution currently contains the app project and no automated test project.
