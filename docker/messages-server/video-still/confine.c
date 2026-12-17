/*
 * The decoder's isolation. It must hold in a container started with Docker's defaults, where the server has no
 * capability, no second user to switch to and often no user namespaces, so it is built only from what every process may
 * do to itself: a seccomp filter and resource limits. Neither can be undone once set.
 *
 * The filter names the few system calls decoding needs and the kernel ends the process at any other, but for two it lets
 * past every filter. There is no call left that opens a file, makes a socket, starts a program, or reaches another
 * process, so the data folder, the server's environment and the network are out of reach whatever the decoder is tricked
 * into running. Descriptors the process was started with are no way out either: it may read 0 and write 1 alone.
 *
 * The two are uretprobe (335) and uprobe (336), which newer kernels have for their own probes and don't filter
 * (seccomp_is_const_allow in kernel/seccomp.c). The kernel refuses both unless they are made from the address of a page it
 * maps for a probe, and it maps one only into a process that someone with the right to trace the host is probing or has
 * probed. Made from there, they run that person's probe and change this process's own registers and stack, nothing else.
 * tests/escape.c checks the refusal.
 */
#define _GNU_SOURCE
#include "confine.h"

#include <fcntl.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <signal.h>
#include <stddef.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/syscall.h>
#include <unistd.h>

#ifndef __x86_64__
#error "The system call numbers below are checked for x86-64 alone, the only architecture the image ships."
#endif

/* An argument is 64 bits; the low half holds every value checked here, and x86-64 keeps it first. */
#define LOW(index) ((unsigned)(offsetof(struct seccomp_data, args) + (index) * 8))
#define LOAD(offset) BPF_STMT(BPF_LD | BPF_W | BPF_ABS, (offset))
#define UNLESS_EQUAL(value, skip) BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (unsigned)(value), 0, (skip))
#define IF_ANY_BIT(bits, skip) BPF_JUMP(BPF_JMP | BPF_JSET | BPF_K, (unsigned)(bits), (skip), 0)
#define ALLOW BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW)
#define END BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS)

#define ANY(call) UNLESS_EQUAL(call, 1), ALLOW
#define ONLY_WHEN(call, index, value) UNLESS_EQUAL(call, 4), LOAD(LOW(index)), UNLESS_EQUAL(value, 1), ALLOW, END

static int limit(int resource, rlim_t most)
{
    struct rlimit now;
    if (getrlimit(resource, &now) != 0) return -1;
    /* A lower limit set from outside stays. */
    if (now.rlim_max == RLIM_INFINITY || now.rlim_max > most) now.rlim_max = most;
    now.rlim_cur = now.rlim_max;
    return setrlimit(resource, &now);
}

/* When the host runs short of memory the kernel should end the decoder, never the server. Only a preference: a system
 * that refuses it still has the limits below. */
static void end_me_first(void)
{
    int file = open("/proc/self/oom_score_adj", O_WRONLY | O_CLOEXEC);
    if (file < 0) return;
    ssize_t ignored = write(file, "1000", 4);
    (void)ignored;
    close(file);
}

int confine(void)
{
    static struct sock_filter calls[] = {
        /* Another architecture's numbers mean other calls (32-bit calls work in a 64-bit process). x32's carry a high
         * bit, so they equal none below. */
        LOAD(offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 1, 0),
        END,
        LOAD(offsetof(struct seccomp_data, nr)),
        ONLY_WHEN(SYS_read, 0, STDIN_FILENO),
        ONLY_WHEN(SYS_write, 0, STDOUT_FILENO),
        /* Fresh memory alone: never a file's, and never memory that can be run. MAP_FIXED, which the allocator uses for a
         * guard page, only says where among the process's own addresses. */
        UNLESS_EQUAL(SYS_mmap, 7), LOAD(LOW(3)), BPF_STMT(BPF_ALU | BPF_AND | BPF_K, ~(unsigned)MAP_FIXED),
            UNLESS_EQUAL(MAP_PRIVATE | MAP_ANONYMOUS, 3),
            LOAD(LOW(2)), IF_ANY_BIT(~(PROT_READ | PROT_WRITE), 1), ALLOW, END,
        UNLESS_EQUAL(SYS_mprotect, 4), LOAD(LOW(2)), IF_ANY_BIT(~(PROT_READ | PROT_WRITE), 1), ALLOW, END,
        ANY(SYS_munmap),
        ANY(SYS_mremap),
        ANY(SYS_madvise),
        ANY(SYS_brk),
        ANY(SYS_exit_group),
        END,
    };
    struct sock_fprog filter = { sizeof calls / sizeof calls[0], calls };

    end_me_first();
    /* Not dumpable: a crash writes the video to no core file and hands it to no crash reporter on the host, which a core
     * limit of 0 alone does not stop. */
    if (prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) != 0) return -1;
    if (limit(RLIMIT_CORE, 0) != 0 || limit(RLIMIT_AS, CONFINE_MEMORY_BYTES) != 0 || limit(RLIMIT_CPU, CONFINE_CPU_SECONDS) != 0) return -1;
    /* The server ends a decoder that takes too long; this ends one whose server is gone. An ignored or blocked signal is
     * inherited, so neither is taken for granted. */
    sigset_t wall;
    sigemptyset(&wall);
    sigaddset(&wall, SIGALRM);
    if (signal(SIGALRM, SIG_DFL) == SIG_ERR || sigprocmask(SIG_UNBLOCK, &wall, NULL) != 0) return -1;
    alarm(CONFINE_WALL_SECONDS);
    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0) return -1;
    return prctl(PR_SET_SECCOMP, SECCOMP_MODE_FILTER, &filter, 0, 0) == 0 ? 0 : -1;
}
