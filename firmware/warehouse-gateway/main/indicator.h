#pragma once

#include <stdbool.h>

void indicator_start(void);
void indicator_configured(void);
void indicator_network(bool connected);
void indicator_online(bool connected);
void indicator_upload(bool active);
void indicator_rejected(void);
void indicator_fault(void);
