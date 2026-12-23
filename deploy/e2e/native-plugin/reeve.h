#ifndef REEVE_H
#define REEVE_H

#include <stdint.h>

#define REEVE_OK 0
#define REEVE_INVALID_ARGUMENT (-1)

#define REEVE_OP_HEALTH_GET "health.get"
#define REEVE_OP_INPUT_COMMAND "input.command"
#define REEVE_OP_BLOCK_EXECUTE "block.execute"
#define REEVE_OP_ALERT_SUBSCRIBE "alert.subscribe"
#define REEVE_OP_ALERT_DELIVER "alert.deliver"
#define REEVE_OP_ALERT_UNSUBSCRIBE "alert.unsubscribe"
#define REEVE_OP_CAMERA_MEDIA_ORIGIN "camera.media_origin"
#define REEVE_OP_DEVICE_DISCOVERED "device.discovered"
#define REEVE_OP_DEVICE_STATE "device.state"
#define REEVE_OP_ISSUE_RAISE "issue.raise"

typedef struct reeve_host reeve_host;
typedef struct reeve_reply reeve_reply;

typedef struct reeve_plugin {
    uint32_t struct_size;
    const char *plugin_type_id;
    const char *const *operations;
    const char *facts_json;
    void *user;
    int32_t (*create)(void *user, reeve_host *host, const char *config_json, void **instance);
    void (*start)(void *instance, reeve_reply *reply);
    void (*stop)(void *instance, reeve_reply *reply);
    void (*destroy)(void *instance);
    void (*call)(void *user, void *instance, reeve_host *host, const char *operation, const char *request_json, reeve_reply *reply);
} reeve_plugin;

int32_t reeve_run(const reeve_plugin *plugin, int argc, char **argv);
int32_t reeve_call(reeve_host *host, const char *operation, const char *request_json, char **response_json);
void reeve_reply_ok(reeve_reply *reply, const char *response_json);
void reeve_reply_fail(reeve_reply *reply, const char *code, const char *message, const char *details_json);
void reeve_free(char *text);
int32_t reeve_last_error(char **error_json);

#endif
