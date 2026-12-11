# Device protocol

This reference describes messages exchanged by the app and firmware on the local network. The [architecture](architecture.md) describes the device roles.

## Broker discovery

The app and client devices send the UTF-8 string `HELLO!` as an IPv4 UDP broadcast. The main device listens on UDP `46789` by default and replies to the sender with four newline-terminated fields.

```text
HELLO!
<device-uid>
<broker-ipv4>
<broker-tcp-port>
```

The main device advertises its own UID and Wi-Fi IPv4 address. The UID is `R1` followed by the station MAC rendered as twelve hexadecimal digits. The default broker port is TCP `1883`. The fixed discovery port in the app must match `CONFIG_MAIN_DISCOVERY_SERVICE_PORT` in firmware. Before using the advertised endpoint, the firmware client checks for the greeting, a nonempty UID, a dotted-decimal IPv4 address, and a TCP port in the range 1–65535. A missing or invalid reply triggers another discovery attempt.

Source files are [firmware `comm.cpp`](../smart-relay-esp32/main/src/comm.cpp) and [app `DiscoveryServiceClient.cs`](../smart-relay-app/Clab.Smart.Relay.App/Library/DiscoveryServiceClient.cs).

## MQTT topics

Topic paths include the leading `/`. The app and device models identify properties by their `alias`. The firmware MQTT client uses TCP and publishes messages at QoS 0 with retention off.

| Topic | Publisher | Contents |
| --- | --- | --- |
| `/dev/{uid}/telem` | Firmware | Base64-encoded device telemetry. |
| `/dev/{uid}/prop/{alias}/desired` | App | Requested encoded property value. |
| `/dev/{uid}/prop/{alias}/value` | Firmware | Encoded current value returned after an accepted write or a successful query. |
| `/dev/{uid}/cmd/{command}/exec` | App | Base64-encoded 32-bit timestamp in Unix seconds followed by optional command data. |
| `/dev/{uid}/cmd/{command}/ack` | Firmware | Base64-encoded copy of the command timestamp when the handler returns an acknowledgment. |
| `/dev/{uid}/cmd/{command}/nack` | Firmware | Base64-encoded copy of the command timestamp on a negative acknowledgment. |

The `query` command appends the UTF-8 property alias after the timestamp. A successful query publishes `/value` for that device and alias. A query that cannot locate the property can return `/nack` with the command timestamp. The app allows up to three seconds for either reply. Concurrent callers querying the same alias on the same device share one MQTT request and can cancel their waits independently. The app increments the query timestamp when needed to distinguish requests it issues in the same second. A `/value` message carries the property value alone, so the app matches it by device and alias. Firmware also recognizes latch `refresh`, `restart`, and `restart-hard`.

Sources for dispatch and payload handling are [firmware `control.cpp`](../smart-relay-esp32/main/src/control.cpp), [app `Device.cs`](../smart-relay-app/Clab.Smart.Relay.App/Library/Device.cs), and [app aliases in `DeviceTags.cs`](../smart-relay-app/Clab.Smart.Relay.App/Library/DeviceTags.cs).

## Telemetry payload

Periodic telemetry and output-change telemetry use the same frame on `/dev/{uid}/telem`. The firmware writes the following fields in order before Base64 encoding. Multibyte numbers are little-endian.

| Position | Field |
| --- | --- |
| Bytes 0–3 | UTC timestamp as `uint32` Unix seconds. Zero indicates the relay has yet to synchronize its clock since boot. |
| Bytes 4–5 | Hardware revision byte, then software revision byte with major in the high nibble and minor in the low nibble. |
| Bytes 6–7 | Packed channel counts. Byte 6 contains current and voltage counts. Byte 7 contains pulse and temperature counts. The first count in each byte uses the high nibble. |
| Bytes 8–11 | Latch count, relay count, digital input count, then a reserved zero byte. |
| Bytes 12–23 | Three `uint32` bit masks in order for latch outputs, relay outputs, and digital inputs. Bit 0 represents channel index 0. |
| From byte 24 | `uint16` readings in channel order, grouped by current (µA), voltage (mV), pulse count, and temperature (hundredths of a kelvin). Group lengths come from the header counts. |
| After the readings | Model name bytes, including the terminating NUL. |

`MAIN_LOOP_INTERVAL_MILLIS` controls periodic publishing. The control task also publishes in the cycle where it detects a relay or latch output change. Changes in the same cycle share one frame. If publishing fails, the task retries on the next cycle with the latest output state. Both paths include the timestamp field, I/O report, and model name. On a zero timestamp, the app uses receipt time for the readings and reports that it is waiting for the relay clock in the program editor.

The payload layout comes from [the shared publisher](../smart-relay-esp32/main/src/comm.cpp), [the I/O report writer](../smart-relay-esp32/components/iot_services/src/io_service.cpp), and [the app decoder](../smart-relay-app/Clab.Smart.Relay.App/Library/Device.cs).

## Writable properties

An accepted write applies the decoded value, stores the original MQTT payload in NVS under the alias, and publishes it back on `/value`. The current firmware handler recognizes the following aliases.

| Alias | Contents after Base64 decoding |
| --- | --- |
| `rd{index}` and `ld{index}` | Two bytes for relay or latch timing, with start delay followed by stop delay in seconds. |
| `over` | Two little-endian `uint32` override masks, latch first and relay second. A set bit requests that its output turn on. A cleared bit releases the manual request for that output. |
| `pf{index}` | A little-endian `uint16` pulse filter delay in milliseconds. |
| `rule{index}` | Combined rule text with semicolon-separated condition slots inside braces, followed by an output port such as `r0`. A condition has the form `<port>[<index>]<operator><value>,<target-uid>`. |
| `prog{index}` | Program text `{start,end,duration,idle}[outputs]`. Output aliases are comma-separated, for example `[r0,l0]`. |

The read-only `rule_limits` property returns two Base64-encoded bytes. The first is the number of rule slots and the second is the number of condition slots per rule. The reference firmware defaults to eight rules and four conditions per rule. Rule indices are zero-based. With eight slots, `rule0` through `rule7` are valid. A query for an out-of-range slot or an unused slot returns `nack`. If older firmware returns no limits, the app continues to probe its 32 known rule aliases.

A combined rule carries exactly the configured number of condition slots and up to 256 decoded bytes. Keep unused slots empty between delimiters. For example, `{;v[0]>1.25,<target-uid>;;}r0` has four slots and uses only the second. Thresholds on the wire use a decimal point. The app localizes them for display.

The app displays and accepts temperature thresholds in degrees Celsius. Absolute temperature thresholds remain in kelvin on the wire, so existing saved rules retain their meaning. The change operator compares a temperature difference, which has the same numerical value in degrees Celsius and kelvin.

A combined rule requests its output when all of its active conditions are true. When several rules target the same output, any active rule can request it. One rule becoming false leaves the output requested while another rule is still true.

The app selects the first rule slot that the device reports as vacant and checks the slot again before saving. When editing a stored rule, it checks that the original value is still current. The firmware persists an accepted rule before applying it and publishes the original Base64 value on `/value`. If a supported rule slot cannot be read because of a storage error, the query is left unconfirmed so the app does not mistake the error for a vacant slot.

The read-only `program_limits` property returns one Base64-encoded byte with the number of program slots. The reference firmware defaults to eight. With eight slots, `prog0` through `prog7` are valid. A zero count skips program queries. If older firmware returns no limit, the app continues to probe its 32 known program aliases.

The app publishes timing property edits on the current MQTT connection and waits up to three seconds for a `/value` with the same device UID, alias, and value. The editor stays open for retry if it times out. Each relay and latch delay accepts 0 to 255 seconds. Pulse filter delays accept 0 to 65535 milliseconds.

The override editor reads the applied masks before enabling changes and waits for a matching `/value` when saving. It displays the masks separately from the reported output state in telemetry. An output can stay on after the override is released if a rule or program still requests it.

The app checks the program slot before publishing to `/desired`. The firmware accepts a supported slot, an end after start, a positive duration, and at least one output supported by the board. It stores the Base64 payload in NVS, applies the program, and sends the applied value on `/value`. It loads stored programs into the control loop at startup. See [the property handler](../smart-relay-esp32/main/src/control.cpp), [the control service](../smart-relay-esp32/components/iot_services/src/ctrl_service.cpp), and [firmware formats](../smart-relay-esp32/components/iot_services/include/iot_services/comm_api.h).

Program records contain `{start,end,duration,idle}[outputs]`. Start and end are UTC Unix timestamps. Duration and idle are in seconds. The program can request outputs from start inclusive to end exclusive. It first requests its outputs at start and stops at start plus duration, or at end if end comes first. With zero idle it runs once. With positive idle the cycle repeats every duration plus idle seconds measured from start. The first idle second is exactly at the duration boundary of each cycle. Zero duration never requests an output. I/O delays, rule requests, and overrides still affect the physical output.

The app edits and displays start and end in the current local time zone and converts those times to UTC for the wire. It rejects a newly selected local time that is skipped or occurs twice during a clock change. An unchanged saved time keeps its original UTC timestamp, including seconds.

### Automation lifecycle

Lifecycle commands accept only supported `ruleN` and `progN` aliases for the addressed relay. Publish requests without the retain flag. The firmware ignores retained operation replays.

| Topic | Payload |
| --- | --- |
| `/dev/{uid}/automation/query` | Empty request to discover support and read current slot state. |
| `/dev/{uid}/automation/state` | Base64-encoded four little-endian `uint32` masks in order. Occupied rules, occupied programs, paused rules, paused programs. Bit 0 represents slot 0. The relay publishes this on query and after successful changes. |
| `/dev/{uid}/prop/{alias}/enabled` | ASCII `0` to pause or `1` to resume. An app can append `\|{token}\|{expected}` to correlate the response and compare the stored value before applying the change. |
| `/dev/{uid}/prop/{alias}/delete` | Empty payload, or ASCII `{token}\|{expected}` for a correlated, conditional delete. |
| `/dev/{uid}/prop/{alias}/lifecycle` | ASCII `{token}\|{status}\|{relayMask}\|{latchMask}`. The status is `ok`, `conflict`, or `rejected`. On success, the two eight-digit hexadecimal masks report outputs currently requested by automations or overrides. |

Use a 32-character lowercase hexadecimal request token. The expected value is the exact Base64 property value previously reported on `/value`. A changed definition produces `conflict`. For an uncorrelated command, the response token is empty. The app enables the lifecycle actions after receiving a supported state frame.

Pausing preserves the definition and slot across reboot. Editing a paused entry preserves its paused state. The relay records the definition and enabled state in the same NVS entry. Existing unmarked records load as enabled, and the `/desired` and `/value` encodings stay compatible. Resume resets rule evaluations and uses fresh telemetry. Programs evaluate their existing UTC schedule at the current time without replaying elapsed intervals.

Delete erases the persistent slot, clears its live definition and cached evaluations, and withdraws its output requests. Deleting a valid, already empty slot succeeds. A subsequent property query for the slot returns the usual vacant-slot NACK. The same operations never modify other properties, and existing output delays continue to govern physical switching.
