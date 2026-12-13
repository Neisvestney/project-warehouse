#include "setup.h"

#include <ctype.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#include "driver/usb_serial_jtag.h"
#include "esp_system.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "lwip/inet.h"
#include "lwip/sockets.h"
#include "mbedtls/platform_util.h"
#include "nvs.h"

#define SETTINGS_VERSION 1

bool gateway_settings_load(gateway_settings_t *settings)
{
    nvs_handle_t nvs;
    if (nvs_open("gateway", NVS_READONLY, &nvs) != ESP_OK) {
        return false;
    }
    size_t size = sizeof(*settings);
    esp_err_t result = nvs_get_blob(nvs, "settings", settings, &size);
    nvs_close(nvs);
    return result == ESP_OK && size == sizeof(*settings) && settings->version == SETTINGS_VERSION;
}

static bool read_line(char *line, size_t capacity, bool echo)
{
    static bool skip_lf;
    size_t size = 0;
    size_t excess = 0;
    while (true) {
        unsigned char byte;
        if (usb_serial_jtag_read_bytes(&byte, 1, pdMS_TO_TICKS(250)) != 1) {
            continue;
        }
        bool ignore = skip_lf && byte == '\n';
        skip_lf = byte == '\r';
        if (ignore) {
            continue;
        }
        if (byte == '\r' || byte == '\n' || byte == 3) {
            line[size] = '\0';
            puts("");
            return byte != 3 && excess == 0;
        }
        if (byte == 8 || byte == 127) {
            if (excess) {
                excess--;
            } else if (size) {
                size--;
                if (echo) {
                    fputs("\b \b", stdout);
                }
            }
        } else if (byte >= 32) {
            if (size + 1 == capacity || excess) {
                excess++;
            } else {
                line[size++] = (char)byte;
                if (echo) {
                    putchar(byte);
                }
            }
        }
        if (echo) {
            fflush(stdout);
            fsync(fileno(stdout));
        }
    }
}

static bool prompt(const char *label, char *line, size_t capacity, bool echo)
{
    fputs(label, stdout);
    fflush(stdout);
    fsync(fileno(stdout));
    return read_line(line, capacity, echo);
}

static bool normalize_server(char *input)
{
    const char *host = input;
    if (strncmp(host, "https://", 8) == 0) {
        host += 8;
    } else if (strncmp(host, "wss://", 6) == 0) {
        host += 6;
    }
    size_t length = strlen(host);
    if (length && host[length - 1] == '/') {
        length--;
    }
    const char *port = memchr(host, ':', length);
    size_t host_length = port ? (size_t)(port - host) : length;
    if (!host_length || host_length > 253) {
        return false;
    }
    unsigned label_length = 0;
    for (size_t i = 0; i < host_length; i++) {
        unsigned char byte = host[i];
        if (byte == '.') {
            if (!label_length || host[i - 1] == '-') {
                return false;
            }
            label_length = 0;
        } else if ((isalnum(byte) || (byte == '-' && label_length)) && ++label_length <= 63) {
            continue;
        } else {
            return false;
        }
    }
    if (!label_length || host[host_length - 1] == '-') {
        return false;
    }
    if (port) {
        unsigned number = 0;
        for (const char *digit = port + 1; digit < host + length; digit++) {
            if (!isdigit((unsigned char)*digit) || (number = number * 10 + (*digit - '0')) > 65535) {
                return false;
            }
        }
        if (!number) {
            return false;
        }
    }
    memmove(input, host, length);
    input[length] = '\0';
    return true;
}

static bool parse_subnet(char *cidr, gateway_settings_t *settings)
{
    if (!*cidr) {
        return true;
    }
    char *slash = strchr(cidr, '/');
    if (!slash || !isdigit((unsigned char)slash[1])) {
        return false;
    }
    *slash = '\0';
    char *end;
    long bits = strtol(slash + 1, &end, 10);
    struct in_addr address;
    if (*end || bits < 1 || bits > 30 || inet_pton(AF_INET, cidr, &address) != 1) {
        return false;
    }
    uint32_t mask = UINT32_MAX << (32 - bits);
    settings->printer_mask = htonl(mask);
    settings->printer_network = address.s_addr & settings->printer_mask;
    return true;
}

static bool collect_settings(gateway_settings_t *settings)
{
    char server[270];
    char subnet[24];
    if (!prompt("Wi-Fi network name (SSID): ", settings->ssid, sizeof(settings->ssid), true) ||
        !prompt("Wi-Fi password: ", settings->password, sizeof(settings->password), false) ||
        !prompt("WMS address: ", server, sizeof(server), true) ||
        !prompt("Gateway token: ", settings->token, sizeof(settings->token), false) ||
        !prompt("Printer subnet in CIDR notation (press Enter to use the Wi-Fi subnet): ", subnet, sizeof(subnet), true)) {
        return false;
    }
    size_t password_length = strlen(settings->password);
    if (!settings->ssid[0] || (password_length && password_length < 8) ||
        (password_length == 64 && strspn(settings->password, "0123456789abcdefABCDEF") != 64) ||
        strlen(settings->token) != 64 || strspn(settings->token, "0123456789abcdefABCDEF") != 64 ||
        !normalize_server(server) || strlen(server) >= sizeof(settings->server) ||
        !parse_subnet(subnet, settings)) {
        return false;
    }
    strcpy(settings->server, server);
    return true;
}

static esp_err_t save_settings(const gateway_settings_t *settings)
{
    nvs_handle_t nvs;
    esp_err_t result = nvs_open("gateway", NVS_READWRITE, &nvs);
    if (result == ESP_OK) {
        result = nvs_set_blob(nvs, "settings", settings, sizeof(*settings));
        if (result == ESP_OK) {
            result = nvs_commit(nvs);
        }
        nvs_close(nvs);
    }
    return result;
}

static void console_task(void *arg)
{
    (void)arg;
    // Keep unexpected pasted credentials out of the console output.
    puts("Type setup to configure the gateway.");
    char command[16];
    while (true) {
        if (!read_line(command, sizeof(command), false) || strcmp(command, "setup") != 0) {
            mbedtls_platform_zeroize(command, sizeof(command));
            continue;
        }
        gateway_settings_t settings = { .version = SETTINGS_VERSION };
        bool valid = collect_settings(&settings);
        esp_err_t result = valid ? save_settings(&settings) : ESP_ERR_INVALID_ARG;
        mbedtls_platform_zeroize(&settings, sizeof(settings));
        if (!valid) {
            puts("Setup was canceled or the settings are invalid. Type setup to try again.");
        } else if (result == ESP_OK) {
            puts("Settings saved. Restarting.");
            fflush(stdout);
            vTaskDelay(pdMS_TO_TICKS(300));
            esp_restart();
        } else {
            printf("Could not save settings (%s).\n", esp_err_to_name(result));
        }
    }
}

void gateway_setup_start(void)
{
    usb_serial_jtag_driver_config_t config = { .tx_buffer_size = 512, .rx_buffer_size = 512 };
    ESP_ERROR_CHECK(usb_serial_jtag_driver_install(&config));
    ESP_ERROR_CHECK(xTaskCreate(console_task, "setup", 4096, NULL, 4, NULL) == pdPASS ? ESP_OK : ESP_ERR_NO_MEM);
}
