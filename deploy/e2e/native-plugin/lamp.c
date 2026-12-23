#include "reeve.h"
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <unistd.h>

typedef struct lamp {
    reeve_host *host;
    atomic_bool on;
    char camera[256];
} lamp;

static _Atomic(lamp *) running;

static int32_t report(lamp *lamp) {
    char state[512];
    snprintf(state, sizeof state,
        "{\"sourceId\":\"e2e-native-lamp\",\"state\":{\"type\":\"Light\",\"id\":\"00000000-0000-0000-0000-000000000000\","
        "\"sourceId\":\"e2e-native-lamp\",\"friendlyName\":\"Native lamp\",\"online\":true,\"isOn\":%s},"
        "\"reportedKeys\":[\"light.isOn\"]}",
        atomic_load(&lamp->on) ? "true" : "false");
    return reeve_call(lamp->host, REEVE_OP_DEVICE_STATE, state, NULL);
}

static void answer(reeve_reply *reply, int32_t status) {
    if (status == REEVE_OK) {
        reeve_reply_ok(reply, NULL);
        return;
    }

    char *error = NULL;
    reeve_last_error(&error);
    reeve_reply_fail(reply, "HOST_CALL_FAILED", error, NULL);
    reeve_free(error);
}

static int32_t create(void *user, reeve_host *host, const char *config, void **instance) {
    (void)user;
    static const char field[] = "\"CameraUrl\":\"";
    const char *url = strstr(config, field);
    lamp *made = calloc(1, sizeof *made);
    if (url == NULL || made == NULL || sscanf(url + sizeof field - 1, "%255[^\"]", made->camera) != 1) {
        free(made);
        return REEVE_INVALID_ARGUMENT;
    }

    made->host = host;
    *instance = made;
    return REEVE_OK;
}

static void start(void *instance, reeve_reply *reply) {
    lamp *lamp = instance;
    static const char light[] =
        "{\"device\":{\"deviceKind\":\"light\",\"sourceId\":\"e2e-native-lamp\",\"friendlyName\":\"Native lamp\","
        "\"state\":{\"stateKey\":\"on\",\"displayName\":\"Power\",\"isControllable\":true}}}";
    static const char camera[] =
        "{\"device\":{\"deviceKind\":\"camera\",\"sourceId\":\"e2e-native-camera\",\"friendlyName\":\"Native camera\"}}";
    int32_t status = reeve_call(lamp->host, REEVE_OP_DEVICE_DISCOVERED, light, NULL);
    if (status == REEVE_OK) {
        status = reeve_call(lamp->host, REEVE_OP_DEVICE_DISCOVERED, camera, NULL);
    }
    if (status == REEVE_OK) {
        status = report(lamp);
    }
    if (status == REEVE_OK) {
        atomic_store(&running, lamp);
    }
    answer(reply, status);
}

static void stop(void *instance, reeve_reply *reply) {
    (void)instance;
    atomic_store(&running, NULL);
    reeve_reply_ok(reply, NULL);
}

static void destroy(void *instance) {
    free(instance);
}

static void set(lamp *lamp, bool on, reeve_reply *reply) {
    atomic_store(&lamp->on, on);
    answer(reply, report(lamp));
}

static void health(reeve_reply *reply) {
    struct rlimit data = {0};
    getrlimit(RLIMIT_DATA, &data);
    char health[256];
    snprintf(health, sizeof health,
        "{\"status\":\"Healthy\",\"message\":\"Lamp " LAMP_VERSION ", uid %u, no new privileges %d, data limit %llu\"}",
        (unsigned)getuid(), prctl(PR_GET_NO_NEW_PRIVS, 0, 0, 0, 0), (unsigned long long)data.rlim_cur);
    reeve_reply_ok(reply, health);
}

static void call(void *user, void *instance, reeve_host *host, const char *operation, const char *request, reeve_reply *reply) {
    (void)user;
    (void)host;
    lamp *lamp = instance;
    if (strcmp(operation, REEVE_OP_HEALTH_GET) == 0) {
        health(reply);
    } else if (strcmp(operation, REEVE_OP_INPUT_COMMAND) == 0) {
        set(lamp, strstr(request, "\"boolValue\":true") != NULL, reply);
    } else if (strcmp(operation, REEVE_OP_CAMERA_MEDIA_ORIGIN) == 0) {
        char origin[384];
        snprintf(origin, sizeof origin, "{\"origin\":{\"baseUri\":\"%s\",\"snapshotPath\":\"/snapshot.jpg\"}}", lamp->camera);
        reeve_reply_ok(reply, origin);
    } else if (strcmp(operation, REEVE_OP_BLOCK_EXECUTE) == 0) {
        if (strstr(request, "\"blockTypeId\":\"e2e.native.crash\"") != NULL) {
            abort();
        }
        struct lamp *shown = atomic_load(&running);
        if (shown != NULL && strstr(request, "\"blockTypeId\":\"e2e.native.raise-issue\"") != NULL) {
            answer(reply, reeve_call(shown->host, REEVE_OP_ISSUE_RAISE,
                "{\"code\":\"e2e.light-the-lamp\",\"severity\":\"Warning\",\"message\":\"Light the lamp.\"}", NULL));
            return;
        }
        reeve_reply_ok(reply, strstr(request, "\"Value\":true") != NULL
            ? "{\"outputs\":{\"Result\":false}}"
            : "{\"outputs\":{\"Result\":true}}");
    } else if (strcmp(operation, REEVE_OP_ALERT_DELIVER) == 0) {
        struct lamp *shown = atomic_load(&running);
        if (shown != NULL && strstr(request, "\"code\":\"e2e.light-the-lamp\"") != NULL) {
            set(shown, true, reply);
        } else {
            reeve_reply_ok(reply, NULL);
        }
    } else {
        reeve_reply_ok(reply, NULL);
    }
}

int main(int argc, char **argv) {
    static const char *const operations[] = {
        REEVE_OP_HEALTH_GET,
        REEVE_OP_INPUT_COMMAND,
        REEVE_OP_CAMERA_MEDIA_ORIGIN,
        REEVE_OP_BLOCK_EXECUTE,
        REEVE_OP_ALERT_SUBSCRIBE,
        REEVE_OP_ALERT_DELIVER,
        REEVE_OP_ALERT_UNSUBSCRIBE,
        NULL,
    };
    static const reeve_plugin plugin = {
        .struct_size = sizeof plugin,
        .plugin_type_id = "e2e-native-lamp",
        .operations = operations,
        .create = create,
        .start = start,
        .stop = stop,
        .destroy = destroy,
        .call = call,
    };
    return reeve_run(&plugin, argc, argv) == REEVE_OK ? EXIT_SUCCESS : EXIT_FAILURE;
}
