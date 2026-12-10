#include "iot_services/comm_api.h"

#include "esp_log.h"

static const char *TAG = "iot_services::comm_api";


namespace clab::iot_services {
    
    dev_status_t::dev_status_t(const uint8_t *buffer, size_t buffer_size) {
        _data_buffer = buffer;
        _data_size = buffer_size;
    }

    esp_err_t dev_program_t::parse_from(std::string_view program) {
        while (!program.empty() && program.back() == '\0')
            program.remove_suffix(1);

        if (program.size() < 4 || program.size() > PROGRAM_TEXT_MAX_SIZE ||
                program.front() != '{' || program.back() != ']')
            return ESP_ERR_INVALID_ARG;

        const auto close = program.find('}');
        if (close == program.npos || close + 2 >= program.size() || program[close + 1] != '[')
            return ESP_ERR_INVALID_ARG;

        dev_program_t parsed = {};
        uint32_t *fields[] = {&parsed.start_ts, &parsed.end_ts, &parsed.duration, &parsed.idle};
        auto schedule = program.substr(1, close - 1);
        for (size_t k = 0; k < 4; k++) {
            const auto separator = schedule.find(',');
            const bool last = k == 3;
            if ((separator == schedule.npos) != last)
                return ESP_ERR_INVALID_ARG;

            const auto field = schedule.substr(0, separator);
            const auto end = field.data() + field.size();
            const auto number = std::from_chars(field.data(), end, *fields[k]);
            if (number.ec != std::errc{} || number.ptr != end)
                return ESP_ERR_INVALID_ARG;

            if (!last)
                schedule.remove_prefix(separator + 1);
        }

        auto outputs = program.substr(close + 2, program.size() - close - 3);
        while (!outputs.empty()) {
            const auto separator = outputs.find(',');
            const auto output = outputs.substr(0, separator);
            uint8_t index = 0;
            if (output.size() < 2 || !parse_rule_port_index(output.substr(1), index))
                return ESP_ERR_INVALID_ARG;

            const uint32_t bit = UINT32_C(1) << index;
            if (output[0] == port_type_t::LATCH)
                parsed.latch_mask |= bit;
            else if (output[0] == port_type_t::RELAY)
                parsed.relay_mask |= bit;
            else
                return ESP_ERR_INVALID_ARG;

            if (separator == outputs.npos)
                break;
            outputs.remove_prefix(separator + 1);
            if (outputs.empty())
                return ESP_ERR_INVALID_ARG;
        }

        *this = parsed;
        return ESP_OK;
    }
}
