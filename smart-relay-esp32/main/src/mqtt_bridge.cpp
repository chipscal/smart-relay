#include "plugin/mqtt_bridge.h"

#include "esp_log.h"

static const char *TAG = "mqtt_bridge";

#if CONFIG_MQTT_PROTOCOL_5 && CONFIG_MQTT_TRANSPORT_SSL && CONFIG_MBEDTLS_HAVE_TIME_DATE

#include <algorithm>
#include <atomic>
#include <cstring>
#include <memory>
#include <new>
#include <span>

#include "ble/broker_setup.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/queue.h"
#include "freertos/task.h"
#include "mbedtls/platform_util.h"
#include "mqtt_client.h"
#include "plugin/comm.h"
#include "plugin/network_time.h"

namespace clab::plugins {
    static constexpr int64_t MESSAGE_LIFETIME_US = 2000000;
    static constexpr TickType_t CONNECTION_TIMEOUT = pdMS_TO_TICKS(15000);
    static constexpr TickType_t RETRY_DELAY = pdMS_TO_TICKS(5000);
    static constexpr TickType_t POLL_INTERVAL = pdMS_TO_TICKS(250);
    static constexpr size_t TOPIC_CAPACITY = 128;
    static constexpr size_t QUEUE_DEPTH = 8;

    static constexpr esp_mqtt_topic_t local_topics[] = {
        {"/dev/+/telem", 0},
        {"/dev/+/prop/+/value", 0},
        {"/dev/+/cmd/+/ack", 0},
        {"/dev/+/cmd/+/nack", 0},
        {"/dev/+/automation/state", 0},
        {"/dev/+/prop/+/lifecycle", 0},
    };

    static constexpr esp_mqtt_topic_t remote_topics[] = {
        {"/dev/+/prop/+/desired", 0},
        {"/dev/+/prop/+/enabled", 0},
        {"/dev/+/prop/+/delete", 0},
        {"/dev/+/cmd/+/exec", 0},
        {"/dev/+/automation/query", 0},
    };

    enum link_state_t {
        CONNECTING,
        SUBSCRIBING,
        READY,
        FAILED
    };

    struct bridge_message_t {
        bool from_remote;
        size_t size;
        size_t received;
        int64_t expires_at;
        char topic[TOPIC_CAPACITY];
        char payload[comm_safe_max_packet_size];
    };

    struct bridge_session_t;

    struct bridge_side_t {
        bridge_session_t &session;
        const bool remote;
        std::atomic<link_state_t> state {CONNECTING};
        std::atomic<bool> connected {false};
        esp_mqtt_client_handle_t client = nullptr;
        bool started = false;
        int subscribe_id = -1;
        std::unique_ptr<bridge_message_t> incoming;
    };

    struct bridge_session_t {
        const uint32_t revision;
        const QueueHandle_t messages;
        bridge_side_t local {*this, false};
        bridge_side_t remote {*this, true};
    };

    static std::span<const esp_mqtt_topic_t> filters(const bridge_side_t &side) {
        return side.remote ? std::span<const esp_mqtt_topic_t>(remote_topics) :
                std::span<const esp_mqtt_topic_t>(local_topics);
    }

    static bool session_ready(const bridge_session_t &session) {
        return session.revision == broker_setup_remote_revision() && !broker_setup_restart_pending() &&
                session.local.state.load() == READY && session.remote.state.load() == READY;
    }

    static void receive_message(bridge_side_t &side, const esp_mqtt_event_t &event) {
        if (!session_ready(side.session) || event.retain || event.dup) {
            side.incoming.reset();
            return;
        }

        if (event.current_data_offset == 0) {
            side.incoming.reset();
            if (!event.topic || event.topic_len <= 0 || event.topic_len >= static_cast<int>(TOPIC_CAPACITY) ||
                    event.total_data_len < 0 || event.total_data_len > comm_safe_max_packet_size)
                return;

            const std::string_view topic(event.topic, event.topic_len);
            if (topic.find('\0') != topic.npos || topic.find_first_of("+#") != topic.npos ||
                    std::ranges::none_of(filters(side), [topic](const esp_mqtt_topic_t &filter) {
                        return comm_topic_matches(filter.filter, topic);
                    }))
                return;

            side.incoming.reset(new (std::nothrow) bridge_message_t);
            if (!side.incoming)
                return;
            auto &message = *side.incoming;
            message.from_remote = side.remote;
            message.size = event.total_data_len;
            message.received = 0;
            message.expires_at = esp_timer_get_time() + MESSAGE_LIFETIME_US;
            memcpy(message.topic, topic.data(), topic.size());
            message.topic[topic.size()] = '\0';
            message.payload[0] = '\0';
        }

        auto *message = side.incoming.get();
        if (!message)
            return;
        if (event.current_data_offset != static_cast<int>(message->received) ||
                event.total_data_len != static_cast<int>(message->size) || event.data_len < 0 ||
                static_cast<size_t>(event.data_len) > message->size - message->received ||
                (event.data_len != 0 && !event.data) || esp_timer_get_time() >= message->expires_at) {
            side.incoming.reset();
            return;
        }
        if (event.data_len != 0) {
            memcpy(message->payload + message->received, event.data, event.data_len);
            message->received += event.data_len;
        }
        if (message->received == message->size) {
            side.incoming.release();
            if (xQueueSend(side.session.messages, &message, 0) != pdTRUE)
                delete message;
        }
    }

    static int subscribe_to_source(const bridge_side_t &side) {
        static constexpr esp_mqtt5_subscribe_property_config_t remote_options {
            .no_local_flag = true,
            .retain_as_published_flag = true,
            .retain_handle = 2,
        };
        if (side.remote) {
            if (esp_mqtt5_client_set_subscribe_property(side.client, &remote_options) != ESP_OK)
                return -1;
        }

        const auto topics = filters(side);
        return esp_mqtt_client_subscribe_multiple(side.client, topics.data(), topics.size());
    }

    static void bridge_event(void *arg, esp_event_base_t, int32_t event_id, void *event_data) {
        auto &side = *static_cast<bridge_side_t *>(arg);
        const auto &event = *static_cast<esp_mqtt_event_handle_t>(event_data);
        switch (event_id) {
            case MQTT_EVENT_CONNECTED:
                side.connected.store(true);
                side.subscribe_id = subscribe_to_source(side);
                side.state.store(side.subscribe_id >= 0 ? SUBSCRIBING : FAILED);
                break;
            case MQTT_EVENT_SUBSCRIBED:
                if (side.state.load() != SUBSCRIBING || event.msg_id != side.subscribe_id)
                    break;
                if (event.data && event.data_len == static_cast<int>(filters(side).size()) &&
                        std::all_of(event.data, event.data + event.data_len, [](char result) { return result == 0; })) {
                    side.state.store(READY);
                } else {
                    ESP_LOGW(TAG, "%s broker rejected bridge subscriptions", side.remote ? "Remote" : "Local");
                    side.state.store(FAILED);
                }
                break;
            case MQTT_EVENT_DATA:
                receive_message(side, event);
                break;
            case MQTT_EVENT_ERROR:
                if (event.error_handle && event.error_handle->error_type == MQTT_ERROR_TYPE_TCP_TRANSPORT) {
                    ESP_LOGW(TAG, "%s bridge transport failed (TLS: 0x%x, certificate flags: 0x%x)",
                            side.remote ? "Remote" : "Local", event.error_handle->esp_tls_last_esp_err,
                            event.error_handle->esp_tls_cert_verify_flags);
                } else {
                    ESP_LOGW(TAG, "%s broker connection failed", side.remote ? "Remote" : "Local");
                }
                side.state.store(FAILED);
                break;
            case MQTT_EVENT_DISCONNECTED:
                side.connected.store(false);
                side.state.store(FAILED);
                break;
        }
    }

    static esp_err_t start_client(bridge_side_t &side, const esp_mqtt_client_config_t &config) {
        side.client = esp_mqtt_client_init(&config);
        if (!side.client)
            return ESP_ERR_NO_MEM;
        auto result = esp_mqtt_client_register_event(side.client, MQTT_EVENT_ANY, bridge_event, &side);
        if (result == ESP_OK) {
            result = esp_mqtt_client_start(side.client);
            side.started = result == ESP_OK;
            if (side.started)
                vTaskDelay(1); // Let the higher-priority ESP-MQTT task enter its run loop.
        }
        return result;
    }

    static void stop_client(bridge_side_t &side) {
        if (!side.client)
            return;

        if (side.started) {
            // ESP-MQTT stop can fail if a connected transport cannot send DISCONNECT.
            // Request a disconnect in its own task, which also handles a failed send.
            do {
                esp_mqtt_client_disconnect(side.client);
                vTaskDelay(1);
            } while (esp_mqtt_client_stop(side.client) != ESP_OK && side.connected.load());
        }
        esp_mqtt_client_destroy(side.client);
    }

    static void run_session(const broker_remote_profile_t::settings_t &profile, uint32_t revision,
            QueueHandle_t messages) {
        bridge_session_t session {revision, messages};
        char client_id[CONFIG_IOT_DEVICEUID_MAX_SIZE + sizeof("-bridge")];
        snprintf(client_id, sizeof(client_id), "%s-bridge", comm_get_device_uid());

        esp_mqtt_client_config_t local_config {};
        local_config.broker.address.hostname = "127.0.0.1";
        local_config.broker.address.port = CONFIG_MAIN_MQTT_BROKER_LISTEN_PORT;
        local_config.broker.address.transport = MQTT_TRANSPORT_OVER_TCP;
        local_config.credentials.client_id = client_id;
        local_config.session.keepalive = 20;
        local_config.network.timeout_ms = 3000;
        local_config.network.disable_auto_reconnect = true;
        local_config.task.priority = tskIDLE_PRIORITY + 3;
        auto result = start_client(session.local, local_config);

        if (result == ESP_OK) {
            auto remote_config = local_config;
            remote_config.broker.address.hostname = profile.host;
            remote_config.broker.address.port = profile.port;
            remote_config.broker.address.transport = MQTT_TRANSPORT_OVER_SSL;
            remote_config.broker.verification.certificate = profile.ca;
            remote_config.broker.verification.certificate_len = strlen(profile.ca) + 1;
            remote_config.broker.verification.common_name = profile.host;
            remote_config.session.protocol_ver = MQTT_PROTOCOL_V_5;
            remote_config.network.timeout_ms = 5000;
            if (profile.use_client_certificate) {
                remote_config.credentials.authentication.certificate = profile.identity;
                remote_config.credentials.authentication.certificate_len = strlen(profile.identity) + 1;
                remote_config.credentials.authentication.key = profile.secret;
                remote_config.credentials.authentication.key_len = strlen(profile.secret) + 1;
            } else {
                remote_config.credentials.username = profile.identity;
                remote_config.credentials.authentication.password = profile.secret;
            }
            result = start_client(session.remote, remote_config);
        }

        if (result == ESP_OK) {
            bool announced = false;
            const auto start = xTaskGetTickCount();
            while (session.revision == broker_setup_remote_revision() && !broker_setup_restart_pending() &&
                    session.local.state.load() != FAILED && session.remote.state.load() != FAILED) {
                if (session_ready(session)) {
                    if (!announced) {
                        ESP_LOGI(TAG, "Local and remote brokers connected. MQTT forwarding active");
                        announced = true;
                    }
                } else if (xTaskGetTickCount() - start >= CONNECTION_TIMEOUT) {
                    ESP_LOGW(TAG, "Timed out waiting for the bridge connections and subscriptions");
                    break;
                }

                bridge_message_t *packet;
                if (xQueueReceive(messages, &packet, POLL_INTERVAL) != pdTRUE)
                    continue;
                const std::unique_ptr<bridge_message_t> message(packet);
                if (!session_ready(session) || esp_timer_get_time() >= message->expires_at)
                    continue;
                auto &destination = message->from_remote ? session.local : session.remote;
                if (esp_mqtt_client_publish(destination.client, message->topic, message->payload, message->size, 0, 0) < 0) {
                    destination.state.store(FAILED);
                    ESP_LOGW(TAG, "Bridge publish failed. Reconnecting with a clean session");
                }
            }
            if (announced)
                ESP_LOGI(TAG, "MQTT forwarding stopped");
        } else {
            ESP_LOGW(TAG, "Cannot start the MQTT bridge clients: %s", esp_err_to_name(result));
        }

        // Stop both producers before releasing queued messages or TLS configuration buffers.
        stop_client(session.remote);
        stop_client(session.local);
        bridge_message_t *packet;
        while (xQueueReceive(messages, &packet, 0) == pdTRUE)
            delete packet;
    }

    static void bridge_task(void *) {
        const auto messages = xQueueCreate(QUEUE_DEPTH, sizeof(bridge_message_t *));
        if (!messages) {
            ESP_LOGW(TAG, "Cannot allocate the MQTT bridge queue");
            vTaskDelete(nullptr);
            return;
        }

        bool waiting_for_time = false;
        while (true) {
            if (!broker_setup_remote_enabled() || broker_setup_restart_pending()) {
                waiting_for_time = false;
                vTaskDelay(POLL_INTERVAL);
                continue;
            }
            if (!network_time_is_synchronized()) {
                if (!waiting_for_time) {
                    ESP_LOGI(TAG, "Waiting for synchronized UTC before connecting to the remote broker");
                    waiting_for_time = true;
                }
                vTaskDelay(POLL_INTERVAL);
                continue;
            }

            const auto revision = broker_setup_remote_revision();
            const std::unique_ptr<broker_remote_profile_t> profile(new (std::nothrow) broker_remote_profile_t);
            if (profile) {
                const auto result = broker_setup_load_remote_profile(*profile);
                if (result == ESP_OK && revision == broker_setup_remote_revision())
                    run_session(profile->settings, revision, messages);
                else if (result != ESP_OK && result != ESP_ERR_NOT_FOUND)
                    ESP_LOGW(TAG, "Cannot read the saved bridge profile: %s", esp_err_to_name(result));
                mbedtls_platform_zeroize(profile.get(), sizeof(*profile));
            } else {
                ESP_LOGW(TAG, "Cannot allocate the saved bridge profile");
            }

            const auto start = xTaskGetTickCount();
            while (revision == broker_setup_remote_revision() && xTaskGetTickCount() - start < RETRY_DELAY)
                vTaskDelay(POLL_INTERVAL);
        }
    }

    esp_err_t mqtt_bridge_start() {
        return xTaskCreate(bridge_task, "mqtt_bridge", 4096, nullptr, tskIDLE_PRIORITY + 1, nullptr) == pdPASS
                ? ESP_OK : ESP_ERR_NO_MEM;
    }
}

#else

esp_err_t clab::plugins::mqtt_bridge_start() {
    ESP_LOGW(TAG, "Remote bridge requires MQTT 5, MQTT TLS transport and Mbed TLS certificate expiry checks");
    return ESP_ERR_NOT_SUPPORTED;
}

#endif
