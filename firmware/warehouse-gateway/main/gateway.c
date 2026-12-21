#include "gateway.h"
#include "indicator.h"
#include "telemetry.h"

#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>

#include "esp_crt_bundle.h"
#include "esp_log.h"
#include "esp_random.h"
#include "esp_timer.h"
#include "esp_tls.h"
#include "freertos/semphr.h"
#include "freertos/task.h"
#include "lwip/sockets.h"
#include "mbedtls/base64.h"
#include "mbedtls/platform_util.h"
#include "mbedtls/sha1.h"

#define READ_TIMEOUT 5000
#define TUNNEL_PATH "/api/print-planning/warehouse-gateways/connect"
#define SUBPROTOCOL "warehouse-gateway.v1"
#define WS_GUID "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"

typedef struct {
    esp_tls_t *tls;
    int fd;
    SemaphoreHandle_t worker_done;
    const atomic_uint *network_epoch;
    unsigned epoch;
    size_t read_offset;
    size_t read_size;
    unsigned char rx[2048];
    unsigned char tx[2048];
    unsigned char message[COMMAND_LIMIT + 1];
    size_t message_size;
    unsigned opcode;
    bool telemetry;
    int64_t next_batch;
    gateway_session_t commands;
} tunnel_t;

int64_t gateway_now_ms(void)
{
    return esp_timer_get_time() / 1000;
}

int gateway_wait_socket(int fd, bool write, int64_t deadline, const atomic_bool *stopped)
{
    while (!stopped || !atomic_load(stopped)) {
        int64_t remaining = deadline - gateway_now_ms();
        if (remaining <= 0) {
            return 0;
        }
        struct timeval timeout = { .tv_usec = 1000 * (remaining < 100 ? remaining : 100) };
        fd_set fds;
        FD_ZERO(&fds);
        FD_SET(fd, &fds);
        int ready = select(fd + 1, write ? NULL : &fds, write ? &fds : NULL, NULL, &timeout);
        if (ready != 0 && (ready > 0 || errno != EINTR)) {
            return ready;
        }
    }
    return -1;
}

static bool network_up(const tunnel_t *tunnel)
{
    return atomic_load(tunnel->network_epoch) == tunnel->epoch;
}

static int wait_tls(tunnel_t *tunnel, int error, int64_t deadline)
{
    while (network_up(tunnel)) {
        int64_t slice = gateway_now_ms() + 100;
        int ready = gateway_wait_socket(tunnel->fd, error == ESP_TLS_ERR_SSL_WANT_WRITE,
                                        slice < deadline ? slice : deadline, &tunnel->commands.stopped);
        if (ready || gateway_now_ms() >= deadline) {
            return ready;
        }
    }
    return -1;
}

static int fill_input(tunnel_t *tunnel, int64_t deadline)
{
    while (network_up(tunnel)) {
        int count = esp_tls_conn_read(tunnel->tls, tunnel->rx, sizeof(tunnel->rx));
        if (count > 0) {
            tunnel->read_offset = 0;
            tunnel->read_size = count;
            return count;
        }
        if (count != ESP_TLS_ERR_SSL_WANT_READ && count != ESP_TLS_ERR_SSL_WANT_WRITE) {
            return -1;
        }
        int ready = wait_tls(tunnel, count, deadline);
        if (ready <= 0) {
            return ready;
        }
    }
    return -1;
}

static bool read_bytes(tunnel_t *tunnel, void *output, size_t size, int64_t deadline)
{
    unsigned char *data = output;
    while (size && network_up(tunnel) && gateway_now_ms() < deadline) {
        if (tunnel->read_offset == tunnel->read_size && fill_input(tunnel, deadline) <= 0) {
            return false;
        }
        size_t available = tunnel->read_size - tunnel->read_offset;
        size_t count = size < available ? size : available;
        memcpy(data, tunnel->rx + tunnel->read_offset, count);
        tunnel->read_offset += count;
        data += count;
        size -= count;
    }
    return size == 0;
}

static bool write_bytes(tunnel_t *tunnel, const void *input, size_t size, int64_t deadline)
{
    const unsigned char *data = input;
    while (size && network_up(tunnel) && gateway_now_ms() < deadline) {
        int count = esp_tls_conn_write(tunnel->tls, data, size);
        if (count > 0) {
            data += count;
            size -= count;
        } else if ((count != ESP_TLS_ERR_SSL_WANT_READ && count != ESP_TLS_ERR_SSL_WANT_WRITE) ||
                   wait_tls(tunnel, count, deadline) <= 0) {
            return false;
        }
    }
    return size == 0;
}

static bool has_token(const char *list, const char *token)
{
    while (*list) {
        list += strspn(list, " \t,");
        size_t length = strcspn(list, ",");
        size_t end = length;
        while (end && (list[end - 1] == ' ' || list[end - 1] == '\t')) {
            end--;
        }
        if (end == strlen(token) && strncasecmp(list, token, end) == 0) {
            return true;
        }
        list += length;
    }
    return false;
}

static int read_upgrade(tunnel_t *tunnel, const char *expected, int64_t deadline)
{
    char *header = (char *)tunnel->message;
    size_t size = 0;
    for (; size < COMMAND_LIMIT; size++) {
        if (!read_bytes(tunnel, header + size, 1, deadline) || !header[size]) {
            return 0;
        }
        if (size >= 3 && memcmp(header + size - 3, "\r\n\r\n", 4) == 0) {
            break;
        }
    }
    if (size == COMMAND_LIMIT) {
        return 0;
    }
    header[size + 1] = '\0';
    char *line = strstr(header, "\r\n");
    *line = '\0';
    if (strlen(header) < 12 || strncmp(header, "HTTP/1.1 ", 9) != 0 ||
        strspn(header + 9, "0123456789") != 3 || (header[12] && header[12] != ' ')) {
        return 0;
    }
    int status = atoi(header + 9);
    if (status != 101) {
        return status;
    }

    bool upgrade = false;
    bool connection = false;
    bool accept = false;
    bool protocol = false;
    for (line += 2; strncmp(line, "\r\n", 2) != 0;) {
        char *end = strstr(line, "\r\n");
        char *next = end + 2;
        *end = '\0';
        char *value = strchr(line, ':');
        if (!value) {
            return 0;
        }
        *value++ = '\0';
        value += strspn(value, " \t");
        while (end > value && (end[-1] == ' ' || end[-1] == '\t')) {
            *--end = '\0';
        }
        if (strcasecmp(line, "Upgrade") == 0) {
            upgrade |= has_token(value, "websocket");
        } else if (strcasecmp(line, "X-Warehouse-Telemetry") == 0) {
            tunnel->telemetry = strcmp(value, "1") == 0;
        } else if (strcasecmp(line, "Connection") == 0) {
            connection |= has_token(value, "Upgrade");
        } else if (strcasecmp(line, "Sec-WebSocket-Accept") == 0) {
            if (accept || strcmp(value, expected) != 0) {
                return 0;
            }
            accept = true;
        } else if (strcasecmp(line, "Sec-WebSocket-Protocol") == 0) {
            if (protocol || strcmp(value, SUBPROTOCOL) != 0) {
                return 0;
            }
            protocol = true;
        } else if (strcasecmp(line, "Sec-WebSocket-Extensions") == 0) {
            return 0;
        }
        line = next;
    }
    return upgrade && connection && accept && protocol ? 101 : 0;
}

static int connect_wms(tunnel_t *tunnel)
{
    const char *server = tunnel->commands.settings->server;
    const char *port = strchr(server, ':');
    const esp_tls_cfg_t tls_config = { .crt_bundle_attach = esp_crt_bundle_attach, .timeout_ms = READ_TIMEOUT };
    if (esp_tls_conn_new_sync(server, port ? port - server : strlen(server),
                             port ? atoi(port + 1) : 443, &tls_config, tunnel->tls) != 1 ||
        esp_tls_get_conn_sockfd(tunnel->tls, &tunnel->fd) != ESP_OK ||
        fcntl(tunnel->fd, F_SETFL, O_NONBLOCK) < 0) {
        return 0;
    }

    unsigned char random_key[16];
    unsigned char key[25];
    unsigned char hash[20];
    unsigned char accept[29];
    char challenge[sizeof(key) + sizeof(WS_GUID)];
    size_t encoded;
    esp_fill_random(random_key, sizeof(random_key));
    if (mbedtls_base64_encode(key, sizeof(key), &encoded, random_key, sizeof(random_key)) != 0) {
        return 0;
    }
    int length = snprintf(challenge, sizeof(challenge), "%s%s", (char *)key, WS_GUID);
    if (mbedtls_sha1((const unsigned char *)challenge, length, hash) != 0 ||
        mbedtls_base64_encode(accept, sizeof(accept), &encoded, hash, sizeof(hash)) != 0) {
        return 0;
    }
    char *request = (char *)tunnel->tx;
    length = snprintf(request, sizeof(tunnel->tx),
                      "GET " TUNNEL_PATH " HTTP/1.1\r\nHost: %s\r\n"
                      "Upgrade: websocket\r\nConnection: Upgrade\r\n"
                      "Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: %s\r\n"
                      "Sec-WebSocket-Protocol: " SUBPROTOCOL "\r\n"
                      "X-Warehouse-Pull: 1\r\n"
                      "X-Warehouse-Gateway-Upload-Timeout: 900000\r\nAuthorization: Bearer %s\r\n\r\n",
                      server, (char *)key, tunnel->commands.settings->token);
    int64_t deadline = gateway_now_ms() + READ_TIMEOUT;
    bool sent = length > 0 && length < sizeof(tunnel->tx) && write_bytes(tunnel, request, length, deadline);
    mbedtls_platform_zeroize(request, sizeof(tunnel->tx));
    return sent ? read_upgrade(tunnel, (const char *)accept, deadline) : 0;
}

static bool send_frame(tunnel_t *tunnel, unsigned opcode, const void *payload, size_t size)
{
    unsigned char header[14] = { 0x80 | opcode };
    size_t length = 2;
    if (size < 126) {
        header[1] = 0x80 | size;
    } else if (size <= UINT16_MAX) {
        header[1] = 0xfe;
        header[2] = size >> 8;
        header[3] = size;
        length = 4;
    } else {
        header[1] = 0xff;
        length = 10;
        for (size_t i = length; i > 2; i--) {
            header[i - 1] = (uint64_t)size >> (8 * (length - i));
        }
    }
    unsigned char *mask = header + length;
    esp_fill_random(mask, 4);
    int64_t deadline = gateway_now_ms() + READ_TIMEOUT;
    if (!write_bytes(tunnel, header, length + 4, deadline)) {
        return false;
    }
    const unsigned char *data = payload;
    for (size_t offset = 0; offset < size;) {
        size_t count = size - offset;
        if (count > sizeof(tunnel->tx)) {
            count = sizeof(tunnel->tx);
        }
        for (size_t i = 0; i < count; i++) {
            tunnel->tx[i] = data[offset + i] ^ mask[(offset + i) % 4];
        }
        if (!write_bytes(tunnel, tunnel->tx, count, deadline)) {
            return false;
        }
        offset += count;
    }
    return true;
}

static bool flush_events(tunnel_t *tunnel)
{
    if (!tunnel->telemetry || gateway_now_ms() < tunnel->next_batch) {
        return true;
    }
    // The upper half is free even when a complete binary chunk is waiting for the printer.
    _Static_assert(COMMAND_LIMIT >= CHUNK_LIMIT + 4096, "Telemetry buffer overlaps upload");
    char *buffer = (char *)tunnel->message + CHUNK_LIMIT + 1;
    size_t size = telemetry_batch(buffer);
    if (size) {
        if (!send_frame(tunnel, 1, buffer, size)) {
            return false;
        }
        telemetry_sent();
    }
    tunnel->next_batch = gateway_now_ms() + 5000;
    return true;
}

static bool read_frame(tunnel_t *tunnel)
{
    unsigned char header[2];
    int64_t deadline = gateway_now_ms() + READ_TIMEOUT;
    if (!read_bytes(tunnel, header, sizeof(header), deadline) || (header[0] & 0x70) || (header[1] & 0x80)) {
        return false;
    }
    bool fin = header[0] & 0x80;
    unsigned opcode = header[0] & 0x0f;
    size_t size = header[1];
    if (opcode >= 8) {
        unsigned char payload[125];
        if (!fin || size > sizeof(payload) || !read_bytes(tunnel, payload, size, deadline)) {
            return false;
        }
        if (opcode == 8) {
            if (size != 1) {
                send_frame(tunnel, 8, payload, size);
            }
            return false;
        }
        return opcode == 10 || (opcode == 9 && send_frame(tunnel, 10, payload, size));
    }
    if (size == 126) {
        if (!read_bytes(tunnel, header, sizeof(header), deadline)) {
            return false;
        }
        size = (size_t)header[0] << 8 | header[1];
        if (size < 126) {
            return false;
        }
    } else if (size == 127) {
        return false;
    }
    if (opcode != 0) {
        if (tunnel->opcode || (opcode != 1 && opcode != 2)) {
            return false;
        }
        tunnel->opcode = opcode;
        tunnel->message[0] = opcode;
    } else if (!tunnel->opcode) {
        return false;
    }
    size_t limit = tunnel->opcode == 1 ? COMMAND_LIMIT : CHUNK_LIMIT;
    if (size > limit - tunnel->message_size ||
        !read_bytes(tunnel, tunnel->message + 1 + tunnel->message_size, size, deadline)) {
        return false;
    }
    tunnel->message_size += size;
    if (!fin) {
        return true;
    }
    size_t length = tunnel->message_size + 1;
    bool binary = tunnel->opcode == 2;
    int queue_wait = binary ? UPLOAD_PRINTER_WRITE_IDLE_MS + 1000 : 3500;
    int64_t queue_deadline = gateway_now_ms() + queue_wait;
    tunnel->opcode = 0;
    tunnel->message_size = 0;
    while (queue_wait > 0) {
        int slice = binary && queue_wait > 500 ? 500 : queue_wait;
        if (xMessageBufferSend(tunnel->commands.incoming, tunnel->message, length, pdMS_TO_TICKS(slice)) == length) {
            return true;
        }
        if (atomic_load(&tunnel->commands.stopped) || (binary && !flush_events(tunnel))) {
            return false;
        }
        queue_wait = queue_deadline - gateway_now_ms();
    }
    ESP_LOGW("gateway", "Printer command buffer stayed full");
    return false;
}

static void exchange(tunnel_t *tunnel)
{
    int64_t idle_until = gateway_now_ms() + 60000;
    tunnel->next_batch = gateway_now_ms() + 5000;
    while (network_up(tunnel) && !atomic_load(&tunnel->commands.stopped) && gateway_now_ms() < idle_until) {
        gateway_reply_t reply;
        if (xQueueReceive(tunnel->commands.outgoing, &reply, 0) == pdPASS) {
            bool sent = send_frame(tunnel, 1, reply.data, reply.size);
            free(reply.data);
            if (!sent) {
                break;
            }
        }
        if (!tunnel->opcode && !flush_events(tunnel)) {
            break;
        }
        int ready = tunnel->read_offset < tunnel->read_size ? 1 : fill_input(tunnel, gateway_now_ms() + 40);
        if (ready < 0 || (ready > 0 && !read_frame(tunnel))) {
            break;
        }
        if (ready > 0) {
            idle_until = gateway_now_ms() + 60000;
        }
    }
}

static void printer_worker(void *arg)
{
    tunnel_t *tunnel = arg;
    gateway_printer_task(&tunnel->commands);
    xSemaphoreGive(tunnel->worker_done);
    vTaskDelete(NULL);
}

int gateway_run(const gateway_settings_t *settings, const esp_netif_ip_info_t *wifi,
                const atomic_uint *network_epoch, unsigned epoch)
{
    tunnel_t *tunnel = calloc(1, sizeof(*tunnel));
    if (!tunnel) {
        return 0;
    }
    tunnel->commands.settings = settings;
    tunnel->commands.wifi = *wifi;
    atomic_init(&tunnel->commands.stopped, false);
    tunnel->network_epoch = network_epoch;
    tunnel->epoch = epoch;
    tunnel->tls = esp_tls_init();
    int status = tunnel->tls ? connect_wms(tunnel) : 0;
    if (status == 101) {
        tunnel->worker_done = xSemaphoreCreateBinary();
        tunnel->commands.incoming = xMessageBufferCreate(16384);
        tunnel->commands.outgoing = xQueueCreate(2, sizeof(gateway_reply_t));
        if (tunnel->worker_done && tunnel->commands.incoming && tunnel->commands.outgoing &&
            xTaskCreate(printer_worker, "printer", 6144, tunnel, 5, NULL) == pdPASS) {
            ESP_LOGI("gateway", "Connected to WMS");
            indicator_online(true);
            exchange(tunnel);
            if (tunnel->telemetry) {
                telemetry_disconnect(false, 0);
            }
            indicator_online(false);
            atomic_store(&tunnel->commands.stopped, true);
            xSemaphoreTake(tunnel->worker_done, portMAX_DELAY);
            gateway_reply_t reply;
            while (xQueueReceive(tunnel->commands.outgoing, &reply, 0) == pdPASS) {
                free(reply.data);
            }
            ESP_LOGI("gateway", "WMS session closed");
        }
        if (tunnel->commands.outgoing) {
            vQueueDelete(tunnel->commands.outgoing);
        }
        if (tunnel->commands.incoming) {
            vMessageBufferDelete(tunnel->commands.incoming);
        }
        if (tunnel->worker_done) {
            vSemaphoreDelete(tunnel->worker_done);
        }
    }
    if (tunnel->tls) {
        esp_tls_conn_destroy(tunnel->tls);
    }
    free(tunnel);
    return status;
}
