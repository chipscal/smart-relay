#include "plugin/comm.h"
#include "plugin/network_time.h"

#include "esp_system.h"
#include "esp_log.h"
#include "esp_random.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/queue.h"
#include "freertos/task.h"
#include "mbedtls/base64.h"
#include "esp_mac.h"

#include "string.h"
#include <string>
#include <string_view>
#include <algorithm>
#include <array>
#include <atomic>
#include <charconv>
#include <unordered_map>
#include <vector>

#include "iot_services/iot_services.h"
#include "iot_services/io_service.h"
#include "iot_services/rtc_service.h"
#include "iot_services/storage_service.h"
#include "iot_services/wifi_service.h"
#include "iot_services/board.h"
#include "iot_services/reaction_service.h"

#include "mosq_broker_c_api.h"
#include "mqtt_client.h"
#if CONFIG_MQTT_PROTOCOL_5
#include "mqtt5_client.h"
#endif

#include "lwip/err.h"
#include "lwip/inet.h"
#include "lwip/sockets.h"
#include "lwip/sys.h"
#include <lwip/netdb.h>

static const char *TAG = "plugins::comm";

namespace clab::plugins {

    TaskHandle_t                        comm_mqtt_broker_task_handle = NULL;

    esp_mqtt_client_handle_t            comm_mqtt_client_handle = NULL;

    struct reaction_command_t {
        int64_t observed_us;
        size_t  slot;
        char    target[CONFIG_IOT_DEVICEUID_MAX_SIZE + 1];
        char    alias[8];
    };

    static constexpr int64_t reaction_lifetime_us = 2000000;
    static constexpr int64_t reconnect_delay_us = 10000000;
    static QueueHandle_t reaction_commands;
    static TaskHandle_t network_task;
    static std::atomic<int64_t> connected_since_us;
    static std::atomic<int64_t> reconnect_due_us;

    std::unordered_map<std::string, comm_message_callback_t>  comm_callbacks;

    char                                comm_device_address[CONFIG_IOT_DEVICEUID_MAX_SIZE + 1] = "R1XXXXXXXXXXXX";

    TaskHandle_t                        comm_discovery_server_task_handle = NULL;


    void comm_mqtt_broker_task(void *params) {
        

        struct mosq_broker_config config = {
            .host = CONFIG_MAIN_MQTT_BROKER_LISTEN_ON,
            .port = CONFIG_MAIN_MQTT_BROKER_LISTEN_PORT,
            .tls_cfg = NULL,
        };

        mosq_broker_run(&config);
    }

    esp_err_t comm_plugin() {

        uint8_t mac[6];
        esp_err_t result = esp_read_mac(mac, ESP_MAC_WIFI_STA);
        if (result != ESP_OK) {
            ESP_LOGE(TAG, "Unable to get wifi mac!");
            return result;
        }


        clab::iot_services::sprint_array_hex(comm_device_address + 2, mac, 6);

        return ESP_OK;
    }

    const char *comm_get_device_uid(){
        
        return comm_device_address;
    }

    esp_err_t comm_mqtt_broker_start() {
        
        auto task_result = xTaskCreate(comm_mqtt_broker_task, "mqtt_broker", 4096, NULL, tskIDLE_PRIORITY, &comm_mqtt_broker_task_handle); 
        if (task_result != pdPASS ) {
            ESP_LOGE(TAG, "Error occurred during send task creation...");
            return ESP_FAIL;
        }
        ESP_LOGI(TAG, "MQTT broker task launched...");

        return ESP_OK;
    }

    bool comm_topic_matches(std::string_view filter, std::string_view topic) {
        while (true) {
            const auto filter_separator = filter.find('/');
            const auto topic_separator = topic.find('/');
            const auto filter_level = filter.substr(0, filter_separator);
            if (filter_level == "#" && filter_separator == filter.npos)
                return true;
            if (filter_level != "+" && filter_level != topic.substr(0, topic_separator))
                return false;

            if (filter_separator == filter.npos)
                return topic_separator == topic.npos;
            if (topic_separator == topic.npos)
                return filter.substr(filter_separator + 1) == "#";

            filter.remove_prefix(filter_separator + 1);
            topic.remove_prefix(topic_separator + 1);
        }
    }

    /*
    * @brief Event handler registered to receive MQTT events
    *
    *  This function is called by the MQTT client event loop.
    *
    * @param handler_args user data registered to the event.
    * @param base Event base for the handler(always MQTT Base in this example).
    * @param event_id The id for the received event.
    * @param event_data The data for the event, esp_mqtt_event_handle_t.
    */
    static void mqtt_event_handler(void *handler_args, esp_event_base_t base, int32_t event_id, void *event_data)
    {
        ESP_LOGD(TAG, "Event dispatched from event loop base=%s, event_id=%" PRIi32 "", base, event_id);
        esp_mqtt_event_handle_t event = static_cast<esp_mqtt_event_handle_t>(event_data);
        esp_mqtt_client_handle_t client = event->client;
        switch ((esp_mqtt_event_id_t)event_id) {
        case MQTT_EVENT_CONNECTED: {
            connected_since_us.store(esp_timer_get_time());
            reconnect_due_us.store(0);
            ESP_LOGI(TAG, "MQTT_EVENT_CONNECTED");
            if (comm_callbacks.empty())
                break;

            std::vector<esp_mqtt_topic_t> subscriptions;
            subscriptions.reserve(comm_callbacks.size());
            for (const auto &subscription : comm_callbacks)
                subscriptions.push_back({subscription.first.c_str(), 0});

#if CONFIG_MQTT_PROTOCOL_5
            // A live retained publish must keep its retain bit so it cannot execute a custom command.
            static constexpr esp_mqtt5_subscribe_property_config_t options {
                .retain_as_published_flag = true,
            };
            const auto result = esp_mqtt5_client_set_subscribe_property(client, &options);
            if (result != ESP_OK) {
                ESP_LOGE(TAG, "Unable to set subscription options: %s", esp_err_to_name(result));
                break;
            }
#endif
            if (esp_mqtt_client_subscribe_multiple(client, subscriptions.data(), subscriptions.size()) < 0)
                ESP_LOGE(TAG, "Unable to subscribe to device topics");
            break;
        }
        case MQTT_EVENT_DISCONNECTED:
            connected_since_us.store(0);
            reconnect_due_us.store(esp_timer_get_time() + reconnect_delay_us);
            ESP_LOGI(TAG, "MQTT_EVENT_DISCONNECTED");
            break;
        case MQTT_EVENT_SUBSCRIBED:
            ESP_LOGI(TAG, "MQTT_EVENT_SUBSCRIBED, msg_id=%d", event->msg_id);
            break;
        case MQTT_EVENT_UNSUBSCRIBED:
            ESP_LOGI(TAG, "MQTT_EVENT_UNSUBSCRIBED, msg_id=%d", event->msg_id);
            break;
        case MQTT_EVENT_PUBLISHED:
            ESP_LOGI(TAG, "MQTT_EVENT_PUBLISHED, msg_id=%d", event->msg_id);
            break;
        case MQTT_EVENT_DATA: {
            if (event->topic == nullptr)
                break;

            const std::string topic(event->topic, event->topic_len);
            const bool override_write = topic.ends_with("/prop/over/desired");
            const bool program_write = topic.ends_with("/desired") && topic.find("/prop/prog") != std::string::npos;
            if ((override_write || program_write) &&
                    (event->current_data_offset != 0 || event->data_len != event->total_data_len))
                break;

            if ((topic.ends_with("/enabled") || topic.ends_with("/delete") || topic.ends_with("/cmd/custom/exec")) &&
                    (event->retain || event->current_data_offset != 0 || event->data_len != event->total_data_len))
                break;

            ESP_LOGI(TAG, "MQTT_EVENT_DATA");
            ESP_LOGI(TAG, "TOPIC=%.*s", event->topic_len, event->topic);
            ESP_LOGI(TAG, "DATA=%.*s", event->data_len, event->data);

            for (auto callback_kv : comm_callbacks) {
                ESP_LOGI(TAG, "Comparing with: %s", callback_kv.first.c_str());
                if (comm_topic_matches(callback_kv.first, topic)) {
                    ESP_LOGI(TAG, "Found!");
                    callback_kv.second(topic.c_str(), event->data, event->data_len);
                    break;
                }
            }
            break;
        }
        case MQTT_EVENT_ERROR:
            ESP_LOGI(TAG, "MQTT_EVENT_ERROR");
            if (event->error_handle->error_type == MQTT_ERROR_TYPE_TCP_TRANSPORT) {
                ESP_LOGI(TAG, "Last error code reported from esp-tls: 0x%x", event->error_handle->esp_tls_last_esp_err);
                ESP_LOGI(TAG, "Last tls stack error number: 0x%x", event->error_handle->esp_tls_stack_err);
                ESP_LOGI(TAG, "Last captured errno : %d (%s)",  event->error_handle->esp_transport_sock_errno,
                        strerror(event->error_handle->esp_transport_sock_errno));
            } else if (event->error_handle->error_type == MQTT_ERROR_TYPE_CONNECTION_REFUSED) {
                ESP_LOGI(TAG, "Connection refused error: 0x%x", event->error_handle->connect_return_code);
            } else {
                ESP_LOGW(TAG, "Unknown error type: 0x%x", event->error_handle->error_type);
            }
            break;
        default:
            ESP_LOGI(TAG, "Other event id:%d", event->event_id);
            break;
        }
    }

    esp_err_t comm_mqtt_client_start(const char *broker_address, uint32_t broker_port) {
        network_task = xTaskGetCurrentTaskHandle();
        reaction_commands = xQueueCreate(CONFIG_IOT_REACTION_MAX, sizeof(reaction_command_t));
        if (!reaction_commands)
            return ESP_ERR_NO_MEM;

        esp_mqtt_client_config_t mqtt_cfg = {
            .broker = {
                .address = {
                    .hostname = broker_address,
                    .transport = MQTT_TRANSPORT_OVER_TCP,
                    .port = broker_port
                }
            }
        };
        // Only the network task reconnects, so a QoS 0 Reaction publish cannot cross sessions.
        mqtt_cfg.network.disable_auto_reconnect = true;
#if CONFIG_MQTT_PROTOCOL_5
        mqtt_cfg.session.protocol_ver = MQTT_PROTOCOL_V_5;
#endif

        comm_mqtt_client_handle = esp_mqtt_client_init(&mqtt_cfg);
        if (comm_mqtt_client_handle == NULL) {
            ESP_LOGE(TAG, "Cannot init MQTT client!");
            return ESP_FAIL;
        }
        /* The last argument may be used to pass data to the event handler, in this example mqtt_event_handler */
        
        esp_err_t result = esp_mqtt_client_register_event(comm_mqtt_client_handle, esp_mqtt_event_id_t::MQTT_EVENT_ANY, 
                mqtt_event_handler, NULL);
        if (result != ESP_OK) {
            ESP_LOGE(TAG, "Unable to register mqtt event handler!");
            return result;
        }

        result = esp_mqtt_client_start(comm_mqtt_client_handle);
        if (result != ESP_OK) {
            ESP_LOGE(TAG, "Unable to start MQTT client!");
            return result;
        }

        return ESP_OK;
    }

    esp_err_t comm_pub_message(const char *topic, const uint8_t *payload, size_t payload_size) {

        int msg_id = esp_mqtt_client_publish(comm_mqtt_client_handle, topic, (const char *)(payload), payload_size, 0, 0);
        if (msg_id < 0) {
            ESP_LOGE(TAG, "Error occurred during publish: %s - %d", topic, msg_id);
            return ESP_FAIL;
        }

        return ESP_OK;
    }

    static bool is_live_reaction(int64_t observed_us) {
        const auto connected = connected_since_us.load();
        return connected != 0 && observed_us > connected &&
                esp_timer_get_time() - observed_us <= reaction_lifetime_us;
    }

    esp_err_t comm_queue_reaction_command(size_t slot, std::string_view target, std::string_view alias, int64_t observed_us) {
        if (!is_live_reaction(observed_us))
            return ESP_ERR_INVALID_STATE;

        reaction_command_t command {};
        if (target.empty() || target.size() >= sizeof(command.target) || alias.size() >= sizeof(command.alias))
            return ESP_ERR_INVALID_ARG;

        command.observed_us = observed_us;
        command.slot = slot;
        target.copy(command.target, target.size());
        alias.copy(command.alias, alias.size());
        if (xQueueSend(reaction_commands, &command, 0) != pdTRUE)
            return ESP_ERR_NO_MEM;

        xTaskNotify(network_task, comm_reaction_ready, eSetBits);
        return ESP_OK;
    }

    void comm_service_reaction_commands() {
        reaction_command_t command;
        while (xQueueReceive(reaction_commands, &command, 0) == pdTRUE) {
            if (!is_live_reaction(command.observed_us) ||
                    !clab::iot_services::reaction_is_current(command.slot, command.observed_us))
                continue;

            static constexpr char hex[] = "0123456789abcdef";
            uint8_t random[16];
            char payload[2 * sizeof(random) + 1 + sizeof(command.alias)];
            esp_fill_random(random, sizeof(random));
            for (size_t k = 0; k < sizeof(random); ++k) {
                payload[k * 2]     = hex[random[k] >> 4];
                payload[k * 2 + 1] = hex[random[k] & 15];
            }
            const auto payload_size = 2 * sizeof(random) + snprintf(payload + 2 * sizeof(random),
                    sizeof(payload) - 2 * sizeof(random), "|%s", command.alias);

            char topic[sizeof("/dev//cmd/custom/exec") + CONFIG_IOT_DEVICEUID_MAX_SIZE];
            snprintf(topic, sizeof(topic), "/dev/%s/cmd/custom/exec", command.target);
            if (comm_pub_message(topic, reinterpret_cast<const uint8_t *>(payload), payload_size) == ESP_OK)
                ESP_LOGI(TAG, "react%u sent %s to %s", static_cast<unsigned>(command.slot), command.alias, command.target);
        }

        auto due = reconnect_due_us.load();
        if (due != 0 && esp_timer_get_time() >= due && reconnect_due_us.compare_exchange_strong(due, 0) &&
                esp_mqtt_client_reconnect(comm_mqtt_client_handle) != ESP_OK) {
            int64_t idle = 0;
            reconnect_due_us.compare_exchange_strong(idle, esp_timer_get_time() + reconnect_delay_us);
        }
    }

    esp_err_t comm_pub_telemetry(bool save_pulses) {
        constexpr size_t timestamp_size = sizeof(uint32_t);
        constexpr size_t report_size = clab::iot_services::io_buffer_report_size;
        constexpr char model_name[] = MODEL_NAME;
        uint8_t frame[timestamp_size + report_size + sizeof(model_name)];

        esp_err_t result = clab::iot_services::io_buffer_report(frame + timestamp_size, report_size, save_pulses);
        if (result != ESP_OK) {
            return result;
        }

        uint32_t timestamp = network_time_is_synchronized() ? clab::iot_services::rtc_get_utc() : 0;
        if (!clab::iot_services::is_little_endian()) {
            timestamp = clab::iot_services::swap_uint32(timestamp);
        }
        memcpy(frame, &timestamp, timestamp_size);
        memcpy(frame + timestamp_size + report_size, model_name, sizeof(model_name));

        // Mbed TLS requires space for a terminator beyond the encoded bytes.
        uint8_t encoded[4 * ((sizeof(frame) + 2) / 3) + 1];
        size_t encoded_size;
        if (mbedtls_base64_encode(encoded, sizeof(encoded), &encoded_size, frame, sizeof(frame)) != 0) {
            return ESP_FAIL;
        }

        char topic[sizeof("/dev/") + CONFIG_IOT_DEVICEUID_MAX_SIZE + sizeof("/telem") - 1];
        snprintf(topic, sizeof(topic), "/dev/%s/telem", comm_get_device_uid());
        return comm_pub_message(topic, encoded, encoded_size);
    }

    esp_err_t comm_sub_message(const char *topic, comm_message_callback_t callback) {
        if (comm_mqtt_client_handle != nullptr)
            return ESP_ERR_INVALID_STATE;
        return comm_callbacks.emplace(topic, callback).second ? ESP_OK : ESP_ERR_NOT_ALLOWED;
    }

    static void discovery_server_task(void *params) {
        char rx_buffer[128];
        char addr_str[128];
        int addr_family = AF_INET;
        uint16_t port = CONFIG_MAIN_DISCOVERY_SERVICE_PORT;


        while (1) {
            struct sockaddr_in dest_addr_ip4;
            dest_addr_ip4.sin_addr.s_addr = htonl(INADDR_ANY);
            dest_addr_ip4.sin_family = AF_INET;
            dest_addr_ip4.sin_port = htons(port);
    
            int sock = socket(addr_family, SOCK_DGRAM, IPPROTO_IP);
            if (sock < 0) {
                ESP_LOGE(TAG, "Unable to create socket: errno %d", errno);
            }
            ESP_LOGI(TAG, "Socket created");
    
            #if defined(CONFIG_LWIP_NETBUF_RECVINFO)
                int enable = 1;
                lwip_setsockopt(sock, IPPROTO_IP, IP_PKTINFO, &enable, sizeof(enable));
            #endif
    
            // set timeout
            struct timeval timeout;
            timeout.tv_sec = 60 * 10;
            timeout.tv_usec = 0;
            if (setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) < 0) {
                ESP_LOGE(TAG, "Failed to set sock options: errno %d", errno);
                break;
            }
            
            // set broadcast
            int bc = 1;
            if (setsockopt(sock, SOL_SOCKET, SO_BROADCAST, &bc, sizeof(bc)) < 0) {
                ESP_LOGE(TAG, "Failed to set sock options: errno %d", errno);
                break;
            }
    
            int err = bind(sock, (struct sockaddr *)&dest_addr_ip4, sizeof(dest_addr_ip4));
            if (err < 0) {
                ESP_LOGE(TAG, "Socket unable to bind: errno %d", errno);
                break;
            }
            ESP_LOGI(TAG, "Socket bound, port %d", port);
    
            struct sockaddr_storage source_addr; // Large enough for both IPv4 or IPv6
            socklen_t socklen = sizeof(source_addr);
    
            #if defined(CONFIG_LWIP_NETBUF_RECVINFO) 
                struct iovec iov;
                struct msghdr msg;
                struct cmsghdr *cmsgtmp;
                u8_t cmsg_buf[CMSG_SPACE(sizeof(struct in_pktinfo))];
    
                iov.iov_base = rx_buffer;
                iov.iov_len = sizeof(rx_buffer);
                msg.msg_control = cmsg_buf;
                msg.msg_controllen = sizeof(cmsg_buf);
                msg.msg_flags = 0;
                msg.msg_iov = &iov;
                msg.msg_iovlen = 1;
                msg.msg_name = (struct sockaddr *)&source_addr;
                msg.msg_namelen = socklen;
            #endif


            while (1) {
                ESP_LOGI(TAG, "Waiting for data");
                #if defined(CONFIG_LWIP_NETBUF_RECVINFO)
                    int len = recvmsg(sock, &msg, 0);
                #else
                    int len = recvfrom(sock, rx_buffer, sizeof(rx_buffer) - 1, 0, (struct sockaddr *)&source_addr, &socklen);
                #endif
                if (len < 0) {
                    ESP_LOGE(TAG, "recvfrom failed: errno %d", errno);
                    break;
                }
                // Data received
                else {
                    // Get the sender's ip address as string
                    if (source_addr.ss_family == PF_INET) {
                        inet_ntoa_r(((struct sockaddr_in *)&source_addr)->sin_addr, addr_str, sizeof(addr_str) - 1);
                        #if defined(CONFIG_LWIP_NETBUF_RECVINFO)
                            for ( cmsgtmp = CMSG_FIRSTHDR(&msg); cmsgtmp != NULL; cmsgtmp = CMSG_NXTHDR(&msg, cmsgtmp) ) {
                                if ( cmsgtmp->cmsg_level == IPPROTO_IP && cmsgtmp->cmsg_type == IP_PKTINFO ) {
                                    struct in_pktinfo *pktinfo;
                                    pktinfo = (struct in_pktinfo*)CMSG_DATA(cmsgtmp);
                                    ESP_LOGI(TAG, "dest ip: %s", inet_ntoa(pktinfo->ipi_addr));
                                }
                            }
                        #endif
                    } else if (source_addr.ss_family == PF_INET6) {
                        inet6_ntoa_r(((struct sockaddr_in6 *)&source_addr)->sin6_addr, addr_str, sizeof(addr_str) - 1);
                    }

                    rx_buffer[len] = 0; // Null-terminate whatever we received and treat like a string...
                    ESP_LOGI(TAG, "Received %d bytes from %s:", len, addr_str);
                    ESP_LOGI(TAG, "%s", rx_buffer);


                    if (strcmp(rx_buffer, "HELLO!") == 0) {
                        
                        ESP_LOGI(TAG, "Discovery request received!");


                        uint32_t address;
                        esp_err_t result = clab::iot_services::wifi_get_ip(&address);
                        if (result != ESP_OK) {
                            ESP_LOGE(TAG, "Error occurred during ip get");
                            break;
                        }
                        
                        len = sprintf(rx_buffer, "HELLO!\n%s\n%d.%d.%d.%d\n%d\n", comm_device_address, ((uint8_t *)&address)[0], ((uint8_t *)&address)[1]
                            ,((uint8_t *)&address)[2], ((uint8_t *)&address)[3], CONFIG_MAIN_MQTT_BROKER_LISTEN_PORT);
    
    
                        int err = sendto(sock, rx_buffer, len, 0, (struct sockaddr *)&source_addr, sizeof(source_addr));
                        if (err < 0) {
                            ESP_LOGE(TAG, "Error occurred during sending: errno %d", errno);
                            break;
                        }
                    } 
                }
            }

            if (sock != -1) {
                ESP_LOGE(TAG, "Shutting down socket and restarting...");
                shutdown(sock, 0);
                close(sock);
            }
        }
        
        vTaskDelete(comm_discovery_server_task_handle);
    }

    esp_err_t comm_discovery_server_start() {
        auto task_result = xTaskCreate(discovery_server_task, "discovery_server", 4096, NULL, tskIDLE_PRIORITY, &comm_discovery_server_task_handle); 
        if (task_result != pdPASS ) {
            ESP_LOGE(TAG, "Error occurred during discovery task creation...");
            return ESP_FAIL;
        }
        ESP_LOGI(TAG, "Discovery server task launched...");

        return ESP_OK;
    }

    static constexpr std::string_view discovery_hello { "HELLO!" };

    static bool parse_discovery_reply(std::string_view reply, char *address_buffer, uint32_t *port) {
        if (reply.find('\0') != std::string_view::npos) {
            return false;
        }

        std::array<std::string_view, 4> fields;
        for (auto &field : fields) {
            const auto newline = reply.find('\n');
            if (newline == std::string_view::npos) {
                return false;
            }

            field = reply.substr(0, newline);
            if (!field.empty() && field.back() == '\r') {
                field.remove_suffix(1);
            }
            reply.remove_prefix(newline + 1);
        }

        const auto &[greeting, device_uid, broker_ip, broker_port] = fields;
        if (!reply.empty() || greeting != discovery_hello || device_uid.empty() ||
                broker_ip.empty() || broker_ip.size() >= INET_ADDRSTRLEN) {
            return false;
        }

        char ip_text[INET_ADDRSTRLEN] = {};
        memcpy(ip_text, broker_ip.data(), broker_ip.size());

        // Require dotted decimal as advertised by the responder. lwIP can parse other IPv4 forms.
        struct in_addr address;
        char canonical_ip[INET_ADDRSTRLEN];
        if (inet_pton(AF_INET, ip_text, &address) != 1 ||
                inet_ntoa_r(address, canonical_ip, sizeof(canonical_ip)) == nullptr ||
                broker_ip != canonical_ip || address.s_addr == htonl(INADDR_ANY) ||
                address.s_addr == htonl(INADDR_BROADCAST)) {
            return false;
        }

        uint16_t tcp_port = 0;
        const char *port_end = broker_port.data() + broker_port.size();
        const auto parsed_port = std::from_chars(broker_port.data(), port_end, tcp_port);
        if (parsed_port.ec != std::errc{} || parsed_port.ptr != port_end || tcp_port == 0) {
            return false;
        }

        memcpy(address_buffer, ip_text, broker_ip.size() + 1);
        *port = tcp_port;
        return true;
    }

    esp_err_t comm_discovery_request_server_info(char *address_buffer, size_t address_buffer_size, uint32_t *port) {
        if (address_buffer == nullptr || address_buffer_size < INET_ADDRSTRLEN || port == nullptr) {
            return ESP_ERR_INVALID_ARG;
        }

        ESP_LOGI(TAG, "Starting discovery...");

        uint32_t address, netmask;
        esp_err_t result = clab::iot_services::wifi_get_ip(&address, &netmask);
        if (result != ESP_OK) {
            ESP_LOGE(TAG, "Error occurred during ip get");
            return ESP_FAIL;
        }

        ESP_LOGI(TAG, "Found network configuration: IP:%d.%d.%d.%d, NETMASK:%d.%d.%d.%d", 
                ((uint8_t *)&address)[0], ((uint8_t *)&address)[1],((uint8_t *)&address)[2], ((uint8_t *)&address)[3],
                ((uint8_t *)&netmask)[0], ((uint8_t *)&netmask)[1],((uint8_t *)&netmask)[2], ((uint8_t *)&netmask)[3]);


        uint32_t broadcast_address = address | (~netmask);
        ESP_LOGI(TAG, "Using broadcast address -> IP:%d.%d.%d.%d", ((uint8_t *)&broadcast_address)[0], 
                ((uint8_t *)&broadcast_address)[1],((uint8_t *)&broadcast_address)[2], ((uint8_t *)&broadcast_address)[3]);


        struct sockaddr_in dest_addr_ip4;
        dest_addr_ip4.sin_addr.s_addr = broadcast_address;
        dest_addr_ip4.sin_family = AF_INET;
        dest_addr_ip4.sin_port = htons(CONFIG_MAIN_DISCOVERY_SERVICE_PORT);

        int sock = socket(AF_INET, SOCK_DGRAM, IPPROTO_IP);
        if (sock < 0) {
            ESP_LOGE(TAG, "Unable to create socket: errno %d", errno);
            return ESP_FAIL;
        }
        ESP_LOGI(TAG, "Socket created");

        // set timeout
        struct timeval timeout;
        timeout.tv_sec = 10;
        timeout.tv_usec = 0;
        if (setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)) < 0) {
            ESP_LOGE(TAG, "Failed to set sock options: errno %d", errno);
            closesocket(sock);
            return ESP_FAIL;
        }
        
        // set broadcast
        int bc = 1;
        if (setsockopt(sock, SOL_SOCKET, SO_BROADCAST, &bc, sizeof(bc)) < 0) {
            ESP_LOGE(TAG, "Failed to set sock options: errno %d", errno);
            closesocket(sock);
            return ESP_FAIL;
        }

        int err = sendto(sock, discovery_hello.data(), discovery_hello.size(), 0,
                (struct sockaddr *)&dest_addr_ip4, sizeof(dest_addr_ip4));
        if (err < 0) {
            ESP_LOGE(TAG, "Error occurred during sending: errno %d", errno);
            closesocket(sock);
            return ESP_FAIL;
        }

        char rx_buffer[128];
        const auto received_size = recvfrom(sock, rx_buffer, sizeof(rx_buffer), 0, nullptr, nullptr);
        if (received_size < 0) {
            ESP_LOGE(TAG, "recvfrom failed: errno %d", errno);
            closesocket(sock);
            return ESP_FAIL;
        }
        closesocket(sock);

        const auto reply_size = static_cast<size_t>(received_size);
        if (reply_size >= sizeof(rx_buffer) ||
                !parse_discovery_reply(std::string_view(rx_buffer, reply_size), address_buffer, port)) {
            ESP_LOGW(TAG, "Ignoring invalid broker discovery reply");
            return ESP_ERR_INVALID_RESPONSE;
        }

        ESP_LOGI(TAG, "Discovered MQTT broker %s:%u", address_buffer, static_cast<unsigned int>(*port));
        return ESP_OK;
    }

}
