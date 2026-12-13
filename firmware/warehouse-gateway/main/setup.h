#pragma once

#include <stdbool.h>
#include <stdint.h>

typedef struct {
    uint32_t version;
    char ssid[33];
    char password[65];
    char server[260];
    char token[65];
    uint32_t printer_network;
    uint32_t printer_mask;
} gateway_settings_t;

bool gateway_settings_load(gateway_settings_t *settings);
void gateway_setup_start(void);
