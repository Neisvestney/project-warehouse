#pragma once

#include <stdatomic.h>
#include <stddef.h>

#include "esp_netif.h"
#include "freertos/FreeRTOS.h"
#include "freertos/message_buffer.h"
#include "freertos/queue.h"
#include "setup.h"

#define COMMAND_LIMIT 8192
#define CHUNK_LIMIT 4096
#define REPLY_LIMIT (64 * 1024)
#define BODY_LIMIT (32 * 1024)
#define UPLOAD_PRINTER_WRITE_IDLE_MS 15000

typedef struct {
    const gateway_settings_t *settings;
    esp_netif_ip_info_t wifi;
    MessageBufferHandle_t incoming;
    QueueHandle_t outgoing;
    atomic_bool stopped;
} gateway_session_t;

typedef struct {
    char *data;
    size_t size;
    size_t capacity;
} gateway_reply_t;

int64_t gateway_now_ms(void);
int gateway_wait_socket(int fd, bool write, int64_t deadline, const atomic_bool *stopped);
int gateway_run(const gateway_settings_t *settings, const esp_netif_ip_info_t *wifi,
                const atomic_uint *network_epoch, unsigned epoch);
void gateway_printer_task(void *arg);
