#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

enum { CALL, CANCEL, OK, FAILED, POST };

struct frame {
    int kind;
    long id;
    char target[128];
    char *payload;
    uint32_t length;
};

static int pool;
static char build[4096];
static long last_id;
static char subject[128] = "{}";

static void fail(const char *text)
{
    fprintf(stderr, "%s\n", text);
    exit(3);
}

static void read_all(void *into, size_t length)
{
    for (char *at = into; length > 0;) {
        ssize_t got = read(pool, at, length);
        if (got <= 0)
            exit(4);
        at += got;
        length -= (size_t)got;
    }
}

static void write_all(const void *from, size_t length)
{
    for (const char *at = from; length > 0;) {
        ssize_t put = write(pool, at, length);
        if (put <= 0)
            exit(4);
        at += put;
        length -= (size_t)put;
    }
}

static void send_frame(int kind, long id, const char *target, const char *payload, uint32_t length)
{
    char header[512];
    uint32_t lengths[2];
    if (target == NULL)
        lengths[0] = (uint32_t)snprintf(header, sizeof header, "{\"kind\":%d,\"id\":%ld}", kind, id);
    else
        lengths[0] = (uint32_t)snprintf(header, sizeof header, "{\"kind\":%d,\"id\":%ld,\"target\":\"%s\",\"options\":{\"owner\":\"type:sonoff\"}}", kind, id, target);
    lengths[1] = length;
    write_all(lengths, sizeof lengths);
    write_all(header, lengths[0]);
    write_all(payload, length);
}

static long number(const char *header, const char *name)
{
    const char *at = strstr(header, name);
    return at == NULL ? 0 : strtol(at + strlen(name), NULL, 10);
}

static struct frame receive(void)
{
    uint32_t lengths[2];
    read_all(lengths, sizeof lengths);
    char *header = calloc(1, lengths[0] + 1);
    struct frame frame = { .payload = calloc(1, lengths[1] + 1), .length = lengths[1] };
    read_all(header, lengths[0]);
    read_all(frame.payload, lengths[1]);
    frame.kind = (int)number(header, "\"kind\":");
    frame.id = number(header, "\"id\":");
    const char *target = strstr(header, "\"target\":\"");
    if (target != NULL)
        sscanf(target + strlen("\"target\":\""), "%127[^\"]", frame.target);
    free(header);
    return frame;
}

static char *script(const char *name)
{
    char path[4300];
    snprintf(path, sizeof path, "%s/on/%s", build, name);
    FILE *file = fopen(path, "r");
    if (file == NULL)
        return NULL;
    char *text = calloc(1, 65536);
    if (fread(text, 1, 65535, file) == 0)
        *text = 0;
    fclose(file);
    return text;
}

static void hang(void)
{
    signal(SIGTERM, SIG_IGN);
    printf("hanging\n");
    fflush(stdout);
    for (;;)
        pause();
}

static int connected(void)
{
    struct sockaddr_un address = { .sun_family = AF_UNIX };
    snprintf(address.sun_path, sizeof address.sun_path, "%s", getenv("REEVE_SOCKET"));
    pool = socket(AF_UNIX, SOCK_STREAM, 0);
    return connect(pool, (struct sockaddr *)&address, sizeof address) == 0;
}

static void let_a_stranger_go_first(void)
{
    char byte;
    pid_t stranger = fork();
    if (stranger == 0)
        _exit(connected() && read(pool, &byte, 1) == 0 ? 0 : 1);
    int status;
    if (waitpid(stranger, &status, 0) != stranger || status != 0)
        fail("the pool kept the stranger");
}

static void lock_home(void)
{
    if (chdir(getenv("HOME")) != 0 || mkdir("locked", 0700) != 0 || mkdir("locked/inner", 0) != 0 || chmod("locked", 0500) != 0)
        fail("the home cannot be locked");
}

static void take_memory(void)
{
    for (;;) {
        char *block = malloc(16 << 20);
        if (block == NULL)
            abort();
        memset(block, 1, 16 << 20);
    }
}

static void serve(struct frame frame);

static struct frame ask(const char *target, const char *payload, uint32_t length)
{
    long id = ++last_id;
    send_frame(CALL, id, target, payload, length);
    for (;;) {
        struct frame frame = receive();
        if ((frame.kind == OK || frame.kind == FAILED) && frame.id == id)
            return frame;
        serve(frame);
    }
}

static void tell(long id, const char *variable)
{
    char text[4200];
    const char *value = getenv(variable);
    send_frame(OK, id, NULL, text, (uint32_t)snprintf(text, sizeof text, "\"%s\"", value == NULL ? "" : value));
}

static void serve(struct frame frame)
{
    if (frame.kind == OK || frame.kind == FAILED)
        return;
    if (frame.kind == CANCEL) {
        send_frame(CALL, ++last_id, "host.cancelled", subject, (uint32_t)strlen(subject));
        return;
    }

    char id[64];
    const char *named = strstr(frame.payload, "\"instanceId\":\"");
    if (named != NULL && sscanf(named + strlen("\"instanceId\":\""), "%63[^\"]", id) == 1)
        snprintf(subject, sizeof subject, "{\"instanceId\":\"%s\"}", id);

    char *does = script(frame.target);
    if (does != NULL && strcmp(does, "exit") == 0)
        fail("this is the end");
    if (does != NULL && strcmp(does, "hang") == 0)
        hang();
    if (does != NULL && strcmp(does, "memory") == 0)
        take_memory();
    if (does != NULL && strcmp(does, "stopped") == 0)
        raise(SIGSTOP);
    if (frame.kind == POST) {
        if (strcmp(frame.target, "library.stop") == 0)
            exit(0);
        send_frame(CALL, ++last_id, "host.posted", frame.payload, frame.length);
        return;
    }

    if (does == NULL)
        send_frame(OK, frame.id, NULL, frame.payload, frame.length);
    else if (strncmp(does, "host ", 5) == 0) {
        char *other = script("asked");
        struct frame answer = other == NULL ? ask(does + 5, frame.payload, frame.length) : ask(does + 5, other, (uint32_t)strlen(other));
        send_frame(answer.kind, frame.id, NULL, answer.payload, answer.length);
    } else if (strcmp(does, "home") == 0) {
        tell(frame.id, "HOME");
    } else if (strcmp(does, "python") == 0) {
        tell(frame.id, "REEVE_PYTHON_HOME");
    } else if (strcmp(does, "wait") != 0)
        send_frame(OK, frame.id, NULL, does, (uint32_t)strlen(does));
}

int main(int argc, char **argv)
{
    (void)argc;
    snprintf(build, sizeof build, "%s", argv[0]);
    *strrchr(build, '/') = 0;
    char *start = script("start");
    if (start != NULL && strcmp(start, "exit") == 0)
        fail("this is no start");
    if (start != NULL && strcmp(start, "hang") == 0)
        hang();

    if (start != NULL && strcmp(start, "stranger") == 0)
        let_a_stranger_go_first();
    if (start != NULL && strcmp(start, "lock") == 0)
        lock_home();
    if (!connected())
        fail("the pool cannot be reached");
    if (start != NULL && strcmp(start, "silent") == 0)
        hang();

    char *hello = script("hello");
    if (ask("pool.hello", hello, (uint32_t)strlen(hello)).kind == FAILED)
        fail("the pool refused");
    printf("ready\n");
    fflush(stdout);
    for (;;)
        serve(receive());
}
