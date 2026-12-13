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
| **Main Service** | Confirm the broker listen port and discovery port. Kconfig defaults are TCP `1883` and UDP `46789`. The app uses that UDP port directly. Set the main device's role through authenticated BLE. |
| **Remote MQTT bridge** | Under **Component config**, enable **ESP-MQTT Configurations → Enable MQTT protocol 5.0** and **Enable MQTT over SSL**, and enable **mbedTLS → Enable mbedtls certificate expiry check**. Fresh configurations use `sdkconfig.defaults`. Existing configurations may need these options enabled manually. |
| **Bluetooth** | Enable NimBLE, Secure Connections and persistent bonding. Disable legacy pairing and Secure Connections debug keys. Fresh configurations use [sdkconfig.defaults](../smart-relay-esp32/sdkconfig.defaults). Verify these options in existing configurations before building. |
| **Application Rollback** | Enable **Enable app rollback support** (`CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE`). In an existing configuration, use `/` in `idf.py menuconfig` to find the option. Flash the rebuilt bootloader over USB before using this feature on the board. |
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
| Save broker role through the [MQTT setup characteristic](protocol.md#mqtt-setup-over-ble), then restart the main device | Serial logs show the broker role, Wi-Fi startup, the discovery responder, and the embedded broker. |
| Scan from the app on the same network | The main device appears with an advertised address and port. |
| Select the broker and open **Devices** | The device list receives the main device UID after the app sees its MQTT traffic. By default periodic telemetry uses a 60-second interval. |
| Open the device and inspect its status | The app has an incoming telemetry sample to display. Compare the reported inputs, output state, and revisions with the bench device. |
| Restart the app and reconnect to the same broker | Previously observed devices and their last known telemetry appear immediately. Device controls become available after a fresh frame, and the device becomes **Active**. |
| Connect to a different broker, then return to the original broker | Each broker displays its own device history. If the original broker's IP changes, its advertised UID still identifies its history. |
| Boot a second ESP32 in client mode | The client logs the main device's advertised broker address and port, then connects. Its UID appears in the app after it publishes telemetry. |
| Boot the client with the main device offline, then bring the main device online | The client retries discovery and connects once it receives a valid reply. |

To verify that the client uses the advertised port, set `MAIN_MQTT_BROKER_LISTEN_PORT` to a non-default port in the main device's build and keep the client build at its default. Compare the client's `Discovered MQTT broker` log with the endpoint shown in the app's scan results.

To verify the telemetry format, capture a periodic message on `/dev/{uid}/telem`. After the control-loop rate limit allows another output-change report, change an output on the bench and capture the message logged as `Sending telemetry after an output change`. Base64-decode both payloads and compare the timestamp, I/O fields, and NUL-terminated model name using the [telemetry layout](protocol.md#telemetry-payload). Confirm that the app shows the new output state. When a second board is available, check that it can evaluate a rule against either frame.

If the app sees the broker but lists no devices, check the device's MQTT connection and telemetry log. If it sees no brokers, read the local MQTT role over BLE and check IPv4 broadcast reachability and UDP port agreement. See the [device protocol](protocol.md) for what the app expects on the network.

For a role change on a Wi-Fi-provisioned bench board, pair using its device-specific PIN, write hex `00 00 01 04` with response to the MQTT setup characteristic, then read status until it reports saved. Restart and expect hex `01 00 01 01 00` on a board without a remote profile. The embedded broker should be discoverable. Repeat with `00 00 01 03` and restart. Expect `01 00 00 00 00` and client discovery instead. Verify a write on an unauthenticated connection requests pairing or is rejected before storing the role.

In the Windows or Android app, use [MQTT setup](projects/app/README.md#mqtt-setup-over-ble) to save the broker role and each remote authentication mode. Confirm that the saved role changes immediately, the active role changes after restart, and the remote mode survives restart. Use a test certificate ZIP with a mismatched client key and confirm that the previous profile remains saved. Use **Disable remote profile** and check that the board is still discoverable as a local broker.

On an unloaded bench relay, choose **Restart relay**, then **Cancel**. The serial monitor should show no restart. Repeat and confirm. Expect the app to report that the relay accepted the restart and the serial monitor to show `Managed restart requested over BLE` followed by boot. Scan and read MQTT settings again. The active role should match the saved role and the remote authentication mode should be unchanged. Repeat while the LAN broker is unavailable to verify that BLE restart does not depend on MQTT.

If MQTT setup is missing from Bluetooth discovery after a firmware update, check the serial boot log for `BLE MQTT setup characteristic ready`. On Windows, retry after reconnecting to let an existing bond receive the GATT service change. If it is still missing, remove the relay under Windows Bluetooth settings and scan again using the saved device-specific PIN.

With broker mode selected, upload a TLS profile using the frame layout in the [protocol reference](protocol.md#mqtt-setup-over-ble). Check that the reported authentication mode survives a restart. Repeat with both authentication modes, a mismatched client key, and a disconnected partial write. Expect the two valid profiles to save and the invalid or incomplete writes to preserve the last saved mode. Write hex `00 00 01 00` and restart. Expect the remote mode to be disabled and the local broker to remain discoverable.

### Remote bridge bench verification

Use a Wi-Fi-provisioned ESP32-S3 in broker mode, an unloaded relay output, and a bench Mosquitto MQTT 5 TLS listener. Install the broker certificate and key from Admin and allow the two accounts to use the [bridge topic filters](protocol.md#remote-mqtt-forwarding). Verify MQTT usernames and passwords and client certificate authentication on their respective listeners. For each profile, wait for `MQTT forwarding active` in the serial log and connect the app to the remote broker.

- Observe telemetry on the remote Devices page. Read a device property, write a test value, then pause or resume a test rule. Expect the local device to receive each request and the remote app to receive its corresponding value or acknowledgment. Observe both brokers and confirm one delivery per live command and no forwarding of unrelated topics.
- Interrupt the WAN. Repeat a read and a write through the embedded broker to verify local operation. Publish a test command to the remote broker while offline and seed a retained command on an unused test slot. Restore the WAN. Verify the bridge comes back, the old commands do not execute, and a fresh remote request works. Clear the retained test message.
- Save a profile with a wrong CA, a mismatched hostname, or an expired server certificate on the test broker. Verify that TLS rejects each connection while the embedded broker remains available. On a boot without a reachable time source, verify the bridge waits for UTC while the embedded broker works.
- Replace or disable the profile through BLE while the bridge is active. Verify forwarding stops on the old connection, the new profile connects when valid, and the same local broker remains available throughout.

### OTA first-boot verification

Use the reference ESP32-S3 with unloaded outputs, USB recovery access, and the custom partition table. Keep the access point and MQTT broker unavailable during both runs. Build with `CONFIG_BOOTLOADER_APP_ROLLBACK_ENABLE=y` and use a full flash to install the rollback-enabled bootloader and a known-good factory image.

On the successful first boot of a pending candidate, expect `OTA image pending verification`, BLE advertising, and `OTA image accepted: ota_0` (or the slot used). Restart again and verify the same slot boots without repeating pending-image verification. The Wi-Fi profile and local broker role should remain readable over BLE.

Repeat with a candidate that fails a required check. For a controlled bench failure, insert `check_startup(ota_pending, "Bench diagnostic failure", ESP_FAIL);` inside the final `if (ota_pending)` block immediately before image confirmation and build the candidate. Expect the named failure and `OTA image rejected. Rolling back`, followed by the previously working slot or factory partition. Verify that BLE is available again on the fallback image.

#### Stage a pending image over USB

The following procedure exercises the bootloader and first-boot checks independently of BLE transfer. From `smart-relay-esp32` in an ESP-IDF 5.5.4 shell, full-flash a known-good build at the start of each trial with `idf.py -p COMx flash`. This initializes OTA metadata and installs the factory fallback. Substitute the bench board's serial port for `COMx`. Build the candidate and write it into slot 0:

```powershell
idf.py build
python "$env:IDF_PATH/components/app_update/otatool.py" --port COMx write_ota_partition --slot 0 --input build/smart-relay-esp32.bin
```

For the factory launcher, remove the failure injection if present and temporarily add this block after the running-partition log in `app_main`:

```cpp
const auto *candidate = esp_partition_find_first(ESP_PARTITION_TYPE_APP, ESP_PARTITION_SUBTYPE_APP_OTA_0, nullptr);
esp_ota_img_states_t candidate_state;
if (partition->subtype == ESP_PARTITION_SUBTYPE_APP_FACTORY && candidate &&
        esp_ota_get_state_partition(candidate, &candidate_state) == ESP_ERR_NOT_FOUND) {
    ESP_ERROR_CHECK(esp_ota_set_boot_partition(candidate));
    esp_restart();
}
```

Run `idf.py -p COMx app-flash monitor` to build and flash just the factory launcher. It schedules the staged image once through ESP-IDF, which makes the next boot pending. After the trial, remove the temporary launcher and rebuild. Use a full flash of the normal firmware to restore the bench setup.

### BLE firmware update

Use a Smart Relay WiFi R1 rev. 0.1 with unloaded outputs, USB recovery access, and an individual BLE PIN from first setup. Build with ESP-IDF 5.5.4 and the custom OTA partition table. From `smart-relay-esp32`, install a known-good build containing the current BLE update service and rollback-enabled bootloader. Replace `COMx` with the board's serial port.

```powershell
idf.py -p COMx flash monitor
```

In another build of this firmware, generate the candidate with `idf.py build`. Use `build/smart-relay-esp32.bin` as the update file. Keep the configured relay's Wi-Fi access point and MQTT broker unavailable during these checks. Use both Windows and Android.

For the first Windows trial, keep the existing Bluetooth pairing across the USB flash. Read **MQTT settings** after scanning to check provisioning discovery, then try the upload. If Windows still cannot enumerate the relay's characteristics, confirm you have its device-specific PIN, remove the relay under Windows Bluetooth settings, and scan again from the app to pair.

1. In **Wi-Fi setup**, scan and select the relay. Under **Firmware update**, choose **Select firmware file** and pick the application binary. Choose **Update firmware** and check the UID and filename in the confirmation. Confirm the transfer and expect increasing progress, `OTA image staged` in the serial log, and an app confirmation for the same UID after restart. Check the serial log for `OTA image accepted` and verify the saved settings are still readable over BLE.
2. Select `build/bootloader/bootloader.bin` and expect the file to be rejected before connecting. Repeat with an image larger than the 2 MiB limit. Start a valid upload, then use **Cancel upload** while the progress is increasing. Repeat by interrupting Bluetooth during transfer. In both cases the running slot should stay unchanged and a new upload should work after Bluetooth reconnects.
3. Use a candidate with the controlled diagnostic failure from [OTA first-boot verification](#ota-first-boot-verification). Transfer its application binary. Expect the serial log to show rejection, the previously working image to boot, and the app to report rollback for the same UID. Keep a working build with the compatible BLE result service in the fallback slot.
4. Repeat a successful upload. Make the relay unreachable over BLE after it starts restarting, then leave it unreachable for the app's one-minute verification window. Expect the app to report that it could not confirm the update. Check the actual running image in the serial log before retrying.

### Device maintenance bench verification

On Windows or Android, connect to the LAN broker and open a test relay after it reports telemetry. Check that the three-dot menu opens next to its button at the top right of the device header and closes when dismissed. Select **Restart relay** and cancel the confirmation. Verify there is no restart on the serial log. Repeat and confirm. Expect the app to report that it sent the request, the relay to restart, and telemetry to resume. Test on a relay that hosts the broker and on a client relay when both are available. The app should reconnect to the broker normally. Check that the menu is hidden for cached devices until fresh telemetry arrives on the current session.

The reference R1 has no latches, so **Refresh latch outputs** should be absent. On a board reporting latch outputs, use unloaded outputs, confirm **Refresh latch outputs**, and expect the relay to acknowledge the command and reapply the latch state. Check that a missing reply yields a confirmation timeout.

### Input change telemetry bench verification

Build and flash the firmware with ESP-IDF 5.5.4. Use a Smart Relay WiFi R1 rev. 0.1 and a local MQTT broker. From Bash with Mosquitto clients, replace the broker and UID placeholders and monitor the report times:

```bash
broker='<broker>'
device='/dev/<relay-uid>'
mosquitto_sub -h "$broker" -t "$device/telem" -v |
  while IFS= read -r frame; do printf '%s %s\n' "$(date '+%H:%M:%S.%3N')" "$frame"; done
```

- Observe the idle cadence. Press and hold a button on a digital-only input longer than **Digital input debounce (ms)**, then release it. Expect a report on each filtered change without waiting for the periodic interval. Check the logical level in the app.
- On the shared digital and pulse input, generate two falling edges inside the configured pulse filter interval. The first accepted falling edge increments the pulse count. The second leaves it unchanged even if the corresponding digital level changes. After the interval elapses, expect another accepted count.
- Change an output and an input close together. Verify the app receives the latest levels and count. Interrupt MQTT during a series of input changes, then reconnect and verify the latest values arrive without a burst replaying the intermediate transitions.
- Reboot and check that restoring a pulse count and sampling the initial digital levels do not trigger extra change reports. Verify normal periodic reporting and the next input change still work.

### Local Reaction bench verification

In an ESP-IDF 5.5.4 shell in `smart-relay-esp32`, run `idf.py menuconfig` to check **Max Reactions** and **Conditions per Reaction** under **IoT Service**. The following test uses eight slots and four conditions per Reaction. Run `idf.py build` and `idf.py -p COMx flash monitor`, replacing `COMx` with the board port. Use a button on the first digital input and keep the serial monitor open.

From Bash with Mosquitto clients, replace the broker and UID placeholders. Configure both edges and query the capability:

```bash
broker='<broker>'
device='/dev/<relay-uid>'
pub() { mosquitto_pub -h "$broker" -t "$device/$1" -m "$2"; }
encode() { printf '%s' "$1" | base64 | tr -d '\n'; }
pub cmd/query/exec "$( (printf '\0\0\0\0'; printf '%s' react_limits) | base64 | tr -d '\n')"
pub prop/react0/desired "$(encode '{d[0]^;;;}')"
pub prop/react1/desired "$(encode '{d[0]v;;;}')"
```

Expect `react_limits/value` (default `AggE` with custom actions enabled in format version 2) and a `/value` echo for each definition. Press and hold the button, then release it. Expect exactly one `react0 matched a local digital edge` and one `react1 matched a local digital edge` when their respective logical transitions occur. Check the actual board polarity when comparing physical press and release.

With the default 80 ms digital debounce, return the switch to its logical low position. Expect the falling match and no additional rising match. If this particular switch still produces extra matches, try a longer **Digital input debounce (ms)** interval and repeat.

Run `pub prop/react0/enabled 0` to pause and `pub prop/react0/enabled 1` to resume while holding the input. Verify the held level causes no match. Repeat with a reboot and while MQTT is unavailable. Try a threshold on the edge, a remote condition target, an out-of-range input, and a `ruleX` write containing an edge operator. Expect the invalid writes to leave the previously saved definitions intact.

#### Verify a local or remote Reaction command

Use the same Bash variables and functions, a switch on DIN2, and an unloaded R1 output with zero start and stop delays. Configure a one-second command and its local Reaction:

```bash
pub prop/custom0/desired 'cgDoAwAA'
pub prop/react0/desired "$(encode '{d[1]^;;;}custom0')"
pub prop/react0/enabled 1
```

Set DIN2 low, then high, and hold it. Verify one approximately one-second pulse and one `react0 local custom0: accepted` log. Repeat with the MQTT broker unavailable after configuration.

For the remote trial, connect a second relay to the same broker, configure `custom0` on that relay, and replace the local action on the source with a targeted action. Use the actual target UID in uppercase.

```bash
target_uid='<target-uid>'
mosquitto_pub -h "$broker" -t "/dev/$target_uid/prop/custom0/desired" -m 'cgDoAwAA'
pub prop/react0/desired "$(encode "{d[1]^;;;}custom0,$target_uid")"
mosquitto_sub -h "$broker" -t "/dev/$target_uid/cmd/custom/+" -v
```

Expect one invocation for each qualifying press. If a distinct second press arrives before the one-second request ends, expect a `busy` response without extending the pulse. Repeat an edge while disconnected, restore the broker, and check that the old edge is not replayed. A fresh edge should work after both relays reconnect. Try an invalid target UID and alias, and verify a command action is rejected on `ruleX`.

### Timed MQTT command bench verification

Build and flash the firmware with ESP-IDF 5.5.4 and MQTT 5 support. Use a broker that supports MQTT 5, an unloaded relay output, zero start and stop delays, and no competing output requests. From Bash with Mosquitto clients, replace the broker and UID placeholders. Start the monitor in one shell.

```bash
broker='<broker>'
device='/dev/<relay-uid>'
mosquitto_sub -h "$broker" -t "$device/#" -v
```

In another Bash shell, set the same variables, query the capability, configure slots 0 and 7 for relay output 0, and send an invocation.

```bash
broker='<broker>'
device='/dev/<relay-uid>'
mosquitto_pub -h "$broker" -t "$device/cmd/query/exec" -m 'AAAAAGN1c3RvbV9saW1pdHM='
mosquitto_pub -h "$broker" -t "$device/prop/custom0/desired" -m 'cgD6AAAA'
mosquitto_pub -h "$broker" -t "$device/prop/custom7/desired" -m 'cgDcBQAA'
mosquitto_pub -h "$broker" -t "$device/cmd/custom/exec" -m '73a1d2b09f78426caef1375b1d0832ee|custom0'
```

- Expect `custom_limits/value` and both definition echoes. Measure a pulse of approximately 250 ms, allowing for scheduler resolution. Re-send the same ID within 60 seconds and expect `duplicate` with no second pulse.
- Invoke `custom7` with a fresh ID and expect approximately 1.5 seconds. Send a distinct invocation to the same output while that pulse is active and expect `busy` with no extension. Repeat with a concurrent rule or override and verify that expiry releases only the timed request.
- Try writing to `custom8` or saving an invalid output or duration. Expect no write echo and verify the previous saved definition by querying it. Execute `custom8` with a fresh ID and expect `invalid`.
- Use a fresh ID and the retained flag for one test publish. The online relay should stay idle and ignore the retained message again after reconnecting. Clear the retained test frame with `mosquitto_pub -h "$broker" -t "$device/cmd/custom/exec" -r -n`. Verify ordinary commands and a new non-retained custom invocation work after reconnect.
- Reboot during a longer pulse using the managed restart command. Verify the transient pulse does not resume, the definitions remain queryable, and a fresh invocation works. Repeat during an MQTT interruption and check that the running pulse still ends on schedule. Measure both transitions at the output when a slow broker coalesces telemetry.

On a board with latch outputs, use unloaded outputs and a logic analyzer. Configure a timed command for latch 0. With zero start and stop delays and the latch initially low, expect a positive strobe of the configured board width, then the requested hold time measured from the end of that strobe to the start of the negative strobe. Repeat with the latch already high under a fixed request. Expect no new positive strobe and verify the latch stays high when the timed request expires. Also make a relay deadline fall inside a latch strobe and verify the relay can turn off before that strobe ends. Use a latch refresh and a managed restart to verify the driver completes the strobes and restores only the saved steady states.

#### Verify the Commands section in the app

On Windows and Android, open a live relay running firmware with timed command support. Keep the output unloaded, with zero start and stop delays. In **Commands**, add a definition for R1 with a duration of 250 ms and a second definition of 1,500 ms. Edit the second duration, cancel one edit, and reopen the device to check the confirmed definitions. On Windows, resize the window across the layout breakpoint and check that Commands stays above Rules. In the narrow layout, verify that each **+** button stays fully visible and that the Commands, Rules, and Programs number badges and card edges line up.

Use **Actions → Execute** on each definition and check the relay and per-card result. While an acknowledgment is pending, verify that the command card disables its **Actions** button and that the command topic receives a single invocation. Invoke the other command on the same output while it is active and expect a busy rejection. Interrupt MQTT while waiting for a response, then reconnect. Verify that cached devices offer no command controls until fresh telemetry and capabilities arrive. Repeat with firmware that has no timed command capability and expect the Commands section to be hidden and no slot queries.

#### Verify timed command deletion

On Windows and Android, configure two timed commands on firmware with `custom_delete` support. Open **Actions → Delete** on the first command and cancel at the confirmation prompt. Verify both definitions remain. Repeat and confirm the delete. Check that the card disappears after the relay replies, the other command still works, and the vacant slot is reusable after reboot. Repeat a delete during an active pulse and verify the pulse completes on its original deadline. Open **Actions** for the same command in two app instances, change it in one, then try deleting it from the stale menu. Expect a conflict and verify the new value remains. On older firmware with timed command support, expect **Actions** to offer only **Execute** and **Edit**.

To check the wire behavior, use the Bash `broker`, `device`, and `custom0` setup from the timed command test. If the stored definition is still `cgD6AAAA`, send:

```bash
token=$(od -An -N16 -tx1 /dev/urandom | tr -d '[:space:]')
mosquitto_pub -h "$broker" -t "$device/prop/custom0/delete" -m "$token|cgD6AAAA"
```

Monitor `/prop/custom0/lifecycle` for the matching token and `ok`. A later query must report the slot vacant. Save the command again with a different duration and send the old expected definition with a fresh token. Expect `conflict` with the replacement intact. Try an out-of-range slot and expect rejection. Use an isolated bench broker for retained-message testing and clear the retained test frame afterward.

#### Verify the Reaction editor

Build and run the [app](#app) on Windows and Android. Use a source relay with version 2 Reaction support and a configured timed command on an unloaded output. Connect to its broker, open the live device, and choose **Reactions → +**. Select **DIN2**, **Rising**, **This relay**, and the configured command. Save, reopen the card, and check the trigger and command name. Press and hold the input and expect one pulse. Change the transition to **Falling** and verify one pulse on release. Add a level condition on another digital input and verify the same edge only triggers when that condition is met.

Connect a second relay to the same broker and configure a command on it. Change the Reaction to use that relay and command. Expect one pulse on the destination when the selected edge occurs. Power down the destination, reopen the editor, and check that the saved UID and command name remain visible. Editing the trigger with **Keep saved action** should preserve that destination. To exercise stale selection, select a verified command, change or remove it from another app instance, then save the Reaction. Expect the editor to request a refresh and leave the Reaction unchanged.

Check that firmware with no Reaction capability hides the section and receives no `reactN` queries. Version 1 firmware displays the editor with log-only actions. Confirm that existing Rules still edit their usual conditions and outputs.

On firmware with `react_state`, open **Actions → Pause** and check for **Paused** on the Reaction card. Repeat the edge and expect no new pulse. Edit and save the paused Reaction, restart the relay, and verify that **Paused** still appears after fresh telemetry. Select **Actions → Resume**, verify that **Paused** disappears, and generate a new edge to check that the pulse returns. Repeat the pause and resume check through the MQTT bridge when available. On firmware with Reaction definitions and no `react_state`, verify that the card still offers **Edit**.

Open **Actions → Delete** and cancel at the confirmation prompt. Verify the Reaction still appears. Repeat and confirm the deletion. Expect the card to disappear, the slot to be reusable with **+**, and the deleted Reaction to stay absent after a restart. Trigger the former input edge with the slot empty and expect no new pulse.

Open **Actions** on a command, Reaction, rule, and program. Verify that **Delete** shares the same list as the other options. Dismiss each menu with the close button in the upper-right corner and check that the entry is unchanged. On Windows, resize the window around the narrow layout breakpoint while the menu is open. On Android, check that Back dismisses it and leaves the Device page open.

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

Select **Comm API** for override and program record validation. Expect valid records to round-trip, truncated or malformed records to fail, and unsupported output bits or indices to leave the previously decoded values intact.

For the production firmware bench check, flash the normal image and use an unloaded relay. Apply an override from the app and confirm the matching value and output telemetry. Restart the board and read the override again. On a bench fixture with both latch and relay outputs, alternate two valid mask pairs and inspect the applied snapshot at each control-loop update. Every snapshot should be one complete pair. If storage failure can be injected on the fixture, check that the write emits no success echo and that querying returns the previous applied pair. Save a valid program and verify it remains listed after restart. A test image with a stored program referencing an unavailable output should ignore the entire record at boot.
