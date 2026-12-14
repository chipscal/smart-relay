# Device management app

[`Clab.Smart.Relay.sln`](../../../smart-relay-app/Clab.Smart.Relay.sln) contains a .NET 10 MAUI app. Windows and Android are the primary development targets and the planned platforms for sideloading. iOS and Mac Catalyst are available for testing. The [project file](../../../smart-relay-app/Clab.Smart.Relay.App/Clab.Smart.Relay.App.csproj) declares Android, iOS, and Mac Catalyst targets and adds Windows when built on Windows. See [development](../../development.md#app) for setup.

## User flow

1. Use **Home** to scan the local network or connect manually.
2. **Scan** discovers brokers over IPv4 UDP. Select a broker and connect to open **Devices**.
3. The menu shows **Devices (no broker)** until the broker connects, then enables **Devices**. The page shows saved devices for the connected broker as soon as the connection opens. A saved device opens in read-only mode with the last known telemetry until it sends a frame during the current connection. New devices appear when the app observes their MQTT traffic.
4. Open a device from **Devices** to see its UID, model, input and output status, properties, and rules. Use the back arrow to return to the list. The page builds a narrow or wide layout and requests properties as it loads. The timing property editor supports relay and latch delays and pulse filters. The manual override editor shows the applied override separately from the output state and lets you force or release supported outputs. Both editors close after the device confirms the value.
5. In **Rules**, use **+** to open the first available slot or **Edit** to reopen a saved rule. Select an output and add, edit, or remove conditions for inputs reported by the selected source device. **Save** waits for the relay to confirm the applied value. **Cancel** or Back discards the draft before sending it.
6. In **Programs**, use **+** or **Edit** to choose local start and end times, specify active and idle durations in seconds, and select outputs. Zero idle runs the program once. The editor shows the relay time from its latest telemetry to help compare the app and relay clocks. The confirmed program appears in the list and is restored from the relay after a restart.
7. On supported firmware, open **Actions** on a rule or program for **Edit**, **Pause** or **Resume**, and **Delete**. Paused entries remain editable and keep their slot. Delete releases the slot after relay confirmation. If another automation or an override still requests a stopped entry's output, the app identifies that output. The device telemetry shows the physical output state.

On a connected device that reports timed command support, **Commands** appears above **Rules**. The cards use slot numbers starting at 1. Use **+** to configure the first available slot and select a reported output and duration in milliseconds. Open **Actions** to **Edit** or **Execute** a command. An accepted execution request confirms that the relay queued it. The device telemetry shows the observed output state. On compatible firmware, **Actions → Delete** frees the slot after relay confirmation. See the [timed command protocol](../../protocol.md#timed-output-commands).

On compatible firmware, **Reactions** appears below **Commands**. Use **+** to add a Reaction or **Edit** to reopen one. Select a rising or falling edge on a digital input of the current relay. Use **+** under **Conditions at the trigger** to check other digital inputs at that edge. Choose **Log only**, a configured command on **This relay**, or a configured command on another relay connected to the same broker. The editor and the Reaction card display the saved destination and command name, such as **COMMAND1**, even when the target is unavailable. Use the refresh icon next to the destination picker to check for updated choices. When the firmware reports Reaction state, **Actions** offers **Edit**, **Pause** or **Resume**, and **Delete**. A paused Reaction shows **Paused** and keeps its configuration across restarts. Confirming **Delete** frees the slot after the relay acknowledges it. A version 1 relay supports log-only Reactions. [Verify the editor on Windows and Android](../../development.md#verify-the-reaction-editor).

Open **Wi-Fi setup** from the app menu to configure a nearby relay over Bluetooth before connecting to MQTT. Select the relay by UID, enter its SSID and password, and save. Use an empty password for an open network. First setup uses the shared initial PIN. The app generates and saves the device PIN in platform secure storage. Use **Show saved Bluetooth PIN** to pair another app installation. The public initial PIN allows a nearby client to claim an unconfigured board, so perform initial setup in a controlled environment.

After Wi-Fi setup, **Set fallback time server** reads the relay's current setting and lets you save a hostname or IPv4 address over BLE. Clear the field to restore the default. The relay restarts after saving. This action works without a broker connection.

On Windows and Android, use **Wi-Fi setup → Firmware update** to install a local `smart-relay-esp32.bin` on a nearby relay. Select the relay by UID, choose the application binary, then review the UID and filename before confirming. You can cancel while the image is uploading. After upload, keep the relay nearby and powered while the app reconnects to check whether the new image was accepted or rolled back. The update works without Wi-Fi or MQTT after first setup has saved the relay's individual BLE PIN. The board needs a rollback-enabled bootloader and firmware with the current BLE update service. See the [BLE firmware update procedure](../../development.md#ble-firmware-update).

## Remote broker connection

Open **Home → Connect manually** and enter the broker's DNS name or IP address and its MQTT port. **Use TLS** starts enabled with port `8883`. Use a reachable MQTT 5 TCP listener. Enter the username and password together when the listener requires them. For the embedded LAN broker, **Scan local network** still discovers the relay using UDP.

The app validates TLS with the platform trust store by default. To use the private Smart Relay CA, enable **Trust the Smart Relay CA**. **Save remote broker** is enabled initially. When a TLS connection succeeds with saving enabled, the app stores the endpoint, credentials, and selected CA in platform secure storage. **Scan → Last remote broker** can reconnect using those settings or forget them. Failed connections and plaintext connections leave the saved remote broker intact.

### Private CA and certificates

Use **Admin → Create private CA** on the app installation that will issue certificates. **Export broker certificate and key** takes the public DNS name or IP used by clients so the resulting server certificate has the correct subject alternative name. The archive contains `ca.crt`, `broker.crt`, and `broker.key` for the owner-managed Mosquitto server.

**Export device certificate and key** issues a TLS client certificate for the selected relay UID. It bundles `ca.crt`, `device.crt`, and `device.key` for MQTT setup over BLE. The private CA signing key stays in the issuing app's secure storage. Each archive contains the corresponding endpoint's private key.

Set **Validity in years** before creating the CA or exporting a certificate. Defaults are five years for the CA and one year for broker and device certificates. When the selected duration extends beyond the CA's expiration, the issued certificate expires with the CA and the panel shows that limit and the effective date.

To replace the private CA, set its new **Validity in years**, choose **Replace private CA**, and select **Replace CA** in the confirmation dialog. Check the new expiration and SHA-256 fingerprint in **Certificate authority**. Issue and install new broker and device certificates, import the new `ca.crt` in other app installations, then connect from **Home** to save the remote broker with the new CA.

Use **Admin → Import public CA certificate** and select `ca.crt` to set the CA for new manual connections with **Trust the Smart Relay CA**. Import works on any app installation, including the one that issues certificates. The latest imported CA takes precedence for those connections, and certificate issuance continues to use the locally generated CA. To update **Last remote broker**, connect from **Home** with saving enabled. The app uses the server TLS certificate and optional MQTT username/password. If the bridge uses mutual TLS, configure Mosquitto with a separate listener for app connections that uses the server certificate and the app's MQTT credentials.

### MQTT setup over BLE

Open **Wi-Fi setup**, scan for a relay that already has Wi-Fi settings, and select it. Under **MQTT setup**, select **Read MQTT settings** to see the role loaded at boot, the saved role, and the saved remote authentication mode. Select **Broker** or **Client** and choose **Save local role**. Choose **Restart relay** and confirm to apply the choice. Once the relay is back, scan again and read its active role.

After saving the broker role, enter the remote TLS hostname or address and port. For **Username and password**, enter both fields and select the public `ca.crt`. For **Client certificate**, select the device certificate ZIP exported from Admin. Choose **Save remote profile** and wait for confirmation. **Disable remote profile** removes the saved remote configuration. The relay reports the saved authentication mode and keeps the profile contents private. When the broker role is active, the firmware connects with the new profile after UTC synchronization. Check the relay's serial log for the live connection result.

## Device maintenance

Open the **Maintenance** menu using the three dots at the top right of the device header. It appears once the current broker session has received telemetry from the selected device. Both actions ask for confirmation and are sent directly over the connected MQTT session.

- **Restart relay** requests the firmware's managed restart. The app reports when it has sent the request. Wait for device telemetry to return and use **Scan** to reconnect if the broker stays disconnected. For a test with an active output, verify the restored state on the relay.
- **Refresh latch outputs** appears when the device reports latch outputs. It reapplies their stored state and reports whether the relay confirmed the request. It can briefly drive the latch hardware.

Forced restart remains a service command.

## Source map

| Source | Responsibility |
| --- | --- |
| [`AppShell.xaml`](../../../smart-relay-app/Clab.Smart.Relay.App/AppShell.xaml) | Home, Scan, Devices, Device, and Wi-Fi setup routes. |
| [`MauiProgram.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/MauiProgram.cs) and [`AppState.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/AppState.cs) | Register the shared app state, manage the MQTT client, and track devices by UID. |
| [`DiscoveryServiceClient.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/DiscoveryServiceClient.cs) | Send discovery broadcasts and decode the broker's advertised name, IPv4 address, and TCP port. |
| [`DeviceHistory.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/DeviceHistory.cs) | Store last known telemetry and device membership in app-local files keyed by broker UID. Use the endpoint when discovery provides no UID. |
| [`WifiProvisioning.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/WifiProvisioning.cs) | Discover and configure relays over BLE and store their PINs in secure storage by device UID. |
| [`MQTTClient.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/MQTTClient.cs) and [`TopicTree.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/TopicTree.cs) | Wrap the managed MQTTnet client and dispatch messages to matching callbacks. |
| [`Device.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/Device.cs) and [`DeviceTags.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/DeviceTags.cs) | Decode telemetry, track properties, and route device commands and property updates through MQTT. |
| [`Pages/DevicePage/`](../../../smart-relay-app/Clab.Smart.Relay.App/Pages/DevicePage/) and [`Components/`](../../../smart-relay-app/Clab.Smart.Relay.App/Components/) | Build device views and provide editors for properties, rules, and programs. |

When changing a topic, alias, or payload, check both the app and firmware implementations in the [device protocol](../../protocol.md).
