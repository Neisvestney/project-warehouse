#include "indicator.h"

#include <stdatomic.h>

#include "driver/gpio.h"
#include "esp_log.h"
#include "esp_timer.h"

enum { UNCONFIGURED, WIFI, WMS, ONLINE, UPLOAD, REJECTED, FAULT };
static atomic_bool configured, network, online, uploading, rejected, fault;

void indicator_configured(void) { atomic_store(&configured, true); }
void indicator_network(bool connected) { atomic_store(&network, connected); }
void indicator_online(bool connected) { atomic_store(&online, connected); }
void indicator_upload(bool active) { atomic_store(&uploading, active); }
void indicator_rejected(void) { atomic_store(&rejected, true); }
void indicator_fault(void) { atomic_store(&fault, true); }

static int state(void)
{
    if (atomic_load(&fault)) return FAULT;
    if (atomic_load(&rejected)) return REJECTED;
    if (!atomic_load(&configured)) return UNCONFIGURED;
    if (!atomic_load(&network)) return WIFI;
    if (!atomic_load(&online)) return WMS;
    return atomic_load(&uploading) ? UPLOAD : ONLINE;
}

static bool lit(int mode, int ms)
{
    switch (mode) {
    case WIFI: return ms % 1000 < 500;
    case WMS:
    case REJECTED: {
        int phase = ms % 2000;
        return phase < (mode == WMS ? 500 : 750) && phase % 250 < 100;
    }
    case ONLINE: return ms % 5000 < 100;
    case UPLOAD: return ms % 250 < 125;
    case FAULT: return true;
    default: return false;
    }
}

static void update(void *arg)
{
    (void)arg;
    static int previous = -1, level = 0;
    static int64_t start;
    int current = state();
    int64_t now = esp_timer_get_time();
    if (current != previous) {
        previous = current;
        start = now;
    }
    int next = lit(current, (int)(((now - start) / 1000) % 10000));
    if (next != level && gpio_set_level(GPIO_NUM_2, next) == ESP_OK) {
        level = next;
    }
}

void indicator_start(void)
{
    const gpio_config_t led = {
        .pin_bit_mask = 1ULL << GPIO_NUM_2,
        .mode = GPIO_MODE_OUTPUT
    };
    const esp_timer_create_args_t args = { .callback = update, .name = "indicator", .skip_unhandled_events = true };
    esp_timer_handle_t timer;
    if (gpio_set_level(GPIO_NUM_2, 0) != ESP_OK || gpio_config(&led) != ESP_OK ||
        esp_timer_create(&args, &timer) != ESP_OK) {
        ESP_LOGW("gateway", "Indicator unavailable");
        return;
    }
    if (esp_timer_start_periodic(timer, 25000) != ESP_OK) {
        esp_timer_delete(timer);
        ESP_LOGW("gateway", "Indicator timer unavailable");
    }
}
