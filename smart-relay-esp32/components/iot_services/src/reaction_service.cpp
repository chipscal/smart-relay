#include "iot_services/reaction_service.h"
#include "iot_services/comm_api.h"
#include "iot_services/ctrl_service.h"
#include "iot_services/io_service.h"
#include "iot_services/storage_service.h"

#include "esp_log.h"
#include "esp_timer.h"
#include "freertos/queue.h"
#include "freertos/semphr.h"
#include "mbedtls/base64.h"
#include "nvs.h"

#include <array>
#include <atomic>
#include <cstdio>

namespace clab::iot_services {
    static const char *TAG = "reactions";
    static constexpr size_t event_queue_size = 16;

    static_assert(CONFIG_IOT_REACTION_SIZE >= 1 && CONFIG_IOT_REACTION_SIZE <= RULE_MAX_CONDITIONS);
    static_assert(CONFIG_IOT_REACTION_MAX >= 1 && CONFIG_IOT_REACTION_MAX <= RULE_MAX_SLOTS);

    struct reaction_t {
        unary_rule_t<CONFIG_IOT_DEVICEUID_MAX_SIZE> conditions[CONFIG_IOT_REACTION_SIZE];
        int64_t armed_after_us;
        char    target[CONFIG_IOT_DEVICEUID_MAX_SIZE + 1];
        char    command[8];
        bool    enabled;
        bool    configured;
    };

    struct digital_transition_t {
        uint32_t rising;
        uint32_t falling;
        uint32_t levels;
        int64_t  observed_us;
    };

    static std::array<reaction_t, CONFIG_IOT_REACTION_MAX> reactions;
    static SemaphoreHandle_t reaction_mutex;
    static QueueHandle_t transition_queue;
    static std::atomic<uint32_t> dropped_transitions;
    static reaction_action_handler_t action_handler;

    static bool decode_action(std::string_view action, reaction_t &reaction) {
        if (action.empty())
            return true;

        const auto separator = action.find(',');
        const auto alias = action.substr(0, separator);
        if (alias.size() != 7 || !alias.starts_with("custom") || alias.back() < '0' || alias.back() > '7')
            return false;

        if (separator != action.npos) {
            const auto target = action.substr(separator + 1);
            if (target.size() != 14 || target.size() > CONFIG_IOT_DEVICEUID_MAX_SIZE || !target.starts_with("R1") ||
                    target.substr(2).find_first_not_of("0123456789ABCDEF") != target.npos)
                return false;
            target.copy(reaction.target, target.size());
        }

        alias.copy(reaction.command, alias.size());
        return true;
    }

    static esp_err_t decode_reaction(std::string_view encoded, reaction_t &reaction) {
        uint8_t buffer[RULE_TEXT_MAX_SIZE];
        size_t size;
        if (encoded.size() > RULE_BASE64_MAX_SIZE || mbedtls_base64_decode(buffer, sizeof(buffer), &size,
                reinterpret_cast<const uint8_t *>(encoded.data()), encoded.size()) != 0)
            return ESP_ERR_INVALID_ARG;

        const std::string_view text(reinterpret_cast<const char *>(buffer), size);
        const auto close = text.find('}');
        if (text.size() < 3 || text.front() != '{' || close == text.npos ||
                !decode_action(text.substr(close + 1), reaction))
            return ESP_ERR_INVALID_ARG;

        const auto result = parse_rule_conditions(text.substr(1, close - 1), reaction.conditions, true);
        if (result != ESP_OK)
            return result;

        size_t edges = 0;
        for (const auto &condition : reaction.conditions) {
            if (condition.op == NOPE)
                continue;
            if (condition.port.type != DIGITAL || condition.port.index >= io_n_digital)
                return ESP_ERR_INVALID_ARG;
            if (condition.op == RISING || condition.op == FALLING)
                ++edges;
            else if ((condition.op != EQ && condition.op != NEQ) || (condition.value != 0 && condition.value != 1))
                return ESP_ERR_INVALID_ARG;
        }
        reaction.configured = edges == 1;
        return reaction.configured ? ESP_OK : ESP_ERR_INVALID_ARG;
    }

    static bool matches(const reaction_t &reaction, const digital_transition_t &transition) {
        if (!reaction.enabled || transition.observed_us <= reaction.armed_after_us)
            return false;

        for (const auto &condition : reaction.conditions) {
            if (condition.op == NOPE)
                continue;
            const auto bit = uint32_t{1} << condition.port.index;
            const bool high = (transition.levels & bit) != 0;
            if ((condition.op == RISING && (transition.rising & bit) == 0) ||
                    (condition.op == FALLING && (transition.falling & bit) == 0) ||
                    (condition.op == EQ && high != (condition.value != 0)) ||
                    (condition.op == NEQ && high == (condition.value != 0)))
                return false;
        }
        return true;
    }

    static void queue_transition(uint32_t rising, uint32_t falling, uint32_t levels, int64_t observed_us) {
        const digital_transition_t transition {rising, falling, levels, observed_us};
        if (xQueueSend(transition_queue, &transition, 0) != pdTRUE)
            dropped_transitions.fetch_add(1, std::memory_order_relaxed);
    }

    static void reaction_task(void *) {
        digital_transition_t transition;
        while (true) {
            if (xQueueReceive(transition_queue, &transition, portMAX_DELAY) != pdTRUE)
                continue;

            for (size_t k = 0; k < reactions.size(); ++k) {
                char target[sizeof(reaction_t::target)];
                char command[sizeof(reaction_t::command)];
                xSemaphoreTake(reaction_mutex, portMAX_DELAY);
                const auto &reaction = reactions[k];
                const bool matched = matches(reaction, transition);
                if (matched) {
                    memcpy(target, reaction.target, sizeof(target));
                    memcpy(command, reaction.command, sizeof(command));
                }
                xSemaphoreGive(reaction_mutex);
                if (!matched)
                    continue;

                ESP_LOGI(TAG, "react%u matched a local digital edge", static_cast<unsigned>(k));
                if (command[0] != '\0') {
                    const auto result = action_handler(k, target, command, transition.observed_us);
                    if (result != ESP_OK)
                        ESP_LOGW(TAG, "react%u action skipped: %s", static_cast<unsigned>(k), esp_err_to_name(result));
                }
            }

            const auto dropped = dropped_transitions.exchange(0, std::memory_order_relaxed);
            if (dropped != 0)
                ESP_LOGW(TAG, "Dropped %lu local transitions while the queue was full", static_cast<unsigned long>(dropped));
        }
    }

    esp_err_t reaction_init(reaction_action_handler_t handler) {
        if (!handler)
            return ESP_ERR_INVALID_ARG;
        action_handler = handler;
        reaction_mutex = xSemaphoreCreateMutex();
        if (!reaction_mutex)
            return ESP_ERR_NO_MEM;
        transition_queue = xQueueCreate(event_queue_size, sizeof(digital_transition_t));
        if (!transition_queue) {
            vSemaphoreDelete(reaction_mutex);
            return ESP_ERR_NO_MEM;
        }

        for (size_t k = 0; k < reactions.size(); ++k) {
            char alias[16];
            std::snprintf(alias, sizeof(alias), "react%u", static_cast<unsigned>(k));
            char record[RULE_BASE64_MAX_SIZE + 1];
            size_t size;
            const auto result = storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, alias, record, sizeof(record), &size);
            if (result != ESP_OK)
                continue;
            const bool paused = size != 0 && record[0] == automation_paused_prefix;
            reaction_t candidate {};
            if (decode_reaction({record + paused, size - paused}, candidate) == ESP_OK) {
                candidate.enabled = !paused;
                reactions[k] = candidate;
            } else {
                ESP_LOGW(TAG, "Ignoring invalid stored %s", alias);
            }
        }

        if (xTaskCreate(reaction_task, "reactions", 3072, nullptr, tskIDLE_PRIORITY + 1, nullptr) != pdPASS) {
            vQueueDelete(transition_queue);
            vSemaphoreDelete(reaction_mutex);
            return ESP_ERR_NO_MEM;
        }
        io_set_digital_edge_listener(queue_transition);
        return ESP_OK;
    }

    bool reaction_is_current(size_t slot, int64_t observed_us) {
        if (slot >= reactions.size())
            return false;
        xSemaphoreTake(reaction_mutex, portMAX_DELAY);
        const auto &reaction = reactions[slot];
        const bool current = reaction.enabled && observed_us > reaction.armed_after_us;
        xSemaphoreGive(reaction_mutex);
        return current;
    }

    reaction_state_t reaction_get_state() {
        reaction_state_t state {};
        xSemaphoreTake(reaction_mutex, portMAX_DELAY);
        for (size_t k = 0; k < reactions.size(); k++) {
            if (!reactions[k].configured)
                continue;
            const auto bit = uint32_t{1} << k;
            state.occupied |= bit;
            if (!reactions[k].enabled)
                state.paused |= bit;
        }
        xSemaphoreGive(reaction_mutex);
        return state;
    }

    esp_err_t reaction_save(size_t slot, std::string_view encoded) {
        reaction_t candidate {};
        if (slot >= reactions.size() || decode_reaction(encoded, candidate) != ESP_OK)
            return ESP_ERR_INVALID_ARG;

        char alias[16];
        std::snprintf(alias, sizeof(alias), "react%u", static_cast<unsigned>(slot));
        char record[RULE_BASE64_MAX_SIZE + 1];
        size_t size;
        auto result = storage_db_get(CONFIG_IOT_IO_STORAGE_NAMESPACE, alias, record, sizeof(record), &size);
        if (result != ESP_OK && result != ESP_ERR_NVS_NOT_FOUND)
            return result;

        const bool paused = result == ESP_OK && size != 0 && record[0] == automation_paused_prefix;
        record[0] = automation_paused_prefix;
        encoded.copy(record + 1, encoded.size());
        result = storage_db_set(CONFIG_IOT_IO_STORAGE_NAMESPACE, alias, record + !paused, encoded.size() + paused);
        if (result != ESP_OK)
            return result;

        xSemaphoreTake(reaction_mutex, portMAX_DELAY);
        candidate.enabled = !paused;
        candidate.armed_after_us = esp_timer_get_time();
        reactions[slot] = candidate;
        xSemaphoreGive(reaction_mutex);
        return ESP_OK;
    }

    void reaction_set_enabled(size_t slot, bool enabled) {
        xSemaphoreTake(reaction_mutex, portMAX_DELAY);
        reactions[slot].enabled = enabled && reactions[slot].configured;
        reactions[slot].armed_after_us = esp_timer_get_time();
        xSemaphoreGive(reaction_mutex);
    }

    void reaction_clear(size_t slot) {
        xSemaphoreTake(reaction_mutex, portMAX_DELAY);
        reactions[slot] = {};
        xSemaphoreGive(reaction_mutex);
    }
}
