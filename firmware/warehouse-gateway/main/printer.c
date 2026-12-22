#include "gateway.h"
#include "indicator.h"
#include "telemetry.h"
#include "pull.h"
#include "freertos/semphr.h"
#include "freertos/task.h"

#include <errno.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>

#include "cJSON.h"
#include "esp_timer.h"
#include "http_parser.h"
#include "lwip/inet.h"
#include "lwip/sockets.h"
#include "mbedtls/base64.h"

#define MAX_UPLOAD (100 * 1024 * 1024 + 4096)
#define DATAGRAM_LIMIT 1024
#define UPLOAD_PROGRESS_MS 5000

typedef struct {
    bool active;
    bool http_ok;
    const char *traceparent;
    uint32_t bytes;
    uint32_t wait_us;
    uint32_t write_us;
    uint32_t response_us;
    atomic_uint queue_bytes;
    uint32_t open_ms, max_stall_ms;
    int socket_error;
    uint32_t *phase;
    int64_t phase_started;
    int64_t next_progress;
    int64_t sampled_ms;
    uint32_t sampled_bytes;
} upload_metrics_t;

typedef struct {
    gateway_session_t *session;
    unsigned char message[COMMAND_LIMIT + 2];
    gateway_reply_t reply;
    int64_t deadline;
    int write_idle_ms;
    const char *id;
    upload_metrics_t upload;
    cJSON *json;
    SemaphoreHandle_t pull_slot;
} command_t;

typedef struct {
    gateway_reply_t *reply;
    const char *id;
    bool head;
    bool done;
    bool too_large;
    char name[129];
    char value[1025];
    size_t name_size;
    size_t value_size;
    bool in_value;
    unsigned headers;
    size_t body_size;
    unsigned char tail[3];
    size_t tail_size;
} http_response_t;

static bool reserve_reply(gateway_reply_t *reply, size_t needed)
{
    if (needed > REPLY_LIMIT + 1) {
        return false;
    }
    if (needed <= reply->capacity) {
        return true;
    }
    size_t capacity = reply->capacity ? reply->capacity : 1024;
    while (capacity < needed) {
        capacity *= 2;
    }
    if (capacity > REPLY_LIMIT) {
        capacity = REPLY_LIMIT + 1;
    }
    char *data = realloc(reply->data, capacity);
    if (!data) {
        return false;
    }
    reply->data = data;
    reply->capacity = capacity;
    return true;
}

static bool append(gateway_reply_t *reply, const char *format, ...)
{
    if (!reserve_reply(reply, reply->size + 1)) {
        reply->size = REPLY_LIMIT + 1;
        return false;
    }
    size_t capacity = reply->capacity - reply->size;
    va_list args;
    va_start(args, format);
    int count = vsnprintf(reply->data + reply->size, capacity, format, args);
    va_end(args);
    if (count >= 0 && (size_t)count >= capacity && reserve_reply(reply, reply->size + count + 1)) {
        capacity = reply->capacity - reply->size;
        va_start(args, format);
        count = vsnprintf(reply->data + reply->size, capacity, format, args);
        va_end(args);
    }
    if (count < 0 || (size_t)count >= capacity) {
        reply->size = REPLY_LIMIT + 1;
        return false;
    }
    reply->size += count;
    return true;
}

static bool append_base64(gateway_reply_t *reply, const unsigned char *data, size_t size)
{
    if (!size) {
        return true;
    }
    size_t encoded;
    if (!reserve_reply(reply, reply->size + 4 * ((size + 2) / 3) + 1) ||
        mbedtls_base64_encode((unsigned char *)reply->data + reply->size,
                              reply->capacity - reply->size, &encoded, data, size) != 0) {
        return false;
    }
    reply->size += encoded;
    return true;
}

static void append_json_string(gateway_reply_t *reply, const char *value, size_t size)
{
    append(reply, "\"");
    for (size_t i = 0; i < size && reply->size <= REPLY_LIMIT; i++) {
        unsigned char byte = value[i];
        if (byte == '"' || byte == '\\') {
            append(reply, "\\%c", byte);
        } else if (byte < 32 || byte >= 127) {
            append(reply, "\\u%04x", byte);
        } else {
            append(reply, "%c", byte);
        }
    }
    append(reply, "\"");
}

static const char *string_field(const cJSON *json, const char *name)
{
    return cJSON_GetStringValue(cJSON_GetObjectItemCaseSensitive(json, name));
}

static bool number_field(const cJSON *json, const char *name, int min, int max, int *out)
{
    const cJSON *field = cJSON_GetObjectItemCaseSensitive(json, name);
    if (!cJSON_IsNumber(field) || field->valueint != field->valuedouble ||
        field->valueint < min || field->valueint > max) {
        return false;
    }
    *out = field->valueint;
    return true;
}

static bool uuid(const char *id)
{
    if (!id || strlen(id) != 36) {
        return false;
    }
    for (size_t i = 0; i < 36; i++) {
        if (i == 8 || i == 13 || i == 18 || i == 23) {
            if (id[i] != '-') {
                return false;
            }
        } else if (!strchr("0123456789abcdefABCDEF", id[i])) {
            return false;
        }
    }
    return true;
}

static bool bounded_json(const char *json, size_t size)
{
    unsigned depth = 0;
    bool quoted = false;
    for (size_t i = 0; i < size; i++) {
        char byte = json[i];
        if (quoted && byte == '\\') {
            if (size - i >= 6 && memcmp(json + i, "\\u0000", 6) == 0) {
                return false;
            }
            i++;
        } else if (byte == '"') {
            quoted = !quoted;
        } else if (!quoted && (byte == '{' || byte == '[')) {
            if (++depth > 4) {
                return false;
            }
        } else if (!quoted && (byte == '}' || byte == ']')) {
            if (!depth--) {
                return false;
            }
        }
    }
    return !depth && !quoted && !memchr(json, '\0', size);
}

static void report_upload(command_t *command, bool finished, bool ok)
{
    upload_metrics_t *upload = &command->upload;
    if (!upload->active) {
        return;
    }
    if (!command->pull_slot) {
        size_t queued = xStreamBufferBytesAvailable(command->session->incoming);
        if (queued > upload->queue_bytes) {
            upload->queue_bytes = queued;
        }
    }
    int64_t now = gateway_now_ms();
    if (!finished && now < upload->next_progress) {
        return;
    }
    if (upload->phase) {
        int64_t phase_now = esp_timer_get_time();
        *upload->phase += phase_now - upload->phase_started;
        upload->phase_started = phase_now;
    }
    upload->next_progress = now + UPLOAD_PROGRESS_MS;
    int64_t elapsed = now - upload->sampled_ms;
    uint32_t rate = elapsed > 0 ? (uint64_t)(upload->bytes - upload->sampled_bytes) * 1000 / elapsed : 0;
    upload->sampled_ms = now;
    upload->sampled_bytes = upload->bytes;
    telemetry_upload(upload->traceparent, finished, ok, upload->bytes, upload->wait_us / 1000,
                     upload->write_us / 1000, upload->response_us / 1000, upload->queue_bytes,
                     command->pull_slot != NULL, upload->open_ms, upload->max_stall_ms, upload->socket_error, rate);
}

static void set_upload_phase(command_t *command, uint32_t *phase)
{
    upload_metrics_t *upload = &command->upload;
    if (upload->active) {
        int64_t now = esp_timer_get_time();
        if (upload->phase) {
            *upload->phase += now - upload->phase_started;
        }
        upload->phase = phase;
        upload->phase_started = now;
    }
}

static size_t receive_message(command_t *command, int64_t deadline)
{
    while (!atomic_load(&command->session->stopped) && gateway_now_ms() < deadline) {
        report_upload(command, false, false);
        size_t size = xMessageBufferReceive(command->session->incoming, command->message,
                                            sizeof(command->message) - 1, pdMS_TO_TICKS(40));
        if (size) {
            return size;
        }
    }
    return 0;
}

static int new_socket(int type)
{
    int fd = socket(AF_INET, type, 0);
    if (fd >= 0 && fcntl(fd, F_SETFL, O_NONBLOCK) < 0) {
        close(fd);
        return -1;
    }
    return fd;
}

static int wait_socket(command_t *command, int fd, bool write, int64_t deadline)
{
    while (command->upload.active) {
        report_upload(command, false, false);
        int64_t progress = command->upload.next_progress;
        if (progress >= deadline) {
            break;
        }
        int ready = gateway_wait_socket(fd, write, progress, &command->session->stopped);
        if (ready != 0) {
            return ready;
        }
    }
    return gateway_wait_socket(fd, write, deadline, &command->session->stopped);
}

static bool allowed_target(const gateway_session_t *session, const char *ip, struct in_addr *address)
{
    if (!ip || inet_pton(AF_INET, ip, address) != 1) {
        return false;
    }
    char canonical[INET_ADDRSTRLEN];
    if (!inet_ntop(AF_INET, address, canonical, sizeof(canonical)) || strcmp(ip, canonical) != 0) {
        return false;
    }
    uint32_t host = ntohl(address->s_addr);
    bool private = host >> 24 == 10 || host >> 20 == 0xac1 || host >> 16 == 0xc0a8;
    uint32_t mask = session->settings->printer_mask;
    uint32_t network = session->settings->printer_network;
    if (!mask) {
        mask = session->wifi.netmask.addr;
        network = session->wifi.ip.addr & mask;
    }
    return private && mask && (address->s_addr & mask) == network &&
           address->s_addr != network && address->s_addr != (network | ~mask) &&
           address->s_addr != session->wifi.ip.addr;
}

static bool connect_printer(command_t *command, int fd, const struct sockaddr_in *target)
{
    if (connect(fd, (const struct sockaddr *)target, sizeof(*target)) == 0) {
        return true;
    }
    int error;
    socklen_t size = sizeof(error);
    int64_t idle = gateway_now_ms() + 2500;
    return errno == EINPROGRESS &&
           wait_socket(command, fd, true, idle < command->deadline ? idle : command->deadline) > 0 &&
           getsockopt(fd, SOL_SOCKET, SO_ERROR, &error, &size) == 0 && error == 0;
}

static bool write_printer(command_t *command, int fd, const void *input, size_t size, bool body)
{
    const char *data = input;
    int64_t last = gateway_now_ms();
    while (size) {
        int64_t idle = last + command->write_idle_ms;
        int ready = wait_socket(command, fd, true, idle < command->deadline ? idle : command->deadline);
        int error = errno;
        int64_t now = gateway_now_ms();
        if (now - last > command->upload.max_stall_ms) {
            command->upload.max_stall_ms = now - last;
        }
        if (ready <= 0) {
            command->upload.socket_error = !ready ? ETIMEDOUT :
                (atomic_load(&command->session->stopped) ? ECANCELED : error);
            return false;
        }
        int count = send(fd, data, size, 0);
        if (count > 0) {
            if (body && command->upload.active) {
                command->upload.bytes += count;
            }
            data += count;
            size -= count;
            last = gateway_now_ms();
        } else if (count == 0 || (errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR)) {
            command->upload.socket_error = count == 0 ? EPIPE : errno;
            return false;
        }
    }
    return size == 0;
}

static bool http_token(const char *text, size_t limit)
{
    const char *allowed = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!#$%&'*+-.^_`|~";
    return text && *text && strlen(text) <= limit && strspn(text, allowed) == strlen(text);
}

static bool valid_http(const char *method, const char *path, const cJSON *headers)
{
    if (!http_token(method, 32) || strcasecmp(method, "CONNECT") == 0 || !path ||
        path[0] != '/' || strlen(path) > 1024 || !cJSON_IsObject(headers)) {
        return false;
    }
    for (const unsigned char *byte = (const unsigned char *)path; *byte; byte++) {
        if (*byte < 33 || *byte > 126 || *byte == '#') {
            return false;
        }
    }
    unsigned count = 0;
    const cJSON *header;
    cJSON_ArrayForEach(header, headers) {
        const char *value = cJSON_GetStringValue(header);
        if (++count > 32 || !http_token(header->string, 128) || !value || strlen(value) > 1024 ||
            strcasecmp(header->string, "Host") == 0 || strcasecmp(header->string, "Content-Length") == 0 ||
            strcasecmp(header->string, "Transfer-Encoding") == 0 || strcasecmp(header->string, "Connection") == 0 ||
            strcasecmp(header->string, "Upgrade") == 0 || strcasecmp(header->string, "Expect") == 0) {
            return false;
        }
        for (const unsigned char *byte = (const unsigned char *)value; *byte; byte++) {
            if ((*byte < 32 && *byte != '\t') || *byte == 127) {
                return false;
            }
        }
    }
    return true;
}

static bool write_headers(command_t *command, int fd, const char *ip, int port, const char *method,
                          const char *path, const cJSON *headers, int length)
{
    char *line = (char *)command->message;
    int count = snprintf(line, sizeof(command->message),
                         "%s %s HTTP/1.1\r\nHost: %s:%d\r\nContent-Length: %d\r\nConnection: close\r\n",
                         method, path, ip, port, length);
    if (!write_printer(command, fd, line, count, false)) {
        return false;
    }
    const cJSON *header;
    cJSON_ArrayForEach(header, headers) {
        count = snprintf(line, sizeof(command->message), "%s: %s\r\n", header->string, header->valuestring);
        if (!write_printer(command, fd, line, count, false)) {
            return false;
        }
    }
    return write_printer(command, fd, "\r\n", 2, false);
}

static int flush_header(http_response_t *response)
{
    if (!response->name_size) {
        return 0;
    }
    append(response->reply, "%s", response->headers++ ? "," : "");
    append_json_string(response->reply, response->name, response->name_size);
    append(response->reply, ":");
    append_json_string(response->reply, response->value, response->value_size);
    response->name_size = 0;
    response->value_size = 0;
    response->in_value = false;
    response->too_large = response->headers > 32 || response->reply->size > REPLY_LIMIT;
    return response->too_large ? -1 : 0;
}

static int response_begin(http_parser *parser)
{
    http_response_t *response = parser->data;
    response->reply->size = 0;
    response->headers = 0;
    append(response->reply, "{\"type\":\"http.result\",\"requestId\":\"%s\",\"headers\":{", response->id);
    return 0;
}

static int header_name(http_parser *parser, const char *data, size_t size)
{
    if (parser->flags & F_TRAILING) {
        return 0;
    }
    http_response_t *response = parser->data;
    if (response->in_value && flush_header(response) != 0) {
        return -1;
    }
    if (size >= sizeof(response->name) - response->name_size) {
        response->too_large = true;
        return -1;
    }
    memcpy(response->name + response->name_size, data, size);
    response->name_size += size;
    return 0;
}

static int header_value(http_parser *parser, const char *data, size_t size)
{
    if (parser->flags & F_TRAILING) {
        return 0;
    }
    http_response_t *response = parser->data;
    if (size >= sizeof(response->value) - response->value_size) {
        response->too_large = true;
        return -1;
    }
    memcpy(response->value + response->value_size, data, size);
    response->value_size += size;
    response->in_value = true;
    return 0;
}

static int headers_complete(http_parser *parser)
{
    http_response_t *response = parser->data;
    if (parser->status_code == 101 || parser->status_code < 100 || parser->status_code > 599) {
        return -1;
    }
    if (flush_header(response) != 0 ||
        !append(response->reply, "},\"statusCode\":%u,\"body\":\"", parser->status_code)) {
        response->too_large = true;
        return -1;
    }
    bool no_body = response->head || parser->status_code < 200 || parser->status_code == 204 ||
                   parser->status_code == 304;
    if (!no_body && (parser->flags & F_CONTENTLENGTH) && parser->content_length > BODY_LIMIT) {
        response->too_large = true;
        return -1;
    }
    return no_body ? 1 : 0;
}

static int response_body(http_parser *parser, const char *input, size_t size)
{
    http_response_t *response = parser->data;
    if (size > BODY_LIMIT - response->body_size) {
        response->too_large = true;
        return -1;
    }
    response->body_size += size;
    const unsigned char *data = (const unsigned char *)input;
    if (response->tail_size) {
        while (response->tail_size < 3 && size) {
            response->tail[response->tail_size++] = *data++;
            size--;
        }
        if (response->tail_size < 3) {
            return 0;
        }
        if (!append_base64(response->reply, response->tail, 3)) {
            response->too_large = true;
            return -1;
        }
    }
    size_t full = size - size % 3;
    if (!append_base64(response->reply, data, full)) {
        response->too_large = true;
        return -1;
    }
    response->tail_size = size - full;
    memcpy(response->tail, data + full, response->tail_size);
    return 0;
}

static int response_complete(http_parser *parser)
{
    if (parser->status_code < 200) {
        return 0;
    }
    http_response_t *response = parser->data;
    if (!append_base64(response->reply, response->tail, response->tail_size) || !append(response->reply, "\"}")) {
        response->too_large = true;
        return -1;
    }
    response->done = true;
    http_parser_pause(parser, 1);
    return 0;
}

static const char *read_http_response(command_t *command, int fd, bool head)
{
    static const http_parser_settings callbacks = {
        .on_message_begin = response_begin,
        .on_header_field = header_name,
        .on_header_value = header_value,
        .on_headers_complete = headers_complete,
        .on_body = response_body,
        .on_message_complete = response_complete,
    };
    http_response_t response = { .reply = &command->reply, .id = command->id, .head = head };
    http_parser parser = { 0 };
    http_parser_init(&parser, HTTP_RESPONSE);
    parser.data = &response;
    while (wait_socket(command, fd, false, command->deadline) > 0) {
        int count = recv(fd, command->message, CHUNK_LIMIT, 0);
        if (count < 0) {
            if (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR) {
                continue;
            }
            break;
        }
        http_parser_execute(&parser, &callbacks, (const char *)command->message, count);
        if (response.done) {
            command->upload.http_ok = parser.status_code < 300;
            return NULL;
        }
        if (response.too_large || HTTP_PARSER_ERRNO(&parser) == HPE_HEADER_OVERFLOW) {
            return "response_too_large";
        }
        if (!count || HTTP_PARSER_ERRNO(&parser) != HPE_OK) {
            break;
        }
    }
    return gateway_now_ms() >= command->deadline ? "timeout" : "connection_failed";
}

enum { PULL_SLOTS = COMMAND_LIMIT / CHUNK_LIMIT };
_Static_assert(PULL_SLOTS >= 2, "HTTPS upload requires at least two blocks");

typedef struct {
    command_t *command;
    pull_t *pull;
    SemaphoreHandle_t space, ready, done;
    atomic_bool cancelled;
    atomic_uint buffered;
    int sizes[PULL_SLOTS];
} download_t;

static void download_task(void *arg)
{
    download_t *stream = arg;
    unsigned slot = 0;
    while (!atomic_load(&stream->cancelled)) {
        if (!xSemaphoreTake(stream->space, pdMS_TO_TICKS(40))) {
            continue;
        }
        unsigned char *block = stream->command->message + slot * CHUNK_LIMIT;
        int size = pull_read(stream->pull, block, CHUNK_LIMIT, &stream->cancelled);
        stream->sizes[slot] = size;
        if (size > 0) {
            unsigned buffered = atomic_fetch_add(&stream->buffered, size) + size;
            if (buffered > stream->command->upload.queue_bytes) {
                stream->command->upload.queue_bytes = buffered;
            }
        }
        xSemaphoreGive(stream->ready);
        if (size <= 0) {
            break;
        }
        slot = (slot + 1) % PULL_SLOTS;
    }
    xSemaphoreGive(stream->done);
    vTaskDelete(NULL);
}

static const char *stream_upload(command_t *command, pull_t *pull, int fd, int remaining)
{
    StaticSemaphore_t space, ready, done;
    download_t stream = {
        .command = command, .pull = pull,
        .space = xSemaphoreCreateCountingStatic(PULL_SLOTS, PULL_SLOTS, &space),
        .ready = xSemaphoreCreateCountingStatic(PULL_SLOTS, 0, &ready),
        .done = xSemaphoreCreateBinaryStatic(&done),
    };
    if (xTaskCreate(download_task, "https_read", 6144, &stream, 5, NULL) != pdPASS) {
        return "upload_unavailable";
    }
    const char *error = NULL;
    unsigned slot = 0;
    while (remaining > 0) {
        set_upload_phase(command, &command->upload.wait_us);
        while (!xSemaphoreTake(stream.ready, pdMS_TO_TICKS(40))) {
            report_upload(command, false, false);
            if (atomic_load(&command->session->stopped) || gateway_now_ms() >= command->deadline) {
                error = "download_failed";
                break;
            }
        }
        set_upload_phase(command, NULL);
        int count = error ? 0 : stream.sizes[slot];
        if (count <= 0 || count > remaining) {
            error = count == PULL_INVALID_BODY || count > remaining ? "invalid_download" : "download_failed";
            break;
        }
        set_upload_phase(command, &command->upload.write_us);
        bool written = write_printer(command, fd, command->message + slot * CHUNK_LIMIT, count, true);
        set_upload_phase(command, NULL);
        if (!written) {
            error = "printer_write_failed";
            break;
        }
        atomic_fetch_sub(&stream.buffered, count);
        remaining -= count;
        slot = (slot + 1) % PULL_SLOTS;
        xSemaphoreGive(stream.space);
    }
    atomic_store(&stream.cancelled, true);
    xSemaphoreTake(stream.done, portMAX_DELAY);
    return error;
}

static const char *run_http(command_t *command, const cJSON *json)
{
    const char *ip = string_field(json, "ip");
    const char *method = string_field(json, "method");
    const char *path = string_field(json, "path");
    const cJSON *headers = cJSON_GetObjectItemCaseSensitive(json, "headers");
    int remaining;
    int port;
    if (!number_field(json, "bodyLength", 0, MAX_UPLOAD, &remaining) ||
        !number_field(json, "port", 1, 65535, &port) || !valid_http(method, path, headers)) {
        atomic_store(&command->session->stopped, true);
        return NULL;
    }

    struct sockaddr_in target = { .sin_family = AF_INET, .sin_port = htons(port) };
    int fd = -1;
    const char *error = NULL;
    pull_t *pull = NULL;
    if (!allowed_target(command->session, ip, &target.sin_addr)) {
        error = "invalid_target";
    } else {
        if (command->pull_slot) {
            set_upload_phase(command, &command->upload.wait_us);
            int64_t opening = gateway_now_ms();
            bool invalid;
            pull = pull_open(command->session, command->id, string_field(json, "bodySha256"),
                             remaining, command->deadline, &invalid);
            command->upload.open_ms = gateway_now_ms() - opening;
            set_upload_phase(command, NULL);
            if (!pull) {
                return invalid ? "invalid_download" : "download_failed";
            }
        }
        fd = new_socket(SOCK_STREAM);
        bool connected = fd >= 0 && connect_printer(command, fd, &target);
        set_upload_phase(command, &command->upload.write_us);
        bool headers_written = connected && write_headers(command, fd, ip, port, method, path, headers, remaining);
        set_upload_phase(command, NULL);
        if (!headers_written) {
            if (fd >= 0) {
                close(fd);
                fd = -1;
            }
            error = !connected && strcmp(path, "/printGcode") == 0 ? "printer_connect_failed" : "connection_failed";
        }
    }

    if (pull && fd >= 0) {
        error = stream_upload(command, pull, fd, remaining);
    }
    while (remaining > 0 && !command->pull_slot) {
        set_upload_phase(command, &command->upload.wait_us);
        int count = (int)receive_message(command, command->deadline) - 1;
        set_upload_phase(command, NULL);
        if (count <= 0 || count > remaining || command->message[0] != 2) {
            atomic_store(&command->session->stopped, true);
            break;
        }
        remaining -= count;
        if (fd >= 0) {
            set_upload_phase(command, &command->upload.write_us);
            bool written = write_printer(command, fd, command->message + 1, count, true);
            set_upload_phase(command, NULL);
            if (!written) {
                close(fd);
                fd = -1;
                error = "printer_write_failed";
            }
        }
    }
    if (pull) {
        pull_close(pull);
    }
    if (fd >= 0) {
        if (!error && !atomic_load(&command->session->stopped)) {
            set_upload_phase(command, &command->upload.response_us);
            error = read_http_response(command, fd, strcasecmp(method, "HEAD") == 0);
            set_upload_phase(command, NULL);
        }
        close(fd);
    }
    return error;
}

static const char *run_udp(command_t *command, const cJSON *json)
{
    unsigned char *data = command->message;
    int port;
    int wait_ms;
    size_t size;
    const char *payload = string_field(json, "payload");
    if (!number_field(json, "port", 1, 65535, &port) || !number_field(json, "waitMs", 0, 180000, &wait_ms) ||
        !payload || mbedtls_base64_decode(data, DATAGRAM_LIMIT, &size,
                                         (const unsigned char *)payload, strlen(payload)) != 0) {
        atomic_store(&command->session->stopped, true);
        return NULL;
    }
    const esp_netif_ip_info_t *wifi = &command->session->wifi;
    struct sockaddr_in local = { .sin_family = AF_INET, .sin_addr.s_addr = wifi->ip.addr };
    struct sockaddr_in broadcast = { .sin_family = AF_INET, .sin_port = htons(port),
                                     .sin_addr.s_addr = wifi->ip.addr | ~wifi->netmask.addr };
    int fd = new_socket(SOCK_DGRAM);
    int enable = 1;
    if (fd < 0) {
        return "udp_failed";
    }
    if (!wifi->netmask.addr || setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &enable, sizeof(enable)) != 0 ||
        bind(fd, (struct sockaddr *)&local, sizeof(local)) != 0 ||
        sendto(fd, data, size, 0, (struct sockaddr *)&broadcast, sizeof(broadcast)) != (int)size) {
        close(fd);
        return "udp_failed";
    }

    int64_t until = gateway_now_ms() + wait_ms;
    int64_t deadline = until < command->deadline ? until : command->deadline;
    append(&command->reply, "{\"type\":\"udp.result\",\"requestId\":\"%s\",\"datagrams\":[", command->id);
    unsigned count = 0;
    int ready;
    while ((ready = wait_socket(command, fd, false, deadline)) > 0) {
        struct sockaddr_in source;
        socklen_t address_size = sizeof(source);
        int received = recvfrom(fd, data, DATAGRAM_LIMIT + 1, 0, (struct sockaddr *)&source, &address_size);
        if (received < 0) {
            if (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR) {
                continue;
            }
            close(fd);
            return "udp_failed";
        }
        char ip[INET_ADDRSTRLEN];
        if (count == 32 || received > DATAGRAM_LIMIT || !source.sin_port ||
            !inet_ntop(AF_INET, &source.sin_addr, ip, sizeof(ip))) {
            continue;
        }
        append(&command->reply, "%s{\"ip\":\"%s\",\"port\":%u,\"payload\":\"", count++ ? "," : "",
               ip, (unsigned)ntohs(source.sin_port));
        if (!append_base64(&command->reply, data, received) || !append(&command->reply, "\"}")) {
            close(fd);
            return "response_too_large";
        }
    }
    close(fd);
    if (ready < 0) {
        return "udp_failed";
    }
    if (gateway_now_ms() >= command->deadline) {
        return "timeout";
    }
    append(&command->reply, "]}");
    return NULL;
}

static bool finish_command(command_t *command, const char *error)
{
    gateway_session_t *session = command->session;
    if (error) {
        command->reply.size = 0;
        append(&command->reply, "{\"type\":\"error\",\"requestId\":\"%s\",\"code\":\"%s\"}", command->id, error);
    }
    bool queued = !atomic_load(&session->stopped) && command->reply.size && command->reply.size <= REPLY_LIMIT &&
                  xQueueSend(session->outgoing, &command->reply, 0) == pdPASS;
    report_upload(command, true, queued && !error && command->upload.http_ok);
    cJSON_Delete(command->json);
    if (!queued) {
        free(command->reply.data);
        atomic_store(&session->stopped, true);
    }
    return queued;
}

static void upload_task(void *arg)
{
    command_t *command = arg;
    SemaphoreHandle_t slot = command->pull_slot;
    indicator_upload(true);
    const char *error = run_http(command, command->json);
    indicator_upload(false);
    finish_command(command, error);
    free(command);
    xSemaphoreGive(slot);
    vTaskDelete(NULL);
}

void gateway_printer_task(void *arg)
{
    gateway_session_t *session = arg;
    StaticSemaphore_t storage;
    SemaphoreHandle_t slot = xSemaphoreCreateBinaryStatic(&storage);
    xSemaphoreGive(slot);
    command_t *command = calloc(1, sizeof(*command));
    if (!command) {
        atomic_store(&session->stopped, true);
        return;
    }
    command->session = session;
    while (!atomic_load(&session->stopped)) {
        size_t size = receive_message(command, INT64_MAX);
        if (size <= 1 || command->message[0] != 1 || !bounded_json((const char *)command->message + 1, size - 1)) {
            break;
        }
        int64_t started = gateway_now_ms();
        command->message[size] = '\0';
        cJSON *json = cJSON_ParseWithLengthOpts((const char *)command->message + 1, size, NULL, true);
        command->id = string_field(json, "requestId");
        const char *type = string_field(json, "type");
        int timeout;
        const char *path = string_field(json, "path");
        bool upload = type && strcmp(type, "http.request") == 0 && path && strcmp(path, "/uploadGcode") == 0;
        command->upload = (upload_metrics_t){
            .active = upload,
            .traceparent = upload ? string_field(json, "traceparent") : NULL,
            .next_progress = started + UPLOAD_PROGRESS_MS,
            .sampled_ms = started,
        };
        if (!uuid(command->id) || !type || !number_field(json, "timeoutMs", 1, upload ? 900000 : 180000, &timeout)) {
            report_upload(command, true, false);
            cJSON_Delete(json);
            break;
        }
        command->deadline = started + timeout;
        command->write_idle_ms = upload ? UPLOAD_PRINTER_WRITE_IDLE_MS : 2500;
        command->reply = (gateway_reply_t){0};
        command->json = json;
        if (upload && cJSON_HasObjectItem(json, "bodySha256")) {
            command_t *next = calloc(1, sizeof(*next));
            if (next && xSemaphoreTake(slot, pdMS_TO_TICKS(100)) == pdPASS) {
                command->pull_slot = slot;
                if (xTaskCreate(upload_task, "https_upload", 8192, command, 5, NULL) == pdPASS) {
                    command = next;
                    command->session = session;
                    continue;
                }
                command->pull_slot = NULL;
                xSemaphoreGive(slot);
            }
            free(next);
            finish_command(command, "upload_unavailable");
            command->upload.active = false;
            continue;
        }
        const char *error = NULL;
        if (strcmp(type, "http.request") == 0) {
            if (upload) {
                indicator_upload(true);
            }
            error = run_http(command, json);
            if (upload) {
                indicator_upload(false);
            }
        } else if (strcmp(type, "udp.discover") == 0) {
            error = run_udp(command, json);
        } else {
            atomic_store(&session->stopped, true);
        }
        if (!finish_command(command, error)) {
            break;
        }
        command->upload.active = false;
    }
    atomic_store(&session->stopped, true);
    xSemaphoreTake(slot, portMAX_DELAY);
    vSemaphoreDelete(slot);
    free(command);
}
