#include "gateway.h"
#include "indicator.h"
#include "telemetry.h"

#include <string.h>

#include "esp_event.h"
#include "esp_log.h"
#include "esp_netif_sntp.h"
#include "esp_wifi.h"
#include "freertos/task.h"
#include "nvs_flash.h"

static const char *TAG = "gateway";
static atomic_uint network_epoch;
static atomic_bool has_address;
static gateway_settings_t settings;

static void wifi_event(void *arg, esp_event_base_t base, int32_t event, void *data)
{
    (void)arg;
    if (base == IP_EVENT && event == IP_EVENT_STA_GOT_IP) {
        const ip_event_got_ip_t *ip = data;
        if (ip->ip_changed) {
            atomic_fetch_add(&network_epoch, 1);
        }
        atomic_store(&has_address, true);
        indicator_network(true);
    } else {
        if (base == WIFI_EVENT && event == WIFI_EVENT_STA_DISCONNECTED) {
            const wifi_event_sta_disconnected_t *disconnect = data;
            telemetry_disconnect(true, disconnect->reason);
            ESP_LOGW(TAG, "Wi-Fi disconnected, reason=%u", (unsigned)disconnect->reason);
        }
        atomic_store(&has_address, false);
        indicator_network(false);
        atomic_fetch_add(&network_epoch, 1);
    }
}

void app_main(void)
{
    indicator_start();
    esp_err_t result = nvs_flash_init();
    if (result != ESP_OK) {
        ESP_LOGE(TAG, "NVS init failed: %s", esp_err_to_name(result));
        indicator_fault();
        return;
    }
    gateway_setup_start();
    if (!gateway_settings_load(&settings)) {
        return;
    }

    indicator_configured();
    ESP_ERROR_CHECK(esp_netif_init());
    ESP_ERROR_CHECK(esp_event_loop_create_default());
    esp_netif_t *wifi = esp_netif_create_default_wifi_sta();
    ESP_ERROR_CHECK(wifi ? ESP_OK : ESP_ERR_NO_MEM);
    wifi_init_config_t wifi_init = WIFI_INIT_CONFIG_DEFAULT();
    ESP_ERROR_CHECK(esp_wifi_init(&wifi_init));
    ESP_ERROR_CHECK(esp_wifi_set_storage(WIFI_STORAGE_RAM));
    ESP_ERROR_CHECK(esp_event_handler_register(WIFI_EVENT, WIFI_EVENT_STA_DISCONNECTED, wifi_event, NULL));
    ESP_ERROR_CHECK(esp_event_handler_register(IP_EVENT, IP_EVENT_STA_LOST_IP, wifi_event, NULL));
    ESP_ERROR_CHECK(esp_event_handler_register(IP_EVENT, IP_EVENT_STA_GOT_IP, wifi_event, NULL));
    ESP_ERROR_CHECK(esp_wifi_set_mode(WIFI_MODE_STA));
    wifi_config_t config = { .sta = { .threshold.authmode = settings.password[0] ? WIFI_AUTH_WPA2_PSK : WIFI_AUTH_OPEN,
                                     .pmf_cfg = { .capable = true } } };
    memcpy(config.sta.ssid, settings.ssid, sizeof(config.sta.ssid));
    memcpy(config.sta.password, settings.password, sizeof(config.sta.password));
    ESP_ERROR_CHECK(esp_wifi_set_config(WIFI_IF_STA, &config));
    ESP_ERROR_CHECK(esp_wifi_start());
    ESP_ERROR_CHECK(esp_wifi_set_ps(WIFI_PS_NONE));

    esp_sntp_config_t sntp = ESP_NETIF_SNTP_DEFAULT_CONFIG("pool.ntp.org");
    sntp.start = false;
    ESP_ERROR_CHECK(esp_netif_sntp_init(&sntp));
    bool sntp_started = false;
    bool time_ready = false;
    int retry_ms = 1000;
    while (true) {
        if (!atomic_load(&has_address)) {
            esp_wifi_connect();
            vTaskDelay(pdMS_TO_TICKS(3000));
            continue;
        }
        unsigned epoch = atomic_load(&network_epoch);
        esp_netif_ip_info_t ip;
        if (esp_netif_get_ip_info(wifi, &ip) != ESP_OK || !ip.ip.addr) {
            vTaskDelay(pdMS_TO_TICKS(1000));
            continue;
        }
        if (!sntp_started) {
            ESP_ERROR_CHECK(esp_netif_sntp_start());
            sntp_started = true;
        }
        if (!time_ready) {
            time_ready = esp_netif_sntp_sync_wait(pdMS_TO_TICKS(3000)) == ESP_OK;
            continue;
        }
        if (!atomic_load(&has_address) || epoch != atomic_load(&network_epoch)) {
            continue;
        }
        int64_t started = gateway_now_ms();
        int status = gateway_run(&settings, &ip, &network_epoch, epoch);
        if (status == 401) {
            indicator_rejected();
            ESP_LOGW(TAG, "Device token rejected. Run setup with a valid token.");
            return;
        }
        if (status == 400 || status == 404) {
            ESP_LOGW(TAG, "WMS returned HTTP %d. Check the gateway endpoint and subprotocol.", status);
        }
        if (gateway_now_ms() - started >= 30000) {
            retry_ms = 1000;
        }
        vTaskDelay(pdMS_TO_TICKS(status == 409 ? 5000 : retry_ms));
        if (retry_ms < 30000) {
            retry_ms = retry_ms <= 15000 ? retry_ms * 2 : 30000;
        }
    }
}
