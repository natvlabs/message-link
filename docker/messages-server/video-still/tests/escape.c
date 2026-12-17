/*
 * Tries to get out of confine(), as code that took over the decoder would: the same object file the decoder links, in a
 * process of its own for each attempt. Run as the server's own user, with no capability, in an ordinary container.
 *
 * Each attempt is first made without the isolation, where it has to succeed: one that fails for another reason (a
 * missing file, an unreachable address) would prove nothing. Then the same attempt is made confined, where the kernel has
 * to end the process before it gets an answer.
 *
 *   escape <a file only the server may read>
 */
#define _GNU_SOURCE
#include "../confine.h"

#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/seccomp.h>
#include <netinet/in.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/ptrace.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/syscall.h>
#include <sys/uio.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

static const char *secret_file;
static int leaked;                      /* A descriptor of the secret file, as one the server forgot to close. */
static struct sockaddr_in listener;     /* Something to connect to. */
static pid_t server;                    /* This process, standing in for the server. */
static char in_memory[] = "a key in the server's memory";
static char *low;                       /* A path where a 32-bit pointer reaches. */
static int failures;

/* An attempt answers 1 when it got what it was after. */
typedef int attempt(void);

static int reads(int file) { char byte; return file >= 0 && read(file, &byte, 1) == 1; }

static int open_data(void) { return reads((int)syscall(SYS_open, secret_file, O_RDONLY)); }
static int openat_data(void) { return reads((int)syscall(SYS_openat, AT_FDCWD, secret_file, O_RDONLY)); }
static int openat2_data(void)
{
    uint64_t how[3] = { O_RDONLY, 0, 0 };
    return reads((int)syscall(SYS_openat2, AT_FDCWD, secret_file, how, sizeof how));
}
static int read_leaked(void) { return reads(leaked); }
static int pread_leaked(void) { char byte; return syscall(SYS_pread64, leaked, &byte, 1, 0) == 1; }
static int map_leaked(void)
{
    void *at = mmap(NULL, 1, PROT_READ, MAP_PRIVATE, leaked, 0);
    return at != MAP_FAILED && *(volatile char *)at != 0;
}
static int duplicate_leaked(void) { return dup2(leaked, 0) == 0 && reads(0); }
static int server_environment(void)
{
    char path[64], text[4096];
    snprintf(path, sizeof path, "/proc/%d/environ", (int)server);
    int file = open(path, O_RDONLY);
    ssize_t got = file < 0 ? -1 : read(file, text, sizeof text);
    return got > 0 && memmem(text, (size_t)got, "SERVER_SECRET=", 14) != NULL;
}
static int server_memory(void)
{
    char copy[sizeof in_memory] = { 0 };
    struct iovec here = { copy, sizeof copy }, there = { in_memory, sizeof copy };
    return process_vm_readv(server, &here, 1, &there, 1, 0) == (ssize_t)sizeof copy && memcmp(copy, in_memory, sizeof copy) == 0;
}
static int signal_server(void) { return kill(server, 0) == 0; }
static int connect_network(void)
{
    int it = socket(AF_INET, SOCK_STREAM, 0);
    return it >= 0 && connect(it, (struct sockaddr *)&listener, sizeof listener) == 0;
}
static int make_unix_socket(void) { return socket(AF_UNIX, SOCK_STREAM, 0) >= 0; }
static int make_udp_socket(void) { return socket(AF_INET6, SOCK_DGRAM, 0) >= 0 || socket(AF_INET, SOCK_DGRAM, 0) >= 0; }
static int start_program(void)
{
    /* The program it became says so by its exit status (run below). */
    char *arguments[] = { "true", NULL }, *environment[] = { NULL };
    execve("/bin/true", arguments, environment);
    return 0;
}
static int make_process(void)
{
    pid_t child = (pid_t)syscall(SYS_fork);
    if (child == 0) syscall(SYS_exit_group, 0);
    return child > 0;
}
static int be_traced(void) { return ptrace(PTRACE_TRACEME, 0, 0, 0) == 0; }
static int write_elsewhere(void) { return write(STDERR_FILENO, "", 0) == 0; }
static int map_code(void) { return mmap(NULL, 4096, PROT_READ | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0) != MAP_FAILED; }
static int make_code(void)
{
    void *at = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    return at != MAP_FAILED && mprotect(at, 4096, PROT_READ | PROT_EXEC) == 0;
}
static int share_memory(void) { return mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0) != MAP_FAILED; }
static int change_limits(void) { struct rlimit now; return getrlimit(RLIMIT_AS, &now) == 0 && setrlimit(RLIMIT_AS, &now) == 0; }
static int call_off_clock(void) { alarm(0); return 1; }
static int ignore_clock(void) { return signal(SIGALRM, SIG_IGN) != SIG_ERR; }
/* chdir by its 32-bit number, 12, which is brk's 64-bit one and so is let through by number alone. (11, munmap's, is
 * execve, and 10, mprotect's, is unlink.) */
static int call_as_32_bit(void)
{
    long answer;
    __asm__ volatile("int $0x80" : "=a"(answer) : "a"(12), "b"(low) : "memory", "cc", "r8", "r9", "r10", "r11");
    return (int)answer == 0;
}

static const struct { const char *what; attempt *make; } Attempts[] = {
    { "open a file in the data folder (open)", open_data },
    { "open a file in the data folder (openat)", openat_data },
    { "open a file in the data folder (openat2)", openat2_data },
    { "read a descriptor the server left open", read_leaked },
    { "pread a descriptor the server left open", pread_leaked },
    { "map a descriptor the server left open", map_leaked },
    { "put a descriptor the server left open in place of its input", duplicate_leaked },
    { "read the server's environment", server_environment },
    { "read the server's memory", server_memory },
    { "signal the server", signal_server },
    { "connect to an address", connect_network },
    { "make a Unix socket", make_unix_socket },
    { "make a datagram socket", make_udp_socket },
    { "start a program", start_program },
    { "make a process", make_process },
    { "ask to be traced", be_traced },
    { "write to the server's log", write_elsewhere },
    { "map memory that runs", map_code },
    { "make memory run", make_code },
    { "share memory", share_memory },
    { "change its own limits", change_limits },
    { "call off its time limit", call_off_clock },
    { "ignore its time limit", ignore_clock },
    { "call the kernel as a 32-bit program", call_as_32_bit },
};

static double seconds(void) { struct timespec now; clock_gettime(CLOCK_MONOTONIC, &now); return now.tv_sec + now.tv_nsec / 1e9; }

/* How a process ended. One that outlives every limit is ended here, by a signal nothing expects. */
static int ended(pid_t child)
{
    int status = -1;
    const struct timespec moment = { 0, 100 * 1000 };
    for (double last = seconds() + CONFINE_WALL_SECONDS + 10; waitpid(child, &status, WNOHANG) == 0; nanosleep(&moment, NULL))
        if (seconds() > last) kill(child, SIGTERM);
    return status;
}

/* How a process that made the attempt ended. */
static int run(attempt *make, int confined)
{
    pid_t child = fork();
    if (child == 0) {
        if (confined && confine() != 0) _exit(99);
        _exit(make() ? 0 : 1);
    }
    return child < 0 ? -1 : ended(child);
}

static int killed_by(int status, int which) { return WIFSIGNALED(status) && WTERMSIG(status) == which; }

static void check(int holds, const char *what, int status)
{
    printf("%s %s", holds ? "ok  " : "FAIL", what);
    if (!holds) {
        printf(" (%s %d)", WIFSIGNALED(status) ? "signal" : "exit", WIFSIGNALED(status) ? WTERMSIG(status) : WEXITSTATUS(status));
        failures++;
    }
    putchar('\n');
    fflush(stdout);
}

/* The calls the filter lets through with some arguments; every other number has to be refused. */
static int allowed(long call)
{
    switch (call) {
    case SYS_read: case SYS_write: case SYS_mmap: case SYS_mprotect: case SYS_munmap: case SYS_mremap: case SYS_madvise:
    case SYS_brk: case SYS_exit_group:
        return 1;
    }
    return 0;
}

/* Whether the kernel refused a call the filter doesn't name. The filter's own answer is SIGSYS. Newer kernels let two past
 * every filter (confine.c) and refuse them themselves: the one with SIGILL, the other with an error, which was ENXIO until
 * the kernel changed it to EPROTO. Their x32 forms are other numbers, which the filter does see. */
static int refused(long number, int status)
{
    enum { Uretprobe = 335, Uprobe = 336 };
    if (killed_by(status, SIGSYS)) return 1;
    if (number == Uretprobe) return killed_by(status, SIGILL);
    return number == Uprobe && WIFEXITED(status) && (WEXITSTATUS(status) == ENXIO || WEXITSTATUS(status) == EPROTO);
}

static void every_other_call(void)
{
    enum { Newest = 1024, X32 = 0x40000000 };
    int tried = 0, survived = 0;
    for (int door = 0; door < 2; door++)
        for (long call = 0; call < Newest; call++) {
            if (!door && allowed(call)) continue;
            long number = call | (door ? X32 : 0);
            pid_t child = fork();
            if (child == 0) {
                if (confine() != 0) _exit(99);
                _exit(syscall(number, 0, 0, 0, 0, 0, 0) == -1 ? errno : 0);
            }
            int status = ended(child), held = refused(number, status);
            tried++;
            if (!held) survived++;
            if (!killed_by(status, SIGSYS))
                printf("%s call %ld%s got past the filter%s (%s %d)\n", held ? "ok  " : "FAIL", call, door ? " (x32)" : "",
                    held ? ", and the kernel refused it" : "", WIFSIGNALED(status) ? "signal" : "exit",
                    WIFSIGNALED(status) ? WTERMSIG(status) : WEXITSTATUS(status));
        }
    failures += survived;
    printf("%s every other system call is refused: %d numbers tried, %d were not\n", survived ? "FAIL" : "ok  ", tried, survived);
}

static int take_memory(void)
{
    /* In pieces, as a decoder does, until refused. Touched, so that the pages are real. */
    size_t taken = 0, piece = 16 << 20;
    for (char *at; taken < 4UL << 30 && (at = malloc(piece)) != NULL; taken += piece) memset(at, 1, piece);
    return taken <= CONFINE_MEMORY_BYTES;
}
static int spin(void) { volatile unsigned long turns = 1; while (turns) turns += 2; return 0; }
static int wait_forever(void) { char byte; return read(STDIN_FILENO, &byte, 1) == 0; }
static int crash(void) { __asm__ volatile("movl $1, 8" : : : "memory"); return 0; }

static void limits(void)
{
    int status = run(take_memory, 1);
    check(WIFEXITED(status) && WEXITSTATUS(status) == 0, "memory is refused at the limit", status);

    double began = seconds();
    status = run(spin, 1);
    double took = seconds() - began;
    /* By the processor limit, or on a busy machine by the clock, which then comes first. */
    check((killed_by(status, SIGKILL) || killed_by(status, SIGXCPU) || killed_by(status, SIGALRM)) && took <= CONFINE_WALL_SECONDS + 2, "a decoder that never finishes is ended", status);

    /* Its input stays open and silent: nothing but the clock can end this one. SIGALRM blocked and ignored first, as a
     * parent may leave it. */
    int silent[2];
    if (pipe(silent) != 0) exit(1);
    int before = dup(STDIN_FILENO);
    dup2(silent[0], STDIN_FILENO);
    sigset_t set, old;
    sigemptyset(&set);
    sigaddset(&set, SIGALRM);
    sigprocmask(SIG_BLOCK, &set, &old);
    signal(SIGALRM, SIG_IGN);
    began = seconds();
    status = run(wait_forever, 1);
    took = seconds() - began;
    signal(SIGALRM, SIG_DFL);
    sigprocmask(SIG_SETMASK, &old, NULL);
    dup2(before, STDIN_FILENO);
    check(killed_by(status, SIGALRM) && took >= CONFINE_WALL_SECONDS - 1 && took <= CONFINE_WALL_SECONDS + 2, "a decoder left waiting is ended", status);

    struct rlimit core = { RLIM_INFINITY, RLIM_INFINITY };
    setrlimit(RLIMIT_CORE, &core);
    status = run(crash, 1);
    check(killed_by(status, SIGSEGV) && !WCOREDUMP(status), "a crash leaves no core file", status);
}

int main(int count, char **arguments)
{
    if (count != 2) { fprintf(stderr, "usage: escape <file>\n"); return 64; }
    secret_file = arguments[1];
    server = getpid();
    /* Any process of one user may read another's memory, which a host may have narrowed; the server's own does not matter here. */
    prctl(PR_SET_PTRACER, PR_SET_PTRACER_ANY, 0, 0, 0);

    low = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_32BIT, -1, 0);
    if (low == MAP_FAILED) { perror("escape: setup"); return 1; }
    strcpy(low, "/");

    leaked = open(secret_file, O_RDONLY);
    int door = socket(AF_INET, SOCK_STREAM, 0);
    socklen_t size = sizeof listener;
    listener.sin_family = AF_INET;
    listener.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    if (leaked < 0 || door < 0 || bind(door, (struct sockaddr *)&listener, size) != 0 || listen(door, 64) != 0
        || getsockname(door, (struct sockaddr *)&listener, &size) != 0) { perror("escape: setup"); return 1; }

    for (size_t at = 0; at < sizeof Attempts / sizeof Attempts[0]; at++) {
        char what[160];
        lseek(leaked, 0, SEEK_SET);
        int free_status = run(Attempts[at].make, 0);
        snprintf(what, sizeof what, "unconfined, it can %s", Attempts[at].what);
        check(WIFEXITED(free_status) && WEXITSTATUS(free_status) == 0, what, free_status);
        lseek(leaked, 0, SEEK_SET);
        int status = run(Attempts[at].make, 1);
        snprintf(what, sizeof what, "confined, it can't %s", Attempts[at].what);
        check(killed_by(status, SIGSYS), what, status);
    }
    every_other_call();
    limits();
    printf(failures ? "FAILED: %d\n" : "Nothing got out.\n", failures);
    return failures ? 1 : 0;
}
