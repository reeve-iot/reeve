#define _GNU_SOURCE
#include <elf.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <signal.h>
#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/syscall.h>
#include <unistd.h>

#define EXIT_LAUNCHER_FAILED 126
#define THREAD_STACK_BYTES (1024 * 1024)
#define NICENESS 5
#define OOM_SCORE 800

#define LANDLOCK_CREATE_RULESET 444
#define LANDLOCK_ADD_RULE 445
#define LANDLOCK_RESTRICT_SELF 446
#define LANDLOCK_QUERY_VERSION 1
#define LANDLOCK_PATH_RULE 1

#define FS_EXECUTE (1ULL << 0)
#define FS_WRITE_FILE (1ULL << 1)
#define FS_READ_FILE (1ULL << 2)
#define FS_READ_DIR (1ULL << 3)
#define FS_ALL_V1 ((1ULL << 13) - 1)
#define FS_REFER (1ULL << 13)
#define FS_TRUNCATE (1ULL << 14)
#define FS_IOCTL_DEV (1ULL << 15)
#define FS_READ_ONLY (FS_EXECUTE | FS_READ_FILE | FS_READ_DIR)

#define SCOPE_ABSTRACT_UNIX_SOCKET (1ULL << 0)
#define SCOPE_SIGNAL (1ULL << 1)

#define PYTHON_HOME "REEVE_PYTHON_HOME="

#if defined(__x86_64__)
#define OWN_MACHINE EM_X86_64
#define OWN_CALLS AUDIT_ARCH_X86_64
#define FIRST_FOREIGN_CALL 0x40000000U
#elif defined(__aarch64__)
#define OWN_MACHINE EM_AARCH64
#define OWN_CALLS AUDIT_ARCH_AARCH64
#define FIRST_FOREIGN_CALL UINT32_MAX
#else
#error "reeve-launch supports x86-64 and arm64"
#endif

struct ruleset {
  uint64_t files;
  uint64_t network;
  uint64_t scoped;
};

struct __attribute__((packed)) path_rule {
  uint64_t allowed;
  int32_t directory;
};

static const char *const system_directories[] = {"/usr", "/bin", "/lib", "/lib64", "/etc", "/sys", "/proc/self", NULL};
static const char *const readable_files[] = {"/proc/cpuinfo", "/proc/meminfo", "/proc/stat", "/dev/urandom", "/dev/random", NULL};
static const char *const writable_files[] = {"/dev/null", "/dev/zero", "/dev/full", NULL};

__attribute__((noreturn, format(printf, 1, 2))) static void fail(const char *format, ...) {
  int error = errno;
  va_list values;
  va_start(values, format);
  fputs("reeve-launch: ", stderr);
  vfprintf(stderr, format, values);
  va_end(values);
  if (error != 0) {
    fprintf(stderr, ": %s", strerror(error));
  }
  fputc('\n', stderr);
  exit(EXIT_LAUNCHER_FAILED);
}

__attribute__((noreturn)) static void refuse_arguments(void) {
  errno = 0;
  fail("usage: reeve-launch <private directory> <build directory> <library directory> <data limit in bytes, 0 for none> "
       "[NAME=VALUE...] -- <program> [argument...] | reeve-launch --landlock");
}

static void limit(int resource, const char *name, rlim_t soft, rlim_t hard) {
  struct rlimit value = {soft, hard};
  if (setrlimit(resource, &value) != 0) {
    fail("the %s cannot be limited", name);
  }
}

static void limit_memory(const char *text) {
  char *end;
  errno = 0;
  unsigned long long bytes = strtoull(text, &end, 10);
  if (errno != 0 || *text < '0' || *text > '9' || *end != '\0') {
    refuse_arguments();
  }
  if (bytes > 0) {
    limit(RLIMIT_DATA, "data memory", bytes, bytes);
  }
  struct rlimit stack;
  if (getrlimit(RLIMIT_STACK, &stack) != 0) {
    fail("the stack limit cannot be read");
  }
  limit(RLIMIT_STACK, "stack", THREAD_STACK_BYTES, stack.rlim_max);
  limit(RLIMIT_CORE, "core dump", 0, 0);
}

static void end_before_the_pool(void) {
  FILE *file = fopen("/proc/self/oom_score_adj", "r+");
  int score;
  if (file == NULL || fscanf(file, "%d", &score) != 1) {
    fail("the out-of-memory score cannot be read");
  }
  rewind(file);
  if (score < OOM_SCORE && (fprintf(file, "%d", OOM_SCORE) < 0 || fflush(file) != 0)) {
    fail("the out-of-memory score cannot be set");
  }
  fclose(file);
  if (prctl(PR_SET_PDEATHSIG, SIGKILL) != 0) {
    fail("the end of the pool cannot be watched");
  }
}

static void lower_priority(void) {
  errno = 0;
  if (nice(NICENESS) == -1 && errno != 0) {
    fail("the priority cannot be lowered");
  }
}

static int landlock_version(void) {
  long version = syscall(LANDLOCK_CREATE_RULESET, NULL, 0, LANDLOCK_QUERY_VERSION);
  return version > 0 ? (int)version : 0;
}

static void keep_in_the_group(void) {
  struct sock_filter rules[] = {
      BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
      BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, OWN_CALLS, 0, 4),
      BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
      BPF_JUMP(BPF_JMP | BPF_JGE | BPF_K, FIRST_FOREIGN_CALL, 2, 0),
      BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_setsid, 1, 0),
      BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_setpgid, 0, 1),
      BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | EPERM),
      BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),
  };
  struct sock_fprog filter = {sizeof rules / sizeof *rules, rules};
  if (prctl(PR_SET_SECCOMP, SECCOMP_MODE_FILTER, &filter) != 0 && errno != EINVAL) {
    fail("the plugin cannot be kept in its process group");
  }
}

static void allow(int rules, const char *path, uint64_t allowed, int required) {
  int directory = open(path, O_PATH | O_CLOEXEC);
  if (directory < 0) {
    if (required || errno != ENOENT) {
      fail("%s cannot be opened", path);
    }
    return;
  }
  struct path_rule rule = {allowed, directory};
  if (syscall(LANDLOCK_ADD_RULE, rules, LANDLOCK_PATH_RULE, &rule, 0) != 0) {
    fail("the access to %s cannot be allowed", path);
  }
  close(directory);
}

static void allow_each(int rules, const char *const *paths, uint64_t allowed) {
  for (; *paths != NULL; paths++) {
    allow(rules, *paths, allowed, 0);
  }
}

static void restrict_access(const char *private_directory, const char *build, const char *library, const char *python) {
  int version = landlock_version();
  if (version == 0) {
    return;
  }
  uint64_t all = FS_ALL_V1 | (version >= 2 ? FS_REFER : 0) | (version >= 3 ? FS_TRUNCATE : 0) | (version >= 5 ? FS_IOCTL_DEV : 0);
  struct ruleset handled = {all, 0, version >= 6 ? SCOPE_ABSTRACT_UNIX_SOCKET | SCOPE_SIGNAL : 0};
  size_t size = version >= 6 ? sizeof handled : sizeof handled.files;
  int rules = (int)syscall(LANDLOCK_CREATE_RULESET, &handled, size, 0);
  if (rules < 0) {
    fail("the access rules cannot be made");
  }
  allow_each(rules, system_directories, FS_READ_ONLY);
  allow_each(rules, readable_files, FS_READ_FILE);
  allow_each(rules, writable_files, FS_READ_FILE | FS_WRITE_FILE);
  allow(rules, library, FS_READ_ONLY, 1);
  allow(rules, build, FS_READ_ONLY, 1);
  if (python != NULL) {
    allow(rules, python, FS_READ_ONLY, 1);
  }
  allow(rules, private_directory, all, 1);
  if (syscall(LANDLOCK_RESTRICT_SELF, rules, 0) != 0) {
    fail("the access rules cannot be applied");
  }
  close(rules);
}

static void set_variable(const char *name, const char *value) {
  if (setenv(name, value, 1) != 0) {
    fail("the variable %s cannot be set", name);
  }
}

static void set_environment(const char *private_directory, const char *build, const char *library, char **first, char **end) {
  char *libraries;
  if (clearenv() != 0 || asprintf(&libraries, "%s:%s", library, build) < 0) {
    fail("the environment cannot be made");
  }
  set_variable("HOME", private_directory);
  set_variable("TMPDIR", private_directory);
  set_variable("LD_LIBRARY_PATH", libraries);
  for (; first < end; first++) {
    if (putenv(*first) != 0) {
      fail("the variable %s cannot be set", *first);
    }
  }
}

static void check_program(const char *path) {
  int file = open(path, O_RDONLY | O_CLOEXEC);
  if (file < 0) {
    fail("%s cannot be opened", path);
  }
  Elf64_Ehdr header;
  ssize_t length = read(file, &header, sizeof header);
  if (length < 0) {
    fail("%s cannot be read", path);
  }
  close(file);
  errno = 0;
  if (length != sizeof header || memcmp(header.e_ident, ELFMAG, SELFMAG) != 0 || header.e_ident[EI_CLASS] != ELFCLASS64) {
    fail("%s is not a 64-bit ELF program", path);
  }
  if (header.e_machine != OWN_MACHINE) {
    fail("%s is built for another architecture", path);
  }
}

static void lead_a_group(void) {
  if (setpgid(0, 0) != 0) {
    fail("a process group cannot be made");
  }
}

static void close_files_of_the_pool(void) {
  if (close_range(STDERR_FILENO + 1, ~0U, CLOSE_RANGE_CLOEXEC) != 0) {
    fail("the open files of the pool cannot be closed");
  }
}

int main(int count, char **values) {
  if (count == 2 && strcmp(values[1], "--landlock") == 0) {
    printf("%d\n", landlock_version());
    return 0;
  }
  if (count < 7) {
    refuse_arguments();
  }
  const char *private_directory = values[1];
  const char *build = values[2];
  const char *library = values[3];
  char **variables = values + 5;
  char **separator = variables;
  const char *python = NULL;
  while (*separator != NULL && strcmp(*separator, "--") != 0) {
    if (strchr(*separator, '=') == NULL) {
      refuse_arguments();
    }
    if (strncmp(*separator, PYTHON_HOME, strlen(PYTHON_HOME)) == 0) {
      python = *separator + strlen(PYTHON_HOME);
    }
    separator++;
  }
  if (*separator == NULL || separator[1] == NULL) {
    refuse_arguments();
  }
  char **program = separator + 1;

  lead_a_group();
  limit_memory(values[4]);
  lower_priority();
  end_before_the_pool();
  close_files_of_the_pool();
  if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0) {
    fail("new privileges cannot be refused");
  }
  keep_in_the_group();
  restrict_access(private_directory, build, library, python);
  check_program(program[0]);
  set_environment(private_directory, build, library, variables, separator);
  execv(program[0], program);
  fail("%s cannot be started", program[0]);
}
