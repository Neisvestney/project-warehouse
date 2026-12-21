#include "telemetry.h"
#include "gateway.h"

#include <stdio.h>
#include <string.h>

#include "esp_heap_caps.h"
#include "esp_wifi.h"

typedef struct {
    const char *kind;
    int64_t ms;
    unsigned reason, bytes, wait, write, response, queue;
    unsigned free, minimum, largest;
    int rssi;
    int phy, channel, power, socket_error;
    unsigned open_ms, max_stall_ms, rate_bps;
    bool https;
    bool ok;
    char parent[56];
} event_t;

#define CAPACITY (8192 / sizeof(event_t))
static event_t events[CAPACITY];
static portMUX_TYPE lock = portMUX_INITIALIZER_UNLOCKED;
static uint64_t head, tail, dropped;
static uint64_t batch_start, batch_end, batch_dropped;
static atomic_bool upload_sample;

static void record(event_t *event)
{
    event->ms = gateway_now_ms();
    portENTER_CRITICAL(&lock);
    if (tail - head == CAPACITY) {
        ++head;
        ++dropped;
    }
    events[tail++ % CAPACITY] = *event;
    portEXIT_CRITICAL(&lock);
}

void telemetry_disconnect(bool wifi, unsigned reason)
{
    event_t event = {.kind = wifi ? "wifiDown" : "sessionDown", .reason = reason};
    record(&event);
}

void telemetry_upload(const char *traceparent, bool finished, bool ok, uint32_t bytes,
                      uint32_t wait_ms, uint32_t write_ms, uint32_t response_ms, uint32_t queue_bytes,
                      bool https, uint32_t open_ms, uint32_t max_stall_ms, int socket_error,
                      uint32_t rate_bps)
{
    event_t event = {
        .kind = finished ? "upload" : "progress", .ok = ok, .bytes = bytes,
        .wait = wait_ms, .write = write_ms, .response = response_ms, .queue = queue_bytes,
        .https = https, .open_ms = open_ms, .max_stall_ms = max_stall_ms, .socket_error = socket_error,
        .rate_bps = rate_bps,
    };
    if (traceparent && strlen(traceparent) == 55 && strspn(traceparent, "0123456789abcdef-") == 55) {
        memcpy(event.parent, traceparent, 55);
    }
    record(&event);
    atomic_store(&upload_sample, true);
}

static void sample(void)
{
    int rssi;
    if (esp_wifi_sta_get_rssi(&rssi) != ESP_OK) {
        return;
    }
    multi_heap_info_t info;
    wifi_phy_mode_t phy;
    uint8_t channel;
    wifi_second_chan_t second;
    int8_t power;
    heap_caps_get_info(&info, MALLOC_CAP_8BIT);
    event_t event = {
        .kind = "sample", .rssi = rssi, .free = info.total_free_bytes,
        .minimum = info.minimum_free_bytes, .largest = info.largest_free_block,
        .phy = esp_wifi_sta_get_negotiated_phymode(&phy) == ESP_OK ? (int)phy : -1,
        .channel = esp_wifi_get_channel(&channel, &second) == ESP_OK ? channel : 0,
        .power = esp_wifi_get_max_tx_power(&power) == ESP_OK ? power : -1,
    };
    record(&event);
}

size_t telemetry_batch(char buffer[4096])
{
    static int64_t next_sample;
    if (atomic_exchange(&upload_sample, false) || gateway_now_ms() >= next_sample) {
        sample();
        next_sample = gateway_now_ms() + 30000;
    }
    portENTER_CRITICAL(&lock);
    uint64_t start = head, end = tail;
    batch_dropped = dropped;
    portEXIT_CRITICAL(&lock);
    int used = snprintf(buffer, 4096, "{\"type\":\"telemetry\",\"dropped\":%llu,\"events\":[", batch_dropped);
    batch_start = batch_end = start;
    while (batch_end < end && batch_end - start < 16) {
        portENTER_CRITICAL(&lock);
        bool overwritten = batch_end < head;
        event_t e = events[batch_end % CAPACITY];
        portEXIT_CRITICAL(&lock);
        if (overwritten) {
            break;
        }
        int n = snprintf(buffer + used, 4096 - used, "%s{\"kind\":\"%s\",\"ms\":%lld",
                         batch_end == start ? "" : ",", e.kind, e.ms);
        if (n < 0 || used + n >= 4096) {
            break;
        }
        char *fields = buffer + used + n;
        size_t space = 4096 - used - n;
        int extra;
        if (strcmp(e.kind, "sample") == 0) {
            extra = snprintf(fields, space, ",\"rssi\":%d,\"free\":%u,\"minimum\":%u,\"largest\":%u,"
                             "\"phy\":%d,\"channel\":%d,\"maxTxQuarterDbm\":%d}",
                             e.rssi, e.free, e.minimum, e.largest, e.phy, e.channel, e.power);
        } else if (strcmp(e.kind, "upload") == 0 || strcmp(e.kind, "progress") == 0) {
            extra = snprintf(fields, space, ",\"bytes\":%u,\"waitMs\":%u,\"writeMs\":%u,"
                             "\"responseMs\":%u,\"queueBytes\":%u,\"https\":%d,\"openMs\":%u,"
                             "\"maxStallMs\":%u,\"socketError\":%d,\"rateBps\":%u%s%s%s%s}",
                             e.bytes, e.wait, e.write, e.response, e.queue,
                             e.https, e.open_ms, e.max_stall_ms, e.socket_error, e.rate_bps,
                             strcmp(e.kind, "upload") ? "" : (e.ok ? ",\"ok\":1" : ",\"ok\":0"),
                             *e.parent ? ",\"traceparent\":\"" : "", e.parent, *e.parent ? "\"" : "");
        } else {
            extra = snprintf(fields, space, ",\"reason\":%u}", e.reason);
        }
        if (extra < 0) {
            break;
        }
        n += extra;
        if (used + n + 2 > 4096) {
            break;
        }
        used += n;
        ++batch_end;
    }
    memcpy(buffer + used, "]}", 2);
    return batch_end == start ? 0 : used + 2;
}

void telemetry_sent(void)
{
    portENTER_CRITICAL(&lock);
    // Evictions during transmission only count if the event wasn't sent.
    dropped -= (head < batch_end ? head : batch_end) - batch_start;
    if (head < batch_end) {
        head = batch_end;
    }
    dropped -= batch_dropped;
    portEXIT_CRITICAL(&lock);
}
