#define _GNU_SOURCE
#include <errno.h>
#include <stdio.h>
#include <sys/wait.h>
#include <unistd.h>

#define SETSID_OF_I386 66
#define SETSID_OF_X32 (0x40000000 + 112)

static long as_i386(void)
{
#if defined(__x86_64__)
    long result;
    __asm__ volatile("int $0x80" : "=a"(result) : "a"(SETSID_OF_I386) : "r8", "r9", "r10", "r11", "memory");
    return (int)result;
#else
    return -EPERM;
#endif
}

static long as_x32(void)
{
#if defined(__x86_64__)
    long result;
    __asm__ volatile("syscall" : "=a"(result) : "a"(SETSID_OF_X32) : "rcx", "r11", "memory");
    return result;
#else
    return -EPERM;
#endif
}

static void show(const char *name, long (*leave)(void))
{
    fflush(stdout);
    pid_t child = fork();
    if (child == 0)
        _exit(leave() == -EPERM ? 0 : 1);
    int status = 1;
    waitpid(child, &status, 0);
    printf("%s %s\n", name, WIFEXITED(status) && WEXITSTATUS(status) == 0 ? "refused" : WIFSIGNALED(status) ? "unknown to the kernel" : "not refused");
}

int main(void)
{
    show("i386", as_i386);
    show("x32", as_x32);
    return 0;
}
