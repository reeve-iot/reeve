#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/prctl.h>
#include <unistd.h>

static pid_t child(void)
{
    pid_t started = fork();
    if (started != 0)
        return started;
    prctl(PR_SET_PDEATHSIG, SIGKILL);
    for (;;)
        pause();
}

int main(void)
{
    if (setpgid(0, 0) != 0)
        return 1;
    pid_t other = child();
    pid_t left = child();
    if (other < 0 || left < 0 || setpgid(other, other) != 0 || setpgid(0, other) != 0)
        return 2;
    signal(SIGTERM, SIG_IGN);
    printf("ready\n");
    fflush(stdout);
    for (;;)
        pause();
}
