// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

#if !defined(_WIN32) && !defined(_GNU_SOURCE)
#define _GNU_SOURCE
#endif
#include "netcrane_native.h"

#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>

#if defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <bcrypt.h>
#include <direct.h>
#include <io.h>
#include <process.h>
#ifndef PATH_MAX
#define PATH_MAX 4096
#endif
#else
#include <dirent.h>
#include <pthread.h>
#include <sched.h>
#include <sys/uio.h>
#include <unistd.h>
#if defined(__APPLE__)
#include <crt_externs.h>
#else
#include <sys/random.h>
extern char **environ;
#endif
#endif

#if defined(_MSC_VER)
#define NC_THREAD_LOCAL __declspec(thread)
#else
#define NC_THREAD_LOCAL _Thread_local
#endif

#include "runtime_clock_reader.h"
#include "runtime_environment_reader.h"
#include "runtime_libc_initializer.h"
#include "runtime_process_exit.h"
#include "runtime_standard_output.h"
#include "runtime_system_initializer.h"

_Static_assert(sizeof(NetCraneEhNode) <= 512,
               "NetCraneEhNode must fit within Cranelift's 512-byte EH stack slot");

// External NetWasm runtime functions used by the native EH bridge
extern netwasm_address_t frame_mark_root(void);
extern netwasm_address_t frame_mark_value_cursor(void);
extern uint32_t frame_mark_stack_trace(void);
extern void frame_marks_rewind(netwasm_address_t root, netwasm_address_t value_cursor, uint32_t stack_trace);
extern void begin_throw(netwasm_reference_t exception);
extern void begin_rethrow(netwasm_reference_t exception);
extern netwasm_reference_t exception_get_active(void);
extern uint32_t exception_get_active_type_id(void);
extern void report_unhandled_exception(void);

static int g_argc = 0;
static char **g_argv = NULL;

static char **get_host_environ(void)
{
#if defined(_WIN32)
    return _environ;
#elif defined(__APPLE__)
    char ***envp = _NSGetEnviron();
    return envp != NULL ? *envp : NULL;
#else
    return environ;
#endif
}

// ============================================================================
// NetWasm Runtime Platform Shims (replacing WASI imports with native OS APIs)
// ============================================================================

void runtime_initialize_libc(void)
{
    // Native libc is already initialized before main().
}

void runtime_initialize_system(void)
{
    // Host environment and stdio are ready.
}

char **runtime_read_environment(void)
{
    return get_host_environ();
}

_Noreturn void runtime_exit_process(int status)
{
    fflush(NULL);
    _exit(status);
}

#if defined(_WIN32)

ssize_t runtime_write_standard_output(int descriptor, const void *contents, size_t length)
{
    if (length == 0) return 0;
    unsigned int chunk = length > 0x7fffffffu ? 0x7fffffffu : (unsigned int)length;
    return (ssize_t)_write(descriptor, contents, chunk);
}

ssize_t runtime_write_standard_output_vectors(int descriptor, const struct iovec *vectors, int count)
{
    ssize_t total = 0;
    for (int i = 0; i < count; i++) {
        if (vectors[i].iov_len == 0) continue;
        ssize_t n = runtime_write_standard_output(descriptor, vectors[i].iov_base, vectors[i].iov_len);
        if (n < 0) return total > 0 ? total : -1;
        total += n;
    }
    return total;
}

int runtime_close_standard_output(int descriptor)
{
    return _close(descriptor);
}

off_t runtime_seek_standard_output(int descriptor, off_t offset, int whence)
{
    return (off_t)_lseeki64(descriptor, (__int64)offset, whence);
}

int runtime_read_clock(clockid_t clock, struct timespec *ts)
{
    if (ts == NULL) return EINVAL;
    if (clock == 0) {
        int64_t ticks = netcrane_utc_now_ticks() - 621355968000000000LL;
        ts->tv_sec = (time_t)(ticks / 10000000LL);
        ts->tv_nsec = (long)((ticks % 10000000LL) * 100LL);
    } else {
        int64_t ns = netcrane_monotonic_ns();
        ts->tv_sec = (time_t)(ns / 1000000000LL);
        ts->tv_nsec = (long)(ns % 1000000000LL);
    }
    return 0;
}

int runtime_read_clock_resolution(clockid_t clock, struct timespec *resolution)
{
    (void)clock;
    if (resolution == NULL) return EINVAL;
    resolution->tv_sec = 0;
    resolution->tv_nsec = 100;
    return 0;
}

int runtime_read_entropy(void *buffer, size_t length)
{
    unsigned char *ptr = (unsigned char *)buffer;
    size_t remaining = length;
    while (remaining > 0) {
        ULONG chunk = remaining > 0x7fffffffu ? 0x7fffffffu : (ULONG)remaining;
        if (BCryptGenRandom(NULL, ptr, chunk, BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0) {
            return EIO;
        }
        ptr += chunk;
        remaining -= chunk;
    }
    return 0;
}

#else

ssize_t runtime_write_standard_output(int descriptor, const void *contents, size_t length)
{
    return write(descriptor, contents, length);
}

ssize_t runtime_write_standard_output_vectors(int descriptor, const struct iovec *vectors, int count)
{
    return writev(descriptor, vectors, count);
}

int runtime_close_standard_output(int descriptor)
{
    return close(descriptor);
}

off_t runtime_seek_standard_output(int descriptor, off_t offset, int whence)
{
    return lseek(descriptor, offset, whence);
}

int runtime_read_clock(clockid_t clock, struct timespec *ts)
{
    if (clock_gettime(clock, ts) == 0) {
        return 0;
    }
    return errno;
}

int runtime_read_clock_resolution(clockid_t clock, struct timespec *resolution)
{
    if (clock_getres(clock, resolution) == 0) {
        return 0;
    }
    return errno;
}

int runtime_read_entropy(void *buffer, size_t length)
{
#if defined(__APPLE__)
    arc4random_buf(buffer, length);
    return 0;
#else
    unsigned char *ptr = (unsigned char *)buffer;
    size_t remaining = length;
    while (remaining > 0) {
        ssize_t got = getrandom(ptr, remaining, 0);
        if (got < 0) {
            if (errno == EINTR) continue;
            return errno;
        }
        ptr += (size_t)got;
        remaining -= (size_t)got;
    }
    return 0;
#endif
}

#endif

// NetWasm runtime random seed symbol (used by MarvinSeedRuntime)
uint64_t runtime_random_seed(void)
{
    return netcrane_random_seed();
}

// ============================================================================
// Exception Unwinding Bridge (zero overhead on non-try functions)
// ============================================================================

static NC_THREAD_LOCAL NetCraneEhNode *g_eh_top = NULL;

uint32_t netcrane_eh_node_size(void)
{
    return (uint32_t)sizeof(NetCraneEhNode);
}

void *netcrane_eh_push(NetCraneEhNode *node)
{
    node->prev = g_eh_top;
    node->root_mark = frame_mark_root();
    node->value_cursor = frame_mark_value_cursor();
    node->stack_trace_mark = frame_mark_stack_trace();
    node->exception_frame_token = 0;
    g_eh_top = node;
    return (void *)&node->env;
}

void netcrane_eh_pop(NetCraneEhNode *node)
{
    g_eh_top = node->prev;
}

static _Noreturn void unwind_to_handler(void)
{
    if (g_eh_top == NULL) {
        uint32_t tid = exception_get_active_type_id();
        fprintf(stderr, "Unhandled managed exception (type_id=%u)\n", tid);
        report_unhandled_exception();
        fflush(NULL);
        _exit(134);
    }
    NetCraneEhNode *node = g_eh_top;
    g_eh_top = node->prev;
    frame_marks_rewind(node->root_mark, node->value_cursor, node->stack_trace_mark);
#if defined(_WIN32)
    longjmp(node->env, 1);
#else
    _longjmp(node->env, 1);
#endif
}

_Noreturn void netcrane_throw(netwasm_reference_t exception)
{
    begin_throw(exception);
    unwind_to_handler();
}

_Noreturn void netcrane_rethrow(netwasm_reference_t exception)
{
    begin_rethrow(exception);
    unwind_to_handler();
}

_Noreturn void netcrane_rethrow_unwind(void)
{
    unwind_to_handler();
}

// ============================================================================
// Memory Helpers
// ============================================================================

void netcrane_memzero(void *dst, size_t len)
{
    if (len > 0) memset(dst, 0, len);
}

void netcrane_memcopy(void *dst, const void *src, size_t len)
{
    if (len > 0) memcpy(dst, src, len);
}

void netcrane_memmove(void *dst, const void *src, size_t len)
{
    if (len > 0) memmove(dst, src, len);
}

void netcrane_memset(void *dst, int32_t value, size_t len)
{
    if (len > 0) memset(dst, value, len);
}

// ============================================================================
// Native Platform Bridge for NetWasm.CoreLib
// ============================================================================

static void write_all(int fd, const uint8_t *bytes, int32_t length)
{
    if (bytes == NULL || length <= 0) return;
    size_t remaining = (size_t)length;
    const uint8_t *ptr = bytes;
    while (remaining > 0) {
        ssize_t n = runtime_write_standard_output(fd, ptr, remaining);
        if (n < 0) {
#ifndef _WIN32
            if (errno == EINTR) continue;
#endif
            return;
        }
        ptr += (size_t)n;
        remaining -= (size_t)n;
    }
}

void netcrane_stdout_write(const uint8_t *bytes, int32_t length)
{
    write_all(1, bytes, length);
}

void netcrane_stderr_write(const uint8_t *bytes, int32_t length)
{
    write_all(2, bytes, length);
}

int32_t netcrane_stdin_read(uint8_t *buffer, int32_t length)
{
    if (buffer == NULL || length <= 0) return 0;
#if defined(_WIN32)
    int n = _read(0, buffer, (unsigned int)length);
    return n < 0 ? 0 : (int32_t)n;
#else
    for (;;) {
        ssize_t n = read(STDIN_FILENO, buffer, (size_t)length);
        if (n < 0) {
            if (errno == EINTR) continue;
            return 0;
        }
        return (int32_t)n;
    }
#endif
}

int32_t netcrane_isatty(int32_t fd)
{
#if defined(_WIN32)
    return _isatty(fd) ? 1 : 0;
#else
    return isatty(fd) ? 1 : 0;
#endif
}

// .NET ticks: 100-ns intervals since 0001-01-01T00:00:00Z
int64_t netcrane_utc_now_ticks(void)
{
#if defined(_WIN32)
    FILETIME ft;
    GetSystemTimeAsFileTime(&ft);
    uint64_t file_time = ((uint64_t)ft.dwHighDateTime << 32) | (uint64_t)ft.dwLowDateTime;
    const int64_t win_epoch_ticks = 504911232000000000LL; // 1601-01-01 in .NET ticks
    return win_epoch_ticks + (int64_t)file_time;
#else
    struct timespec ts;
    clock_gettime(CLOCK_REALTIME, &ts);
    const int64_t unix_epoch_ticks = 621355968000000000LL; // 1970-01-01 in .NET ticks
    return unix_epoch_ticks + (int64_t)ts.tv_sec * 10000000LL + (int64_t)(ts.tv_nsec / 100);
#endif
}

int64_t netcrane_monotonic_ns(void)
{
#if defined(_WIN32)
    static LARGE_INTEGER freq;
    if (freq.QuadPart == 0) QueryPerformanceFrequency(&freq);
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    int64_t sec = now.QuadPart / freq.QuadPart;
    int64_t rem = now.QuadPart % freq.QuadPart;
    return sec * 1000000000LL + (rem * 1000000000LL) / freq.QuadPart;
#else
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000000000LL + (int64_t)ts.tv_nsec;
#endif
}

void netcrane_random_fill(uint8_t *buffer, int32_t length)
{
    if (buffer == NULL || length <= 0) return;
    runtime_read_entropy(buffer, (size_t)length);
}

uint64_t netcrane_random_seed(void)
{
    uint64_t seed = 0;
    if (runtime_read_entropy(&seed, sizeof(seed)) != 0) {
        int64_t ns = netcrane_monotonic_ns();
        seed = (uint64_t)ns ^ (uint64_t)(uintptr_t)&seed;
    }
    return seed;
}

int32_t netcrane_argc(void)
{
    return g_argc;
}

int32_t netcrane_argv_at(int32_t index, uint8_t *buffer, int32_t capacity)
{
    if (index < 0 || index >= g_argc || g_argv == NULL || g_argv[index] == NULL) {
        return -1;
    }
    size_t len = strlen(g_argv[index]);
    if (buffer != NULL && capacity > 0) {
        size_t copy = len < (size_t)capacity ? len : (size_t)capacity;
        memcpy(buffer, g_argv[index], copy);
    }
    return (int32_t)len;
}

int32_t netcrane_env_count(void)
{
    char **env = get_host_environ();
    if (env == NULL) return 0;
    int32_t count = 0;
    while (env[count] != NULL) count++;
    return count;
}

int32_t netcrane_env_at(int32_t index, uint8_t *buffer, int32_t capacity)
{
    char **env = get_host_environ();
    if (env == NULL || index < 0) return -1;
    int32_t count = 0;
    while (env[count] != NULL && count < index) count++;
    if (env[count] == NULL) return -1;
    size_t len = strlen(env[count]);
    if (buffer != NULL && capacity > 0) {
        size_t copy = len < (size_t)capacity ? len : (size_t)capacity;
        memcpy(buffer, env[count], copy);
    }
    return (int32_t)len;
}

int32_t netcrane_getcwd(uint8_t *buffer, int32_t capacity)
{
    char tmp[PATH_MAX];
#if defined(_WIN32)
    if (_getcwd(tmp, (int)sizeof(tmp)) == NULL) return -1;
#else
    if (getcwd(tmp, sizeof(tmp)) == NULL) return -1;
#endif
    size_t len = strlen(tmp);
    if (buffer != NULL && capacity > 0) {
        size_t copy = len < (size_t)capacity ? len : (size_t)capacity;
        memcpy(buffer, tmp, copy);
    }
    return (int32_t)len;
}

_Noreturn void netcrane_exit(int32_t exit_code)
{
    fflush(NULL);
    _exit(exit_code);
}

void netcrane_sleep_ns(uint64_t nanoseconds)
{
    netcrane_gc_enter_safe();
#if defined(_WIN32)
    DWORD ms = (DWORD)((nanoseconds + 999999ULL) / 1000000ULL);
    Sleep(ms);
#else
    struct timespec req, rem;
    req.tv_sec = (time_t)(nanoseconds / 1000000000ULL);
    req.tv_nsec = (long)(nanoseconds % 1000000000ULL);
    while (nanosleep(&req, &rem) == -1 && errno == EINTR) {
        req = rem;
    }
#endif
    netcrane_gc_leave_safe();
}

// ============================================================================
// Portable FileSystem Bridge
// ============================================================================

static int32_t nc_neg_errno(int err)
{
    switch (err) {
#ifdef ENOTEMPTY
        case ENOTEMPTY: return -39;
#endif
#ifdef ENAMETOOLONG
        case ENAMETOOLONG: return -36;
#endif
#ifdef ELOOP
        case ELOOP: return -40;
#endif
        default: return -(int32_t)err;
    }
}

static int copy_cpath(const uint8_t *path, int32_t path_len, char *out, size_t out_cap)
{
    if (path == NULL || path_len < 0 || (size_t)path_len >= out_cap) return 0;
    memcpy(out, path, (size_t)path_len);
    out[path_len] = '\0';
    return 1;
}

// Portable open flags:
// bit 0: read, bit 1: write, bit 2: create, bit 3: trunc, bit 4: append, bit 5: excl
int32_t netcrane_fs_open(const uint8_t *path, int32_t path_len, int32_t flags, int32_t mode)
{
    char cpath[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath))) return -EINVAL;
#if defined(_WIN32)
    int oflags = _O_BINARY;
    if ((flags & 3) == 3) oflags |= _O_RDWR;
    else if (flags & 2) oflags |= _O_WRONLY;
    else oflags |= _O_RDONLY;
    if (flags & 4) oflags |= _O_CREAT;
    if (flags & 8) oflags |= _O_TRUNC;
    if (flags & 16) oflags |= _O_APPEND;
    if (flags & 32) oflags |= _O_EXCL;
    (void)mode;
    int fd = _open(cpath, oflags, _S_IREAD | _S_IWRITE);
    return fd < 0 ? nc_neg_errno(errno) : fd;
#else
    int oflags = 0;
    if ((flags & 3) == 3) oflags |= O_RDWR;
    else if (flags & 2) oflags |= O_WRONLY;
    else oflags |= O_RDONLY;
    if (flags & 4) oflags |= O_CREAT;
    if (flags & 8) oflags |= O_TRUNC;
    if (flags & 16) oflags |= O_APPEND;
    if (flags & 32) oflags |= O_EXCL;
    int fd = open(cpath, oflags, mode > 0 ? (mode_t)mode : 0666);
    return fd < 0 ? nc_neg_errno(errno) : fd;
#endif
}

int32_t netcrane_fs_close(int32_t fd)
{
#if defined(_WIN32)
    return _close(fd) < 0 ? nc_neg_errno(errno) : 0;
#else
    return close(fd) < 0 ? nc_neg_errno(errno) : 0;
#endif
}

int64_t netcrane_fs_read(int32_t fd, uint8_t *buf, int32_t len)
{
    if (len <= 0) return 0;
#if defined(_WIN32)
    int n = _read(fd, buf, (unsigned int)len);
    return n < 0 ? (int64_t)nc_neg_errno(errno) : (int64_t)n;
#else
    for (;;) {
        ssize_t n = read(fd, buf, (size_t)len);
        if (n < 0) {
            if (errno == EINTR) continue;
            return (int64_t)nc_neg_errno(errno);
        }
        return (int64_t)n;
    }
#endif
}

int64_t netcrane_fs_write(int32_t fd, const uint8_t *buf, int32_t len)
{
    if (len <= 0) return 0;
#if defined(_WIN32)
    int n = _write(fd, buf, (unsigned int)len);
    return n < 0 ? (int64_t)nc_neg_errno(errno) : (int64_t)n;
#else
    for (;;) {
        ssize_t n = write(fd, buf, (size_t)len);
        if (n < 0) {
            if (errno == EINTR) continue;
            return (int64_t)nc_neg_errno(errno);
        }
        return (int64_t)n;
    }
#endif
}

int64_t netcrane_fs_seek(int32_t fd, int64_t offset, int32_t whence)
{
    int w = whence == 0 ? SEEK_SET : (whence == 1 ? SEEK_CUR : SEEK_END);
#if defined(_WIN32)
    __int64 r = _lseeki64(fd, (__int64)offset, w);
    return r < 0 ? (int64_t)nc_neg_errno(errno) : (int64_t)r;
#else
    off_t r = lseek(fd, (off_t)offset, w);
    return r < 0 ? (int64_t)nc_neg_errno(errno) : (int64_t)r;
#endif
}

int32_t netcrane_fs_flush(int32_t fd)
{
#if defined(_WIN32)
    return _commit(fd) < 0 ? nc_neg_errno(errno) : 0;
#else
    return fsync(fd) < 0 ? nc_neg_errno(errno) : 0;
#endif
}

int32_t netcrane_fs_ftruncate(int32_t fd, int64_t length)
{
#if defined(_WIN32)
    errno_t rc = _chsize_s(fd, (__int64)length);
    return rc != 0 ? nc_neg_errno((int)rc) : 0;
#else
    return ftruncate(fd, (off_t)length) < 0 ? nc_neg_errno(errno) : 0;
#endif
}

// out_kind: 0 = none, 1 = file, 2 = dir, 3 = symlink/other
int32_t netcrane_fs_stat(const uint8_t *path, int32_t path_len, int64_t *out_size, int32_t *out_kind, int64_t *out_mtime_ticks)
{
    char cpath[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath))) return -EINVAL;
    const int64_t unix_epoch_ticks = 621355968000000000LL;
#if defined(_WIN32)
    struct _stat64 st;
    if (_stat64(cpath, &st) < 0) return nc_neg_errno(errno);
    if (out_size) *out_size = (int64_t)st.st_size;
    if (out_kind) {
        if ((st.st_mode & _S_IFREG) != 0) *out_kind = 1;
        else if ((st.st_mode & _S_IFDIR) != 0) *out_kind = 2;
        else *out_kind = 3;
    }
    if (out_mtime_ticks) {
        *out_mtime_ticks = unix_epoch_ticks + (int64_t)st.st_mtime * 10000000LL;
    }
    return 0;
#else
    struct stat st;
    if (stat(cpath, &st) < 0) return nc_neg_errno(errno);
    if (out_size) *out_size = (int64_t)st.st_size;
    if (out_kind) {
        if (S_ISREG(st.st_mode)) *out_kind = 1;
        else if (S_ISDIR(st.st_mode)) *out_kind = 2;
        else *out_kind = 3;
    }
    if (out_mtime_ticks) {
#if defined(__APPLE__)
        *out_mtime_ticks = unix_epoch_ticks + (int64_t)st.st_mtimespec.tv_sec * 10000000LL + (int64_t)(st.st_mtimespec.tv_nsec / 100);
#else
        *out_mtime_ticks = unix_epoch_ticks + (int64_t)st.st_mtim.tv_sec * 10000000LL + (int64_t)(st.st_mtim.tv_nsec / 100);
#endif
    }
    return 0;
#endif
}

int32_t netcrane_fs_unlink(const uint8_t *path, int32_t path_len)
{
    char cpath[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath))) return -EINVAL;
#if defined(_WIN32)
    return _unlink(cpath) < 0 ? nc_neg_errno(errno) : 0;
#else
    return unlink(cpath) < 0 ? nc_neg_errno(errno) : 0;
#endif
}

int32_t netcrane_fs_mkdir(const uint8_t *path, int32_t path_len)
{
    char cpath[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath))) return -EINVAL;
#if defined(_WIN32)
    return _mkdir(cpath) < 0 ? nc_neg_errno(errno) : 0;
#else
    return mkdir(cpath, 0777) < 0 ? nc_neg_errno(errno) : 0;
#endif
}

int32_t netcrane_fs_rmdir(const uint8_t *path, int32_t path_len)
{
    char cpath[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath))) return -EINVAL;
#if defined(_WIN32)
    return _rmdir(cpath) < 0 ? nc_neg_errno(errno) : 0;
#else
    return rmdir(cpath) < 0 ? nc_neg_errno(errno) : 0;
#endif
}

int32_t netcrane_fs_rename(const uint8_t *old_path, int32_t old_len, const uint8_t *new_path, int32_t new_len)
{
    char c_old[PATH_MAX], c_new[PATH_MAX];
    if (!copy_cpath(old_path, old_len, c_old, sizeof(c_old)) ||
        !copy_cpath(new_path, new_len, c_new, sizeof(c_new))) return -EINVAL;
    return rename(c_old, c_new) < 0 ? nc_neg_errno(errno) : 0;
}

int32_t netcrane_fs_exists(const uint8_t *path, int32_t path_len)
{
    char cpath[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath))) return 0;
#if defined(_WIN32)
    struct _stat64 st;
    if (_stat64(cpath, &st) < 0) return 0;
    return (st.st_mode & _S_IFDIR) != 0 ? 2 : 1;
#else
    struct stat st;
    if (stat(cpath, &st) < 0) return 0;
    return S_ISDIR(st.st_mode) ? 2 : 1;
#endif
}

// Writes NUL-separated entry names into out_buf, returns total bytes needed (or -errno)
int32_t netcrane_fs_listdir(const uint8_t *path, int32_t path_len, uint8_t *out_buf, int32_t cap)
{
    char cpath[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath))) return -EINVAL;
#if defined(_WIN32)
    char pattern[PATH_MAX + 4];
    size_t plen = strlen(cpath);
    if (plen + 3 >= sizeof(pattern)) return -36; // ENAMETOOLONG
    memcpy(pattern, cpath, plen);
    if (plen > 0 && pattern[plen - 1] != '\\' && pattern[plen - 1] != '/') {
        pattern[plen++] = '\\';
    }
    pattern[plen++] = '*';
    pattern[plen] = '\0';

    WIN32_FIND_DATAA fd;
    HANDLE h = FindFirstFileA(pattern, &fd);
    if (h == INVALID_HANDLE_VALUE) return -ENOENT;
    int32_t total = 0;
    do {
        if (strcmp(fd.cFileName, ".") == 0 || strcmp(fd.cFileName, "..") == 0) continue;
        size_t n = strlen(fd.cFileName) + 1;
        if (out_buf != NULL && total + (int32_t)n <= cap) {
            memcpy(out_buf + total, fd.cFileName, n);
        }
        total += (int32_t)n;
    } while (FindNextFileA(h, &fd));
    FindClose(h);
    return total;
#else
    DIR *dir = opendir(cpath);
    if (!dir) return nc_neg_errno(errno);
    int32_t total = 0;
    struct dirent *ent;
    while ((ent = readdir(dir)) != NULL) {
        if (strcmp(ent->d_name, ".") == 0 || strcmp(ent->d_name, "..") == 0) continue;
        size_t n = strlen(ent->d_name) + 1;
        if (out_buf != NULL && total + (int32_t)n <= cap) {
            memcpy(out_buf + total, ent->d_name, n);
        }
        total += (int32_t)n;
    }
    closedir(dir);
    return total;
#endif
}

int32_t netcrane_fs_readlink(const uint8_t *path, int32_t path_len, uint8_t *out_buf, int32_t cap)
{
    char cpath[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath))) return -EINVAL;
#if defined(_WIN32)
    (void)out_buf; (void)cap;
    return -EINVAL;
#else
    if (out_buf == NULL || cap <= 0) return -EINVAL;
    ssize_t n = readlink(cpath, (char *)out_buf, (size_t)cap);
    return n < 0 ? nc_neg_errno(errno) : (int32_t)n;
#endif
}

int32_t netcrane_fs_symlink(const uint8_t *path, int32_t path_len, const uint8_t *target, int32_t target_len)
{
    char cpath[PATH_MAX], ctarget[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath)) ||
        !copy_cpath(target, target_len, ctarget, sizeof(ctarget))) return -EINVAL;
#if defined(_WIN32)
    return -EINVAL;
#else
    return symlink(ctarget, cpath) < 0 ? nc_neg_errno(errno) : 0;
#endif
}

int32_t netcrane_fs_settimes(const uint8_t *path, int32_t path_len, int32_t set_atime, int64_t atime_ticks, int32_t set_mtime, int64_t mtime_ticks)
{
    char cpath[PATH_MAX];
    if (!copy_cpath(path, path_len, cpath, sizeof(cpath))) return -EINVAL;
#if defined(_WIN32)
    (void)set_atime; (void)atime_ticks; (void)set_mtime; (void)mtime_ticks;
    return 0;
#else
    const int64_t unix_epoch_ticks = 621355968000000000LL;
    struct timespec ts[2];
    if (set_atime) {
        int64_t rel = atime_ticks - unix_epoch_ticks;
        ts[0].tv_sec = (time_t)(rel / 10000000LL);
        long rem = (long)(rel % 10000000LL);
        if (rem < 0) { ts[0].tv_sec -= 1; rem += 10000000L; }
        ts[0].tv_nsec = rem * 100L;
    } else {
        ts[0].tv_sec = 0;
        ts[0].tv_nsec = UTIME_OMIT;
    }
    if (set_mtime) {
        int64_t rel = mtime_ticks - unix_epoch_ticks;
        ts[1].tv_sec = (time_t)(rel / 10000000LL);
        long rem = (long)(rel % 10000000LL);
        if (rem < 0) { ts[1].tv_sec -= 1; rem += 10000000L; }
        ts[1].tv_nsec = rem * 100L;
    } else {
        ts[1].tv_sec = 0;
        ts[1].tv_nsec = UTIME_OMIT;
    }
    return utimensat(AT_FDCWD, cpath, ts, 0) < 0 ? nc_neg_errno(errno) : 0;
#endif
}

// ============================================================================
// Portable OS Threading & Recursive Monitor Primitives
// ============================================================================

#if defined(_WIN32)
typedef CRITICAL_SECTION nc_mutex_t;
typedef CONDITION_VARIABLE nc_cond_t;

static inline void nc_mutex_init(nc_mutex_t *m) { InitializeCriticalSection(m); }
static inline void nc_mutex_destroy(nc_mutex_t *m) { DeleteCriticalSection(m); }
static inline void nc_mutex_lock(nc_mutex_t *m) { EnterCriticalSection(m); }
static inline void nc_mutex_unlock(nc_mutex_t *m) { LeaveCriticalSection(m); }
static inline void nc_cond_init(nc_cond_t *c) { InitializeConditionVariable(c); }
static inline void nc_cond_destroy(nc_cond_t *c) { (void)c; }
static inline void nc_cond_signal(nc_cond_t *c) { WakeConditionVariable(c); }
static inline void nc_cond_broadcast(nc_cond_t *c) { WakeAllConditionVariable(c); }
static inline void nc_cond_wait(nc_cond_t *c, nc_mutex_t *m) { SleepConditionVariableCS(c, m, INFINITE); }
static inline int nc_cond_timedwait_ms(nc_cond_t *c, nc_mutex_t *m, uint64_t deadline_ms)
{
    uint64_t now = (uint64_t)GetTickCount64();
    if (now >= deadline_ms) return ETIMEDOUT;
    uint64_t rem = deadline_ms - now;
    DWORD wait_ms = rem > 0x7fffffffULL ? 0x7fffffffUL : (DWORD)rem;
    return SleepConditionVariableCS(c, m, wait_ms) ? 0 : ETIMEDOUT;
}
static inline uint64_t nc_now_ms_for_wait(void) { return (uint64_t)GetTickCount64(); }
#else
typedef pthread_mutex_t nc_mutex_t;
typedef pthread_cond_t nc_cond_t;

static inline void nc_mutex_init(nc_mutex_t *m) { pthread_mutex_init(m, NULL); }
static inline void nc_mutex_destroy(nc_mutex_t *m) { pthread_mutex_destroy(m); }
static inline void nc_mutex_lock(nc_mutex_t *m) { pthread_mutex_lock(m); }
static inline void nc_mutex_unlock(nc_mutex_t *m) { pthread_mutex_unlock(m); }
static inline void nc_cond_init(nc_cond_t *c) { pthread_cond_init(c, NULL); }
static inline void nc_cond_destroy(nc_cond_t *c) { pthread_cond_destroy(c); }
static inline void nc_cond_signal(nc_cond_t *c) { pthread_cond_signal(c); }
static inline void nc_cond_broadcast(nc_cond_t *c) { pthread_cond_broadcast(c); }
static inline void nc_cond_wait(nc_cond_t *c, nc_mutex_t *m) { pthread_cond_wait(c, m); }
static inline int nc_cond_timedwait_ts(nc_cond_t *c, nc_mutex_t *m, const struct timespec *abs_ts)
{
    int rc = pthread_cond_timedwait(c, m, abs_ts);
    return rc == ETIMEDOUT ? ETIMEDOUT : 0;
}
static inline void nc_make_abs_deadline(int32_t timeout_ms, struct timespec *out)
{
    clock_gettime(CLOCK_REALTIME, out);
    int64_t add_sec = (int64_t)timeout_ms / 1000;
    int64_t add_ns = ((int64_t)timeout_ms % 1000) * 1000000LL;
    out->tv_sec += (time_t)add_sec;
    out->tv_nsec += (long)add_ns;
    if (out->tv_nsec >= 1000000000L) {
        out->tv_sec += 1;
        out->tv_nsec -= 1000000000L;
    }
}
#endif

static volatile int32_t g_next_thread_id = 2;
static NC_THREAD_LOCAL int32_t g_tls_thread_id = 0;

int32_t netcrane_thread_current_id(void)
{
    int32_t id = g_tls_thread_id;
    if (id == 0) {
        id = __atomic_fetch_add(&g_next_thread_id, 1, __ATOMIC_RELAXED);
        g_tls_thread_id = id;
    }
    return id;
}

typedef struct NcThreadCtx {
    nc_mutex_t mu;
    nc_cond_t cv;
    void (*trampoline)(int64_t);
    int64_t handle;
    int32_t done;
    volatile int32_t refcount;
} NcThreadCtx;

static void nc_thread_ctx_release(NcThreadCtx *ctx)
{
    if (__atomic_sub_fetch(&ctx->refcount, 1, __ATOMIC_ACQ_REL) == 0) {
        nc_cond_destroy(&ctx->cv);
        nc_mutex_destroy(&ctx->mu);
        free(ctx);
    }
}

static void nc_thread_run_body(NcThreadCtx *ctx)
{
    g_tls_thread_id = __atomic_fetch_add(&g_next_thread_id, 1, __ATOMIC_RELAXED);
    netcrane_gc_thread_attach();
    ctx->trampoline(ctx->handle);
    netcrane_gc_thread_detach();

    nc_mutex_lock(&ctx->mu);
    ctx->done = 1;
    nc_cond_broadcast(&ctx->cv);
    nc_mutex_unlock(&ctx->mu);

    nc_thread_ctx_release(ctx);
}

#if defined(_WIN32)
static unsigned __stdcall nc_win32_thread_proc(void *arg)
{
    nc_thread_run_body((NcThreadCtx *)arg);
    return 0;
}
#else
static void *nc_posix_thread_proc(void *arg)
{
    nc_thread_run_body((NcThreadCtx *)arg);
    return NULL;
}
#endif

int64_t netcrane_thread_start(void (*trampoline)(int64_t), int64_t handle)
{
    if (trampoline == NULL) return 0;
    netcrane_gc_enable_multithreading();

    NcThreadCtx *ctx = (NcThreadCtx *)calloc(1, sizeof(NcThreadCtx));
    if (ctx == NULL) return 0;
    nc_mutex_init(&ctx->mu);
    nc_cond_init(&ctx->cv);
    ctx->trampoline = trampoline;
    ctx->handle = handle;
    ctx->done = 0;
    ctx->refcount = 2;

#if defined(_WIN32)
    uintptr_t h = _beginthreadex(NULL, 0, nc_win32_thread_proc, ctx, 0, NULL);
    if (h == 0) {
        nc_cond_destroy(&ctx->cv);
        nc_mutex_destroy(&ctx->mu);
        free(ctx);
        return 0;
    }
    CloseHandle((HANDLE)h);
#else
    pthread_t pt;
    if (pthread_create(&pt, NULL, nc_posix_thread_proc, ctx) != 0) {
        nc_cond_destroy(&ctx->cv);
        nc_mutex_destroy(&ctx->mu);
        free(ctx);
        return 0;
    }
    pthread_detach(pt);
#endif
    return (int64_t)(uintptr_t)ctx;
}

int32_t netcrane_thread_join(int64_t os_handle, int32_t timeout_ms)
{
    if (os_handle == 0) return 1;
    NcThreadCtx *ctx = (NcThreadCtx *)(uintptr_t)os_handle;
    nc_mutex_lock(&ctx->mu);
    if (ctx->done) {
        nc_mutex_unlock(&ctx->mu);
        return 1;
    }
    if (timeout_ms == 0) {
        nc_mutex_unlock(&ctx->mu);
        return 0;
    }
    netcrane_gc_enter_safe();
    if (timeout_ms < 0) {
        while (!ctx->done) {
            nc_cond_wait(&ctx->cv, &ctx->mu);
        }
    } else {
#if defined(_WIN32)
        uint64_t deadline = nc_now_ms_for_wait() + (uint64_t)timeout_ms;
        while (!ctx->done) {
            if (nc_cond_timedwait_ms(&ctx->cv, &ctx->mu, deadline) == ETIMEDOUT) break;
        }
#else
        struct timespec abs_ts;
        nc_make_abs_deadline(timeout_ms, &abs_ts);
        while (!ctx->done) {
            if (nc_cond_timedwait_ts(&ctx->cv, &ctx->mu, &abs_ts) == ETIMEDOUT) break;
        }
#endif
    }
    int32_t finished = ctx->done ? 1 : 0;
    nc_mutex_unlock(&ctx->mu);
    netcrane_gc_leave_safe();
    return finished;
}

void netcrane_thread_close_handle(int64_t os_handle)
{
    if (os_handle == 0) return;
    nc_thread_ctx_release((NcThreadCtx *)(uintptr_t)os_handle);
}

int32_t netcrane_thread_yield(void)
{
#if defined(_WIN32)
    return SwitchToThread() ? 1 : 0;
#else
    return sched_yield() == 0 ? 1 : 0;
#endif
}

typedef struct NcMonitor {
    nc_mutex_t mu;
    nc_cond_t lock_cv;
    nc_cond_t wait_cv;
    int32_t owner_tid;
    int32_t recursion;
} NcMonitor;

int64_t netcrane_monitor_create(void)
{
    NcMonitor *m = (NcMonitor *)calloc(1, sizeof(NcMonitor));
    if (m == NULL) return 0;
    nc_mutex_init(&m->mu);
    nc_cond_init(&m->lock_cv);
    nc_cond_init(&m->wait_cv);
    return (int64_t)(uintptr_t)m;
}

void netcrane_monitor_destroy(int64_t handle)
{
    if (handle == 0) return;
    NcMonitor *m = (NcMonitor *)(uintptr_t)handle;
    nc_cond_destroy(&m->wait_cv);
    nc_cond_destroy(&m->lock_cv);
    nc_mutex_destroy(&m->mu);
    free(m);
}

int32_t netcrane_monitor_enter(int64_t handle, int32_t timeout_ms)
{
    if (handle == 0) return 0;
    NcMonitor *m = (NcMonitor *)(uintptr_t)handle;
    int32_t tid = netcrane_thread_current_id();

    nc_mutex_lock(&m->mu);
    if (m->owner_tid == tid) {
        m->recursion++;
        nc_mutex_unlock(&m->mu);
        return 1;
    }
    if (m->owner_tid == 0) {
        m->owner_tid = tid;
        m->recursion = 1;
        nc_mutex_unlock(&m->mu);
        return 1;
    }
    if (timeout_ms == 0) {
        nc_mutex_unlock(&m->mu);
        return 0;
    }

    netcrane_gc_enter_safe();
    if (timeout_ms < 0) {
        while (m->owner_tid != 0) {
            nc_cond_wait(&m->lock_cv, &m->mu);
        }
    } else {
#if defined(_WIN32)
        uint64_t deadline = nc_now_ms_for_wait() + (uint64_t)timeout_ms;
        while (m->owner_tid != 0) {
            if (nc_cond_timedwait_ms(&m->lock_cv, &m->mu, deadline) == ETIMEDOUT) break;
        }
#else
        struct timespec abs_ts;
        nc_make_abs_deadline(timeout_ms, &abs_ts);
        while (m->owner_tid != 0) {
            if (nc_cond_timedwait_ts(&m->lock_cv, &m->mu, &abs_ts) == ETIMEDOUT) break;
        }
#endif
    }
    int32_t acquired = 0;
    if (m->owner_tid == 0) {
        m->owner_tid = tid;
        m->recursion = 1;
        acquired = 1;
    }
    nc_mutex_unlock(&m->mu);
    netcrane_gc_leave_safe();
    return acquired;
}

int32_t netcrane_monitor_exit(int64_t handle)
{
    if (handle == 0) return 0;
    NcMonitor *m = (NcMonitor *)(uintptr_t)handle;
    int32_t tid = netcrane_thread_current_id();

    nc_mutex_lock(&m->mu);
    if (m->owner_tid != tid || m->recursion <= 0) {
        nc_mutex_unlock(&m->mu);
        return 0;
    }
    if (--m->recursion == 0) {
        m->owner_tid = 0;
        nc_cond_signal(&m->lock_cv);
    }
    nc_mutex_unlock(&m->mu);
    return 1;
}

int32_t netcrane_monitor_is_entered(int64_t handle)
{
    if (handle == 0) return 0;
    NcMonitor *m = (NcMonitor *)(uintptr_t)handle;
    int32_t tid = netcrane_thread_current_id();

    nc_mutex_lock(&m->mu);
    int32_t entered = (m->owner_tid == tid && m->recursion > 0) ? 1 : 0;
    nc_mutex_unlock(&m->mu);
    return entered;
}

int32_t netcrane_monitor_wait(int64_t handle, int32_t timeout_ms)
{
    if (handle == 0) return -1;
    NcMonitor *m = (NcMonitor *)(uintptr_t)handle;
    int32_t tid = netcrane_thread_current_id();

    nc_mutex_lock(&m->mu);
    if (m->owner_tid != tid || m->recursion <= 0) {
        nc_mutex_unlock(&m->mu);
        return -1;
    }
    int32_t saved_rec = m->recursion;
    m->owner_tid = 0;
    m->recursion = 0;
    nc_cond_signal(&m->lock_cv);

    netcrane_gc_enter_safe();
    int32_t pulsed = 0;
    if (timeout_ms < 0) {
        nc_cond_wait(&m->wait_cv, &m->mu);
        pulsed = 1;
    } else if (timeout_ms > 0) {
#if defined(_WIN32)
        uint64_t deadline = nc_now_ms_for_wait() + (uint64_t)timeout_ms;
        pulsed = (nc_cond_timedwait_ms(&m->wait_cv, &m->mu, deadline) == 0) ? 1 : 0;
#else
        struct timespec abs_ts;
        nc_make_abs_deadline(timeout_ms, &abs_ts);
        pulsed = (nc_cond_timedwait_ts(&m->wait_cv, &m->mu, &abs_ts) == 0) ? 1 : 0;
#endif
    }
    // Re-acquire monitor before returning to managed caller
    while (m->owner_tid != 0) {
        nc_cond_wait(&m->lock_cv, &m->mu);
    }
    m->owner_tid = tid;
    m->recursion = saved_rec;
    nc_mutex_unlock(&m->mu);
    netcrane_gc_leave_safe();
    return pulsed;
}

int32_t netcrane_monitor_pulse(int64_t handle)
{
    if (handle == 0) return 0;
    NcMonitor *m = (NcMonitor *)(uintptr_t)handle;
    int32_t tid = netcrane_thread_current_id();

    nc_mutex_lock(&m->mu);
    if (m->owner_tid != tid || m->recursion <= 0) {
        nc_mutex_unlock(&m->mu);
        return 0;
    }
    nc_cond_signal(&m->wait_cv);
    nc_mutex_unlock(&m->mu);
    return 1;
}

int32_t netcrane_monitor_pulse_all(int64_t handle)
{
    if (handle == 0) return 0;
    NcMonitor *m = (NcMonitor *)(uintptr_t)handle;
    int32_t tid = netcrane_thread_current_id();

    nc_mutex_lock(&m->mu);
    if (m->owner_tid != tid || m->recursion <= 0) {
        nc_mutex_unlock(&m->mu);
        return 0;
    }
    nc_cond_broadcast(&m->wait_cv);
    nc_mutex_unlock(&m->mu);
    return 1;
}

// ============================================================================
// Thread-Safe Static Constructor (.cctor) Guard (ECMA-335 re-entrant + STW-safe)
// ============================================================================

typedef struct NcActiveCctor {
    volatile int32_t *state;
    int32_t owner_tid;
    struct NcActiveCctor *next;
} NcActiveCctor;

static nc_mutex_t g_cctor_mu;
static nc_cond_t g_cctor_cv;
static NcActiveCctor *g_active_cctors = NULL;

void netcrane_cctor_run(volatile int32_t *state, void (*cctor_fn)(void))
{
    if (__atomic_load_n(state, __ATOMIC_ACQUIRE) == 2) return;
    int32_t tid = netcrane_thread_current_id();

    nc_mutex_lock(&g_cctor_mu);
    for (;;) {
        int32_t s = __atomic_load_n(state, __ATOMIC_ACQUIRE);
        if (s == 2) {
            nc_mutex_unlock(&g_cctor_mu);
            return;
        }
        if (s == 0) {
            __atomic_store_n(state, 1, __ATOMIC_RELEASE);
            break;
        }
        // State == 1 (in progress): allow re-entrant access on the owning thread per ECMA-335
        for (NcActiveCctor *cur = g_active_cctors; cur != NULL; cur = cur->next) {
            if (cur->state == state && cur->owner_tid == tid) {
                nc_mutex_unlock(&g_cctor_mu);
                return;
            }
        }
        // Another thread is initializing this type: enter GC-safe state while waiting
        netcrane_gc_enter_safe();
        nc_cond_wait(&g_cctor_cv, &g_cctor_mu);
        nc_mutex_unlock(&g_cctor_mu);
        netcrane_gc_leave_safe();
        nc_mutex_lock(&g_cctor_mu);
    }

    NcActiveCctor node;
    node.state = state;
    node.owner_tid = tid;
    node.next = g_active_cctors;
    g_active_cctors = &node;
    nc_mutex_unlock(&g_cctor_mu);

    cctor_fn();

    nc_mutex_lock(&g_cctor_mu);
    NcActiveCctor **link = &g_active_cctors;
    while (*link != NULL) {
        if (*link == &node) {
            *link = node.next;
            break;
        }
        link = &(*link)->next;
    }
    __atomic_store_n(state, 2, __ATOMIC_RELEASE);
    nc_cond_broadcast(&g_cctor_cv);
    nc_mutex_unlock(&g_cctor_mu);
}

// ============================================================================
// OS errno & thread-local P/Invoke last error helpers
// ============================================================================

static NC_THREAD_LOCAL int32_t g_tls_last_pinvoke_error = 0;

int32_t netcrane_get_errno(void)
{
#if defined(_WIN32)
    return (int32_t)GetLastError();
#else
    return (int32_t)errno;
#endif
}

void netcrane_set_errno(int32_t value)
{
#if defined(_WIN32)
    SetLastError((DWORD)value);
#else
    errno = (int)value;
#endif
}

int32_t netcrane_get_last_pinvoke_error(void)
{
    return g_tls_last_pinvoke_error;
}

void netcrane_set_last_pinvoke_error(int32_t value)
{
    g_tls_last_pinvoke_error = value;
}

int32_t netcrane_getpid(void)
{
#if defined(_WIN32)
    return (int32_t)GetCurrentProcessId();
#else
    return (int32_t)getpid();
#endif
}

// ============================================================================
// Native Entry Point
// ============================================================================

#ifndef _WIN32
__attribute__((weak))
#endif
int main(int argc, char **argv)
{
    g_tls_thread_id = 1;
    nc_mutex_init(&g_cctor_mu);
    nc_cond_init(&g_cctor_cv);
    g_argc = argc;
    g_argv = argv;
    int32_t rc = netcrane_managed_main();
    fflush(NULL);
    return (int)rc;
}
