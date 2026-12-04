// SPDX-License-Identifier: GPL-2.0-or-later
// Fault-guarded ARM64 JIT probe adapted from Husk's pre-TXM self-granted path.

#include <setjmp.h>
#include <signal.h>
#include <stdint.h>
#include <string.h>
#include <libkern/OSCacheControl.h>

static sigjmp_buf g_probe_jump;
static volatile sig_atomic_t g_probe_running;

static void melnx_jit_probe_signal(int signal_number)
{
    if (g_probe_running) {
        siglongjmp(g_probe_jump, 1);
    }

    signal(signal_number, SIG_DFL);
    raise(signal_number);
}

/*
 * Return codes:
 *   0  executable RW/RX aliases passed the generated-code test
 *   1  the RX view did not reflect the bytes written through the RW view
 *   2  generated code returned an unexpected value
 *   3  SIGBUS, SIGSEGV or SIGILL occurred while probing
 *  -1  a signal handler could not be installed
 */
int melnx_jit_probe_execute(void *rx, void *rw)
{
    static const uint32_t code[2] = { 0x52800540u, 0xD65F03C0u }; /* mov w0, #42 ; ret */
    struct sigaction action;
    struct sigaction old_bus;
    struct sigaction old_segv;
    struct sigaction old_ill;
    int have_bus = 0;
    int have_segv = 0;
    int have_ill = 0;
    volatile int result = 3;

    if (rx == NULL || rw == NULL) {
        return -1;
    }

    memset(&action, 0, sizeof(action));
    action.sa_handler = melnx_jit_probe_signal;
    sigemptyset(&action.sa_mask);

    if (sigaction(SIGBUS, &action, &old_bus) != 0) {
        return -1;
    }
    have_bus = 1;

    if (sigaction(SIGSEGV, &action, &old_segv) != 0) {
        goto restore_handlers;
    }
    have_segv = 1;

    if (sigaction(SIGILL, &action, &old_ill) != 0) {
        goto restore_handlers;
    }
    have_ill = 1;

    g_probe_running = 1;
    if (sigsetjmp(g_probe_jump, 1) == 0) {
        uint32_t readback[2] = { 0, 0 };

        memcpy(rw, code, sizeof(code));
        sys_icache_invalidate(rx, sizeof(code));
        memcpy(readback, rx, sizeof(readback));

        if (readback[0] != code[0] || readback[1] != code[1]) {
            result = 1;
        } else {
            int (*generated_function)(void) = (int (*)(void))rx;
            result = generated_function() == 42 ? 0 : 2;
        }
    } else {
        result = 3;
    }
    g_probe_running = 0;

restore_handlers:
    g_probe_running = 0;
    if (have_ill) {
        sigaction(SIGILL, &old_ill, NULL);
    }
    if (have_segv) {
        sigaction(SIGSEGV, &old_segv, NULL);
    }
    if (have_bus) {
        sigaction(SIGBUS, &old_bus, NULL);
    }

    return (int)result;
}
