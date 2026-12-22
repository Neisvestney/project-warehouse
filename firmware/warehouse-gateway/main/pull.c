#include "pull.h"

#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>

#include "esp_crt_bundle.h"
#include "esp_heap_caps.h"
#include "esp_log.h"
#include "esp_tls.h"
#include "freertos/task.h"
#include "mbedtls/platform_util.h"
#include "mbedtls/sha256.h"

#define PULL_PATH "/api/print-planning/warehouse-gateways/transfers/"
#define PULL_HEADER_LIMIT 2048
#define PULL_OPEN_TIMEOUT_MS 5000

static const char *TAG = "gateway-pull";
static const char hex[] = "0123456789abcdef";

struct pull_t {
    gateway_session_t *session;
    esp_tls_t *tls;
    int fd;
    int64_t deadline;
    size_t remaining;
    size_t offset;
    size_t buffered;
    bool failed;
    mbedtls_sha256_context hash;
    unsigned char expected[32];
    unsigned char input[PULL_HEADER_LIMIT + 1];
};

static void log_failure(const char *phase)
{
    ESP_LOGW(TAG, "%s failed; free heap=%zu largest block=%zu", phase,
             heap_caps_get_free_size(MALLOC_CAP_8BIT), heap_caps_get_largest_free_block(MALLOC_CAP_8BIT));
}

static bool active(const pull_t *pull, int64_t deadline)
{
    return !atomic_load(&pull->session->stopped) && gateway_now_ms() < deadline;
}

static bool parse_digest(const char *digest, unsigned char expected[32])
{
    if (!digest || strlen(digest) != 64) {
        return false;
    }
    for (size_t i = 0; i < 32; i++) {
        const char *high = strchr(hex, digest[i * 2]);
        const char *low = strchr(hex, digest[i * 2 + 1]);
        if (!high || !low) {
            return false;
        }
        expected[i] = (high - hex) * 16 + (low - hex);
    }
    return true;
}

static bool valid_request_id(const char *id)
{
    if (!id || strlen(id) != 36) {
        return false;
    }
    for (size_t i = 0; i < 36; i++) {
        bool separator = i == 8 || i == 13 || i == 18 || i == 23;
        if (separator ? id[i] != '-' : !strchr("0123456789abcdefABCDEF", id[i])) {
            return false;
        }
    }
    return true;
}

static bool connect_tls(pull_t *pull, int64_t deadline)
{
    const char *server = pull->session->settings->server;
    const char *port = strchr(server, ':');
    int host_length = port ? port - server : strlen(server);
    int port_number = port ? atoi(port + 1) : 443;
    int64_t remaining = deadline - gateway_now_ms();
    if (remaining <= 0 || !active(pull, deadline)) {
        return false;
    }
    const esp_tls_cfg_t config = {
        .crt_bundle_attach = esp_crt_bundle_attach,
        .non_block = true,
        .timeout_ms = remaining,
    };
    while (active(pull, deadline)) {
        int result = esp_tls_conn_new_async(server, host_length, port_number, &config, pull->tls);
        if (result == 1) {
            return active(pull, deadline) && esp_tls_get_conn_sockfd(pull->tls, &pull->fd) == ESP_OK;
        }
        esp_tls_conn_state_t state;
        // A TCP select timeout clears ESP-TLS's descriptor sets, so retry with a new connection.
        if (result < 0 || esp_tls_get_conn_state(pull->tls, &state) != ESP_OK || state != ESP_TLS_HANDSHAKE) {
            return false;
        }
        vTaskDelay(1);
    }
    return false;
}

static bool wait_tls(pull_t *pull, int result, int64_t deadline)
{
    return (result == ESP_TLS_ERR_SSL_WANT_READ || result == ESP_TLS_ERR_SSL_WANT_WRITE) &&
           gateway_wait_socket(pull->fd, result == ESP_TLS_ERR_SSL_WANT_WRITE,
                               deadline, &pull->session->stopped) > 0;
}

static int read_tls(pull_t *pull, unsigned char *data, size_t length, int64_t deadline,
                    const atomic_bool *cancelled)
{
    while (active(pull, deadline) && (!cancelled || !atomic_load(cancelled))) {
        int count = esp_tls_conn_read(pull->tls, data, length);
        if (count > 0) {
            return count;
        }
        if (count != ESP_TLS_ERR_SSL_WANT_READ && count != ESP_TLS_ERR_SSL_WANT_WRITE) {
            break;
        }
        int64_t slice = gateway_now_ms() + 1000;
        int ready = gateway_wait_socket(pull->fd, count == ESP_TLS_ERR_SSL_WANT_WRITE,
                                        slice < deadline ? slice : deadline, &pull->session->stopped);
        if (ready < 0) {
            break;
        }
    }
    return -1;
}

static bool send_request(pull_t *pull, const char *id, int64_t deadline)
{
    const gateway_settings_t *settings = pull->session->settings;
    int size = snprintf((char *)pull->input, sizeof(pull->input),
                        "GET " PULL_PATH "%s HTTP/1.1\r\nHost: %s\r\n"
                        "Authorization: Bearer %s\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n",
                        id, settings->server, settings->token);
    int sent = 0;
    if (size > 0 && (size_t)size < sizeof(pull->input)) {
        while (sent < size && active(pull, deadline)) {
            int count = esp_tls_conn_write(pull->tls, pull->input + sent, size - sent);
            if (count > 0) {
                sent += count;
            } else if (!wait_tls(pull, count, deadline)) {
                break;
            }
        }
    }
    mbedtls_platform_zeroize(pull->input, sizeof(pull->input));
    return size > 0 && sent == size;
}

static bool valid_value(const char *value)
{
    for (const unsigned char *p = (const unsigned char *)value; *p; p++) {
        if ((*p < ' ' && *p != '\t') || *p == 127) {
            return false;
        }
    }
    return true;
}

static bool match_length(const char *value, size_t expected)
{
    size_t length = 0;
    if (!*value) {
        return false;
    }
    for (; *value; value++) {
        if (*value < '0' || *value > '9' || length > (SIZE_MAX - (*value - '0')) / 10) {
            return false;
        }
        length = length * 10 + (*value - '0');
    }
    return length == expected;
}

static bool parse_headers(char *header, size_t expected)
{
    char *end = strstr(header, "\r\n");
    *end = '\0';
    if ((strncmp(header, "HTTP/1.1 200 ", 13) != 0 && strncmp(header, "HTTP/1.0 200 ", 13) != 0) ||
        !valid_value(header + 13)) {
        return false;
    }

    bool have_length = false;
    bool have_encoding = false;
    for (char *line = end + 2; strncmp(line, "\r\n", 2) != 0;) {
        end = strstr(line, "\r\n");
        char *next = end + 2;
        *end = '\0';
        size_t name_length = strspn(line, "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!#$%&'*+-.^_`|~");
        if (!name_length || line[name_length] != ':') {
            return false;
        }
        line[name_length] = '\0';
        char *value = line + name_length + 1;
        value += strspn(value, " \t");
        while (end > value && (end[-1] == ' ' || end[-1] == '\t')) {
            *--end = '\0';
        }
        if (!valid_value(value) || strcasecmp(line, "Transfer-Encoding") == 0) {
            return false;
        }
        if (strcasecmp(line, "Content-Length") == 0) {
            if (have_length || !match_length(value, expected)) {
                return false;
            }
            have_length = true;
        } else if (strcasecmp(line, "Content-Encoding") == 0) {
            if (have_encoding || strcasecmp(value, "identity") != 0) {
                return false;
            }
            have_encoding = true;
        }
        line = next;
    }
    return have_length;
}

static bool read_headers(pull_t *pull, int64_t deadline, bool *invalid)
{
    size_t used = 0;
    while (used < PULL_HEADER_LIMIT) {
        int count = read_tls(pull, pull->input + used, PULL_HEADER_LIMIT - used, deadline, NULL);
        if (count <= 0) {
            return false;
        }
        size_t start = used > 3 ? used - 3 : 0;
        used += count;
        for (size_t i = start; i + 4 <= used; i++) {
            if (memcmp(pull->input + i, "\r\n\r\n", 4) == 0) {
                pull->offset = i + 4;
                pull->buffered = used - pull->offset;
                if (pull->buffered > pull->remaining || memchr(pull->input, 0, pull->offset)) {
                    *invalid = true;
                    return false;
                }
                unsigned char saved = pull->input[pull->offset];
                pull->input[pull->offset] = '\0';
                bool valid = parse_headers((char *)pull->input, pull->remaining);
                pull->input[pull->offset] = saved;
                *invalid = !valid;
                return valid;
            }
        }
    }
    *invalid = true;
    return false;
}

static int64_t open_deadline(const pull_t *pull)
{
    int64_t limit = gateway_now_ms() + PULL_OPEN_TIMEOUT_MS;
    return limit < pull->deadline ? limit : pull->deadline;
}

static bool connect_with_retry(pull_t *pull)
{
    for (int attempt = 0; attempt < 2; attempt++) {
        if (!active(pull, pull->deadline) ||
            (attempt > 0 && pull->deadline - gateway_now_ms() < PULL_OPEN_TIMEOUT_MS)) {
            break;
        }
        pull->tls = esp_tls_init();
        if (!pull->tls) {
            break;
        }
        if (connect_tls(pull, open_deadline(pull))) {
            return true;
        }
        log_failure("HTTPS connection attempt");
        esp_tls_conn_destroy(pull->tls);
        pull->tls = NULL;
    }
    return false;
}

pull_t *pull_open(gateway_session_t *session, const char *request_id, const char *sha256,
                  size_t length, int64_t deadline, bool *invalid)
{
    *invalid = false;
    pull_t *pull = calloc(1, sizeof(*pull));
    if (!pull) {
        log_failure("Pull allocation");
        return NULL;
    }
    pull->session = session;
    pull->deadline = deadline;
    pull->remaining = length;
    mbedtls_sha256_init(&pull->hash);
    const char *failure = "Pull metadata";
    if (!length || !valid_request_id(request_id) || !parse_digest(sha256, pull->expected) ||
        mbedtls_sha256_starts(&pull->hash, 0) != 0) {
        *invalid = true;
        goto failed;
    }
    failure = "HTTPS connect";
    if (!connect_with_retry(pull)) {
        goto failed;
    }
    int64_t http_deadline = open_deadline(pull);
    failure = "HTTPS request";
    if (!send_request(pull, request_id, http_deadline)) {
        goto failed;
    }
    failure = "HTTPS response headers";
    if (!read_headers(pull, http_deadline, invalid) || !active(pull, http_deadline)) {
        goto failed;
    }
    ESP_LOGI(TAG, "HTTPS pull ready; free heap=%zu largest block=%zu",
             heap_caps_get_free_size(MALLOC_CAP_8BIT), heap_caps_get_largest_free_block(MALLOC_CAP_8BIT));
    return pull;

failed:
    log_failure(failure);
    pull_close(pull);
    return NULL;
}

int pull_read(pull_t *pull, unsigned char *data, size_t capacity, const atomic_bool *cancelled)
{
    if (pull->failed) {
        return -1;
    }
    if (!pull->remaining || !capacity) {
        return 0;
    }
    const char *failure = "HTTPS response body";
    int result = -1;
    if (!active(pull, pull->deadline)) {
        goto failed;
    }
    size_t limit = capacity < pull->remaining ? capacity : pull->remaining;
    int count;
    if (pull->buffered) {
        count = limit < pull->buffered ? limit : pull->buffered;
        memcpy(data, pull->input + pull->offset, count);
        pull->offset += count;
        pull->buffered -= count;
    } else {
        count = read_tls(pull, data, limit < INT_MAX ? limit : INT_MAX, pull->deadline, cancelled);
        if (atomic_load(cancelled)) {
            return -1;
        }
        if (count <= 0 || !active(pull, pull->deadline)) {
            goto failed;
        }
    }
    failure = "HTTPS body SHA-256";
    result = PULL_INVALID_BODY;
    if (mbedtls_sha256_update(&pull->hash, data, count) != 0) {
        goto failed;
    }
    if ((size_t)count == pull->remaining) {
        unsigned char digest[32];
        if (esp_tls_get_bytes_avail(pull->tls) > 0) {
            failure = "HTTPS response length";
            goto failed;
        }
        if (mbedtls_sha256_finish(&pull->hash, digest) != 0 || memcmp(digest, pull->expected, sizeof(digest)) != 0) {
            goto failed;
        }
    }
    pull->remaining -= count;
    return count;

failed:
    pull->failed = true;
    log_failure(failure);
    return result;
}

void pull_close(pull_t *pull)
{
    if (!pull) {
        return;
    }
    if (pull->tls) {
        esp_tls_conn_destroy(pull->tls);
    }
    mbedtls_sha256_free(&pull->hash);
    free(pull);
}
