#pragma once
#include <stdint.h>
#include <stddef.h>
#ifdef __cplusplus
extern "C" {
#endif
// Single instance per process. Borrow UTF-8 JSON, return owned UTF-8 JSON.
char *draupnir_call(const char *request);
char *draupnir_agent(const char *request);
// Native attachments. Borrow the capture request and input for this call.
// Release both JSON replies with draupnir_free. Never copy or edit an owned
// result. Release it separately with draupnir_bytes_free before reusing out.
typedef struct { const uint8_t *data; size_t length; } DraupnirBytes;
char *draupnir_capture_bytes(const char *request, const uint8_t *data, size_t length);
char *draupnir_get_bytes(const char *id, DraupnirBytes *out);
void draupnir_bytes_free(DraupnirBytes *out);
// Native only. Borrow exactly 32 bytes per key for the duration of this call.
// Pass NULL for the per-entry secret when listing or opening a legacy entry.
char *draupnir_vault(const char *operation, const char *id, const uint8_t *private_key,
                     const uint8_t *entry_key);
void draupnir_free(char *response);
#ifdef __cplusplus
}
#endif
