// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: MIT

#ifndef NETWASM_RUNTIME_STANDARD_OUTPUT_H
#define NETWASM_RUNTIME_STANDARD_OUTPUT_H

#include <stddef.h>
#ifdef _WIN32
#include <stdint.h>
typedef ptrdiff_t ssize_t;
typedef int64_t off_t;
struct iovec {
    void *iov_base;
    size_t iov_len;
};
#else
#include <sys/types.h>
#include <sys/uio.h>
#endif

ssize_t runtime_write_standard_output(int descriptor, const void *contents, size_t length);
ssize_t runtime_write_standard_output_vectors(int descriptor, const struct iovec *vectors, int count);
int runtime_close_standard_output(int descriptor);
off_t runtime_seek_standard_output(int descriptor, off_t offset, int whence);

#endif
