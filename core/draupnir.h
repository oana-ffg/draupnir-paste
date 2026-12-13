#pragma once
#ifdef __cplusplus
extern "C" {
#endif
// Single instance per process. Borrow UTF-8 JSON, return owned UTF-8 JSON.
char *draupnir_call(const char *request);
char *draupnir_agent(const char *request);
void draupnir_free(char *response);
#ifdef __cplusplus
}
#endif
