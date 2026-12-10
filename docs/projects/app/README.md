# Device management app

[`Clab.Smart.Relay.sln`](../../../smart-relay-app/Clab.Smart.Relay.sln) contains a .NET 10 MAUI app. Windows and Android are the primary development targets and the planned platforms for sideloading. iOS and Mac Catalyst are available for testing. The [project file](../../../smart-relay-app/Clab.Smart.Relay.App/Clab.Smart.Relay.App.csproj) declares Android, iOS, and Mac Catalyst targets and adds Windows when built on Windows. See [development](../../development.md#app) for setup.

## User flow

1. **Home** opens **Scan**. The Home page also has a manual connection control whose handler is empty.
2. **Scan** discovers brokers over IPv4 UDP. Select a broker and connect to open **Devices**.
3. **Devices** lists UIDs observed by `AppState` in incoming MQTT topics. A device can appear on the list after its first message arrives.
4. **Device** shows the selected UID, model, input and output status, properties, and rules. The page builds a narrow or wide layout and requests properties as it loads. The timing property editor supports relay and latch delays and pulse filters. The manual override editor shows the applied override separately from the output state and lets you force or release supported outputs. Both editors close after the device confirms the value. The page also includes rule and program editors whose save handlers are unfinished.

## Source map

| Source | Responsibility |
| --- | --- |
| [`AppShell.xaml`](../../../smart-relay-app/Clab.Smart.Relay.App/AppShell.xaml) | Home, Scan, Devices, and Device routes. |
| [`MauiProgram.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/MauiProgram.cs) and [`AppState.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/AppState.cs) | Register the shared app state, manage the MQTT client, and track devices by UID. |
| [`DiscoveryServiceClient.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/DiscoveryServiceClient.cs) | Send discovery broadcasts and decode the broker's advertised name, IPv4 address, and TCP port. |
| [`MQTTClient.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/MQTTClient.cs) and [`TopicTree.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/TopicTree.cs) | Wrap the managed MQTTnet client and dispatch messages to matching callbacks. |
| [`Device.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/Device.cs) and [`DeviceTags.cs`](../../../smart-relay-app/Clab.Smart.Relay.App/Library/DeviceTags.cs) | Decode telemetry, track properties, and route device commands and property updates through MQTT. |
| [`Pages/DevicePage/`](../../../smart-relay-app/Clab.Smart.Relay.App/Pages/DevicePage/) and [`Components/`](../../../smart-relay-app/Clab.Smart.Relay.App/Components/) | Build device views and provide editors for properties, rules, and programs. |

When changing a topic, alias, or payload, check both the app and firmware implementations in the [device protocol](../../protocol.md).
