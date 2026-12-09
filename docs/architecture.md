# Architecture

The firmware owns device I/O, stores configuration in ESP32 NVS, and runs its control loop on the board. The app keeps an in-memory view of devices it learns about from MQTT. UDP discovery advertises broker endpoints on the local IPv4 network.

```mermaid
flowchart LR
    App[MAUI app] -->|UDP discovery| Discovery[Discovery responder]
    App <-->|MQTT| Broker[MQTT broker]
    Broker <-->|MQTT| Firmware[ESP32 firmware]
    Firmware <-->|Read inputs and drive outputs| IO[Board I/O]
    Firmware <-->|Load and store configuration| NVS[ESP32 NVS]
```

The reference network has one main device selected by its DIP switch. Its ESP32 runs Mosquitto and the discovery responder alongside the same controller firmware used on the other devices. The main device's own MQTT client uses loopback. The other devices broadcast a discovery request on the local network to find the main device. The current firmware receives the discovery response but leaves parsing the advertised endpoint unfinished. See the [firmware startup path](projects/firmware/README.md#startup-and-control).

## From startup to device view

1. The board initializes its hardware services, stored configuration, and Wi-Fi connection. It then selects a broker path based on a configured digital input.
2. The app's Scan page broadcasts for brokers. Selecting a result starts the managed MQTT client with the advertised endpoint.
3. The app watches `/dev/#` and creates a `Device` when it sees a new UID in a topic. It subscribes to that device's telemetry and property values to refresh the device view.
4. The firmware periodically publishes telemetry. The app decodes the timestamp, hardware and software revision fields, I/O status, and measurements into the device model.
5. To change a supported property, the app's MQTT client can publish its desired value. The firmware validates and applies the value, persists it, and publishes the accepted value back to the app. The property editor is still being wired up to this flow.

The firmware control task combines manual overrides, rule actions, and active stored programs into the requested output state. The I/O control layer applies the configured port delays. Rules can consume telemetry broadcast by other devices over MQTT. See the [device protocol](protocol.md) for message directions and the [app project map](projects/app/README.md) for the UI and client entry points.
