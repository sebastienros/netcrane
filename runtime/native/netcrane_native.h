// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

#ifndef NETCRANE_NATIVE_H
#define NETCRANE_NATIVE_H

#include <setjmp.h>
#include <stddef.h>
#include <stdint.h>
#include "native_target.h"

#ifdef __cplusplus
extern "C" {
#endif

// Exception handling unwind stack node (allocated in Cranelift stack slot only in functions with try blocks)
typedef struct NetCraneEhNode {
    struct NetCraneEhNode *prev;
    jmp_buf env;
    netwasm_address_t root_mark;
    netwasm_address_t value_cursor;
    uint32_t stack_trace_mark;
    uint32_t exception_frame_token;
} NetCraneEhNode;

// Called by compiled code around try regions:
// 1. Allocate stack slot of size netcrane_eh_node_size() (or 256 bytes, 16-byte aligned)
// 2. Call netcrane_eh_push(node) -> returns pointer to &node->env
// 3. Call _setjmp(env): 0 = try body, non-zero = exception landed!
// 4. On normal exit from try body, call netcrane_eh_pop(node)
void *netcrane_eh_push(NetCraneEhNode *node);
void netcrane_eh_pop(NetCraneEhNode *node);
uint32_t netcrane_eh_node_size(void);

// Throwing and propagating managed exceptions
_Noreturn void netcrane_throw(netwasm_reference_t exception);
_Noreturn void netcrane_rethrow(netwasm_reference_t exception);
_Noreturn void netcrane_rethrow_unwind(void);

// Memory & helper intrinsics
void netcrane_memzero(void *dst, size_t len);
void netcrane_memcopy(void *dst, const void *src, size_t len);
void netcrane_memmove(void *dst, const void *src, size_t len);
void netcrane_memset(void *dst, int32_t value, size_t len);

// Native POSIX platform bridge (called by NativePosixPlatform in CoreLib)
void netcrane_stdout_write(const uint8_t *bytes, int32_t length);
void netcrane_stderr_write(const uint8_t *bytes, int32_t length);
int32_t netcrane_stdin_read(uint8_t *buffer, int32_t length);
int32_t netcrane_isatty(int32_t fd);

int64_t netcrane_utc_now_ticks(void);
int64_t netcrane_monotonic_ns(void);
void netcrane_random_fill(uint8_t *buffer, int32_t length);
uint64_t netcrane_random_seed(void);

int32_t netcrane_argc(void);
int32_t netcrane_argv_at(int32_t index, uint8_t *buffer, int32_t capacity);
int32_t netcrane_env_count(void);
int32_t netcrane_env_at(int32_t index, uint8_t *buffer, int32_t capacity);
int32_t netcrane_getcwd(uint8_t *buffer, int32_t capacity);
_Noreturn void netcrane_exit(int32_t exit_code);
void netcrane_sleep_ns(uint64_t nanoseconds);

// POSIX FileSystem bridge
int32_t netcrane_fs_open(const uint8_t *path, int32_t path_len, int32_t flags, int32_t mode);
int32_t netcrane_fs_close(int32_t fd);
int64_t netcrane_fs_read(int32_t fd, uint8_t *buf, int32_t len);
int64_t netcrane_fs_write(int32_t fd, const uint8_t *buf, int32_t len);
int64_t netcrane_fs_seek(int32_t fd, int64_t offset, int32_t whence);
int32_t netcrane_fs_flush(int32_t fd);
int32_t netcrane_fs_ftruncate(int32_t fd, int64_t length);
int32_t netcrane_fs_stat(const uint8_t *path, int32_t path_len, int64_t *out_size, int32_t *out_kind, int64_t *out_mtime_ticks);
int32_t netcrane_fs_unlink(const uint8_t *path, int32_t path_len);
int32_t netcrane_fs_mkdir(const uint8_t *path, int32_t path_len);
int32_t netcrane_fs_rmdir(const uint8_t *path, int32_t path_len);
int32_t netcrane_fs_rename(const uint8_t *old_path, int32_t old_len, const uint8_t *new_path, int32_t new_len);
int32_t netcrane_fs_exists(const uint8_t *path, int32_t path_len);
int32_t netcrane_fs_listdir(const uint8_t *path, int32_t path_len, uint8_t *out_buf, int32_t cap);
int32_t netcrane_fs_readlink(const uint8_t *path, int32_t path_len, uint8_t *out_buf, int32_t cap);
int32_t netcrane_fs_symlink(const uint8_t *path, int32_t path_len, const uint8_t *target, int32_t target_len);
int32_t netcrane_fs_settimes(const uint8_t *path, int32_t path_len, int32_t set_atime, int64_t atime_ticks, int32_t set_mtime, int64_t mtime_ticks);

// Cooperative GC threading hooks (implemented in native_runtime.c)
extern volatile int32_t netcrane_gc_stop_requested;
void netcrane_gc_enable_multithreading(void);
void netcrane_gc_thread_attach(void);
void netcrane_gc_thread_detach(void);
void netcrane_gc_enter_safe(void);
void netcrane_gc_leave_safe(void);
void netcrane_gc_safepoint_slow(void);

// OS Threading & Recursive Monitor primitives
int32_t netcrane_thread_current_id(void);
int64_t netcrane_thread_start(void (*trampoline)(int64_t), int64_t handle);
int32_t netcrane_thread_join(int64_t os_handle, int32_t timeout_ms);
void netcrane_thread_close_handle(int64_t os_handle);
int32_t netcrane_thread_yield(void);

int64_t netcrane_monitor_create(void);
void netcrane_monitor_destroy(int64_t handle);
int32_t netcrane_monitor_enter(int64_t handle, int32_t timeout_ms);
int32_t netcrane_monitor_exit(int64_t handle);
int32_t netcrane_monitor_is_entered(int64_t handle);
int32_t netcrane_monitor_wait(int64_t handle, int32_t timeout_ms);
int32_t netcrane_monitor_pulse(int64_t handle);
int32_t netcrane_monitor_pulse_all(int64_t handle);

// Thread-safe static constructor (.cctor) guard
void netcrane_cctor_run(volatile int32_t *state, void (*cctor_fn)(void));

// OS errno and thread-local P/Invoke last error helpers
int32_t netcrane_get_errno(void);
void netcrane_set_errno(int32_t value);
int32_t netcrane_get_last_pinvoke_error(void);
void netcrane_set_last_pinvoke_error(int32_t value);
int32_t netcrane_getpid(void);

// Native runtime entry point implemented by the compiled application object
extern int32_t netcrane_managed_main(void);

#ifdef __cplusplus
}
#endif

#endif
