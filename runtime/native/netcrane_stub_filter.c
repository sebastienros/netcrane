// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

#include <stdint.h>
#include "native_target.h"

// Default fallback archive member when compiled module emits no filter funclets.
uint32_t netwasm_evaluate_filter(
    uint32_t funclet_id,
    netwasm_reference_t exception,
    netwasm_address_t environment)
{
    (void)funclet_id;
    (void)exception;
    (void)environment;
    return 0;
}
