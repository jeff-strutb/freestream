// Sits between Microsoft's libd3d12core.so and AMD's amdxc64.so in a Linux guest.
//
// AMD's Linux driver builds GUID with an 8-byte first field, so on its side a GUID takes 24 bytes and aligns to 8.
// Microsoft's runtime uses the standard 16 bytes. Every video capability request that carries a GUID then disagrees
// about the layout, the runtime reports a driver error and discards all video, including encode.
//
// AMD's libamdenc64.so also uses the C++ runtime without listing it as a dependency, so it loads only in a program that
// already has libstdc++ in its global scope. Without it the driver has no encoder and reports no encode, so this makes
// libstdc++ global before the driver starts.
//
// This wraps the driver's video GetCaps and converts those requests in both directions, and rewrites the decode profile
// GUID in the arguments of the decoder and decoder heap entries. The layouts come from the structures in d3d12video.h. It reads the first decode profile the driver reports and stops converting if the driver already uses
// the standard layout.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef int32_t HRESULT;
typedef HRESULT (*open_adapter_fn)(void *, void *, void *, void *, void *, void *);
typedef HRESULT (*fill_table_fn)(void *, long, void **, long, long, long);
typedef struct {
    uint32_t type;
    uint32_t reserved0;
    uint64_t reserved1;
    void *data;
    uint32_t size;
} caps_args;
typedef HRESULT (*get_caps_fn)(void *, caps_args *);

// Setup reads this to tell the shim from AMD's driver, which it replaces under the same name.
__attribute__((used)) static const char marker[] = "gpupvm-guid-shim";

enum { ADAPTER_GET_CAPS = 0x90, ADAPTER_FILL_TABLE = 0xa0, TABLE_VIDEO = 4, MAX_STRUCT = 512 };

static open_adapter_fn real_open;
static fill_table_fn real_fill;
static get_caps_fn real_get_caps;
static int log_on;
static int wide_guids = -1;  // unknown until the first profile list

// 'u' 32 bits, 'q' 64 bits, 'p' pointer, 'G' a GUID, 'L' a pointer to GUIDs counted by the 'u' before it, () a nested structure.
typedef struct {
    uint32_t type;
    const char *fields;
} layout;

static const layout layouts[] = {
    {0x00, "u(GGu)uuuuuuuuu"},  // DECODE_SUPPORT
    {0x03, "u(GGu)uuuuuuuuuuuuuuu"},  // DECODE_CONVERSION_SUPPORT
    {0x12, "uGuuuuuu"},  // DECODE_HISTOGRAM
    {0x08, "u(GGu)uuuuuuuqq"},  // DECODER_HEAP_SIZE
    {0x01, "uuL"},    // DECODE_PROFILES
    {0x0b, "u(GGu)u"},  // DECODE_PROFILE_FORMAT_COUNT
    {0x02, "u(GGu)up"},  // DECODE_FORMATS
    {0x1c, "u(GGu)u"},  // DECODE_PROTECTED_RESOURCES
};

static const char *find_layout(uint32_t type) {
    for (size_t i = 0; i < sizeof layouts / sizeof *layouts; i++)
        if (layouts[i].type == type) return layouts[i].fields;
    return NULL;
}

static size_t align_up(size_t v, size_t a) { return (v + a - 1) & ~(a - 1); }

// The size of a structure on one side, with each field's offset when asked for. A group in brackets is a nested
// structure: it aligns to its strictest member and its size rounds up to that, which on the driver's side moves whatever
// follows it.
static size_t group_align(const char *f, int wide) {
    size_t a = 4;
    for (; *f && *f != ')'; f++)
        if (*f == 'q' || *f == 'p' || *f == 'L' || (*f == 'G' && wide)) a = 8;
    return a;
}

static size_t measure(const char *f, int wide, size_t *offsets) {
    size_t at = 0, biggest = 4, inner = 4;
    for (size_t i = 0; f[i]; i++) {
        if (offsets) offsets[i] = 0;
        if (f[i] == '(') {
            inner = group_align(f + i + 1, wide);
            at = align_up(at, inner);
            if (inner > biggest) biggest = inner;
            continue;
        }
        if (f[i] == ')') {
            at = align_up(at, inner);
            continue;
        }
        size_t size = 4, align = 4;
        if (f[i] == 'q' || f[i] == 'p' || f[i] == 'L') size = align = 8;
        if (f[i] == 'G') {
            size = wide ? 24 : 16;
            align = wide ? 8 : 4;
        }
        at = align_up(at, align);
        if (offsets) offsets[i] = at;
        at += size;
        if (align > biggest) biggest = align;
    }
    return align_up(at, biggest);
}

static void guid_to_wide(const uint8_t *n, uint8_t *w) {
    memset(w, 0, 24);
    memcpy(w, n, 4);
    memcpy(w + 8, n + 4, 12);
}

static void guid_to_narrow(const uint8_t *w, uint8_t *n) {
    memcpy(n, w, 4);
    memcpy(n + 4, w + 8, 12);
}

static HRESULT convert_and_call(void *device, caps_args *a, const char *f) {
    size_t no[64], wo[64];
    const size_t nsize = measure(f, 0, no), wsize = measure(f, 1, wo), count = strlen(f);
    uint8_t wide[MAX_STRUCT];
    uint8_t *narrow = a->data;
    uint8_t *lists[64] = {0};
    if (a->size != nsize || wsize > sizeof wide) return real_get_caps(device, a);

    memset(wide, 0, wsize);
    uint32_t last_u = 0;
    for (size_t i = 0; i < count; i++) {
        switch (f[i]) {
            case '(':
            case ')': break;
            case 'G': guid_to_wide(narrow + no[i], wide + wo[i]); break;
            case 'L': {
                uint8_t *list = NULL;
                memcpy(&list, narrow + no[i], 8);
                uint8_t *copy = list ? calloc(last_u ? last_u : 1, 24) : NULL;
                lists[i] = copy;
                memcpy(wide + wo[i], &copy, 8);
                break;
            }
            case 'u':
                memcpy(&last_u, narrow + no[i], 4);
                memcpy(wide + wo[i], &last_u, 4);
                break;
            default: memcpy(wide + wo[i], narrow + no[i], 8); break;
        }
    }

    caps_args call = *a;
    call.data = wide;
    call.size = (uint32_t)wsize;
    const HRESULT hr = real_get_caps(device, &call);

    last_u = 0;
    for (size_t i = 0; i < count; i++) {
        switch (f[i]) {
            case '(':
            case ')': break;
            case 'G': guid_to_narrow(wide + wo[i], narrow + no[i]); break;
            case 'L': {
                uint8_t *list = NULL;
                memcpy(&list, narrow + no[i], 8);
                if (lists[i] && hr >= 0)
                    for (uint32_t n = 0; n < last_u; n++) guid_to_narrow(lists[i] + 24 * n, list + 16 * n);
                free(lists[i]);
                break;
            }
            case 'u':
                memcpy(narrow + no[i], wide + wo[i], 4);
                memcpy(&last_u, wide + wo[i], 4);
                break;
            default: memcpy(narrow + no[i], wide + wo[i], 8); break;
        }
    }
    return hr;
}

// A standard GUID has its second and third fields right after the first. A wide one has four bytes of padding there.
static void detect_layout(void *device, caps_args *a) {
    if (wide_guids >= 0 || a->type != 0x01 || a->size != 16) return;
    const uint32_t count = ((uint32_t *)a->data)[1];
    if (!count) return;
    uint8_t *scratch = calloc(count, 24);
    uint8_t request[16];
    memcpy(request, a->data, 8);
    memcpy(request + 8, &scratch, 8);
    caps_args call = *a;
    call.data = request;
    if (scratch && real_get_caps(device, &call) >= 0) wide_guids = memcmp(scratch + 4, "\0\0\0\0", 4) == 0;
    free(scratch);
    if (log_on) fprintf(stderr, "gpupvm-shim: driver GUID layout is %s\n", wide_guids == 1 ? "wide" : "standard");
}

static HRESULT wrapped_get_caps(void *device, caps_args *a) {
    detect_layout(device, a);
    const char *f = wide_guids == 1 ? find_layout(a->type) : NULL;
    const HRESULT hr = f ? convert_and_call(device, a, f) : real_get_caps(device, a);
    if (log_on) {
        fprintf(stderr, "gpupvm-shim: caps type=%#x size=%#x %s hr=%08x:", a->type, a->size, f ? "converted" : "passed", (unsigned)hr);
        for (uint32_t i = 0; a->data && i + 4 <= a->size && i < 64; i += 4) fprintf(stderr, " %08x", ((uint32_t *)a->data)[i / 4]);
        fprintf(stderr, "\n");
    }
    return hr;
}

typedef HRESULT (*adapter_caps_fn)(void *, uint32_t *, void *, void *, long, long);
static adapter_caps_fn real_adapter_caps;

// PROTECTED_RESOURCE_SESSION_TYPES: node, count, then a pointer to GUIDs. The list is asked for at device creation, before
// any video request, and the runtime sizes it at 16 bytes an entry, so a wide list would run off the end of its buffer.
// The scratch list holds either layout, and this is where the layout is first seen.
static HRESULT session_types(void *adapter, uint32_t *what, void *a3, uint8_t *data, long size, long a6) {
    uint32_t count;
    uint8_t *list;
    memcpy(&count, data + 4, 4);
    memcpy(&list, data + 8, 8);
    uint8_t *scratch = count && list ? calloc(count, 24) : NULL;
    if (!scratch) return real_adapter_caps(adapter, what, a3, data, size, a6);
    uint8_t request[16];
    memcpy(request, data, 8);
    memcpy(request + 8, &scratch, 8);
    const HRESULT hr = real_adapter_caps(adapter, what, a3, request, size, a6);
    if (hr >= 0) {
        // This driver reports one session type and leaves it empty, which says nothing about the layout.
        int empty = 1;
        for (int i = 0; i < 24; i++) empty &= scratch[i] == 0;
        if (wide_guids < 0 && !empty) wide_guids = memcmp(scratch + 4, "\0\0\0\0", 4) == 0;
        for (uint32_t i = 0; i < count; i++) {
            if (wide_guids == 1 || (wide_guids < 0 && empty)) guid_to_narrow(scratch + 24 * i, list + 16 * i);
            else memcpy(list + 16 * i, scratch + 16 * i, 16);
        }
    }
    free(scratch);
    return hr;
}

static HRESULT wrapped_adapter_caps(void *adapter, uint32_t *what, void *a3, void *data, long size, long a6) {
    const HRESULT hr = what && what[0] == 0x431 && data && size == 16
        ? session_types(adapter, what, a3, data, size, a6)
        : real_adapter_caps(adapter, what, a3, data, size, a6);
    if (log_on) {
        fprintf(stderr, "gpupvm-shim: adapter caps what=%08x %08x size=%#lx hr=%08x:", what ? what[0] : 0, what ? what[1] : 0, size, (unsigned)hr);
        for (long i = 0; data && i + 4 <= size && i < 32; i += 4) fprintf(stderr, " %08x", ((uint32_t *)data)[i / 4]);
        fprintf(stderr, "\n");
    }
    return hr;
}

// The video table's decoder entries (1 private decoder size, 2 create decoder, 4 private decoder heap size, 5 create
// decoder heap) take arguments that start with NodeMask and the decode configuration: the profile GUID at byte 4, the
// encryption GUID at byte 20, the interlace type at byte 36, then the rest (the heap's size, format, frame rate, bit rate
// and picture count). Unlike the GetCaps structures, the driver reads all of these fields at the runtime's offsets
// (disassembly of its heap create, 2026-11-09). But it identifies the profile by handing a pointer to byte 4 to its
// profile lookup, which compares 24 bytes against its own wide GUIDs; given the runtime's 16-byte GUID it fails, the
// decoder is made for no codec without an error, and every decoded frame comes back all zeros. The driver keeps bytes
// 4..36 and looks the profile up again on every frame. So the profile is rewritten in place as a wide GUID (bytes 4..28)
// and every other field stays where it is. That overwrites the first 8 bytes of the encryption GUID, which the driver
// never reads: its code holds that GUID only to write it into GetCaps answers. Measured: with this rewrite the lookups
// at decoder create, heap create and each frame return H.264, and the decoded frame is no longer zeros.
enum { DECODER_SIZE = 1, DECODER_CREATE = 2, DECODER_HEAP_SIZE = 4, DECODER_HEAP_CREATE = 5, DECODER_ENTRIES = 6 };
// The configuration is 40 bytes; the largest argument structure (the heap's) ends 28 bytes later. Copy a margin past it.
enum { PROFILE_AT = 4, DECODER_ARGS = 128 };
typedef uint64_t (*config_fn)(void *, const void *, void *, void *);
static config_fn real_config[DECODER_ENTRIES];

// Returns whatever the driver's entry returns (a size or an HRESULT) unchanged.
static uint64_t call_config(int entry, void *device, const void *args, void *a3, void *a4) {
    if (wide_guids != 1 || !args) return real_config[entry](device, args, a3, a4);
    uint8_t copy[DECODER_ARGS];
    memcpy(copy, args, sizeof copy);
    guid_to_wide((const uint8_t *)args + PROFILE_AT, copy + PROFILE_AT);
    return real_config[entry](device, copy, a3, a4);
}
static uint64_t wrapped_decoder_size(void *d, const void *p, void *a3, void *a4) { return call_config(DECODER_SIZE, d, p, a3, a4); }
static uint64_t wrapped_decoder_create(void *d, const void *p, void *a3, void *a4) { return call_config(DECODER_CREATE, d, p, a3, a4); }
static uint64_t wrapped_heap_size(void *d, const void *p, void *a3, void *a4) { return call_config(DECODER_HEAP_SIZE, d, p, a3, a4); }
static uint64_t wrapped_heap_create(void *d, const void *p, void *a3, void *a4) { return call_config(DECODER_HEAP_CREATE, d, p, a3, a4); }

static void wrap_entry(void **table, int entry, void *wrapper) {
    if (table[entry] && table[entry] != wrapper) {
        real_config[entry] = (config_fn)table[entry];
        table[entry] = wrapper;
    }
}

static HRESULT wrapped_fill(void *adapter, long id, void **table, long size, long r8, long r9) {
    const HRESULT hr = real_fill(adapter, id, table, size, r8, r9);
    if (hr >= 0 && id == TABLE_VIDEO && table && size >= 8 && table[0] != (void *)wrapped_get_caps) {
        real_get_caps = (get_caps_fn)table[0];
        table[0] = (void *)wrapped_get_caps;
        if (log_on) fprintf(stderr, "gpupvm-shim: wrapped video GetCaps\n");
    }
    if (hr >= 0 && id == TABLE_VIDEO && table && size >= (long)(DECODER_ENTRIES * sizeof(void *))) {
        wrap_entry(table, DECODER_SIZE, (void *)wrapped_decoder_size);
        wrap_entry(table, DECODER_CREATE, (void *)wrapped_decoder_create);
        wrap_entry(table, DECODER_HEAP_SIZE, (void *)wrapped_heap_size);
        wrap_entry(table, DECODER_HEAP_CREATE, (void *)wrapped_heap_create);
    }
    return hr;
}

HRESULT OpenAdapter12(void *args, void *a2, void *a3, void *a4, void *a5, void *a6) {
    log_on = getenv("GPUPVM_SHIM_LOG") != NULL;
    if (!dlopen("libstdc++.so.6", RTLD_NOW | RTLD_GLOBAL) && log_on) fprintf(stderr, "gpupvm-shim: %s\n", dlerror());
#ifndef GPUPVM_SHIM_PRELOAD
    if (!real_open) {
        // The real driver is kept beside this library, under the name setup gives it.
        Dl_info self;
        if (!dladdr((void *)OpenAdapter12, &self) || !self.dli_fname) return (HRESULT)0x80004005;
        char path[4096];
        const char *slash = strrchr(self.dli_fname, '/');
        const size_t dir = slash ? (size_t)(slash - self.dli_fname + 1) : 0;
        if (dir + sizeof "amdxc64.real.so" > sizeof path) return (HRESULT)0x80004005;
        memcpy(path, self.dli_fname, dir);
        memcpy(path + dir, "amdxc64.real.so", sizeof "amdxc64.real.so");
        void *driver = dlopen(path, RTLD_NOW | RTLD_LOCAL);
        real_open = driver ? (open_adapter_fn)dlsym(driver, "OpenAdapter12") : NULL;
        if (!real_open) return (HRESULT)0x80004005;
    }
#endif
    const HRESULT hr = real_open(args, a2, a3, a4, a5, a6);
    if (hr >= 0) {
        uint8_t *funcs = *(uint8_t **)args;
        void **slot = (void **)(funcs + ADAPTER_FILL_TABLE);
        if (*slot != (void *)wrapped_fill) {
            real_fill = (fill_table_fn)*slot;
            *slot = (void *)wrapped_fill;
        }
        void **caps = (void **)(funcs + ADAPTER_GET_CAPS);
        if (*caps != (void *)wrapped_adapter_caps) {
            real_adapter_caps = (adapter_caps_fn)*caps;
            *caps = (void *)wrapped_adapter_caps;
        }
    }
    return hr;
}

#ifdef GPUPVM_SHIM_PRELOAD
// Test build only: lets one process use the shim with no change to the installed driver.
void *dlsym(void *handle, const char *name) {
    static void *(*next)(void *, const char *);
    if (!next) next = (void *(*)(void *, const char *))dlvsym(RTLD_NEXT, "dlsym", "GLIBC_2.34");
    void *found = next(handle, name);
    if (found && strcmp(name, "OpenAdapter12") == 0) {
        real_open = (open_adapter_fn)found;
        return (void *)OpenAdapter12;
    }
    return found;
}
#endif
