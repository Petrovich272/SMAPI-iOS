// ============================================================================
// StardewMobileHost.iOS — 0% JIT Mono 10.0.0 Interpreter Harmony Detour Engine
//
// Redirects managed MonoMethods purely in RW heap memory (0% RX writes, 0% JIT)
// using Mono 10's built-in MINT_TIER_ENTER_METHOD (0x027e) -> optimized_imethod
// dispatch path. Links directly against libmonosgen-2.0.a symbols at build time
// (zero hardcoded Mach-O virtual addresses).
// ============================================================================
#import <Foundation/Foundation.h>
#import <dlfcn.h>
#import <execinfo.h>
#import <fcntl.h>
#import <os/lock.h>
#import <signal.h>
#import <stdint.h>
#import <string.h>
#import <stdio.h>
#import <unistd.h>

// ---- Direct libmonosgen-2.0.a (.NET 10.0.0 ios-arm64) runtime symbols ----
typedef void (*SmapiMonoLogCallback)(const char *log_domain, const char *log_level, const char *message, int32_t fatal, void *user_data);
extern void mono_trace_set_log_handler(SmapiMonoLogCallback callback, void *user_data);
extern int mono_interp_opt;
extern void *mono_interp_get_imethod(void *mono_method);
extern void mono_interp_transform_method(void *imethod, void *context, void *mono_error);
extern void *mono_threads_enter_gc_unsafe_region_unbalanced(void **stackdata);
extern void mono_threads_exit_gc_unsafe_region_unbalanced(void *cookie, void **stackdata);
extern void mono_error_cleanup(void *mono_error);
extern const char *mono_error_get_message(void *mono_error);

// ---- .NET 10.0.0 (v10.0.0) interp.h / interp-internals.h / mintops.def ABI ----
#define SMAPI_INTERP_OPT_INLINE   0x01
#define SMAPI_INTERP_OPT_TIERING  0x10

// Exact InterpMethod arm64 offsets from dotnet/runtime v10.0.0 interp-internals.h
#define SMAPI_IM_OFF_METHOD       0x00u
#define SMAPI_IM_OFF_CODE         0x10u
#define SMAPI_IM_OFF_LOCALS_SIZE  0x90u
#define SMAPI_IM_OFF_ALLOCA_SIZE  0x94u
#define SMAPI_IM_OFF_TRANSFORMED  0x9cu
#define SMAPI_IM_OFF_PARAM_COUNT  0xa0u
#define SMAPI_IM_OFF_HASTHIS      0xa4u
#define SMAPI_IM_OFF_CODE_TYPE    0xacu
#define SMAPI_IM_OFF_ENTRY_COUNT  0xc0u
#define SMAPI_IM_OFF_OPTIMIZED    0xc8u
#define SMAPI_IM_OFF_FLAGS        0xd8u // bit 2 (0x04) = optimized : 1
#define SMAPI_IM_FLAG_OPTIMIZED   0x04u

#define SMAPI_IM_CODE_INTERP      0
#define SMAPI_IM_CODE_COMPILED    1

// Exact MonoMethod / MonoClassField / MonoType offsets from v10.0.0 class-internals.h
#define SMAPI_MONO_METHOD_FLAGS_OFF   0x00u
#define SMAPI_MONO_METHOD_BITFLD_OFF  0x21u // bit 4 = is_inflated, bit 5 = skip_visibility
#define SMAPI_MONO_INFLATED_DECL_OFF  0x40u
#define SMAPI_MONO_FIELD_TYPE_OFF     0x00u
#define SMAPI_MONO_TYPE_ATTRS_OFF     0x08u

// Exact .NET 10.0.0 MINT opcodes from mintops.def:
//   0x027e (638) = MINT_TIER_ENTER_METHOD (oplen = 1)
//   0x0004 (  4) = MINT_RET_VOID          (oplen = 1)
static const uint16_t kSmapiTierRedirectCode[4] = {
    0x027eu, 0x0004u, 0x0004u, 0x0004u
};

#define SMAPI_MAX_DETOURS           4096
#define SMAPI_MAX_SUPERSEDED_REPLS  32

typedef struct {
    void *orig_method;
    void *orig_im;
    void *cur_repl_im;
    void *superseded_repls[SMAPI_MAX_SUPERSEDED_REPLS];
    const uint16_t *superseded_codes[SMAPI_MAX_SUPERSEDED_REPLS];
    int superseded_count;
    const uint16_t *saved_code;
    uint32_t saved_locals_size;
    uint32_t saved_alloca_size;
    int32_t saved_transformed;
    int32_t saved_code_type;
    uint8_t saved_optimized_flag;
    int active;
} SmapiDetourSlot;

static os_unfair_lock gLock = OS_UNFAIR_LOCK_INIT;
static SmapiDetourSlot gSlots[SMAPI_MAX_DETOURS];
static int gSlotUsed = 0;
static volatile int32_t gActiveCount = 0;
static volatile int32_t gEarlyOptBefore = 0;
static volatile int32_t gEarlyOptAfter = 0;
static char gLastError[512] = {0};
static char gLogPath[1024] = {0};

static void appendNativeLog(const char *line) {
    if (!gLogPath[0] || !line) return;
    int fd = open(gLogPath, O_WRONLY | O_APPEND | O_CREAT, 0644);
    if (fd >= 0) {
        (void)write(fd, line, strlen(line));
        (void)write(fd, "\n", 1);
        close(fd);
    }
}

static void smapiMonoLogCallback(const char *log_domain, const char *log_level, const char *message, int32_t fatal, void *user_data) {
    (void)user_data;
    if (!fatal && log_level && strcmp(log_level, "error") != 0 && strcmp(log_level, "critical") != 0)
        return;
    char buf[1024];
    snprintf(buf, sizeof(buf), "[MONO-%s%s] (%s) %s",
             log_level ? log_level : "log",
             fatal ? "/FATAL" : "",
             log_domain ? log_domain : "mono",
             message ? message : "(null)");
    appendNativeLog(buf);
}

static void smapiCrashSignalHandler(int sig, siginfo_t *info, void *ucontext) {
    (void)ucontext;
    char buf[256];
    snprintf(buf, sizeof(buf), "[NATIVE-CRASH] signal=%d code=%d addr=%p",
             sig, info ? info->si_code : 0, info ? info->si_addr : NULL);
    appendNativeLog(buf);

    void *frames[24];
    int n = backtrace(frames, 24);
    for (int i = 0; i < n; i++) {
        Dl_info dli;
        if (dladdr(frames[i], &dli) && dli.dli_sname) {
            ptrdiff_t off = (uint8_t *)frames[i] - (uint8_t *)dli.dli_saddr;
            snprintf(buf, sizeof(buf), "  #%d %p %s + 0x%tx", i, frames[i], dli.dli_sname, off);
        } else {
            snprintf(buf, sizeof(buf), "  #%d %p", i, frames[i]);
        }
        appendNativeLog(buf);
    }

    // Re-raise with default action so OS/LiveContainer handles termination normally
    signal(sig, SIG_DFL);
    raise(sig);
}

__attribute__((used, visibility("default")))
void smapi_ios_harmony_set_log_path(const char *path) {
    if (path && path[0]) {
        strncpy(gLogPath, path, sizeof(gLogPath) - 1);
        gLogPath[sizeof(gLogPath) - 1] = '\0';
        mono_trace_set_log_handler(smapiMonoLogCallback, NULL);

        // Redirect native C stderr (Mono g_assert / g_printerr) into sibling native-stderr.txt
        char stderrPath[1088];
        snprintf(stderrPath, sizeof(stderrPath), "%s.stderr.txt", gLogPath);
        int efd = open(stderrPath, O_WRONLY | O_CREAT | O_TRUNC, 0644);
        if (efd >= 0) {
            dup2(efd, STDERR_FILENO);
            close(efd);
        }

        struct sigaction sa;
        memset(&sa, 0, sizeof(sa));
        sa.sa_sigaction = smapiCrashSignalHandler;
        sa.sa_flags = SA_SIGINFO | SA_RESETHAND;
        sigaction(SIGABRT, &sa, NULL);
        sigaction(SIGSEGV, &sa, NULL);
        sigaction(SIGBUS, &sa, NULL);
        sigaction(SIGILL, &sa, NULL);
    }
}

static dispatch_semaphore_t smapiDetourSem(void) {
    static dispatch_once_t onceToken;
    static dispatch_semaphore_t sem = nil;
    dispatch_once(&onceToken, ^{
        sem = dispatch_semaphore_create(1);
    });
    return sem;
}

static inline void *rdPtr(void *base, uint32_t off) {
    void *v = NULL;
    memcpy(&v, (const uint8_t *)base + off, sizeof(v));
    return v;
}
static inline void wrPtr(void *base, uint32_t off, const void *v) {
    memcpy((uint8_t *)base + off, &v, sizeof(v));
}
static inline uint32_t rdU32(void *base, uint32_t off) {
    uint32_t v = 0;
    memcpy(&v, (const uint8_t *)base + off, sizeof(v));
    return v;
}
static inline void wrU32(void *base, uint32_t off, uint32_t v) {
    memcpy((uint8_t *)base + off, &v, sizeof(v));
}
static inline int32_t rdI32(void *base, uint32_t off) {
    int32_t v = 0;
    memcpy(&v, (const uint8_t *)base + off, sizeof(v));
    return v;
}
static inline void wrI32(void *base, uint32_t off, int32_t v) {
    memcpy((uint8_t *)base + off, &v, sizeof(v));
}

// Runs BEFORE main() / mono_jit_init() / mono_interp_init()!
// Disables INTERP_OPT_TIERING (eliminates patchpoint crashes) and INTERP_OPT_INLINE
// (prevents Mono Interpreter from inlining Harmony target methods before patching).
__attribute__((constructor))
static void smapi_ios_harmony_early_ctor(void) {
    int before = mono_interp_opt;
    int after = before & ~(SMAPI_INTERP_OPT_TIERING | SMAPI_INTERP_OPT_INLINE);
    mono_interp_opt = after;
    gEarlyOptBefore = before;
    gEarlyOptAfter = after;
}

static int ensureTransformedGcUnsafe(void *im, const char *role) {
    if (!im) return -4;
    if (rdI32(im, SMAPI_IM_OFF_TRANSFORMED) != 0 && rdPtr(im, SMAPI_IM_OFF_CODE) != NULL) {
        return 0;
    }
    uint8_t errBuf[256];
    memset(errBuf, 0, sizeof(errBuf));
    mono_interp_transform_method(im, NULL, errBuf);
    uint16_t errCode = 0;
    memcpy(&errCode, errBuf, sizeof(errCode));
    if (errCode != 0) {
        const char *msg = mono_error_get_message(errBuf);
        snprintf(gLastError, sizeof(gLastError), "%s transform MonoError(%u): %s",
                 role ? role : "imethod", (unsigned)errCode, (msg && msg[0]) ? msg : "unknown");
        mono_error_cleanup(errBuf);
        return -4;
    }
    if (rdI32(im, SMAPI_IM_OFF_TRANSFORMED) == 0 || rdPtr(im, SMAPI_IM_OFF_CODE) == NULL) {
        snprintf(gLastError, sizeof(gLastError), "%s transform produced NULL code", role ? role : "imethod");
        return -4;
    }
    return 0;
}

static inline void redirectImethod(void *im, void *repl_im, uint32_t replLocals, uint32_t replAlloca) {
    if (!im || !repl_im || im == repl_im) return;
    __atomic_fetch_or((uint8_t *)im + SMAPI_IM_OFF_FLAGS, SMAPI_IM_FLAG_OPTIMIZED, __ATOMIC_RELEASE);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    if (replLocals > rdU32(im, SMAPI_IM_OFF_LOCALS_SIZE))
        wrU32(im, SMAPI_IM_OFF_LOCALS_SIZE, replLocals);
    if (replAlloca > rdU32(im, SMAPI_IM_OFF_ALLOCA_SIZE))
        wrU32(im, SMAPI_IM_OFF_ALLOCA_SIZE, replAlloca);
    wrPtr(im, SMAPI_IM_OFF_OPTIMIZED, repl_im);
    wrI32(im, SMAPI_IM_OFF_ENTRY_COUNT, 100000);
    __atomic_thread_fence(__ATOMIC_RELEASE);
    wrPtr(im, SMAPI_IM_OFF_CODE, kSmapiTierRedirectCode);
    __atomic_thread_fence(__ATOMIC_RELEASE);
    wrI32(im, SMAPI_IM_OFF_TRANSFORMED, 1);
}

static void widenSingleMethodFlags(void *m) {
    if (!m) return;
    uint16_t *flagsPtr = (uint16_t *)((uint8_t *)m + SMAPI_MONO_METHOD_FLAGS_OFF);
    uint16_t cur = __atomic_load_n(flagsPtr, __ATOMIC_RELAXED);
    for (;;) {
        uint16_t acc = cur & 0x7u;
        if (acc != 2u && acc != 4u) return; // FamANDAssem(2) or Family(4) only (never Public=6!)
        uint16_t targetAcc = (acc == 4u) ? 5u : 3u;
        uint16_t next = (uint16_t)((cur & ~0x7u) | targetAcc);
        if (__atomic_compare_exchange_n(flagsPtr, &cur, next, 1, __ATOMIC_RELEASE, __ATOMIC_RELAXED))
            return;
    }
}

__attribute__((used, visibility("default")))
int smapi_ios_harmony_is_enabled(void) {
    return 1;
}

__attribute__((used, visibility("default")))
int smapi_ios_harmony_get_detour_count(void) {
    return __atomic_load_n(&gActiveCount, __ATOMIC_ACQUIRE);
}

__attribute__((used, visibility("default")))
int smapi_ios_harmony_get_interp_opt(int *outBefore, int *outAfter) {
    if (outBefore) *outBefore = gEarlyOptBefore;
    if (outAfter) *outAfter = gEarlyOptAfter;
    return mono_interp_opt;
}

__attribute__((used, visibility("default")))
const char *smapi_ios_harmony_last_error(void) {
    return gLastError[0] ? gLastError : NULL;
}

__attribute__((used, visibility("default")))
void smapi_ios_harmony_allow_method(void *mono_method) {
    void *cur = mono_method;
    for (int depth = 0; cur && depth < 8; depth++) {
        widenSingleMethodFlags(cur);
        uint8_t bitfld = *((const uint8_t *)cur + SMAPI_MONO_METHOD_BITFLD_OFF);
        if ((bitfld & 0x10u) == 0u) break;
        void *decl = rdPtr(cur, SMAPI_MONO_INFLATED_DECL_OFF);
        if (!decl || decl == cur) break;
        cur = decl;
    }
}

__attribute__((used, visibility("default")))
void smapi_ios_harmony_allow_field(void *mono_field) {
    if (!mono_field) return;
    void *ftype = rdPtr(mono_field, SMAPI_MONO_FIELD_TYPE_OFF);
    if (!ftype) return;
    uint16_t *attrsPtr = (uint16_t *)((uint8_t *)ftype + SMAPI_MONO_TYPE_ATTRS_OFF);
    uint16_t cur = __atomic_load_n(attrsPtr, __ATOMIC_RELAXED);
    for (;;) {
        uint16_t acc = cur & 0x7u;
        if (acc != 2u && acc != 4u) return;
        uint16_t targetAcc = (acc == 4u) ? 5u : 3u;
        uint16_t next = (uint16_t)((cur & ~0x7u) | targetAcc);
        if (__atomic_compare_exchange_n(attrsPtr, &cur, next, 1, __ATOMIC_RELEASE, __ATOMIC_RELAXED))
            return;
    }
}

__attribute__((used, visibility("default")))
int smapi_ios_harmony_detour(void *orig_method, void *repl_method) {
    if (!orig_method || !repl_method || orig_method == repl_method) {
        snprintf(gLastError, sizeof(gLastError), "Invalid orig/repl method pointers");
        return -1;
    }

    // Allow replacement DMD wrapper to access private/internal game members
    __atomic_fetch_or((uint8_t *)repl_method + SMAPI_MONO_METHOD_BITFLD_OFF, 0x20u, __ATOMIC_RELEASE);

    dispatch_semaphore_wait(smapiDetourSem(), DISPATCH_TIME_FOREVER);
    gLastError[0] = '\0';

    int alreadyActive = 0;
    os_unfair_lock_lock(&gLock);
    for (int i = 0; i < gSlotUsed; i++) {
        if (gSlots[i].orig_method == orig_method && gSlots[i].active) {
            alreadyActive = 1;
            break;
        }
    }
    os_unfair_lock_unlock(&gLock);

    // Transition P/Invoke thread from STATE_BLOCKING (GC Safe) -> STATE_RUNNING (GC Unsafe)
    // before calling Mono interpreter internal APIs.
    void *stackdata[2];
    stackdata[0] = (void *)stackdata;
    stackdata[1] = (void *)"smapi_ios_harmony_detour";
    void *gcCookie = mono_threads_enter_gc_unsafe_region_unbalanced(stackdata);

    void *orig_im = mono_interp_get_imethod(orig_method);
    void *repl_im = mono_interp_get_imethod(repl_method);
    int preErr = 0;

    if (gActiveCount >= 36) {
        char tb[256];
        snprintf(tb, sizeof(tb), "[H-TRACE] get_imethod orig=%p repl=%p origT=%d replT=%d codeType=%d",
                 orig_im, repl_im,
                 orig_im ? rdI32(orig_im, SMAPI_IM_OFF_TRANSFORMED) : -1,
                 repl_im ? rdI32(repl_im, SMAPI_IM_OFF_TRANSFORMED) : -1,
                 orig_im ? rdI32(orig_im, SMAPI_IM_OFF_CODE_TYPE) : -1);
        appendNativeLog(tb);
    }

    if (!orig_im || !repl_im || orig_im == repl_im) {
        snprintf(gLastError, sizeof(gLastError), "mono_interp_get_imethod returned NULL or identical imethod");
        preErr = -1;
    } else if (rdPtr(orig_im, SMAPI_IM_OFF_METHOD) != orig_method ||
               rdPtr(repl_im, SMAPI_IM_OFF_METHOD) != repl_method) {
        snprintf(gLastError, sizeof(gLastError), "InterpMethod ABI mismatch at +0x00");
        preErr = -5;
    } else if (rdI32(orig_im, SMAPI_IM_OFF_CODE_TYPE) == SMAPI_IM_CODE_COMPILED) {
        snprintf(gLastError, sizeof(gLastError), "Target method is AOT-compiled (IMETHOD_CODE_COMPILED)");
        preErr = -3;
    } else {
        uint32_t origParams = rdU32(orig_im, SMAPI_IM_OFF_PARAM_COUNT);
        uint32_t origThis   = rdU32(orig_im, SMAPI_IM_OFF_HASTHIS);
        uint32_t replParams = rdU32(repl_im, SMAPI_IM_OFF_PARAM_COUNT);
        uint32_t replThis   = rdU32(repl_im, SMAPI_IM_OFF_HASTHIS);
        int sigOk = (origThis && !replThis)
            ? (replParams == origParams + 1u)
            : (origThis == replThis && replParams == origParams);
        if (!sigOk) {
            snprintf(gLastError, sizeof(gLastError),
                     "Signature mismatch: orig(params=%u,this=%u) vs repl(params=%u,this=%u)",
                     origParams, origThis, replParams, replThis);
            preErr = -5;
        } else {
            if (gActiveCount >= 36) appendNativeLog("[H-TRACE] transform repl...");
            if (ensureTransformedGcUnsafe(repl_im, "repl") != 0) {
                preErr = -4;
            } else {
                if (gActiveCount >= 36) appendNativeLog("[H-TRACE] transform orig...");
                if (!alreadyActive && ensureTransformedGcUnsafe(orig_im, "orig") != 0) {
                    preErr = -4;
                }
            }
            if (gActiveCount >= 36) appendNativeLog("[H-TRACE] transforms done.");
        }
    }

    mono_threads_exit_gc_unsafe_region_unbalanced(gcCookie, stackdata);

    if (preErr != 0) {
        dispatch_semaphore_signal(smapiDetourSem());
        return preErr;
    }

    os_unfair_lock_lock(&gLock);

    SmapiDetourSlot *slot = NULL;
    for (int i = 0; i < gSlotUsed; i++) {
        if (gSlots[i].orig_im == orig_im) {
            slot = &gSlots[i];
            break;
        }
    }
    if (!slot) {
        if (gSlotUsed >= SMAPI_MAX_DETOURS) {
            os_unfair_lock_unlock(&gLock);
            dispatch_semaphore_signal(smapiDetourSem());
            snprintf(gLastError, sizeof(gLastError), "Detour table full (%d)", SMAPI_MAX_DETOURS);
            return -6;
        }
        slot = &gSlots[gSlotUsed++];
        memset(slot, 0, sizeof(*slot));
        slot->orig_method = orig_method;
        slot->orig_im = orig_im;
    }

    // Mark repl_im optimized so it never tries to tier-up recursively
    __atomic_fetch_or((uint8_t *)repl_im + SMAPI_IM_OFF_FLAGS, SMAPI_IM_FLAG_OPTIMIZED, __ATOMIC_RELEASE);
    wrPtr(repl_im, SMAPI_IM_OFF_OPTIMIZED, NULL);
    wrI32(repl_im, SMAPI_IM_OFF_ENTRY_COUNT, 0);

    uint32_t replLocals = rdU32(repl_im, SMAPI_IM_OFF_LOCALS_SIZE);
    uint32_t replAlloca = rdU32(repl_im, SMAPI_IM_OFF_ALLOCA_SIZE);

    if (!slot->active) {
        slot->saved_code           = (const uint16_t *)rdPtr(orig_im, SMAPI_IM_OFF_CODE);
        slot->saved_locals_size    = rdU32(orig_im, SMAPI_IM_OFF_LOCALS_SIZE);
        slot->saved_alloca_size    = rdU32(orig_im, SMAPI_IM_OFF_ALLOCA_SIZE);
        slot->saved_transformed    = rdI32(orig_im, SMAPI_IM_OFF_TRANSFORMED);
        slot->saved_code_type      = rdI32(orig_im, SMAPI_IM_OFF_CODE_TYPE);
        slot->saved_optimized_flag = (uint8_t)(__atomic_load_n((const uint8_t *)orig_im + SMAPI_IM_OFF_FLAGS, __ATOMIC_ACQUIRE) & SMAPI_IM_FLAG_OPTIMIZED);
        slot->superseded_count     = 0;
    } else if (slot->cur_repl_im && slot->cur_repl_im != repl_im) {
        const uint16_t *prevCode = (const uint16_t *)rdPtr(slot->cur_repl_im, SMAPI_IM_OFF_CODE);
        int tracked = 0;
        for (int k = 0; k < slot->superseded_count; k++) {
            if (slot->superseded_repls[k] == slot->cur_repl_im) { tracked = 1; break; }
        }
        if (!tracked && slot->superseded_count < SMAPI_MAX_SUPERSEDED_REPLS && prevCode && prevCode != kSmapiTierRedirectCode) {
            slot->superseded_repls[slot->superseded_count] = slot->cur_repl_im;
            slot->superseded_codes[slot->superseded_count] = prevCode;
            slot->superseded_count++;
        }
        for (int k = 0; k < slot->superseded_count; k++) {
            if (slot->superseded_repls[k] && slot->superseded_repls[k] != repl_im)
                redirectImethod(slot->superseded_repls[k], repl_im, replLocals, replAlloca);
        }
        redirectImethod(slot->cur_repl_im, repl_im, replLocals, replAlloca);
    }

    wrI32(orig_im, SMAPI_IM_OFF_CODE_TYPE, SMAPI_IM_CODE_INTERP);
    redirectImethod(orig_im, repl_im, replLocals, replAlloca);

    int wasActive = slot->active;
    slot->cur_repl_im = repl_im;
    slot->active = 1;
    if (!wasActive) {
        __atomic_fetch_add(&gActiveCount, 1, __ATOMIC_RELEASE);
    }

    os_unfair_lock_unlock(&gLock);
    dispatch_semaphore_signal(smapiDetourSem());
    return 0;
}

__attribute__((used, visibility("default")))
int smapi_ios_harmony_undetour(void *orig_method) {
    if (!orig_method) return -1;
    dispatch_semaphore_wait(smapiDetourSem(), DISPATCH_TIME_FOREVER);
    os_unfair_lock_lock(&gLock);
    int restored = 0;
    for (int i = 0; i < gSlotUsed; i++) {
        SmapiDetourSlot *slot = &gSlots[i];
        if (slot->active && slot->orig_method == orig_method && slot->orig_im && slot->saved_code) {
            for (int k = 0; k < slot->superseded_count; k++) {
                if (slot->superseded_repls[k] && slot->superseded_codes[k]) {
                    wrPtr(slot->superseded_repls[k], SMAPI_IM_OFF_CODE, slot->superseded_codes[k]);
                    wrPtr(slot->superseded_repls[k], SMAPI_IM_OFF_OPTIMIZED, NULL);
                    wrI32(slot->superseded_repls[k], SMAPI_IM_OFF_ENTRY_COUNT, 0);
                }
            }
            slot->superseded_count = 0;
            wrPtr(slot->orig_im, SMAPI_IM_OFF_CODE, slot->saved_code);
            __atomic_thread_fence(__ATOMIC_SEQ_CST);
            wrPtr(slot->orig_im, SMAPI_IM_OFF_OPTIMIZED, NULL);
            wrI32(slot->orig_im, SMAPI_IM_OFF_ENTRY_COUNT, 0);
            if ((slot->saved_optimized_flag & SMAPI_IM_FLAG_OPTIMIZED) == 0u) {
                __atomic_fetch_and((uint8_t *)slot->orig_im + SMAPI_IM_OFF_FLAGS, (uint8_t)(~SMAPI_IM_FLAG_OPTIMIZED), __ATOMIC_RELEASE);
            }
            slot->cur_repl_im = NULL;
            slot->active = 0;
            __atomic_fetch_sub(&gActiveCount, 1, __ATOMIC_RELEASE);
            restored = 1;
            break;
        }
    }
    os_unfair_lock_unlock(&gLock);
    dispatch_semaphore_signal(smapiDetourSem());
    return restored ? 0 : -1;
}
