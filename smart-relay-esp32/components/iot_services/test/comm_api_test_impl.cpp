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

}

#ifdef __cplusplus
}
#endif
