// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

#include <stdint.h>
#include "native_target.h"

// Default fallback archive member when compiled module emits no finalizers.
uint32_t netwasm_managed_finalize(
    netwasm_reference_t object,
    uint32_t type_id)
{
    (void)object;
    (void)type_id;
    return 0;
}
