#pragma once

#include "gateway.h"

typedef struct pull_t pull_t;

pull_t *pull_open(gateway_session_t *session, const char *request_id, const char *sha256,
                  size_t length, int64_t deadline, bool *invalid);
#define PULL_INVALID_BODY (-2)
int pull_read(pull_t *pull, unsigned char *data, size_t capacity, const atomic_bool *cancelled);
void pull_close(pull_t *pull);
