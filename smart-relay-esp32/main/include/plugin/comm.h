#pragma once

#include <string_view>

#include "esp_err.h"


namespace clab::plugins {


    typedef void (*comm_message_callback_t)(const char *topic, const char *payload, size_t payload_size);
    
    constexpr int comm_safe_max_packet_size { 1024 };

    /// @brief Starts up comm services.
    /// @return ESP_OK if success.
    esp_err_t comm_plugin();

    /// @brief Starts the MQTT broker locally.
    /// @return ESP_OK on success.
    esp_err_t comm_mqtt_broker_start();

    /// @brief Starts the MQTT client.
    /// @param is_local_broker if true connects to local broker
    /// @return ESP_OK on success.
    esp_err_t comm_mqtt_client_start(const char *broker_address, uint32_t broker_port);
    
    /// @brief Emit property message.
    /// @param topic of the message
    /// @param payload to send
    /// @param payload_size size of the payload
    /// @return ESP_OK on success.
    esp_err_t comm_pub_message(const char *topic, const uint8_t *payload, size_t payload_size);

    /// @brief Read the current I/O and publish a complete telemetry frame over MQTT.
    /// @param save_pulses Save the pulse counters when their persistence interval is due.
    /// @return ESP_OK on success.
    esp_err_t comm_pub_telemetry(bool save_pulses);

    /// @brief Register a topic subscription before starting the MQTT client.
    /// @param topic to subscribe
    /// @param callback to execute whenever topic message is received
    /// @return ESP_OK on success.
    esp_err_t comm_sub_message(const char *topic, comm_message_callback_t callback);

    /// @brief Match an MQTT topic against a subscription filter with wildcard levels.
    bool comm_topic_matches(std::string_view filter, std::string_view topic);

    /// @brief Starts accepting discovery requests.
    /// @return ESP_OK on success.
    esp_err_t comm_discovery_server_start();

    /// @brief Get server configuration from the network with a broadcast request.
    /// @param[out] address_buffer buffer for the advertised IPv4 address.
    /// @param[in] address_buffer_size capacity in bytes, at least 16 including the terminator.
    /// @param[out] port advertised TCP port in host byte order.
    /// @return ESP_OK on success or ESP_ERR_INVALID_RESPONSE for an unusable reply.
    /// @note Both outputs are updated only after the entire reply is validated.
    esp_err_t comm_discovery_request_server_info(char *address_buffer, size_t address_buffer_size, uint32_t *port);

    /// @brief Get the id of the DEVEUID of Modem.
    /// @return String i.e the DEVEUI.
    const char *comm_get_device_uid();

}
