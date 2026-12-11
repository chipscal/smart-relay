#include <stdio.h>
#include <inttypes.h>
#include "unity.h"
#include "string.h"
#include "esp_log.h"
#include "esp_system.h"
#include "iot_services/iot_services.h"
#include "iot_services/comm_api.h"
#include "iot_services/ctrl_service.h"
#include "mbedtls/base64.h"


#include "freertos/FreeRTOS.h"
#include "freertos/task.h"

static const char *TAG = "iot_services::comm_tests";

#ifdef __cplusplus
extern "C" {
#endif


void comm_api_test_impl() {
   
    auto rule0 = clab::iot_services::unary_rule_t<8>();
    TEST_ASSERT(rule0.parse_from("d[0]=1,12345678") == ESP_OK);
    TEST_ASSERT(rule0.port.type == clab::iot_services::port_type_t::DIGITAL);
    TEST_ASSERT(rule0.port.index == 0);
    TEST_ASSERT(rule0.value == 1.0f);
    TEST_ASSERT(strcmp(rule0.target, "12345678") == 0);

    auto rule1 = clab::iot_services::unary_rule_t<8>();
    TEST_ASSERT(rule1.parse_from("v[2]=1.33,12345678") == ESP_OK);
    TEST_ASSERT(rule1.port.type == clab::iot_services::port_type_t::VOLTAGE);
    TEST_ASSERT(rule1.port.index == 2);
    TEST_ASSERT(rule1.value == 1.33f);
    TEST_ASSERT(strcmp(rule1.target, "12345678") == 0);

    auto combined0 = clab::iot_services::combined_rule_t<4, 8>();
    TEST_ASSERT(combined0.parse_from("{d[12]=1,12345678;v[2]=1.33,12345678;;}r0") == ESP_OK);
    TEST_ASSERT(combined0.rules[0].port.type == clab::iot_services::port_type_t::DIGITAL);
    TEST_ASSERT(combined0.rules[0].port.index == 12);
    TEST_ASSERT(combined0.rules[0].value == 1.0f);
    TEST_ASSERT(strcmp(combined0.rules[0].target, "12345678") == 0);

    TEST_ASSERT(combined0.rules[1].port.type == clab::iot_services::port_type_t::VOLTAGE);
    TEST_ASSERT(combined0.rules[1].port.index == 2);
    TEST_ASSERT(combined0.rules[1].value == 1.33f);
    TEST_ASSERT(strcmp(combined0.rules[1].target, "12345678") == 0);

    TEST_ASSERT(combined0.rules[2].port.type == clab::iot_services::port_type_t::EMPTY);
    TEST_ASSERT(combined0.rules[2].port.index == 0);
    TEST_ASSERT(combined0.rules[2].value == 0);

    TEST_ASSERT(combined0.rules[3].port.type == clab::iot_services::port_type_t::EMPTY);
    TEST_ASSERT(combined0.rules[3].port.index == 0);
    TEST_ASSERT(combined0.rules[3].value == 0);

    TEST_ASSERT(combined0.action.type == clab::iot_services::port_type_t::RELAY);
    TEST_ASSERT(combined0.action.index == 0);

    TEST_ASSERT_EQUAL(ESP_OK, combined0.parse_from("{;v[2]>1.25,12345678;;}r31"));
    TEST_ASSERT_EQUAL(clab::iot_services::port_type_t::EMPTY, combined0.rules[0].port.type);
    TEST_ASSERT_EQUAL_FLOAT(1.25f, combined0.rules[1].value);
    TEST_ASSERT_EQUAL(31, combined0.action.index);
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, combined0.parse_from("{;v[2]>1.25,12345678;}r0"));
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, combined0.parse_from("{;v[2]>1.25,12345678;;;}r0"));
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, combined0.parse_from("{;v[2]>1,25,12345678;;}r0"));
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, combined0.parse_from("{;v[32]>1.25,12345678;;}r0"));
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, combined0.parse_from("{;v[2]>1.25,12345678;;}r32"));
    TEST_ASSERT_EQUAL(31, combined0.action.index);

    auto invalid_slot_rule = clab::iot_services::combined_rule_t<CONFIG_IOT_CRULE_SIZE, CONFIG_IOT_DEVICEUID_MAX_SIZE>();
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, clab::iot_services::ctrl_rule_set(CONFIG_IOT_CRULE_MAX, invalid_slot_rule));

    auto program = clab::iot_services::dev_program_t();
    TEST_ASSERT(program.parse_from("{1744047771,1751305371,14400,72000}[r16,l15]") == ESP_OK);
    TEST_ASSERT(program.start_ts == 1744047771);
    TEST_ASSERT(program.end_ts == 1751305371);
    TEST_ASSERT(program.duration == 14400);
    TEST_ASSERT(program.idle == 72000);
    TEST_ASSERT(program.latch_status(15));
    TEST_ASSERT(program.latch_status(0) == false);
    TEST_ASSERT(program.relay_status(16));
    TEST_ASSERT(program.relay_status(1) == false);

    TEST_ASSERT_EQUAL(ESP_OK, program.parse_from("{103,110,3,2}[r0]"));
    TEST_ASSERT_FALSE(program.is_active_at(102));
    TEST_ASSERT_TRUE(program.is_active_at(103));
    TEST_ASSERT_TRUE(program.is_active_at(105));
    TEST_ASSERT_FALSE(program.is_active_at(106));
    TEST_ASSERT_FALSE(program.is_active_at(107));
    TEST_ASSERT_TRUE(program.is_active_at(108));
    TEST_ASSERT_TRUE(program.is_active_at(109));
    TEST_ASSERT_FALSE(program.is_active_at(110));

    TEST_ASSERT_EQUAL(ESP_OK, program.parse_from("{103,110,3,0}[r0]"));
    TEST_ASSERT_FALSE(program.is_active_at(102));
    TEST_ASSERT_TRUE(program.is_active_at(103));
    TEST_ASSERT_TRUE(program.is_active_at(105));
    TEST_ASSERT_FALSE(program.is_active_at(106));
    TEST_ASSERT_FALSE(program.is_active_at(108));

    TEST_ASSERT_EQUAL(ESP_OK, program.parse_from("{103,105,3,0}[r0]"));
    TEST_ASSERT_TRUE(program.is_active_at(104));
    TEST_ASSERT_FALSE(program.is_active_at(105));
    TEST_ASSERT_EQUAL(ESP_OK, program.parse_from("{103,110,0,2}[r0]"));
    TEST_ASSERT_FALSE(program.is_active_at(103));

    program.start_ts = 0;
    program.end_ts = UINT32_MAX;
    program.duration = UINT32_MAX - 1;
    program.idle = 2;
    TEST_ASSERT_TRUE(program.is_active_at(UINT32_MAX - 2));
    TEST_ASSERT_FALSE(program.is_active_at(UINT32_MAX - 1));
    TEST_ASSERT_FALSE(program.is_active_at(UINT32_MAX));

    TEST_ASSERT_EQUAL(ESP_OK, program.parse_from("{103,110,3,2}[r31,l31]"));
    TEST_ASSERT_EQUAL_UINT32(UINT32_C(1) << 31, program.relay_mask);
    TEST_ASSERT_EQUAL_UINT32(UINT32_C(1) << 31, program.latch_mask);
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, program.parse_from("{103x,110,3,2}[r0]"));
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, program.parse_from("{103,110,3,4294967296}[r0]"));
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, program.parse_from("{103,110,3,2}[r32]"));
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, program.parse_from("{103,110,3,2}[r0,]"));
    TEST_ASSERT_EQUAL_UINT32(UINT32_C(1) << 31, program.relay_mask);

    // The MQTT and NVS paths share the same decoder, including board output validation.
    const auto decode_stored_program = [&program](std::string_view text) {
        uint8_t encoded[clab::iot_services::PROGRAM_BASE64_MAX_SIZE + 1];
        size_t size;
        const auto result = mbedtls_base64_encode(encoded, sizeof(encoded), &size,
                reinterpret_cast<const uint8_t *>(text.data()), text.size());
        return result == 0 ? program.decode_record({reinterpret_cast<const char *>(encoded), size}, 0, 1) : ESP_FAIL;
    };

    TEST_ASSERT_EQUAL(ESP_OK, decode_stored_program("{103,110,3,2}[r0]"));
    constexpr std::string_view invalid_programs[] = {
        "{200,220,4}[r0]",
        "{200,220,4,0}[r0",
        "{200,220,4,0x}[r0]",
        "{200,220,-4,0}[r0]",
        "{200,4294967296,4,0}[r0]",
        "{200,220,4,0}[d0]",
        "{200,220,4,0}[r0,r32]",
        "{200,220,4,0}[r0,r1]",
        "{200,220,4,0}[r0,l0]",
    };
    for (const auto invalid : invalid_programs) {
        TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, decode_stored_program(invalid));
        TEST_ASSERT_EQUAL_UINT32(103, program.start_ts);
        TEST_ASSERT_EQUAL_UINT32(110, program.end_ts);
        TEST_ASSERT_EQUAL_UINT32(3, program.duration);
        TEST_ASSERT_EQUAL_UINT32(2, program.idle);
        TEST_ASSERT_EQUAL_UINT32(0, program.latch_mask);
        TEST_ASSERT_EQUAL_UINT32(1, program.relay_mask);
    }

    clab::iot_services::des_status_t override {};
    constexpr std::string_view override_record = "AQAAgAIAAAA=";
    TEST_ASSERT_EQUAL(ESP_OK, override.decode_override(override_record, 32, 2));
    TEST_ASSERT_EQUAL_UINT32(UINT32_C(0x80000001), override.latch_mask);
    TEST_ASSERT_EQUAL_UINT32(2, override.relay_mask);

    uint8_t encoded_override[clab::iot_services::OVERRIDE_RECORD_CAPACITY];
    size_t encoded_size;
    TEST_ASSERT_EQUAL(ESP_OK, override.encode_override(encoded_override, sizeof(encoded_override), encoded_size));
    TEST_ASSERT_EQUAL_UINT(override_record.size(), encoded_size);
    TEST_ASSERT_EQUAL_MEMORY(override_record.data(), encoded_override, encoded_size);

    for (const auto invalid : {"", "AQAAAA==", "AQAAgAIAAA==", "AQAAgAIAAAAA", "AQAAgAIAAA?="}) {
        TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, override.decode_override(invalid, 32, 2));
        TEST_ASSERT_EQUAL_UINT32(UINT32_C(0x80000001), override.latch_mask);
        TEST_ASSERT_EQUAL_UINT32(2, override.relay_mask);
    }
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, override.decode_override(override_record, 31, 2));
    TEST_ASSERT_EQUAL(ESP_ERR_INVALID_ARG, override.decode_override(override_record, 32, 1));
    TEST_ASSERT_EQUAL_UINT32(UINT32_C(0x80000001), override.latch_mask);
    TEST_ASSERT_EQUAL_UINT32(2, override.relay_mask);
    TEST_ASSERT_EQUAL(ESP_OK, override.decode_override("AAAAAAEAAAA=", 0, 1));
    TEST_ASSERT_EQUAL_UINT32(0, override.latch_mask);
    TEST_ASSERT_EQUAL_UINT32(1, override.relay_mask);
}

#ifdef __cplusplus
}
#endif
