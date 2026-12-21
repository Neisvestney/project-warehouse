#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

void telemetry_disconnect(bool wifi, unsigned reason);
void telemetry_upload(const char *traceparent, bool finished, bool ok, uint32_t bytes,
                      uint32_t wait_ms, uint32_t write_ms, uint32_t response_ms, uint32_t queue_bytes,
                      bool https, uint32_t open_ms, uint32_t max_stall_ms, int socket_error,
                      uint32_t rate_bps);
size_t telemetry_batch(char buffer[4096]);
void telemetry_sent(void);
