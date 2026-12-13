#include "plugin/custom_commands.h"
#include "plugin/comm.h"
#include "iot_services/ctrl_service.h"
#include "iot_services/reaction_service.h"
#include "iot_services/storage_service.h"

#include "esp_log.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "mbedtls/base64.h"
#include "nvs.h"

#include <algorithm>
#include <array>
#include <cstdio>
#include <mutex>

namespace clab::plugins {
    using namespace clab::iot_services;

    static const char *TAG = "custom_commands";
    static constexpr uint8_t slot_count = 8;
    static constexpr uint8_t protocol_version = 1;
    static constexpr size_t definition_size = 6;
    static constexpr size_t encoded_definition_size = 8;
    static constexpr size_t invocation_id_size = 32;
    static constexpr uint32_t minimum_duration_ms = (1000 + configTICK_RATE_HZ - 1) / configTICK_RATE_HZ;
    static constexpr uint32_t maximum_duration_ms = 60000;
    static constexpr int64_t deduplication_us = 60000000;
    static std::mutex definition_mutex;

    struct custom_definition_t {
        port_def_t output;
        uint32_t   duration_ms;
    };

    struct invocation_t {
        std::array<char, invocation_id_size> id;
        int64_t                              expires_us;
        bool                                 accepted;
    };

    // The MQTT task serializes all reads and writes to the invocation cache.
    static std::array<invocation_t, 64> invocations;

    static bool valid_alias(std::string_view alias) {
        return alias.size() == 7 && alias.starts_with("custom") &&
                alias.back() >= '0' && alias.back() < '0' + slot_count;
    }

    static void write_le32(uint8_t *output, uint32_t value) {
        for (size_t k = 0; k < sizeof(value); ++k)
            output[k] = static_cast<uint8_t>(value >> (8 * k));
    }

    static bool decode_definition(std::string_view payload, custom_definition_t &definition) {
        uint8_t bytes[definition_size];
        size_t size;
        if (payload.size() != encoded_definition_size ||
                mbedtls_base64_decode(bytes, sizeof(bytes), &size,
                        reinterpret_cast<const uint8_t *>(payload.data()), payload.size()) != 0 ||
                size != sizeof(bytes))
            return false;

        const auto output = static_cast<port_type_t>(bytes[0]);
        const auto index = bytes[1];
        uint32_t duration_ms = 0;
        for (size_t k = 0; k < sizeof(duration_ms); ++k)
            duration_ms |= static_cast<uint32_t>(bytes[2 + k]) << (8 * k);

        if (!((output == RELAY && index < io_n_relay) || (output == LATCH && index < io_n_latch)) ||
                duration_ms < minimum_duration_ms || duration_ms > maximum_duration_ms)
            return false;

        definition = {{output, index}, duration_ms};
        return true;
    }

    esp_err_t custom_command_save(std::string_view alias, std::string_view payload) {
        custom_definition_t definition;
        if (!valid_alias(alias) || !decode_definition(payload, definition))
            return ESP_ERR_INVALID_ARG;

        char key[8] = {};
        alias.copy(key, alias.size());
        const std::lock_guard lock(definition_mutex);
        return storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE, key, payload.data(), payload.size());
    }

    esp_err_t custom_command_delete(std::string_view alias, std::string_view expected) {
        if (!valid_alias(alias) || expected.size() != encoded_definition_size)
            return ESP_ERR_INVALID_ARG;

        char key[8] = {};
        alias.copy(key, alias.size());
        char stored[encoded_definition_size];
        size_t size = 0;
        const std::lock_guard lock(definition_mutex);
        const auto result = storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, key, stored, sizeof(stored), &size);
        if (result == ESP_ERR_NVS_NOT_FOUND)
            return ESP_OK;
        if (result != ESP_OK)
            return result;
        if (expected != std::string_view(stored, size))
            return ESP_ERR_INVALID_STATE;

        return storage_db_remove(CONFIG_IOT_IO_STORAGE_NAMESPACE, key);
    }

    static esp_err_t read_definition(std::string_view alias, uint8_t *buffer, size_t capacity,
            size_t &size, custom_definition_t &definition) {
        if (!valid_alias(alias))
            return ESP_ERR_NVS_NOT_FOUND;

        char key[8] = {};
        alias.copy(key, alias.size());
        const auto result = storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, key,
                reinterpret_cast<char *>(buffer), capacity, &size);
        if (result != ESP_OK)
            return result;

        if (!decode_definition({reinterpret_cast<const char *>(buffer), size}, definition))
            return ESP_ERR_INVALID_RESPONSE;
        return ESP_OK;
    }

    esp_err_t custom_command_read(std::string_view alias, uint8_t *buffer, size_t capacity, size_t &size) {
        if (alias == "custom_limits") {
            uint8_t limits[10] = {protocol_version, slot_count};
            write_le32(limits + 2, minimum_duration_ms);
            write_le32(limits + 6, maximum_duration_ms);
            return mbedtls_base64_encode(buffer, capacity, &size, limits, sizeof(limits)) == 0 ? ESP_OK : ESP_FAIL;
        }
        if (alias == "custom_delete") {
            const uint8_t version = 1;
            return mbedtls_base64_encode(buffer, capacity, &size, &version, sizeof(version)) == 0 ? ESP_OK : ESP_FAIL;
        }

        custom_definition_t definition;
        return read_definition(alias, buffer, capacity, size, definition);
    }

    static void reply(std::string_view id, const char *status, bool ack) {
        char topic[64];
        char payload[64];
        std::snprintf(topic, sizeof(topic), "/dev/%s/cmd/custom/%s", comm_get_device_uid(), ack ? "ack" : "nack");
        const auto size = std::snprintf(payload, sizeof(payload), "%.*s|%s", static_cast<int>(id.size()), id.data(), status);
        if (comm_pub_message(topic, reinterpret_cast<const uint8_t *>(payload), size) != ESP_OK)
            ESP_LOGW(TAG, "Unable to publish custom command result");
    }

    static const char *run_command(std::string_view alias) {
        uint8_t stored[encoded_definition_size];
        size_t size = 0;
        custom_definition_t definition;
        const std::lock_guard lock(definition_mutex);
        if (read_definition(alias, stored, sizeof(stored), size, definition) != ESP_OK)
            return "invalid";
        return ctrl_start_timed_output(definition.output, definition.duration_ms) == ESP_OK ? "accepted" : "busy";
    }

    esp_err_t custom_command_dispatch(size_t reaction_slot, std::string_view target, std::string_view alias,
            int64_t observed_us) {
        if (!target.empty())
            return comm_queue_reaction_command(reaction_slot, target, alias, observed_us);
        if (!reaction_is_current(reaction_slot, observed_us))
            return ESP_ERR_INVALID_STATE;

        const std::string_view status = run_command(alias);
        ESP_LOGI(TAG, "react%u local %.*s: %.*s", static_cast<unsigned>(reaction_slot),
                static_cast<int>(alias.size()), alias.data(), static_cast<int>(status.size()), status.data());
        return status == "accepted" ? ESP_OK : ESP_FAIL;
    }

    void custom_command_execute(std::string_view payload) {
        if (payload.size() <= invocation_id_size || payload[invocation_id_size] != '|')
            return;

        const auto id = payload.substr(0, invocation_id_size);
        if (!std::all_of(id.begin(), id.end(), [](char character) {
                return (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f');
            }))
            return;

        invocation_t *available = nullptr;
        const auto now = esp_timer_get_time();
        for (auto &entry : invocations) {
            if (entry.expires_us <= now) {
                if (!available)
                    available = &entry;
            } else if (std::equal(id.begin(), id.end(), entry.id.begin())) {
                reply(id, entry.accepted ? "duplicate" : "duplicate-rejected", entry.accepted);
                return;
            }
        }

        if (!available) {
            reply(id, "capacity", false);
            return;
        }

        const auto alias = payload.substr(invocation_id_size + 1);
        const auto status = run_command(alias);
        const bool accepted = std::string_view(status) == "accepted";

        std::copy(id.begin(), id.end(), available->id.begin());
        available->expires_us = esp_timer_get_time() + deduplication_us;
        available->accepted = accepted;
        reply(id, status, accepted);
    }
}
