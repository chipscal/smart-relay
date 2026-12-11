#include "iot_services/comm_api.h"

#include "esp_log.h"
#include "iot_services/iot_services.h"
#include "mbedtls/base64.h"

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

            const auto type = output.front();
            if (type != port_type_t::LATCH && type != port_type_t::RELAY)
                return ESP_ERR_INVALID_ARG;

            auto &mask = type == port_type_t::LATCH ? parsed.latch_mask : parsed.relay_mask;
            mask |= UINT32_C(1) << index;

            if (separator == outputs.npos)
                break;
            outputs.remove_prefix(separator + 1);
            if (outputs.empty())
                return ESP_ERR_INVALID_ARG;
        }

        *this = parsed;
        return ESP_OK;
    }

    esp_err_t dev_program_t::decode_record(std::string_view record, size_t latch_count, size_t relay_count) {
        uint8_t decoded[PROGRAM_TEXT_MAX_SIZE];
        size_t size;
        if (record.empty() || record.size() > PROGRAM_BASE64_MAX_SIZE ||
                mbedtls_base64_decode(decoded, sizeof(decoded), &size,
                        reinterpret_cast<const uint8_t *>(record.data()), record.size()) != 0)
            return ESP_ERR_INVALID_ARG;

        dev_program_t parsed;
        if (parsed.parse_from({reinterpret_cast<const char *>(decoded), size}) != ESP_OK ||
                !output_mask_fits(parsed.latch_mask, latch_count) || !output_mask_fits(parsed.relay_mask, relay_count))
            return ESP_ERR_INVALID_ARG;

        *this = parsed;
        return ESP_OK;
    }

    esp_err_t des_status_t::decode_override(std::string_view record, size_t latch_count, size_t relay_count) {
        uint32_t masks[2];
        size_t size;
        if (record.size() != OVERRIDE_RECORD_CAPACITY - 1 ||
                mbedtls_base64_decode(reinterpret_cast<uint8_t *>(masks), sizeof(masks), &size,
                        reinterpret_cast<const uint8_t *>(record.data()), record.size()) != 0 || size != sizeof(masks))
            return ESP_ERR_INVALID_ARG;

        if (!is_little_endian()) {
            masks[0] = swap_uint32(masks[0]);
            masks[1] = swap_uint32(masks[1]);
        }
        if (!output_mask_fits(masks[0], latch_count) || !output_mask_fits(masks[1], relay_count))
            return ESP_ERR_INVALID_ARG;

        *this = {masks[0], masks[1]};
        return ESP_OK;
    }

    esp_err_t des_status_t::encode_override(uint8_t *buffer, size_t capacity, size_t &written) const {
        const uint32_t masks[] = {
            is_little_endian() ? latch_mask : swap_uint32(latch_mask),
            is_little_endian() ? relay_mask : swap_uint32(relay_mask)
        };
        return mbedtls_base64_encode(buffer, capacity, &written, reinterpret_cast<const uint8_t *>(masks),
                sizeof(masks)) == 0 ? ESP_OK : ESP_ERR_INVALID_SIZE;
    }
}
