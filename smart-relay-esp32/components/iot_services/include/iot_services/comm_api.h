#pragma once

#include "iot_services/iot_services.h"

#include <charconv>
#include <cmath>
#include <cstdlib>
#include <string.h>
#include <string>
#include <string_view>
#include <stdint.h>

namespace clab::iot_services
{
    /// @brief I/O port types.
    enum port_type_t : uint8_t {
        EMPTY       = 0x0,
        RELAY       = 'r',
        LATCH       = 'l',
        // LED         = 'e',
        CURRENT     = 'c',
        VOLTAGE     = 'v',
        PULSE       = 'p',
        DIGITAL     = 'd',
        TEMPERATURE = 't'
    };

    /// @brief Port definition.
    struct port_def_t {
        /// @brief Port type.
        port_type_t type;
        /// @brief Port index.
        uint8_t     index;
    };

    /// @brief Port parameters.
    struct port_conf_t {
        /// @brief Init delay - seconds.
        uint8_t     init_d;
        /// @brief Stop delay - seconds.
        uint8_t     stop_d;

        port_conf_t() {
            memset(this, 0, sizeof(port_conf_t));
        }

        constexpr size_t buffered_size() {
            return sizeof(port_conf_t);
        }

        esp_err_t from_buffer(uint8_t *buffer, size_t buffer_size) {

            if (buffer_size < buffered_size()) {
                return ESP_ERR_INVALID_SIZE;
            }
            
            init_d = buffer[0];
            stop_d = buffer[1];

            return ESP_OK;
        }

        esp_err_t to_buffer(uint8_t *buffer, size_t buffer_size) {

            if (buffer_size < buffered_size()) {
                return ESP_ERR_INVALID_SIZE;
            }
            
            buffer[0] = init_d;
            buffer[1] = stop_d;

            return ESP_OK;
        }
    };

    /// @brief Output ports parameters.
    template<size_t Nl, size_t Nr>
    struct ports_conf_t {
        /// @brief Latch configuration.
        port_conf_t latch_conf[Nl];
        /// @brief Relay configuration.
        port_conf_t relay_conf[Nr];

        constexpr size_t size() {
            return (Nl + Nr) * sizeof(port_conf_t);
        }

        ports_conf_t() {
            memset(this, 0, sizeof(ports_conf_t<Nl, Nr>));
        }

        esp_err_t from_buffer(uint8_t *buffer, size_t buffer_size) {

            if (buffer_size < size()) {
                return ESP_ERR_INVALID_SIZE;
            }
            
            int offset = 0;

            memcpy(latch_conf, buffer + offset, Nl * sizeof(port_conf_t));
            offset += Nl * sizeof(port_conf_t);
            
            memcpy(relay_conf, buffer + offset, Nr * sizeof(port_conf_t));
            offset += Nr * sizeof(port_conf_t);

            return ESP_OK;
        }

        constexpr size_t buffered_size() {
            return (Nl + Nr) * sizeof(port_conf_t);
        }

        esp_err_t to_buffer(uint8_t *buffer, size_t buffer_size) {

            if (buffer_size < sizeof(latch_conf) + sizeof(relay_conf)) {
                return ESP_ERR_INVALID_SIZE;
            }
            
            int offset = 0;

            memcpy(buffer + offset, latch_conf, Nl * sizeof(port_conf_t));
            offset += Nl * sizeof(port_conf_t);
            
            memcpy(buffer + offset, relay_conf, Nr * sizeof(port_conf_t));
            offset += Nr * sizeof(port_conf_t);

            return ESP_OK;
        }

        esp_err_t set_latch_port(size_t idx, port_conf_t &port_conf) {
            if (idx >= Nl) {
                return ESP_ERR_INVALID_ARG;
            }

            latch_conf[idx].init_d = port_conf.init_d;
            latch_conf[idx].stop_d = port_conf.stop_d;

            return ESP_OK;
        }

        esp_err_t set_relay_port(size_t idx, port_conf_t &port_conf) {
            if (idx >= Nr) {
                return ESP_ERR_INVALID_ARG;
            }

            relay_conf[idx].init_d = port_conf.init_d;
            relay_conf[idx].stop_d = port_conf.stop_d;

            return ESP_OK;
        }

    };

    template<size_t Nr>
    struct ports_conf_t<0U, Nr> {
        /// @brief Latch configuration.
        dummy_array<port_conf_t> latch_conf;
        /// @brief Relay configuration.
        port_conf_t relay_conf[Nr];

        constexpr size_t size() {
            return Nr * sizeof(port_conf_t);
        }

        esp_err_t from_buffer(uint8_t *buffer, size_t buffer_size) {

            if (buffer_size < sizeof(relay_conf)) {
                return ESP_ERR_INVALID_SIZE;
            }
            
            int offset = 0;
            
            memcpy(relay_conf, buffer + offset, Nr * sizeof(port_conf_t));
            offset += Nr * sizeof(port_conf_t);

            return ESP_OK;
        }

        constexpr size_t buffered_size() {
            return Nr * sizeof(port_conf_t);
        }

        esp_err_t to_buffer(uint8_t *buffer, size_t buffer_size) {

            if (buffer_size < sizeof(latch_conf) + sizeof(relay_conf)) {
                return ESP_ERR_INVALID_SIZE;
            }
            
            int offset = 0;

            memcpy(buffer + offset, relay_conf, Nr * sizeof(port_conf_t));
            offset += Nr * sizeof(port_conf_t);

            return ESP_OK;
        }

        esp_err_t set_latch_port(size_t idx, port_conf_t &port_conf) {
            return ESP_ERR_INVALID_ARG;
        }

        esp_err_t set_relay_port(size_t idx, port_conf_t &port_conf) {
            if (idx >= Nr) {
                return ESP_ERR_INVALID_ARG;
            }

            relay_conf[idx].init_d = port_conf.init_d;
            relay_conf[idx].stop_d = port_conf.stop_d;

            return ESP_OK;
        }
    };

    template<size_t Nl>
    struct ports_conf_t<Nl, 0U> {
        /// @brief Latch configuration.
        port_conf_t latch_conf[Nl];
        /// @brief Relay configuration.
        dummy_array<port_conf_t> relay_conf;

        constexpr size_t size() {
            return Nl * sizeof(port_conf_t);
        }

        esp_err_t from_buffer(uint8_t *buffer, size_t buffer_size) {

            if (buffer_size < sizeof(latch_conf)) {
                return ESP_ERR_INVALID_SIZE;
            }
            
            int offset = 0;

            memcpy(latch_conf, buffer + offset, Nl * sizeof(port_conf_t));
            offset += Nl * sizeof(port_conf_t);

            return ESP_OK;
        }

        constexpr size_t buffered_size() {
            return Nl * sizeof(port_conf_t);
        }

        esp_err_t to_buffer(uint8_t *buffer, size_t buffer_size) {

            if (buffer_size < sizeof(latch_conf) + sizeof(relay_conf)) {
                return ESP_ERR_INVALID_SIZE;
            }
            
            int offset = 0;

            memcpy(buffer + offset, latch_conf, Nl * sizeof(port_conf_t));
            offset += Nl * sizeof(port_conf_t);
            
            return ESP_OK;
        }

        esp_err_t set_latch_port(size_t idx, port_conf_t &port_conf) {
            if (idx >= Nl) {
                return ESP_ERR_INVALID_ARG;
            }

            latch_conf[idx].init_d = port_conf.init_d;
            latch_conf[idx].stop_d = port_conf.stop_d;

            return ESP_OK;
        }

        esp_err_t set_relay_port(size_t idx, port_conf_t &port_conf) {
            return ESP_ERR_INVALID_ARG;
        }
    };

    template<>
    struct ports_conf_t<0U, 0U> {
        /// @brief Latch configuration.
        dummy_array<port_conf_t> latch_conf;
        /// @brief Relay configuration.
        dummy_array<port_conf_t> relay_conf;
    };


    /// @brief I/O port types.
    enum unary_op_t : uint8_t {
        NOPE       = 0x0,
        EQ          = '=',
        NEQ         = '!',
        GT          = '>',
        GTE         = 'g',
        LT          = '<',
        LTE         = 'l',
        CHANGE      = '?',
        RISING      = '^',
        FALLING     = 'v'
    };

    inline constexpr size_t RULE_MAX_SLOTS = 32;
    inline constexpr size_t RULE_MAX_CONDITIONS = 32;
    inline constexpr size_t RULE_TEXT_MAX_SIZE = 256;
    inline constexpr size_t RULE_BASE64_MAX_SIZE = 4 * ((RULE_TEXT_MAX_SIZE + 2) / 3);

    inline bool parse_rule_port_index(std::string_view text, uint8_t &index) {
        if (text.empty())
            return false;

        unsigned int value = 0;
        const auto end = text.data() + text.size();
        const auto parsed = std::from_chars(text.data(), end, value);
        if (parsed.ec != std::errc{} || parsed.ptr != end || value >= 32)
            return false;

        index = static_cast<uint8_t>(value);
        return true;
    }

    /// @brief Unary rule definition.
    template<size_t T>
    struct unary_rule_t {
        port_def_t      port;
        unary_op_t      op;
        float           value;
        char            target[T + 1];

        constexpr size_t target_size() {
            return T + 1;
        }

        /// @brief Initialize empty.
        unary_rule_t() {
            memset(this, 0, sizeof(unary_rule_t));
        };

        /// @brief Parse a condition of the form d[0]=1,DEVICEUID.
        esp_err_t parse_from(std::string_view rule, bool local = false) {
            if (rule.empty()) {
                *this = unary_rule_t<T>();
                return ESP_OK;
            }

            if (rule.size() < 5 || rule[1] != '[' || std::string_view("rlcvpdt").find(rule[0]) == rule.npos)
                return ESP_ERR_INVALID_ARG;

            const auto index_end = rule.find(']', 2);
            if (index_end == rule.npos || index_end + 1 >= rule.size())
                return ESP_ERR_INVALID_ARG;

            uint8_t port_index = 0;
            const auto operation = rule[index_end + 1];
            if (!parse_rule_port_index(rule.substr(2, index_end - 2), port_index))
                return ESP_ERR_INVALID_ARG;

            const auto value_start = index_end + 2;
            if (operation == RISING || operation == FALLING) {
                if (!local || rule[0] != DIGITAL || value_start != rule.size())
                    return ESP_ERR_INVALID_ARG;
                port = {DIGITAL, port_index};
                op = static_cast<unary_op_t>(operation);
                value = 0;
                memset(target, 0, sizeof(target));
                return ESP_OK;
            }

            if (std::string_view("=!>g<l?").find(operation) == rule.npos)
                return ESP_ERR_INVALID_ARG;
            const auto value_end = rule.find(',', value_start);
            if ((!local && value_end == rule.npos) || (local && value_end != rule.npos) || value_end == value_start)
                return ESP_ERR_INVALID_ARG;

            const auto value_view = rule.substr(value_start, value_end - value_start);
            if (value_view.find_first_not_of("0123456789.+-eE") != rule.npos)
                return ESP_ERR_INVALID_ARG;

            const std::string value_text(value_view);
            char *end = nullptr;
            const auto threshold = std::strtof(value_text.c_str(), &end);
            if (end != value_text.c_str() + value_text.size() || !std::isfinite(threshold))
                return ESP_ERR_INVALID_ARG;

            const auto uid = local ? std::string_view{} : rule.substr(value_end + 1);
            if ((!local && uid.empty()) || uid.size() > T)
                return ESP_ERR_INVALID_SIZE;
            if (uid.find_first_not_of("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_") != rule.npos)
                return ESP_ERR_INVALID_ARG;

            port.type = static_cast<port_type_t>(rule[0]);
            port.index = port_index;
            op = static_cast<unary_op_t>(operation);
            value = threshold;
            memset(target, 0, sizeof(target));
            if (!uid.empty())
                memcpy(target, uid.data(), uid.size());
            return ESP_OK;
        }
    };

    template<size_t N, size_t T>
    esp_err_t parse_rule_conditions(std::string_view conditions, unary_rule_t<T> (&rules)[N], bool local = false) {
        for (size_t k = 0; k < N; ++k) {
            const auto separator = conditions.find(';');
            const bool last = k == N - 1;
            if ((separator == conditions.npos) != last)
                return ESP_ERR_INVALID_ARG;

            const auto result = rules[k].parse_from(conditions.substr(0, separator), local);
            if (result != ESP_OK)
                return result;
            if (!last)
                conditions.remove_prefix(separator + 1);
        }
        return ESP_OK;
    }

    template<size_t N, size_t T>
    struct combined_rule_t {
        unary_rule_t<T>     rules[N];
        port_def_t          action;

        /// @brief Initialize empty.
        combined_rule_t() {
            memset(this, 0, sizeof(combined_rule_t));
        };

        constexpr size_t n_rules() {
            return N;
        }

        /// @brief Parse exactly N semicolon-separated condition slots and one output action.
        /// @note An empty slot remains inactive and occupies its original position.
        esp_err_t parse_from(std::string_view text) {
            while (!text.empty() && text.back() == '\0')
                text.remove_suffix(1);

            if (text.size() < 4 || text.front() != '{')
                return ESP_ERR_INVALID_ARG;

            const auto close = text.find('}');
            if (close == text.npos || text.size() - close < 3)
                return ESP_ERR_INVALID_ARG;

            combined_rule_t<N, T> parsed;
            const auto action_type = static_cast<port_type_t>(text[close + 1]);
            if ((action_type != port_type_t::RELAY && action_type != port_type_t::LATCH) ||
                    !parse_rule_port_index(text.substr(close + 2), parsed.action.index))
                return ESP_ERR_INVALID_ARG;

            const auto result = parse_rule_conditions(text.substr(1, close - 1), parsed.rules);
            if (result != ESP_OK)
                return result;

            parsed.action.type = action_type;
            *this = parsed;
            return ESP_OK;
        }
    };

    // Four 32-bit decimal fields and up to 64 output aliases, with delimiters.
    inline constexpr size_t PROGRAM_TEXT_MAX_SIZE = 320;
    inline constexpr size_t PROGRAM_BASE64_MAX_SIZE = 4 * ((PROGRAM_TEXT_MAX_SIZE + 2) / 3);

    /// @brief Check whether every requested bit has a corresponding output.
    constexpr bool output_mask_fits(uint32_t mask, size_t output_count) {
        return output_count >= 32 || (mask >> output_count) == 0;
    }

    /// @brief Device program definition.
    struct dev_program_t {
        /// @brief Active latch definition.
        uint32_t    latch_mask;
        /// @brief Active relay definition.
        uint32_t    relay_mask;

        /// @brief Inclusive start timestamp in UTC Unix seconds.
        uint32_t    start_ts;
        /// @brief Exclusive end timestamp in UTC Unix seconds.
        uint32_t    end_ts;

        /// @brief Activation time in seconds.
        uint32_t    duration;
        /// @brief Idle time in seconds.
        /// @note Zero runs the active window once. A positive value separates consecutive active windows.
        uint32_t    idle;


        /// @brief Latch output status.
        /// @param idx of the output
        /// @return true if active
        inline bool latch_status(int idx) {
            return ((latch_mask & (1 << idx)) > 0);
        }

        /// @brief Relay output status.
        /// @param idx of the output
        /// @return true if active
        inline bool relay_status(int idx){
            return ((relay_mask & (1 << idx)) > 0);
        }

        /// @brief check if program do not activate any output.
        /// @return true if no output are activated.
        inline bool is_empty() {
            return latch_mask == 0 && relay_mask == 0;
        }

        /// @brief Determine whether the program requests its outputs at a UTC Unix timestamp.
        /// @note The first active window begins at start_ts. The duration and program end are exclusive.
        constexpr bool is_active_at(uint32_t actual_ts) const {
            if (duration == 0 || actual_ts < start_ts || actual_ts >= end_ts)
                return false;

            const auto elapsed = actual_ts - start_ts;
            if (idle == 0)
                return elapsed < duration;

            const auto cycle = static_cast<uint64_t>(duration) + idle;
            return elapsed % cycle < duration;
        }

        /// @brief Initializates from string.
        /// @param program "{<start_ts>,<end_ts>,<duration>,<idle>}[<port0_type><port0_index>, ... ,<portK_type><portK_index>]" 
        /// (e.g. "{1744047771,1751305371,14400,72000}[r0,l0]")
        /// @return ESP_OK on success.
        esp_err_t parse_from(std::string_view program);

        /// @brief Decode a serialized program and validate its outputs against the board.
        /// @note Leaves the current program unchanged on error.
        esp_err_t decode_record(std::string_view record, size_t latch_count, size_t relay_count);
    };


    /// @brief Device status rapresentation.
    struct dev_status_t {

        const uint8_t       *_data_buffer;

        size_t              _data_size;

        /// @brief Set internal buffer handlers.
        /// @param buffer from where to get status
        /// @param buffer_size of the status buffer
        /// @note No copy is made.
        dev_status_t(const uint8_t *buffer, size_t buffer_size);

        // HREV|SREV|n_curr[0:3],n_volt[4:7]|n_pulse[0:3],n_temperature[4:7]
        // n_latch|n_relay|n_digital|reserved[0:7]
        // Latch0|Latch1|Latch2|Latch3 (bit mask)
        // Relay0|Relay1|Relay2|Relay3 (bit mask)
        // Digital0|Digital1|Digital2|Digital3 (bit mask)
        // Current0_LSB|Current0_MSB|...|CurrentN_LSB|CurrentN_MSB
        // Voltage0_LSB|Voltage0_MSB|...|VoltageN_LSB|VoltageN_MSB
        // Pulse0_LSB|Pulse0_MSB|...|PulseN_LSB|PulseN_MSB
        // Temperature0_LSB|Temperature0_MSB|...|TemperatureN_LSB|TemperatureN_MSB

        inline bool        is_valid() {
            if (_data_size < 20) //HREV to Digital3
                return false;

            // Now size functions are safe!
            if (_data_size < 20 + (n_curr() + n_volt() + n_pulse() + n_temperature()) * sizeof(uint16_t))
                return false;

            return true;
        }

        /// @brief Hardware revision.
        inline uint8_t     hrev() {
            return _data_buffer[0];
        }
        /// @brief Software revision.
        inline uint8_t     srev() {
            return (_data_buffer[1] & 0xF0) >> 4;
        }

        /// @brief Software minor.
        inline uint8_t     sminor() {
            return _data_buffer[1] & 0x0F;
        }

        /// @brief Number of installed current input.
        inline uint8_t     n_curr() {
            return (_data_buffer[2] & 0xF0) >> 4;
        }

        /// @brief Number of installed voltage input.
        inline uint8_t     n_volt() {
            return _data_buffer[2] & 0x0F;
        }

        /// @brief Number of installed pulse input.
        inline uint8_t     n_pulse() {
            return (_data_buffer[3] & 0xF0) >> 4;
        }

        /// @brief Number of installed temperature sensor.
        inline uint8_t     n_temperature() {
            return _data_buffer[3] & 0x0F;
        }

        /// @brief Number of installed latch output.
        inline uint8_t     n_latch() {
            return _data_buffer[4] & 0xFF;
        }

        /// @brief Number of installed latch output.
        inline uint8_t     n_relay() {
            return _data_buffer[5] & 0xFF;
        }

        /// @brief Number of installed latch output.
        inline uint8_t     n_digital() {
            return _data_buffer[6] & 0xFF;
        }
        
        /// @brief Latch output status.
        /// @param idx of the output
        /// @return true if active
        inline bool        latch_status(int idx) {
            uint32_t mask;
            memcpy(&mask, _data_buffer + 8, sizeof(uint32_t));
            if (!is_little_endian())
                mask = swap_uint32(mask);

            return ((mask & (1 << idx)) > 0);
        }

        /// @brief Relay output status.
        /// @param idx of the output
        /// @return true if active
        inline bool        relay_status(int idx){
            uint32_t mask;
            memcpy(&mask, _data_buffer + 12, sizeof(uint32_t));
            if (!is_little_endian())
                mask = swap_uint32(mask);

            return ((mask & (1 << idx)) > 0);
        }

        /// @brief Digital input status.
        /// @param idx of the input
        /// @return true if logically high
        inline bool        digital_status(int idx){
            uint32_t mask;
            memcpy(&mask, _data_buffer + 16, sizeof(uint32_t));
            if (!is_little_endian())
                mask = swap_uint32(mask);

            return ((mask & (1 << idx)) > 0);
        }

        /// @brief Current input value.
        /// @param idx of the input
        /// @return mA
        inline float       current_value(int idx) {
            const uint8_t *base_address = _data_buffer + 20 + sizeof(uint16_t) * idx;

            uint16_t value;
            memcpy(&value, base_address, sizeof(uint16_t));
            if (!is_little_endian())
                value = swap_uint16(value);

            return static_cast<float>(value) / 1000.0f;
        }

        /// @brief Voltage input value.
        /// @param idx of the input
        /// @return V
        inline float       voltage_value(int idx) {
            const uint8_t *base_address = _data_buffer + 20 + sizeof(uint16_t) * (n_curr() + idx);

            uint16_t value;
            memcpy(&value, base_address, sizeof(uint16_t));
            if (!is_little_endian())
                value = swap_uint16(value);

            return static_cast<float>(value) / 1000;
        }

        /// @brief Pulse input value.
        /// @param idx of the input
        /// @return pulse count
        inline uint16_t    pulse_value(int idx) {
            const uint8_t *base_address = _data_buffer + 20 + sizeof(uint16_t) * (n_curr() + n_volt() + idx);

            uint16_t value;
            memcpy(&value, base_address, sizeof(uint16_t));
            if (!is_little_endian())
                value = swap_uint16(value);

            return value;
        }

        /// @brief Temperature input value.
        /// @param idx of the input
        /// @return K
        inline float       temperature_value(int idx) {
            const uint8_t *base_address = _data_buffer + 20 + sizeof(uint16_t) * (n_curr() + n_volt() + n_pulse() + idx);

            uint16_t value;
            memcpy(&value, base_address, sizeof(uint16_t));
            if (!is_little_endian())
                value = swap_uint16(value);

            return static_cast<float>(value) / 100.0f;
        }

    };

    // Two 32-bit masks, Base64 encoded with space for the terminating NUL.
    inline constexpr size_t OVERRIDE_RECORD_CAPACITY = 4 * ((2 * sizeof(uint32_t) + 2) / 3) + 1;

    /// @brief Desired status rapresentation.
    struct des_status_t {
        /// @brief Latch port status - (1 << idx) => means Latch[idx] should be enabled.
        uint32_t    latch_mask;
        /// @brief Relay port status - (1 << idx) => means Relay[idx] should be enabled.
        uint32_t    relay_mask;

        /// @brief Decode an override with two little-endian masks, latch first.
        /// @note Leaves the current masks unchanged on error.
        esp_err_t decode_override(std::string_view record, size_t latch_count, size_t relay_count);

        /// @brief Encode the override into a buffer of at least OVERRIDE_RECORD_CAPACITY bytes.
        /// @param written Encoded length excluding the terminating NUL.
        esp_err_t encode_override(uint8_t *buffer, size_t capacity, size_t &written) const;
        // /// @brief Led channel status - (1 << idx) => means Led[idx] control should be enabled.
        // uint8_t     led_mask;

        inline bool latch_status(int idx) {
            return ((latch_mask & (1 << idx)) > 0);
        }

        inline void latch_status(int idx, bool status) {
            if (status)
                latch_mask |= (1 << idx);
            else
                latch_mask &= ~(1 << idx);
        }

        inline bool relay_status(int idx) {
            return ((relay_mask & (1 << idx)) > 0);
        }

        inline void relay_status(int idx, bool status) {
            if (status)
                relay_mask |= (1 << idx);
            else
                relay_mask &= ~(1 << idx);
        }

        // inline bool led_status(int idx) {
        //     return ((led_mask & (1 << idx)) > 0);
        // }

        // inline void led_status(int idx, bool status) {
        //     if (status)
        //         led_mask |= (1 << idx);
        //     else
        //         led_mask &= ~(1 << idx);
        // }
    };
}
