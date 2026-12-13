#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
// Single instance per process. Borrow UTF-8 JSON, return owned UTF-8 JSON.
char *draupnir_call(const char *request);
char *draupnir_agent(const char *request);
// Native only. Borrow exactly 32 bytes per key for the duration of this call.
// Pass NULL for the per-entry secret when listing or opening a legacy entry.
char *draupnir_vault(const char *operation, const char *id, const uint8_t *private_key,
                     const uint8_t *entry_key);
void draupnir_free(char *response);
#ifdef __cplusplus
}
#endif
