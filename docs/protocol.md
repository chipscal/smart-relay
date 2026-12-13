# Device protocol

This reference describes messages exchanged by the app and firmware over the network and Bluetooth. The [architecture](architecture.md) describes the device roles.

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
| `/dev/{uid}/cmd/{command}/exec` | App or firmware | Built-in commands use a Base64-encoded 32-bit timestamp in Unix seconds followed by optional command data. See [timed output commands](#timed-output-commands) for the `custom` format. |
| `/dev/{uid}/cmd/{command}/ack` | Firmware | Built-in commands acknowledge with a Base64-encoded copy of the command timestamp. The `custom` command acknowledges with its invocation ID and status. |
| `/dev/{uid}/cmd/{command}/nack` | Firmware | Built-in commands return a Base64-encoded copy of the command timestamp. The `custom` command returns its invocation ID and rejection status. |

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

`MAIN_LOOP_INTERVAL_MILLIS` controls periodic publishing. Relay or latch changes, filtered digital input changes, and changes in accepted pulse counts wake the same network task. The network task publishes a fresh snapshot and retries after a failure at the control interval. Both paths include the timestamp field, I/O report, and model name. On a zero timestamp, the app uses receipt time for the readings and reports that it is waiting for the relay clock in the program editor.

The I/O sampler runs every 10 ms and starts from the current input levels and restored pulse counts. Digital levels use board polarity and require the stability interval set by `CONFIG_IOT_DIGITAL_DEBOUNCE_MS` before updating telemetry or evaluating a Reaction. The default is 80 ms for both edges. A sampling gap longer than two periods restarts the stability check. Pulse counts retain the configured per-channel filter and are compared as unsigned 16-bit counters, including when a counter wraps. The pulse filter governs the count even on a pin also reported as a digital input.

A frame carries the latest snapshot. Multiple changes during report generation, MQTT blockage, or reconnect can coalesce. A short digital transition may be missed between samples or filtered out. QoS 0 can lose complete reports. The firmware does not queue a history of input transitions for replay.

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

The override editor reads the applied masks before enabling changes and waits for a matching `/value` when saving. The firmware validates the complete record and the board output masks, commits the record to NVS, then applies both masks together and echoes the write. A rejected write leaves the current override in effect. At boot, a missing or invalid record leaves all manual requests cleared. An output can stay on after the override is released if a rule or program still requests it.

The app checks the program slot before publishing to `/desired`. The firmware accepts a supported slot, an end after start, a positive duration, and at least one output supported by the board. It stores the Base64 payload in NVS, applies the program, and sends the applied value on `/value`. It loads stored programs into the control loop at startup. See [the property handler](../smart-relay-esp32/main/src/control.cpp), [the control service](../smart-relay-esp32/components/iot_services/src/ctrl_service.cpp), and [firmware formats](../smart-relay-esp32/components/iot_services/include/iot_services/comm_api.h).

Program records contain `{start,end,duration,idle}[outputs]`. Start and end are UTC Unix timestamps. Duration and idle are in seconds. The four fields are unsigned 32-bit decimal integers. Each output must be a relay or latch index supported by the board. The firmware validates this format on write and when reading a stored record. The program can request outputs from start inclusive to end exclusive. It first requests its outputs at start and stops at start plus duration, or at end if end comes first. With zero idle it runs once. With positive idle the cycle repeats every duration plus idle seconds measured from start. The first idle second is exactly at the duration boundary of each cycle. Zero duration never requests an output. I/O delays, rule requests, and overrides still affect the physical output.

The app edits and displays start and end in the current local time zone and converts those times to UTC for the wire. It rejects a newly selected local time that is skipped or occurs twice during a clock change. An unchanged saved time keeps its original UTC timestamp, including seconds.

### Reactions

Reactions use separate aliases `react0` through the limit reported by `react_limits`. The capability reply is three Base64-encoded bytes in order: format version, slot count, and condition count. Version 1 supports edge matching and version 2 adds custom command actions. The dimensions come from `CONFIG_IOT_REACTION_MAX` and `CONFIG_IOT_REACTION_SIZE`, which default to eight Reactions and four conditions per Reaction.

A version 1 test definition is a Base64-encoded body of the form `{d[0]^;;;}`. Keep exactly the reported number of semicolon-separated condition slots, including empty slots. Each definition has one local digital edge, written `^` for rising or `v` for falling, without a threshold or target UID. Other populated slots can check the local digital level at the time of the edge using `=0`, `=1`, `!0`, or `!1`, without a target UID. For example, `{d[0]^;d[1]=1;;}` matches a rise on the first input if the second input is high in that same filtered snapshot.

Use the existing desired/value query flow and property lifecycle topics to configure, pause, resume, or delete a Reaction. Append a command alias after the closing brace to execute it locally, for example `{d[0]^;;;}custom0`. The local action uses the saved command and works without MQTT. Append a comma and the target UID to invoke it through the broker, for example `{d[0]^;;;}custom0,<target-uid>`. The alias must be `custom0` through `custom7` and the target UID must match the relay UID format, `R1` followed by twelve uppercase hexadecimal digits. Definitions with an empty action still produce a match log. The existing `ruleX` records keep their steady local output actions and reject custom command actions.

Query `react_state` to read the current slot status. The relay publishes `/dev/{uid}/prop/react_state/value` as two Base64-encoded little-endian `uint32` masks in order. The first mask contains occupied slots and the second contains paused slots. Bit 0 represents `react0`. The relay also publishes this snapshot after a successful Reaction save or lifecycle operation. Definition replies keep their existing format. The app offers pause and resume once the relay reports state.

The sampler establishes initial filtered levels and enqueues later changes directly on the same board. Events observed before a definition was edited or re-enabled are ignored for that definition. MQTT telemetry is outside the edge path. If the event queue fills, the firmware drops new transitions and logs the count.

Each matching edge can produce one command without a Reaction cooldown. A remote action uses the timed command MQTT contract with a fresh invocation ID, QoS 0, and retention off. The sender drops remote actions that are older than two seconds, were observed outside the current MQTT session, or were invalidated by an edit or lifecycle change before sending. A missing target or a rejected command does not trigger a retry. The target's regular busy and duration rules still apply.

### Timed output commands

Query `custom_limits` using the regular property query. A supporting relay returns Base64 for ten bytes in this order: protocol version `uint8` (1), slot count `uint8` (8), minimum duration `uint32`, and maximum duration `uint32`. Durations are little-endian milliseconds. The minimum is one scheduler tick rounded up to whole milliseconds (10 ms at 100 Hz). The maximum is 60,000 ms.

Use aliases `custom0` through `custom7` with the usual `/desired`, `/value`, and query topics. The definition is exactly six bytes before Base64 encoding: ASCII `r` or `l` for relay or latch, its zero-based `uint8` output index, and its `uint32` little-endian duration. For example, `cgD6AAAA` configures relay 0 for 250 ms. Only installed outputs are valid. A query for an unused slot or out-of-range alias returns the usual query NACK. A write is echoed after successful storage. A failed write leaves the previous definition available.

Query `custom_delete` for deletion support. A supporting relay returns `AQ==` (version 1) and keeps the `custom_limits` format unchanged. Publish a non-retained request to `/dev/{uid}/prop/customN/delete` with `{token}|{expected}`, using a 32-character lowercase hexadecimal token and the exact Base64 definition reported on `/value`. The reply on the slot's `/lifecycle` topic uses the existing result format with zero output masks. A mismatched definition returns `conflict`, and a slot already vacant returns `ok`. An accepted delete frees only the definition and leaves already accepted timed requests with their original deadlines. Reactions resolve the command alias when they run, so a deleted command is unavailable until a definition is saved in that slot again.

Send a non-retained QoS 0 message to `/dev/{targetUID}/cmd/custom/exec` with ASCII payload `{invocationID}|{alias}`. Use a fresh, random 32-character lowercase hexadecimal invocation ID for each intended execution. The same format is used by the app and other relays and works before clock synchronization. The reply is `{invocationID}|{status}`:

| Topic suffix | Status | Meaning |
| --- | --- | --- |
| `ack` | `accepted` | A timed output request was queued. |
| `ack` | `duplicate` | This ID was previously accepted and produced no new request. |
| `nack` | `invalid` | The slot alias or stored definition is invalid or unavailable. |
| `nack` | `busy` | The output already has a queued or active timed request, or the latch is unavailable while refreshing or after a driver failure. |
| `nack` | `duplicate-rejected` | This ID was previously rejected and produced no new request. |
| `nack` | `capacity` | The receiver has no space to remember a new ID at this time. Treat this as a rejection. |

The relay remembers up to 64 processed IDs for 60 seconds without evicting an unexpired ID. This cache survives MQTT reconnects within a boot. A payload without a valid ID and separator gets no reply. Timed commands require the relay's MQTT 5 support so both live retained publishes and retained subscription replays can be ignored. The receiver uses a clean session and does not queue timed requests from prior sessions.

The output task combines fixed requests from rules, programs, and overrides with timed requests. A low relay starts its hold when its output turns on. A low latch starts its hold when the positive strobe ends. An output that is already high starts its hold when the output task takes the request. It stays high without another positive strobe. The task uses monotonic deadlines and releases only the timed request at expiry. Fixed requests can keep the output on. Start and stop delays apply at physical transitions. An acknowledgment reports request acceptance.

The output task schedules the start and end of each latch strobe and continues to service relay deadlines while a strobe is active. The latch driver uses the board's strobe duration for both polarities. A reboot restores saved definitions. It drops active timed requests and excludes the outputs they alone requested from the managed-restart snapshot.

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
## MQTT setup over BLE

The Wi-Fi provisioning service `fc5820b0-0d4a-4873-9022-1de995f67110` exposes MQTT setup at `fc5820b0-0d4a-4873-9022-1de995f67114`. Reads and writes require an authenticated, encrypted 128-bit BLE connection after initial Wi-Fi provisioning and PIN rotation.

Use writes with response. Each write contains a two-byte little-endian offset followed by 1–18 bytes from the frame. Start at offset zero and increase the offset by the number of frame bytes sent. A new offset-zero write replaces an unfinished upload. Disconnecting discards unfinished uploads.

Every frame starts with version byte `1` and an operation byte.

| Operation | Value | Frame data following the operation |
| --- | --- | --- |
| Disable remote profile | `0` | None |
| Save remote profile with MQTT credentials | `1` | TLS profile with username and password |
| Save remote profile with a client certificate | `2` | TLS profile with client certificate and private key |
| Save local client role | `3` | None |
| Save local broker role | `4` | None |
| Request a managed restart | `5` | None |

A TLS profile has five little-endian 16-bit integers in order. These are the nonzero TCP port and the byte lengths of the host, CA certificate, identity, and secret. Then append those four fields in the same order, each followed by a NUL byte excluded from its length. Embedded NUL bytes are invalid. The host is an ASCII DNS name or IP literal, up to 253 bytes. The CA certificate, client certificate, and unencrypted private key are PEM, up to 2,048 bytes each. A username and password are each limited to 255 bytes. TLS profiles can be saved once the local broker role has been selected, including before the restart that activates it.

Read status after each complete frame. The response has five bytes in order.

| Byte | Meaning |
| --- | --- |
| 0 | Version `1` |
| 1 | `0` ready, `1` receiving, `2` applying, `3` saved, `4` invalid, `5` resource/storage failure, or `6` restart accepted |
| 2 | Saved local role, `0` client or `1` broker |
| 3 | Local role loaded at boot, `0` client or `1` broker |
| 4 | Saved remote authentication mode, `0` disabled, `1` MQTT credentials, or `2` client certificate |

Wait for `3` before requesting a restart to apply a role change. Send hex `00 00 01 05` and read status `6` to confirm that the relay accepted it. The relay leaves a short window to read that status before calling the existing managed restart procedure. Scan again once it has restarted. The firmware checks the profile format, CA certificate, and client certificate/key pairing before saving the profile in a single NVS record. A malformed or incomplete write leaves the previous profile intact. BLE reports the saved mode. The serial log reports the live bridge connection.

## Firmware update over BLE

The update service uses UUID `d6f1d96d-594c-4c53-b1c6-144a1dfde6d8`. Both characteristics require encrypted, authenticated LE Secure Connections with a 16-byte key. The relay must already have an individual BLE PIN from first setup. Multibyte fields are little-endian. The app checks protocol version 3 before sending anything. When updating a relay with older firmware, install a compatible image and rollback-enabled bootloader over USB first.

| Characteristic | UUID | Wire values |
| --- | --- | --- |
| Control | `7ad671aa-21c0-46a4-b722-270e3ae3d830` | Read 11 bytes in order: protocol version `uint8`, transfer state `uint8` (0 idle, 1 receiving, 2 restarting), next slot subtype `uint8` (`0xff` if unavailable), maximum data bytes per block `uint16`, slot capacity `uint32`, and ESP chip ID `uint16`. Write `0x01` followed by image size as `uint32` to begin, `0x02` to finalize, or `0x03` to cancel. |
| Image data and boot result | `23408888-1f40-4cd8-9b89-ca8d45f8a5b0` | Write a `uint32` image offset followed by image bytes, using the reported block size as the upper limit. The final block contains its actual length. Read 21 bytes for the boot result. Byte 0 is protocol version 3, bytes 1–10 describe the running image, and bytes 11–20 describe the most recent rejected image. Each record contains the partition subtype, state (0 unavailable, 1 accepted, 2 rejected or aborted), and the first eight bytes of the image descriptor's ELF SHA-256. An unavailable record uses subtype `0xff`. |

Use writes with response. Acknowledgment of a data write means the contiguous block was written to the inactive OTA partition. A cancel, disconnect before finalization, or invalid block leaves the current boot selection intact. Finalization checks the full image and the application name before selecting the new slot. After the relay reboots, the app reconnects by UID and uses the intended slot and image fingerprint to verify the boot result. If it cannot establish that result, it reports an unconfirmed update.

## Remote MQTT forwarding

The relay in the active broker role bridges its loopback broker to the configured MQTT 5 TLS listener. The remote connection starts after SNTP provides valid UTC. It verifies the configured CA, the server name in the profile and the certificate validity period. A saved profile change takes effect without restarting while the relay is in the broker role.

| Direction | Subscribed topic filters |
| --- | --- |
| Local to remote | `/dev/+/telem`, `/dev/+/prop/+/value`, `/dev/+/cmd/+/ack`, `/dev/+/cmd/+/nack`, `/dev/+/automation/state`, `/dev/+/prop/+/lifecycle` |
| Remote to local | `/dev/+/prop/+/desired`, `/dev/+/prop/+/enabled`, `/dev/+/prop/+/delete`, `/dev/+/cmd/+/exec`, `/dev/+/automation/query` |

Original topic and payload bytes are forwarded at QoS 0 with retention off. The bridge drops retained deliveries and duplicates marked by the source broker. It accepts payloads up to 1,024 bytes and topic names up to 127 bytes. The in-memory queue is bounded and messages expire after two seconds. Disconnects and profile changes discard pending messages. Bridge clients use clean sessions, so commands published during an outage are not replayed after reconnect.
