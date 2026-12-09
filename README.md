# Smart Relay

Smart Relay is an ESP32-based controller and a .NET MAUI app for managing it. The firmware reads board inputs, drives outputs, and exchanges telemetry and configuration over MQTT. The app discovers brokers on the local network and uses MQTT to list devices and show their state.

| To find | Read |
| --- | --- |
| System overview and data flow | [Architecture](docs/architecture.md) |
| Toolchains, local configuration, builds, and bench checks | [Development](docs/development.md) |
| UDP discovery, MQTT topics, and payloads | [Device protocol](docs/protocol.md) |
| Firmware source map, board profiles, and current limitations | [Firmware](docs/projects/firmware/README.md) |
| App source map, screens, and target platforms | [App](docs/projects/app/README.md) |
| Local issue drafts and GitHub publishing | [Issues](docs/issues.md) |
| Repository workflow and coding conventions | [AGENTS.md](AGENTS.md) |

The firmware project is in [`smart-relay-esp32/`](smart-relay-esp32/). The app solution is [`smart-relay-app/Clab.Smart.Relay.sln`](smart-relay-app/Clab.Smart.Relay.sln).
