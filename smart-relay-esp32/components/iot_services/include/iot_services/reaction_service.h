#pragma once

#include "esp_err.h"
#include <cstddef>
#include <string_view>

namespace clab::iot_services {
    /// @brief Restore Reaction definitions and subscribe to filtered local input transitions.
    esp_err_t reaction_init();

    /// @brief Validate and persist a Base64 Reaction definition. Preserve its paused state on edits.
    esp_err_t reaction_save(size_t slot, std::string_view encoded);

    /// @brief Update the running Reaction after its lifecycle change has been persisted.
    void reaction_set_enabled(size_t slot, bool enabled);

    /// @brief Clear the running Reaction after its definition has been deleted from storage.
    void reaction_clear(size_t slot);
}
