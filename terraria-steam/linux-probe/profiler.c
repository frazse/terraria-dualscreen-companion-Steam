#define _POSIX_C_SOURCE 200809L
#include <arpa/inet.h>
#include <stdint.h>
#include <sys/socket.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

/* The game exports the Mono profiler and embedding APIs from its bootstrap.
 * Resolve them there so no second copy of Mono is loaded. */
typedef struct _MonoProfiler MonoProfiler;
typedef struct _MonoProfilerDesc *MonoProfilerHandle;
typedef struct _MonoMethod MonoMethod;
typedef struct _MonoProfilerCallContext MonoProfilerCallContext;
typedef struct _MonoMethodSignature MonoMethodSignature;
typedef struct _MonoClass MonoClass;
typedef struct _MonoAssembly MonoAssembly;
typedef struct _MonoDomain MonoDomain;
typedef struct _MonoImage MonoImage;
typedef struct _MonoObject MonoObject;

extern MonoProfilerHandle mono_profiler_create(MonoProfiler *);
extern void mono_profiler_set_call_instrumentation_filter_callback(
    MonoProfilerHandle, int (*)(MonoProfiler *, MonoMethod *));
extern void mono_profiler_set_method_leave_callback(
    MonoProfilerHandle, void (*)(MonoProfiler *, MonoMethod *, MonoProfilerCallContext *));
extern const char *mono_method_get_name(MonoMethod *);
extern MonoClass *mono_method_get_class(MonoMethod *);
extern MonoMethodSignature *mono_method_signature(MonoMethod *);
extern uint32_t mono_signature_get_param_count(MonoMethodSignature *);
extern const char *mono_class_get_name(MonoClass *);
extern const char *mono_class_get_namespace(MonoClass *);
extern MonoDomain *mono_domain_get(void);
extern MonoAssembly *mono_domain_assembly_open(MonoDomain *, const char *);
extern MonoImage *mono_assembly_get_image(MonoAssembly *);
extern MonoClass *mono_class_from_name(MonoImage *, const char *, const char *);
extern MonoMethod *mono_class_get_method_from_name(MonoClass *, const char *, int);
extern MonoObject *mono_runtime_invoke(MonoMethod *, void *, void **, MonoObject **);

enum { INSTRUMENT_LEAVE = 1 << 3 };
static MonoMethod *tick;
static int attempted;
static int64_t next_tick;

int terrariads_send(const uint8_t *packet, int length, int port)
{
    static int udp = -1;
    if (udp < 0) udp = socket(AF_INET, SOCK_DGRAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
    if (udp < 0 || length <= 0 || port < 1024 || port > 65535) return -1;
    struct sockaddr_in destination = {
        .sin_family = AF_INET,
        .sin_port = htons((uint16_t)port),
        .sin_addr.s_addr = htonl(INADDR_LOOPBACK)
    };
    return (int)sendto(udp, packet, (size_t)length, 0,
        (const struct sockaddr *)&destination, sizeof(destination));
}

static void log_message(const char *message)
{
    const char *path = getenv("TERRARIADS_LINUX_LOG");
    if (!path) return;
    FILE *log = fopen(path, "a");
    if (!log) return;
    fprintf(log, "%s\n", message);
    fclose(log);
}

static int filter(MonoProfiler *profiler, MonoMethod *method)
{
    (void)profiler;
    if (strcmp(mono_method_get_name(method), "Update")) return 0;
    MonoClass *klass = mono_method_get_class(method);
    if (strcmp(mono_class_get_name(klass), "Main") ||
        strcmp(mono_class_get_namespace(klass), "Terraria")) return 0;
    MonoMethodSignature *signature = mono_method_signature(method);
    return signature && mono_signature_get_param_count(signature) == 1 ? INSTRUMENT_LEAVE : 0;
}

static void after_update(MonoProfiler *profiler, MonoMethod *method, MonoProfilerCallContext *context)
{
    (void)profiler;
    (void)method;
    (void)context;
    if (!attempted) {
        attempted = 1;
        log_message("Linux Terraria update callback reached");
        const char *path = getenv("TERRARIADS_LINUX_PROBE");
        MonoAssembly *assembly = path ? mono_domain_assembly_open(mono_domain_get(), path) : NULL;
        MonoClass *klass = assembly ? mono_class_from_name(mono_assembly_get_image(assembly), "TerrariaDSLinux", "Probe") : NULL;
        tick = klass ? mono_class_get_method_from_name(klass, "Tick", 0) : NULL;
        log_message(tick ? "Managed position probe loaded" : "Managed position probe could not be loaded");
    }
    if (!tick) return;
    struct timespec time;
    if (clock_gettime(CLOCK_MONOTONIC, &time)) return;
    int64_t now = (int64_t)time.tv_sec * 1000 + time.tv_nsec / 1000000;
    if (now < next_tick) return;
    next_tick = now + 250;
    MonoObject *exception = NULL;
    mono_runtime_invoke(tick, NULL, NULL, &exception);
    if (exception) {
        tick = NULL;
        log_message("Managed position probe threw an exception and was disabled");
    }
}

static void __attribute__((constructor)) initialize(void)
{
    if (!getenv("TERRARIADS_LINUX_PROBE")) return;
    log_message("Terraria DS Mono profiler initialized");
    MonoProfilerHandle handle = mono_profiler_create(NULL);
    mono_profiler_set_call_instrumentation_filter_callback(handle, filter);
    mono_profiler_set_method_leave_callback(handle, after_update);
}
