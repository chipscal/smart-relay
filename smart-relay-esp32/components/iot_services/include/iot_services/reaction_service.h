#pragma once

#include "esp_err.h"
#include <cstddef>
#include <cstdint>
#include <string_view>

namespace clab::iot_services {
    using reaction_action_handler_t = esp_err_t (*)(size_t slot, std::string_view target,
            std::string_view command, int64_t observed_us);

    struct reaction_state_t {
        uint32_t occupied;
        uint32_t paused;
    };

    /// @brief Restore Reaction definitions and subscribe to filtered local input transitions.
    esp_err_t reaction_init(reaction_action_handler_t handler);

    /// @brief Check whether an observed edge still belongs to the enabled definition in a slot.
    bool reaction_is_current(size_t slot, int64_t observed_us);

    /// @brief Read a consistent occupancy and pause snapshot. Bit 0 represents react0.
    reaction_state_t reaction_get_state();

    /// @brief Validate and persist a Base64 Reaction definition. Preserve its paused state on edits.
    esp_err_t reaction_save(size_t slot, std::string_view encoded);

    /// @brief Update the running Reaction after its lifecycle change has been persisted.
    void reaction_set_enabled(size_t slot, bool enabled);

    /// @brief Clear the running Reaction after its definition has been deleted from storage.
    void reaction_clear(size_t slot);
}
