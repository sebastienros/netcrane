// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Text;
using NetCrane.Frontend.Analysis;
using NetCrane.Frontend.IR;
using NetCrane.Frontend.Layout;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Lowering;

public enum GcKind
{
    Compact,
    NetWasm,
    NetWasmGen,
    Bump
}

public sealed class CompilationContext
{
    public AssemblyUniverse Universe { get; }
    public ClosedWorld World { get; }
    public TargetLayoutEngine Layout { get; }
    public RuntimeTypeTableBuilder.BuiltTypeTable TypeTable { get; }
    public NcirModule Module { get; }
    public GcKind Gc { get; }
    public bool EmitWriteBarriers => Gc == GcKind.NetWasmGen;
    public bool HasInlineAllocationRuns => !World.IsMultithreaded && Gc is GcKind.NetWasm or GcKind.NetWasmGen or GcKind.Compact;
    /// <summary>Memoized safepoint-free IL inliner depth: -1 = not inlinable, 0..3 = required nesting depth.</summary>
    public Dictionary<MethodDesc, int> InlineDepthCache { get; } = new();
    /// <summary>Memoized non-escaping parameter analysis cache for EscapeAnalyzer.</summary>
    public Dictionary<(MethodDesc Method, int ArgIndex), bool> NonEscapingParamCache { get; } = new();
    /// <summary>Closed-world methods proven never to trigger GC on any returning path.</summary>
    public HashSet<MethodDesc> NoGcMethods { get; }
    /// <summary>Count of stack-allocated objects lowered by EscapeAnalyzer across this compilation.</summary>
    public int StackAllocatedObjectCount { get; set; }
    /// <summary>Canonical shared generics plan (__Canon) merging reference-type generic instantiations.</summary>
    public CanonicalGenericsPlan CanonicalGenerics { get; }

    private readonly Dictionary<string, string> _stringSymbols = new(StringComparer.Ordinal);
    private readonly Dictionary<FieldDesc, string> _staticFieldSymbols = new();
    private readonly Dictionary<DefinedTypeDesc, string> _cctorGuardSymbols = new();
    private readonly Dictionary<MethodDesc, string> _dispatchStubSymbols = new();
    private readonly Dictionary<MethodDesc, int> _vtableSlots = new();
    private readonly List<MethodDesc> _vtableSlotMethods = new();
    private readonly Dictionary<int, HashSet<int>> _vtableUsedSlotsByType = new();
    private int _vtableColoredSlotCount;
    private readonly Dictionary<MethodDesc, string> _unboxThunkSymbols = new();
    private readonly Dictionary<MethodDesc, string> _delegateTrampolineSymbols = new();
    private readonly Dictionary<string, string> _coldThrowHelpers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedStaticFieldData = new(StringComparer.Ordinal);
    private readonly Dictionary<MethodDesc, int> _stackTraceMethodIds = new();
    private readonly List<(int Id, string DisplayName)> _stackTraceEntries = new();

    public int VTableSlotCount => _vtableColoredSlotCount;
    public int StackTraceMethodCount => _stackTraceEntries.Count;

    public const string TypeTableSymbol = "nc_runtime_type_table";
    public const string StaticTypeObjectsSymbol = "nc_static_type_objects";
    public const string DelegateTableSymbol = "nc_delegate_trampolines";
    public const string VTableByTypeSymbol = "nc_vtable_by_type";
    public const string GenericDictByTypeSymbol = "nc_generic_dict_by_type";
    public const string StackTraceCharsSymbol = "nc_stack_trace_chars";
    public const string StackTraceTableSymbol = "nc_stack_trace_table";
    public const string PreallocatedOomSymbol = "nc_preallocated_oom";

    public static string SetjmpSymbolName =>
        OperatingSystem.IsWindows() &&
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? "__intrinsic_setjmpex"
            : "_setjmp";

    public CompilationContext(
        AssemblyUniverse universe,
        ClosedWorld world,
        TargetLayoutEngine layout,
        RuntimeTypeTableBuilder.BuiltTypeTable typeTable,
        GcKind gc,
        string optLevel)
    {
        Universe = universe;
        World = world;
        Layout = layout;
        TypeTable = typeTable;
        Gc = gc;
        Module = new NcirModule { PointerSize = 8, OptLevel = optLevel };

        DeclareRuntimeExterns();
        NoGcMethods = SafepointAnalyzer.ComputeNoGcMethods(this);
        CanonicalGenerics = CanonicalGenericsPass.Build(Universe, World, Layout, Gc);
    }

    public string GetMethodSymbol(MethodDesc method) => CanonicalGenerics.GetMethodSymbol(method);

    public int GetOrAssignStackTraceMethodId(MethodDesc method)
    {
        if (!World.NeedsStackTraces) return 0;
        if (_stackTraceMethodIds.TryGetValue(method, out int id)) return id;
        id = _stackTraceEntries.Count + 1;
        _stackTraceMethodIds[method] = id;
        string display = $"{method.DeclaringType.FullName}.{method.Name}()";
        _stackTraceEntries.Add((id, display));
        return id;
    }

    /// <summary>
    /// Inline 6-instruction generational card-table write barrier (matches reference_cards.h on 64-bit).
    /// </summary>
    public static void EmitInlineWriteBarrier(CompilationContext ctx, NcirFunction fn, uint addr)
    {
        if (!ctx.EmitWriteBarriers) return;
        // leaf = netwasm_gc_card_sink + netwasm_gc_card_directory[(addr >> 22) & 16383]
        // *(uint8_t*)(leaf + ((addr >> 8) & 16383)) = 1
        uint dirIdx = fn.BinOp("band", fn.BinOp("u_shr", addr, fn.Icon(NcirType.Ptr, 22)), fn.Icon(NcirType.Ptr, 16383));
        uint dirOff = fn.BinOp("ishl", dirIdx, fn.Icon(NcirType.Ptr, 3));
        uint dirEntry = fn.Load(NcirType.Ptr, fn.BinOp("i_add", fn.GlobalAddr("netwasm_gc_card_directory"), dirOff), 0, NcirMemFlags.NoTrap);
        uint leaf = fn.BinOp("i_add", fn.GlobalAddr("netwasm_gc_card_sink"), dirEntry);
        uint cardIdx = fn.BinOp("band", fn.BinOp("u_shr", addr, fn.Icon(NcirType.Ptr, 8)), fn.Icon(NcirType.Ptr, 16383));
        uint cardPtr = fn.BinOp("i_add", leaf, cardIdx);
        fn.Store8(fn.Icon(NcirType.I32, 1), cardPtr, 0, NcirMemFlags.NoTrap);
    }

    public int GetTypeId(TypeDesc t)
    {
        if (TypeTable.TypeIds.TryGetValue(t, out int id)) return id;
        throw new InvalidOperationException($"Type '{t.FullName}' has no assigned runtime TypeId");
    }

    public int TryGetTypeId(TypeDesc t) => TypeTable.TypeIds.TryGetValue(t, out int id) ? id : 0;

    public static NcirType ToNcirScalarType(TypeDesc t)
    {
        if (t.IsByRef || t.IsPointer || t.IsReferenceType || t.IsStruct) return NcirType.Ptr;
        PrimitiveKind pk = t is DefinedTypeDesc dt && dt.IsEnum ? dt.EnumUnderlyingType!.Primitive : t.Primitive;
        return pk switch
        {
            PrimitiveKind.Boolean or PrimitiveKind.Char or PrimitiveKind.SByte or PrimitiveKind.Byte
                or PrimitiveKind.Int16 or PrimitiveKind.UInt16 or PrimitiveKind.Int32 or PrimitiveKind.UInt32 => NcirType.I32,
            PrimitiveKind.Int64 or PrimitiveKind.UInt64 => NcirType.I64,
            PrimitiveKind.Single => NcirType.F32,
            PrimitiveKind.Double => NcirType.F64,
            PrimitiveKind.IntPtr or PrimitiveKind.UIntPtr => NcirType.Ptr,
            _ => NcirType.Ptr
        };
    }

    public static NcirType ToPInvokeNcirType(TypeDesc t)
    {
        if (t.IsByRef || t.IsPointer || t.IsReferenceType || t.IsStruct) return NcirType.Ptr;
        PrimitiveKind pk = t is DefinedTypeDesc dt && dt.IsEnum ? dt.EnumUnderlyingType!.Primitive : t.Primitive;
        return pk switch
        {
            PrimitiveKind.Boolean or PrimitiveKind.SByte or PrimitiveKind.Byte => NcirType.I8,
            PrimitiveKind.Char or PrimitiveKind.Int16 or PrimitiveKind.UInt16 => NcirType.I16,
            PrimitiveKind.Int32 or PrimitiveKind.UInt32 => NcirType.I32,
            PrimitiveKind.Int64 or PrimitiveKind.UInt64 => NcirType.I64,
            PrimitiveKind.Single => NcirType.F32,
            PrimitiveKind.Double => NcirType.F64,
            PrimitiveKind.IntPtr or PrimitiveKind.UIntPtr => NcirType.Ptr,
            _ => NcirType.Ptr
        };
    }

    public (NcirType[] Params, NcirType[] Returns) GetManagedSignature(MethodDesc m)
    {
        var ps = new List<NcirType>();
        if (m.HasThis) ps.Add(NcirType.Ptr);
        foreach (var p in m.ParamTypes) ps.Add(ToNcirScalarType(p));
        if (CanonicalGenerics.NeedsExplicitDictParam(m))
        {
            ps.Add(NcirType.Ptr); // hidden canonical generic dictionary pointer
        }
        if (m.ReturnType.IsStruct)
        {
            ps.Add(NcirType.Ptr); // hidden sret pointer
            return (ps.ToArray(), Array.Empty<NcirType>());
        }
        if (m.ReturnType.Primitive == PrimitiveKind.Void)
        {
            return (ps.ToArray(), Array.Empty<NcirType>());
        }
        return (ps.ToArray(), new[] { ToNcirScalarType(m.ReturnType) });
    }

    public HashSet<string> ReferencedPInvokeModules { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool EnsurePInvokeExtern(MethodDesc m)
    {
        if (!string.IsNullOrEmpty(m.DllImportModule))
            ReferencedPInvokeModules.Add(m.DllImportModule);
        string entry = m.DllImportEntryPoint!;
        var ps = m.ParamTypes.Select(ToPInvokeNcirType).ToArray();
        var rets = m.ReturnType.Primitive == PrimitiveKind.Void || m.ReturnType.IsStruct
            ? Array.Empty<NcirType>()
            : new[] { ToPInvokeNcirType(m.ReturnType) };
        if (Module.ExternFuncs.TryGetValue(entry, out var existing))
        {
            return existing.Params.SequenceEqual(ps) && existing.Returns.SequenceEqual(rets);
        }
        Module.DeclareExtern(entry, ps, rets);
        return true;
    }

    private void DeclareRuntimeExterns()
    {
        // NetWasm native_runtime.c exports
        Module.DeclareExtern("initialize", new[] { NcirType.Ptr, NcirType.I32, NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("initialize_finalization", Array.Empty<NcirType>(), Array.Empty<NcirType>());
        Module.DeclareExtern("register_types", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("register_string_type", new[] { NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("register_static_root", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("register_type_objects", new[] { NcirType.Ptr, NcirType.I32, NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("get_type_object", new[] { NcirType.I32, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("type_base_id", new[] { NcirType.I32 }, new[] { NcirType.I32 });
        Module.DeclareExtern("type_is_assignable", new[] { NcirType.I32, NcirType.I32 }, new[] { NcirType.I32 });
        Module.DeclareExtern("is_assignable", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.I32 });
        Module.DeclareExtern("is_unbox_compatible", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.I32 });

        // Pay-for-play stack trace hooks (emitted only when World.NeedsStackTraces is true)
        Module.DeclareExtern("stack_trace_initialize", new[] { NcirType.I32, NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("stack_trace_register_symbol", new[] { NcirType.I32, NcirType.Ptr, NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("stack_trace_frame_enter", new[] { NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("stack_trace_frame_leave", new[] { NcirType.I32 }, Array.Empty<NcirType>());

        // GC root & value frames
        Module.DeclareExtern("root_frame_enter", new[] { NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("root_frame_leave", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("exception_cell_enter", new[] { NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("exception_cell_leave", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("value_frame_enter", new[] { NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("value_frame_enter_mapped", new[] { NcirType.Ptr, NcirType.I32, NcirType.I64 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("value_frame_leave", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("value_frame_leave_mapped", new[] { NcirType.Ptr }, Array.Empty<NcirType>());

        // Allocations & inline GC fast-path globals
        Module.DeclareExtern("allocate", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("allocate_object", new[] { NcirType.Ptr, NcirType.I32, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("allocate_object_fallback", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("allocate_finalizable", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExternData("root_frame_arena", writable: true);
        if (HasInlineAllocationRuns)
        {
            Module.DeclareExternData("collector_allocation_runs", writable: true);
        }
        if (World.IsMultithreaded)
        {
            Module.DeclareExternData("netcrane_gc_stop_requested", writable: true);
            Module.DeclareExtern("netcrane_gc_safepoint_slow", Array.Empty<NcirType>(), Array.Empty<NcirType>());
            Module.DeclareExtern("netcrane_thread_start", new[] { NcirType.Ptr, NcirType.I64 }, new[] { NcirType.I64 });
            Module.DeclareExtern("netcrane_cctor_run", new[] { NcirType.Ptr, NcirType.Ptr }, Array.Empty<NcirType>());
        }
        if (EmitWriteBarriers)
        {
            Module.DeclareExternData("netwasm_gc_card_directory", writable: true);
            Module.DeclareExternData("netwasm_gc_card_sink", writable: true);
        }
        Module.DeclareExtern("allocate_string", new[] { NcirType.I32, NcirType.I32, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("allocate_reference_array", new[] { NcirType.I32, NcirType.I32, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("allocate_value_array", new[] { NcirType.I32, NcirType.I32, NcirType.I32, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("allocate_uninitialized_value_array", new[] { NcirType.I32, NcirType.I32, NcirType.I32, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("allocate_rectangular_array", new[] { NcirType.I32, NcirType.Ptr, NcirType.I32, NcirType.I32, NcirType.I32, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("boxed_value_clone", new[] { NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("object_contains_references", new[] { NcirType.Ptr }, new[] { NcirType.I32 });
        Module.DeclareExtern("object_clone", new[] { NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("object_identity_hash", new[] { NcirType.Ptr }, new[] { NcirType.I32 });
        Module.DeclareExtern("runtime_helpers_equals", new[] { NcirType.Ptr, NcirType.Ptr }, new[] { NcirType.I32 });
        Module.DeclareExtern("value_type_hash_code", new[] { NcirType.Ptr }, new[] { NcirType.I32 });
        Module.DeclareExtern("netcrane_get_errno", Array.Empty<NcirType>(), new[] { NcirType.I32 });
        Module.DeclareExtern("netcrane_set_errno", new[] { NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("netcrane_set_last_pinvoke_error", new[] { NcirType.I32 }, Array.Empty<NcirType>());

        // Array helpers
        Module.DeclareExtern("array_copy", new[] { NcirType.Ptr, NcirType.I32, NcirType.Ptr, NcirType.I32, NcirType.I32 }, new[] { NcirType.I32 });
        Module.DeclareExtern("array_clear", new[] { NcirType.Ptr, NcirType.I32, NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("array_clone", new[] { NcirType.Ptr, NcirType.I32, NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("array_rank", new[] { NcirType.Ptr }, new[] { NcirType.I32 });
        Module.DeclareExtern("array_get_length", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.I32 });
        Module.DeclareExtern("array_get_lower_bound", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.I32 });
        Module.DeclareExtern("array_get_value", new[] { NcirType.Ptr, NcirType.I32, NcirType.I32, NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("array_set_value", new[] { NcirType.Ptr, NcirType.I32, NcirType.Ptr, NcirType.I32, NcirType.Ptr }, new[] { NcirType.I32 });

        // GC & Handles & Write Barriers & Finalization
        Module.DeclareExtern("collect", Array.Empty<NcirType>(), Array.Empty<NcirType>());
        Module.DeclareExtern("gc_collect_young", Array.Empty<NcirType>(), Array.Empty<NcirType>());
        Module.DeclareExtern("gc_object_generation", new[] { NcirType.Ptr }, new[] { NcirType.I32 });
        Module.DeclareExtern("gc_get_metric", new[] { NcirType.I32 }, new[] { NcirType.I64 });
        Module.DeclareExtern("gc_metric_is_supported", new[] { NcirType.I32 }, new[] { NcirType.I32 });
        Module.DeclareExtern("record_reference_write", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("record_reference_writes", new[] { NcirType.Ptr, NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("suppress_finalize", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("reregister_for_finalize", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("gc_wait_for_pending_finalizers", Array.Empty<NcirType>(), Array.Empty<NcirType>());
        Module.DeclareExtern("finalizer_safepoint", Array.Empty<NcirType>(), new[] { NcirType.I32 });

        Module.DeclareExtern("weak_handle_new", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.I32 });
        Module.DeclareExtern("weak_handle_get", new[] { NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("weak_handle_set", new[] { NcirType.I32, NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("weak_handle_release", new[] { NcirType.I32 }, Array.Empty<NcirType>());

        Module.DeclareExtern("gc_handle_new", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.I32 });
        Module.DeclareExtern("gc_handle_get", new[] { NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("gc_handle_set", new[] { NcirType.I32, NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("gc_handle_release", new[] { NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("gc_handle_address", new[] { NcirType.I32 }, new[] { NcirType.Ptr });

        Module.DeclareExtern("ephemeron_handle_new", new[] { NcirType.Ptr, NcirType.Ptr }, new[] { NcirType.I32 });
        Module.DeclareExtern("ephemeron_handle_get_key", new[] { NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("ephemeron_handle_get_value", new[] { NcirType.I32 }, new[] { NcirType.Ptr });
        Module.DeclareExtern("ephemeron_handle_set_value", new[] { NcirType.I32, NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("ephemeron_handle_set_target_to_null", new[] { NcirType.I32 }, Array.Empty<NcirType>());
        Module.DeclareExtern("ephemeron_handle_release", new[] { NcirType.I32 }, Array.Empty<NcirType>());

        Module.DeclareExtern("native_alloc", new[] { NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("native_realloc", new[] { NcirType.Ptr, NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("native_free", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("native_aligned_alloc", new[] { NcirType.Ptr, NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("native_aligned_realloc", new[] { NcirType.Ptr, NcirType.Ptr, NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("native_aligned_free", new[] { NcirType.Ptr }, Array.Empty<NcirType>());

        // Exception runtime & NetCrane native EH unwind bridge
        Module.DeclareExtern("exception_get_active", Array.Empty<NcirType>(), new[] { NcirType.Ptr });
        Module.DeclareExtern("exception_clear_active", Array.Empty<NcirType>(), Array.Empty<NcirType>());
        Module.DeclareExtern("end_catch", Array.Empty<NcirType>(), Array.Empty<NcirType>());
        Module.DeclareExtern("report_dispatch_miss", Array.Empty<NcirType>(), Array.Empty<NcirType>());

        Module.DeclareExtern("netcrane_eh_push", new[] { NcirType.Ptr }, new[] { NcirType.Ptr });
        Module.DeclareExtern("netcrane_eh_pop", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        if (OperatingSystem.IsWindows())
            Module.DeclareExtern(SetjmpSymbolName, new[] { NcirType.Ptr, NcirType.Ptr }, new[] { NcirType.I32 });
        else
            Module.DeclareExtern(SetjmpSymbolName, new[] { NcirType.Ptr }, new[] { NcirType.I32 });
        Module.DeclareExtern("netcrane_throw", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("netcrane_rethrow", new[] { NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("netcrane_rethrow_unwind", Array.Empty<NcirType>(), Array.Empty<NcirType>());
        Module.DeclareExtern("netcrane_memmove", new[] { NcirType.Ptr, NcirType.Ptr, NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("netcrane_memzero", new[] { NcirType.Ptr, NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("netcrane_init_array", new[] { NcirType.Ptr, NcirType.Ptr }, Array.Empty<NcirType>());
        Module.DeclareExtern("runtime_random_seed", Array.Empty<NcirType>(), new[] { NcirType.I64 });

        // libm for float remainder %
        Module.DeclareExtern("fmod", new[] { NcirType.F64, NcirType.F64 }, new[] { NcirType.F64 });
        Module.DeclareExtern("fmodf", new[] { NcirType.F32, NcirType.F32 }, new[] { NcirType.F32 });
    }

    public string InternStringLiteral(string value)
    {
        if (_stringSymbols.TryGetValue(value, out var sym)) return sym;
        sym = $"nc_str_{_stringSymbols.Count}";
        _stringSymbols[value] = sym;

        // Exact NetWasm string object layout:
        // [0..3]: stringTypeId (u32), [4..7]: 0 (u32), [8..11]: length (u32), [12..]: UTF-16 chars + NUL
        int byteLen = TargetLayoutEngine.AlignUp(
            TargetLayoutEngine.StringDataOffset + (value.Length + 1) * 2, 8);
        var bytes = new byte[byteLen];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), (uint)GetTypeId(Universe.StringType));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(TargetLayoutEngine.StringLengthOffset, 4), (uint)value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(TargetLayoutEngine.StringDataOffset + i * 2, 2), value[i]);
        }

        Module.AddData(new NcirDataObject
        {
            Name = sym,
            Writable = false,
            Align = 8,
            Bytes = bytes
        });
        return sym;
    }

    public string EnsureStaticField(FieldDesc field)
    {
        if (_staticFieldSymbols.TryGetValue(field, out var sym)) return sym;
        sym = field.StaticSymbolName;
        _staticFieldSymbols[field] = sym;

        if (_emittedStaticFieldData.Add(sym))
        {
            var fl = Layout.GetLayout(field.FieldType);
            int sz = Math.Max(8, TargetLayoutEngine.AlignUp(fl.StorageSize, 8));
            if (field.HasFieldRva && field.FieldRva != 0)
            {
                var sec = field.Assembly.PeReader.GetSectionData(field.FieldRva);
                var init = new byte[Math.Max(sz, fl.StorageSize)];
                int copyLen = Math.Min(fl.StorageSize, sec.Length);
                if (copyLen > 0)
                {
                    var bytes = sec.GetReader(0, copyLen).ReadBytes(copyLen);
                    Array.Copy(bytes, init, copyLen);
                }
                Module.AddData(new NcirDataObject
                {
                    Name = sym,
                    Writable = true,
                    Align = 8,
                    Bytes = init
                });
            }
            else
            {
                Module.AddData(new NcirDataObject
                {
                    Name = sym,
                    Writable = true,
                    Align = 8,
                    ZeroSize = (ulong)sz
                });
            }
        }
        return sym;
    }

    private readonly Dictionary<FieldDesc, string> _fieldHandleDescSymbols = new();

    public string EnsureFieldHandleDescriptor(FieldDesc field)
    {
        if (_fieldHandleDescSymbols.TryGetValue(field, out var sym)) return sym;
        string dataSym = EnsureStaticField(field);
        sym = $"nc_fldh_{field.StaticSymbolName}";
        _fieldHandleDescSymbols[field] = sym;

        int byteLen = Layout.GetLayout(field.FieldType).StorageSize;
        var bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes.AsSpan(8, 8), (long)byteLen);
        var d = new NcirDataObject
        {
            Name = sym,
            Writable = false,
            Align = 8,
            Bytes = bytes
        };
        d.Relocs.Add(new NcirDataReloc(0, "data", dataSym));
        Module.AddData(d);
        return sym;
    }

    private bool _emittedTypeNameTable;
    private bool _emittedTypeFullNameTable;

    public string EnsureTypeNameTable()
    {
        const string sym = "nc_type_names_table";
        if (_emittedTypeNameTable) return sym;
        _emittedTypeNameTable = true;
        EmitTypeStringTable(sym, fullName: false);
        return sym;
    }

    public string EnsureTypeFullNameTable()
    {
        const string sym = "nc_type_fullnames_table";
        if (_emittedTypeFullNameTable) return sym;
        _emittedTypeFullNameTable = true;
        EmitTypeStringTable(sym, fullName: true);
        return sym;
    }

    private void EmitTypeStringTable(string sym, bool fullName)
    {
        int count = TypeTable.OrderedTypes.Count;
        var bytes = new byte[(count + 1) * 8];
        var d = new NcirDataObject
        {
            Name = sym,
            Writable = false,
            Align = 8,
            Bytes = bytes
        };
        string emptySym = InternStringLiteral("");
        d.Relocs.Add(new NcirDataReloc(0, "data", emptySym));
        for (int i = 0; i < count; i++)
        {
            var t = TypeTable.OrderedTypes[i];
            string s = fullName ? t.FullName : FormatTypeShortName(t);
            string strSym = InternStringLiteral(s);
            d.Relocs.Add(new NcirDataReloc((uint)((i + 1) * 8), "data", strSym));
        }
        Module.AddData(d);
    }

    private static string FormatTypeShortName(TypeDesc t) => t switch
    {
        DefinedTypeDesc dt => dt.Name,
        SzArrayTypeDesc sz => $"{FormatTypeShortName(sz.ElementType)}[]",
        MdArrayTypeDesc md => $"{FormatTypeShortName(md.ElementType)}[{new string(',', md.Rank - 1)}]",
        PointerTypeDesc p => $"{FormatTypeShortName(p.ElementType)}*",
        ByRefTypeDesc b => $"{FormatTypeShortName(b.ElementType)}&",
        _ => t.FullName
    };

    private readonly Dictionary<DefinedTypeDesc, string> _enumMetadataSymbols = new();
    private bool _emittedEnumMetadataTable;
    private bool _emittedSzArrayMetaByElem;

    public string EnsureEnumMetadata(DefinedTypeDesc enumType)
    {
        if (_enumMetadataSymbols.TryGetValue(enumType, out var existing)) return existing;
        int tid = GetTypeId(enumType);
        string metaSym = $"nc_enum_meta_{tid}";
        _enumMetadataSymbols[enumType] = metaSym;

        int tc = (enumType.EnumUnderlyingType?.Primitive ?? PrimitiveKind.Int32) switch
        {
            PrimitiveKind.SByte => 1,
            PrimitiveKind.Byte => 2,
            PrimitiveKind.Int16 => 3,
            PrimitiveKind.UInt16 => 4,
            PrimitiveKind.Int32 => 5,
            PrimitiveKind.UInt32 => 6,
            PrimitiveKind.Int64 => 7,
            PrimitiveKind.UInt64 => 8,
            PrimitiveKind.Char => 9,
            _ => 5
        };

        var r = enumType.Assembly.Reader;
        var td = r.GetTypeDefinition(enumType.Handle);
        bool hasFlags = false;
        foreach (var cah in td.GetCustomAttributes())
        {
            var ca = r.GetCustomAttribute(cah);
            if (ca.Constructor.Kind == HandleKind.MemberReference)
            {
                var mr = r.GetMemberReference((MemberReferenceHandle)ca.Constructor);
                if (mr.Parent.Kind == HandleKind.TypeReference)
                {
                    var tr = r.GetTypeReference((TypeReferenceHandle)mr.Parent);
                    if (r.GetString(tr.Name) == "FlagsAttribute" && r.GetString(tr.Namespace) == "System")
                    {
                        hasFlags = true;
                        break;
                    }
                }
                else if (mr.Parent.Kind == HandleKind.TypeDefinition)
                {
                    var atd = r.GetTypeDefinition((TypeDefinitionHandle)mr.Parent);
                    if (r.GetString(atd.Name) == "FlagsAttribute" && r.GetString(atd.Namespace) == "System")
                    {
                        hasFlags = true;
                        break;
                    }
                }
            }
            else if (ca.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var amd = r.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor);
                var atd = r.GetTypeDefinition(amd.GetDeclaringType());
                if (r.GetString(atd.Name) == "FlagsAttribute" && r.GetString(atd.Namespace) == "System")
                {
                    hasFlags = true;
                    break;
                }
            }
        }

        var entries = new List<(ulong Val, int Order, string Name)>();
        int order = 0;
        foreach (var fh in td.GetFields())
        {
            var fd = r.GetFieldDefinition(fh);
            if ((fd.Attributes & (FieldAttributes.Static | FieldAttributes.Literal)) != (FieldAttributes.Static | FieldAttributes.Literal))
                continue;
            var defVal = fd.GetDefaultValue();
            if (defVal.IsNil) continue;
            var c = r.GetConstant(defVal);
            var br = r.GetBlobReader(c.Value);
            ulong raw = c.TypeCode switch
            {
                ConstantTypeCode.SByte => (byte)br.ReadSByte(),
                ConstantTypeCode.Byte => br.ReadByte(),
                ConstantTypeCode.Int16 => (ushort)br.ReadInt16(),
                ConstantTypeCode.UInt16 => br.ReadUInt16(),
                ConstantTypeCode.Char => br.ReadChar(),
                ConstantTypeCode.Int32 => (uint)br.ReadInt32(),
                ConstantTypeCode.UInt32 => br.ReadUInt32(),
                ConstantTypeCode.Int64 => (ulong)br.ReadInt64(),
                ConstantTypeCode.UInt64 => br.ReadUInt64(),
                _ => 0UL
            };
            entries.Add((raw, order++, r.GetString(fd.Name)));
        }
        entries.Sort((a, b) =>
        {
            int cmp = a.Val.CompareTo(b.Val);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        var metaBytes = new byte[32];
        BinaryPrimitives.WriteInt32LittleEndian(metaBytes.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(metaBytes.AsSpan(4, 4), tc);
        BinaryPrimitives.WriteInt32LittleEndian(metaBytes.AsSpan(8, 4), (hasFlags ? 1 : 0) | 2 | 4);
        BinaryPrimitives.WriteInt32LittleEndian(metaBytes.AsSpan(12, 4), entries.Count);
        var metaObj = new NcirDataObject
        {
            Name = metaSym,
            Writable = false,
            Align = 8,
            Bytes = metaBytes
        };

        if (entries.Count > 0)
        {
            string valsSym = $"nc_enum_vals_{tid}";
            var valsBytes = new byte[entries.Count * 8];
            for (int i = 0; i < entries.Count; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(valsBytes.AsSpan(i * 8, 8), entries[i].Val);
            Module.AddData(new NcirDataObject
            {
                Name = valsSym,
                Writable = false,
                Align = 8,
                Bytes = valsBytes
            });

            string namesSym = $"nc_enum_names_{tid}";
            var namesObj = new NcirDataObject
            {
                Name = namesSym,
                Writable = false,
                Align = 8,
                Bytes = new byte[entries.Count * 8]
            };
            for (int i = 0; i < entries.Count; i++)
            {
                string strSym = InternStringLiteral(entries[i].Name);
                namesObj.Relocs.Add(new NcirDataReloc((uint)(i * 8), "data", strSym));
            }
            Module.AddData(namesObj);

            metaObj.Relocs.Add(new NcirDataReloc(16, "data", valsSym));
            metaObj.Relocs.Add(new NcirDataReloc(24, "data", namesSym));
        }

        Module.AddData(metaObj);
        return metaSym;
    }

    public string EnsureEnumMetadataTable()
    {
        const string sym = "nc_enum_meta_by_type";
        if (_emittedEnumMetadataTable) return sym;
        _emittedEnumMetadataTable = true;

        var tbl = new NcirDataObject
        {
            Name = sym,
            Writable = false,
            Align = 8,
            Bytes = new byte[TypeTable.Capacity * 8]
        };
        for (int i = 0; i < TypeTable.OrderedTypes.Count; i++)
        {
            if (TypeTable.OrderedTypes[i] is DefinedTypeDesc dt && dt.IsEnum && !dt.ContainsGenericParameters)
            {
                string metaSym = EnsureEnumMetadata(dt);
                tbl.Relocs.Add(new NcirDataReloc((uint)((i + 1) * 8), "data", metaSym));
            }
        }
        Module.AddData(tbl);
        return sym;
    }

    public string EnsureSzArrayMetaByElemTable()
    {
        const string sym = "nc_szarray_meta_by_elem";
        if (_emittedSzArrayMetaByElem) return sym;
        _emittedSzArrayMetaByElem = true;

        var bytes = new byte[TypeTable.Capacity * 8];
        for (int i = 0; i < TypeTable.OrderedTypes.Count; i++)
        {
            if (TypeTable.OrderedTypes[i] is SzArrayTypeDesc sz)
            {
                int elemTid = TryGetTypeId(sz.ElementType);
                if (elemTid <= 0 || elemTid >= TypeTable.Capacity) continue;
                int arrTid = i + 1;
                int elemSz = sz.ElementType.IsValueType ? Layout.GetLayout(sz.ElementType).StorageSize : 0;
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(elemTid * 8, 4), arrTid);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(elemTid * 8 + 4, 4), elemSz);
            }
        }
        Module.AddData(new NcirDataObject
        {
            Name = sym,
            Writable = false,
            Align = 8,
            Bytes = bytes
        });
        return sym;
    }

    public string? GetCctorGuardSymbol(DefinedTypeDesc dt)
    {
        if (!World.StaticConstructors.TryGetValue(dt, out var cctor)) return null;
        if (_cctorGuardSymbols.TryGetValue(dt, out var sym)) return sym;

        int tid = GetTypeId(dt);
        string flagSym = $"nc_cctor_flag_{tid}";
        sym = $"nc_cctor_guard_{tid}";
        _cctorGuardSymbols[dt] = sym;

        Module.AddData(new NcirDataObject { Name = flagSym, Writable = true, Align = 4, ZeroSize = 4 });

        var fn = new NcirFunction { Name = sym };
        var bEntry = fn.CreateBlock();
        var bRun = fn.CreateBlock();
        var bDone = fn.CreateBlock();

        fn.SwitchToBlock(bEntry);
        uint flagAddr = fn.GlobalAddr(flagSym);
        if (World.IsMultithreaded)
        {
            uint flagVal = fn.AtomicLoad(NcirType.I32, flagAddr);
            fn.BrIf(fn.ICmp("eq", flagVal, fn.Icon(NcirType.I32, 2)), bDone, bRun);

            fn.SwitchToBlock(bRun);
            fn.Call("netcrane_cctor_run", hasReturn: false, flagAddr, fn.FuncAddr(cctor.SymbolName));
            fn.Jump(bDone);
        }
        else
        {
            uint flagVal = fn.Load(NcirType.I32, flagAddr);
            fn.BrIf(flagVal, bDone, bRun);

            fn.SwitchToBlock(bRun);
            uint one = fn.Icon(NcirType.I32, 1);
            fn.Store(one, flagAddr);
            fn.Call(cctor.SymbolName, hasReturn: false);
            fn.Jump(bDone);
        }

        fn.SwitchToBlock(bDone);
        fn.Return();

        Module.Functions.Add(fn);
        return sym;
    }

    public string GetColdThrowHelper(string coreExceptionFullName)
    {
        if (_coldThrowHelpers.TryGetValue(coreExceptionFullName, out var sym)) return sym;
        sym = $"nc_throw_{coreExceptionFullName.Replace('.', '_')}";
        _coldThrowHelpers[coreExceptionFullName] = sym;

        var exType = Universe.TryResolveCoreType(coreExceptionFullName) ?? Universe.ExceptionType;
        int exTypeId = TryGetTypeId(exType);
        if (exTypeId == 0)
        {
            exType = Universe.ExceptionType;
            exTypeId = TryGetTypeId(exType);
            if (exTypeId == 0)
            {
                exType = Universe.ObjectType;
                exTypeId = GetTypeId(exType);
            }
        }
        var exLayout = Layout.GetLayout(exType);
        var ctor = Universe.GetDeclaredMethods(exType)
            .FirstOrDefault(m => m.IsConstructor && m.ParamTypes.Length == 0 && World.ReachableMethods.Contains(m));

        var fn = new NcirFunction { Name = sym };
        var b0 = fn.CreateBlock();
        fn.SwitchToBlock(b0);

        if (coreExceptionFullName == "System.OutOfMemoryException")
        {
            EnsurePreallocatedOom();
            uint oom = fn.GlobalAddr(PreallocatedOomSymbol);
            fn.Call("netcrane_throw", false, oom);
            fn.Trap(9);
        }
        else
        {
            uint rf = fn.Call("root_frame_enter", true, fn.Icon(NcirType.I32, 1))!.Value;
            fn.Store(fn.Icon(NcirType.Ptr, 0), rf);
            uint obj = fn.Call("allocate_object", true,
                fn.Icon(NcirType.Ptr, exLayout.ObjectSize),
                fn.Icon(NcirType.I32, exTypeId),
                fn.Icon(NcirType.I32, exLayout.ObjectRefBitmap.Any(b => b) ? 1 : 0))!.Value;
            fn.Store(obj, rf);
            if (ctor is not null)
            {
                fn.Call(ctor.SymbolName, false, obj);
            }
            uint excObj = fn.Load(NcirType.Ptr, rf);
            fn.Call("root_frame_leave", false, rf);
            fn.Call("netcrane_throw", false, excObj);
            fn.Trap(9);
        }

        Module.Functions.Add(fn);
        return sym;
    }

    private bool _emittedPreallocatedOom;

    private void EnsurePreallocatedOom()
    {
        if (_emittedPreallocatedOom) return;
        _emittedPreallocatedOom = true;
        var oomType = Universe.TryResolveCoreType("System.OutOfMemoryException") ?? Universe.ExceptionType;
        int oomTid = TryGetTypeId(oomType);
        if (oomTid == 0)
        {
            oomType = TryGetTypeId(Universe.ExceptionType) != 0 ? Universe.ExceptionType : Universe.ObjectType;
            oomTid = GetTypeId(oomType);
        }
        var oomLayout = Layout.GetLayout(oomType);
        var oomBytes = new byte[oomLayout.ObjectSize];
        BinaryPrimitives.WriteUInt32LittleEndian(oomBytes.AsSpan(0, 4), (uint)oomTid);
        Module.AddData(new NcirDataObject
        {
            Name = PreallocatedOomSymbol,
            Writable = true,
            Align = 8,
            Bytes = oomBytes
        });
    }

    private int _emittedStaticTypeObjectCount;

    public void EmitGlobalTablesAndStartup()
    {
        // 1. Packed RuntimeTypeTable
        Module.AddData(new NcirDataObject
        {
            Name = TypeTableSymbol,
            Writable = false,
            Align = 8,
            Bytes = TypeTable.TableBytes
        });

        // 2. Pay-for-play static RuntimeType objects: only emit for observed TypeTokenTypes when
        //    RuntimeType reflection/typeof/GetType is reachable (other types lazily allocate in get_type_object).
        if (World.NeedsRuntimeTypeObjects && World.TypeTokenTypes.Count > 0)
        {
            int runtimeTypeFacadeId = GetTypeId(Universe.RuntimeTypeType);
            var tokenIds = new List<int>(World.TypeTokenTypes.Count);
            foreach (var tt in World.TypeTokenTypes)
            {
                int tid = TryGetTypeId(tt);
                if (tid > 0) tokenIds.Add(tid);
            }
            tokenIds.Sort();
            _emittedStaticTypeObjectCount = tokenIds.Count;
            if (tokenIds.Count > 0)
            {
                var typeObjBytes = new byte[tokenIds.Count * TargetLayoutEngine.RuntimeTypeObjectSize];
                for (int i = 0; i < tokenIds.Count; i++)
                {
                    int off = i * TargetLayoutEngine.RuntimeTypeObjectSize;
                    BinaryPrimitives.WriteUInt32LittleEndian(typeObjBytes.AsSpan(off, 4), (uint)runtimeTypeFacadeId);
                    BinaryPrimitives.WriteUInt32LittleEndian(typeObjBytes.AsSpan(off + TargetLayoutEngine.ObjectHeaderSize, 4), (uint)tokenIds[i]);
                }
                Module.AddData(new NcirDataObject
                {
                    Name = StaticTypeObjectsSymbol,
                    Writable = false,
                    Align = 8,
                    Bytes = typeObjBytes
                });
            }
        }

        // 3. Ensure all reachable static fields have data objects
        foreach (var sf in World.ReachableStaticFields) EnsureStaticField(sf);

        // 4. Emit delegate trampoline table (only if delegates are used)
        if (World.DelegateMethodIds.Count > 0)
        {
            EmitDelegateTrampolines();
        }

        // 5. Emit deduplicated O(1) vtable[slot] tables for all polymorphic virtual/interface calls
        if (_vtableSlotMethods.Count > 0)
        {
            EmitVTables();
        }

        // 5b. Emit pay-for-play canonical generic runtime dictionaries (__Canon)
        EmitGenericDictionaries();

        // 6. Emit finalizer dispatch function if any finalizers are reachable
        if (World.Finalizers.Count > 0)
        {
            EmitFinalizerDispatcher();
        }

        // 7. Emit netcrane_managed_main (exported C entry point called from netcrane_native.c's main())
        EmitManagedMain();
    }

    private void WriteDictEntry(NcirDataObject obj, int slotIndex, CanonDictEntryValue entry)
    {
        uint off = (uint)(slotIndex * 8);
        switch (entry.Kind)
        {
            case CanonDictSlotKind.TypeId:
            {
                int tid = TryGetTypeId(entry.Type!);
                BinaryPrimitives.WriteUInt64LittleEndian(obj.Bytes!.AsSpan((int)off, 8), (uint)tid);
                break;
            }
            case CanonDictSlotKind.ArrayAndElemTid:
            {
                int arrTid = TryGetTypeId(entry.Type!);
                int elTid = TryGetTypeId(entry.ElemType!);
                BinaryPrimitives.WriteUInt64LittleEndian(obj.Bytes!.AsSpan((int)off, 8), (uint)arrTid);
                BinaryPrimitives.WriteUInt64LittleEndian(obj.Bytes!.AsSpan((int)off + 8, 8), (uint)elTid);
                break;
            }
            case CanonDictSlotKind.StaticFieldAddr:
            {
                string sym = EnsureStaticField(entry.StaticField!);
                obj.Relocs.Add(new NcirDataReloc(off, "data", sym));
                break;
            }
            case CanonDictSlotKind.CalleeDictAddr:
            {
                string sym = CanonicalGenerics.ExplicitDictSymbols[entry.CalleeMethod!];
                obj.Relocs.Add(new NcirDataReloc(off, "data", sym));
                break;
            }
        }
    }

    private void EmitGenericDictionaries()
    {
        // 1. Per-method explicit dictionaries (static & method-generic __Canon methods)
        foreach (var (member, sym) in CanonicalGenerics.ExplicitDictSymbols.OrderBy(kv => kv.Value, StringComparer.Ordinal))
        {
            var group = CanonicalGenerics.MethodToGroup[member];
            var obj = new NcirDataObject
            {
                Name = sym,
                Writable = false,
                Align = 8,
                Bytes = new byte[Math.Max(1, group.LocalDictSlots) * 8]
            };
            int slot = 0;
            foreach (var entry in group.MemberDictEntries[member])
            {
                WriteDictEntry(obj, slot, entry);
                slot += entry.Kind == CanonDictSlotKind.ArrayAndElemTid ? 2 : 1;
            }
            Module.AddData(obj);
        }

        // 2. Per-type dictionaries + nc_generic_dict_by_type[type_id] table (zero bytes if unused)
        if (!CanonicalGenerics.HasTypeDictionaries) return;

        var byTypeObj = new NcirDataObject
        {
            Name = GenericDictByTypeSymbol,
            Writable = false,
            Align = 8,
            Bytes = new byte[TypeTable.Capacity * 8]
        };

        foreach (var (allocDt, (canonTypeKey, matchedGenericBase)) in CanonicalGenerics.ConcreteTypeDictBindings.OrderBy(kv => TryGetTypeId(kv.Key)))
        {
            int tid = TryGetTypeId(allocDt);
            if (tid <= 0) continue;
            int totalSlots = CanonicalGenerics.TypeDictSlotCounts[canonTypeKey];
            string tdictSym = $"nc_tdict_{tid}";
            var tdictObj = new NcirDataObject
            {
                Name = tdictSym,
                Writable = false,
                Align = 8,
                Bytes = new byte[Math.Max(1, totalSlots) * 8]
            };

            foreach (var group in CanonicalGenerics.TypeDictGroupsByCanonType[canonTypeKey])
            {
                var concreteMember = Universe.GetMethod(matchedGenericBase, group.Representative.Handle, Array.Empty<TypeDesc>());
                if (!group.MemberDictEntries.TryGetValue(concreteMember, out var entries)) continue;
                int slot = group.TypeDictBaseSlot;
                foreach (var entry in entries)
                {
                    WriteDictEntry(tdictObj, slot, entry);
                    slot += entry.Kind == CanonDictSlotKind.ArrayAndElemTid ? 2 : 1;
                }
            }

            Module.AddData(tdictObj);
            byTypeObj.Relocs.Add(new NcirDataReloc((uint)(tid * 8), "data", tdictSym));
        }

        Module.AddData(byTypeObj);
    }

    private int GetOrAssignVTableSlot(MethodDesc vcall)
    {
        if (_vtableSlots.TryGetValue(vcall, out int existing)) return existing;

        // Greedy selector coloring: pick the smallest non-negative slot unused by every concrete type
        // participating in this virtual/interface call. Shrinks vtable tables by 100x+ on large apps.
        var targetTypeIds = new List<int>();
        if (World.DispatchMap.TryGetValue(vcall, out var targets))
        {
            foreach (var (concreteType, _) in targets)
            {
                int cid = TryGetTypeId(concreteType);
                if (cid > 0) targetTypeIds.Add(cid);
            }
        }

        int slot = 0;
        while (true)
        {
            bool conflict = false;
            for (int i = 0; i < targetTypeIds.Count; i++)
            {
                if (_vtableUsedSlotsByType.TryGetValue(targetTypeIds[i], out var used) && used.Contains(slot))
                {
                    conflict = true;
                    break;
                }
            }
            if (!conflict) break;
            slot++;
        }

        for (int i = 0; i < targetTypeIds.Count; i++)
        {
            int cid = targetTypeIds[i];
            if (!_vtableUsedSlotsByType.TryGetValue(cid, out var used))
                _vtableUsedSlotsByType[cid] = used = new HashSet<int>();
            used.Add(slot);
        }

        _vtableSlots[vcall] = slot;
        _vtableSlotMethods.Add(vcall);
        if (slot + 1 > _vtableColoredSlotCount) _vtableColoredSlotCount = slot + 1;
        return slot;
    }

    private string GetOrCreateUnboxThunk(MethodDesc valueTypeImpl)
    {
        if (_unboxThunkSymbols.TryGetValue(valueTypeImpl, out var sym)) return sym;
        sym = $"nc_unbox_{valueTypeImpl.SymbolName}";
        _unboxThunkSymbols[valueTypeImpl] = sym;

        var (paramTypes, returnTypes) = GetManagedSignature(valueTypeImpl);
        var fn = new NcirFunction { Name = sym };
        foreach (var p in paramTypes) fn.Params.Add(p);
        foreach (var r in returnTypes) fn.Returns.Add(r);
        for (int i = 0; i < paramTypes.Length; i++) fn.DeclareVar(paramTypes[i]);

        var b0 = fn.CreateBlock();
        fn.SwitchToBlock(b0);

        var vl = Layout.GetLayout(valueTypeImpl.DeclaringType);
        uint[] callArgs = new uint[paramTypes.Length];
        callArgs[0] = fn.BinOp("i_add", fn.UseVar(0), fn.Icon(NcirType.Ptr, vl.BoxedPayloadOffset));
        for (int i = 1; i < paramTypes.Length; i++) callArgs[i] = fn.UseVar((uint)i);

        string implSym = GetMethodSymbol(valueTypeImpl);
        if (returnTypes.Length > 0)
        {
            uint rv = fn.Call(implSym, true, callArgs)!.Value;
            fn.Return(rv);
        }
        else
        {
            fn.Call(implSym, false, callArgs);
            fn.Return();
        }

        Module.Functions.Add(fn);
        return sym;
    }

    private bool SignaturesMatch(NcirType[] pA, NcirType[] rA, MethodDesc impl)
    {
        var (pB, rB) = GetManagedSignature(impl);
        if (pA.Length != pB.Length || rA.Length != rB.Length) return false;
        for (int i = 0; i < pA.Length; i++) if (pA[i] != pB[i]) return false;
        for (int i = 0; i < rA.Length; i++) if (rA[i] != rB[i]) return false;
        return true;
    }

    private void EmitVTables()
    {
        int slotCount = _vtableColoredSlotCount;
        // Build per-type colored slot vectors (only for concrete types participating in >= 1 polymorphic vcall)
        var slotsByType = new Dictionary<int, string?[]>();

        for (int mIdx = 0; mIdx < _vtableSlotMethods.Count; mIdx++)
        {
            var vcall = _vtableSlotMethods[mIdx];
            int slot = _vtableSlots[vcall];
            if (!World.DispatchMap.TryGetValue(vcall, out var targets)) continue;
            foreach (var (concreteType, impl) in targets)
            {
                int cid = TryGetTypeId(concreteType);
                if (cid <= 0) continue;
                if (!slotsByType.TryGetValue(cid, out var arr))
                {
                    arr = new string?[slotCount];
                    slotsByType[cid] = arr;
                }
                arr[slot] = impl.DeclaringType.IsValueType
                    ? GetOrCreateUnboxThunk(impl)
                    : GetMethodSymbol(impl);
            }
        }

        // Deduplicate identical vtable arrays across types sharing the same dispatch targets
        var keyToVtSym = new Dictionary<string, string>(StringComparer.Ordinal);
        var typeToVtSym = new Dictionary<int, string>();
        int nextVtIdx = 0;

        foreach (var (cid, arr) in slotsByType.OrderBy(kv => kv.Key))
        {
            string key = string.Join('|', arr.Select(s => s ?? string.Empty));
            if (!keyToVtSym.TryGetValue(key, out string? vtSym))
            {
                vtSym = $"nc_vt_{nextVtIdx++}";
                keyToVtSym[key] = vtSym;

                var vtObj = new NcirDataObject
                {
                    Name = vtSym,
                    Writable = false,
                    Align = 8,
                    Bytes = new byte[slotCount * 8]
                };
                for (int s = 0; s < slotCount; s++)
                {
                    if (arr[s] is string targetSym)
                    {
                        vtObj.Relocs.Add(new NcirDataReloc((uint)(s * 8), "func", targetSym));
                    }
                }
                Module.AddData(vtObj);
            }
            typeToVtSym[cid] = vtSym;
        }

        // Global lookup table indexed directly by semantic type_id: nc_vtable_by_type[type_id] -> nc_vt_*
        var byTypeObj = new NcirDataObject
        {
            Name = VTableByTypeSymbol,
            Writable = false,
            Align = 8,
            Bytes = new byte[TypeTable.Capacity * 8]
        };
        foreach (var (cid, vtSym) in typeToVtSym.OrderBy(kv => kv.Key))
        {
            byTypeObj.Relocs.Add(new NcirDataReloc((uint)(cid * 8), "data", vtSym));
        }
        Module.AddData(byTypeObj);
    }

    public string GetVirtualDispatchStub(MethodDesc vcall)
    {
        if (_dispatchStubSymbols.TryGetValue(vcall, out var sym)) return sym;

        sym = $"nc_vdisp_{vcall.SymbolName}";
        _dispatchStubSymbols[vcall] = sym;

        var (paramTypes, returnTypes) = GetManagedSignature(vcall);
        var fn = new NcirFunction { Name = sym };
        foreach (var p in paramTypes) fn.Params.Add(p);
        foreach (var r in returnTypes) fn.Returns.Add(r);
        for (int i = 0; i < paramTypes.Length; i++) fn.DeclareVar(paramTypes[i]);

        var bEntry = fn.CreateBlock();
        fn.SwitchToBlock(bEntry);

        uint thisObj = fn.UseVar(0);
        // Null check on receiver
        var bNonNull = fn.CreateBlock();
        var bNull = fn.CreateBlock();
        uint isNull = fn.ICmp("eq", thisObj, fn.Icon(NcirType.Ptr, 0));
        fn.BrIf(isNull, bNull, bNonNull);

        fn.SwitchToBlock(bNull);
        fn.Call(GetColdThrowHelper("System.NullReferenceException"), false);
        fn.Trap(10);

        fn.SwitchToBlock(bNonNull);
        World.DispatchMap.TryGetValue(vcall, out var targets);
        targets ??= new List<(TypeDesc, MethodDesc)>();

        uint[] forwardArgs = new uint[paramTypes.Length];
        for (int i = 0; i < paramTypes.Length; i++) forwardArgs[i] = fn.UseVar((uint)i);

        // Group concrete types by target implementation for compact dispatch
        var byImpl = targets.GroupBy(t => t.Impl).ToList();
        var bMiss = fn.CreateBlock();

        // Fast path 1: single implementation (e.g., boxed value type or inherited non-overridden method)
        if (byImpl.Count == 1)
        {
            var impl = byImpl[0].Key;
            uint[] callArgs = (uint[])forwardArgs.Clone();
            if (impl.DeclaringType.IsValueType)
            {
                var vl = Layout.GetLayout(impl.DeclaringType);
                callArgs[0] = fn.BinOp("i_add", callArgs[0], fn.Icon(NcirType.Ptr, vl.BoxedPayloadOffset));
            }
            string implSym = GetMethodSymbol(impl);
            if (returnTypes.Length > 0)
            {
                uint rv = fn.Call(implSym, true, callArgs)!.Value;
                fn.Return(rv);
            }
            else
            {
                fn.Call(implSym, false, callArgs);
                fn.Return();
            }
            Module.Functions.Add(fn);
            return sym;
        }

        uint actualTypeId = fn.Load(NcirType.I32, thisObj, 0, NcirMemFlags.ReadOnly);

        // Fast path 2: polymorphic (>= 3 implementations or >= 4 concrete types) with uniform ABI -> O(1) vtable[slot]!
        bool canUseVTable = (byImpl.Count >= 3 || targets.Count >= 4) &&
                            byImpl.All(g => SignaturesMatch(paramTypes, returnTypes, g.Key));
        if (canUseVTable)
        {
            int slot = GetOrAssignVTableSlot(vcall);
            uint tid64 = fn.Conv("u_extend", NcirType.Ptr, actualTypeId);
            uint vtOff = fn.BinOp("ishl", tid64, fn.Icon(NcirType.Ptr, 3));
            uint vtablePtr = fn.Load(NcirType.Ptr, fn.BinOp("i_add", fn.GlobalAddr(VTableByTypeSymbol), vtOff), 0, NcirMemFlags.RodataTable);

            var bHasVt = fn.CreateBlock();
            fn.BrIf(fn.ICmp("ne", vtablePtr, fn.Icon(NcirType.Ptr, 0)), bHasVt, bMiss);

            fn.SwitchToBlock(bHasVt);
            uint fnPtr = fn.Load(NcirType.Ptr, vtablePtr, slot * 8, NcirMemFlags.RodataTable);
            var bHasFn = fn.CreateBlock();
            fn.BrIf(fn.ICmp("ne", fnPtr, fn.Icon(NcirType.Ptr, 0)), bHasFn, bMiss);

            fn.SwitchToBlock(bHasFn);
            if (returnTypes.Length > 0)
            {
                uint rv = fn.CallIndirect(fnPtr, paramTypes, returnTypes[0], forwardArgs)!.Value;
                fn.Return(rv);
            }
            else
            {
                fn.CallIndirect(fnPtr, paramTypes, null, forwardArgs);
                fn.Return();
            }

            fn.SwitchToBlock(bMiss);
            fn.Call("report_dispatch_miss", false);
            fn.Trap(11);

            Module.Functions.Add(fn);
            return sym;
        }

        // Fast path 3: bimorphic (2 implementations, <= 3 concrete types) or fallback -> compact guarded compare
        foreach (var grp in byImpl)
        {
            var impl = grp.Key;
            var bCall = fn.CreateBlock();

            foreach (var (concreteType, _) in grp)
            {
                int cid = TryGetTypeId(concreteType);
                if (cid == 0) continue;
                var bNext = fn.CreateBlock();
                uint match = fn.ICmp("eq", actualTypeId, fn.Icon(NcirType.I32, cid));
                fn.BrIf(match, bCall, bNext);
                fn.SwitchToBlock(bNext);
            }

            // Emit call block
            var cur = fn.CurrentBlock;
            fn.SwitchToBlock(bCall);
            uint[] callArgs = (uint[])forwardArgs.Clone();
            // If impl is declared on a value type (boxed virtual call!), adjust `this` to boxed payload address!
            if (impl.DeclaringType.IsValueType)
            {
                var vl = Layout.GetLayout(impl.DeclaringType);
                callArgs[0] = fn.BinOp("i_add", callArgs[0], fn.Icon(NcirType.Ptr, vl.BoxedPayloadOffset));
            }
            string implSym = GetMethodSymbol(impl);
            if (returnTypes.Length > 0)
            {
                uint rv = fn.Call(implSym, true, callArgs)!.Value;
                fn.Return(rv);
            }
            else
            {
                fn.Call(implSym, false, callArgs);
                fn.Return();
            }
            fn.SwitchToBlock(cur);
        }

        fn.Jump(bMiss);
        fn.SwitchToBlock(bMiss);
        fn.Call("report_dispatch_miss", false);
        fn.Trap(11);

        Module.Functions.Add(fn);
        return sym;
    }

    private void EmitDelegateTrampolines()
    {
        int maxId = World.DelegateMethodIds.Count;
        var tableBytes = new byte[(maxId + 1) * 8];
        var tableData = new NcirDataObject
        {
            Name = DelegateTableSymbol,
            Writable = false,
            Align = 8,
            Bytes = tableBytes
        };

        foreach (var (targetMethod, id) in World.DelegateMethodIds)
        {
            // Every delegate trampoline has signature: (target_obj: Ptr, formalParams..., [sret: Ptr]) -> [ret]
            // Static target drops target_obj; instance target passes target_obj as `this` (or unboxes payload if valuetype).
            string trampName = $"nc_deltramp_{id}_{targetMethod.SymbolName}";
            _delegateTrampolineSymbols[targetMethod] = trampName;

            var (rawParams, rawRets) = GetManagedSignature(targetMethod);
            var fn = new NcirFunction { Name = trampName };
            string directSym = GetMethodSymbol(targetMethod);
            if (targetMethod.HasThis)
            {
                // Already takes `this` as param 0!
                foreach (var p in rawParams) fn.Params.Add(p);
                foreach (var r in rawRets) fn.Returns.Add(r);
                for (int i = 0; i < rawParams.Length; i++) fn.DeclareVar(rawParams[i]);
                var b0 = fn.CreateBlock();
                fn.SwitchToBlock(b0);
                uint[] args = new uint[rawParams.Length];
                for (int i = 0; i < rawParams.Length; i++) args[i] = fn.UseVar((uint)i);
                string callee = targetMethod.IsVirtual && World.VirtualCallTargets.Contains(targetMethod)
                    ? GetVirtualDispatchStub(targetMethod)
                    : directSym;
                if (callee == directSym && targetMethod.DeclaringType.IsValueType)
                {
                    var vl = Layout.GetLayout(targetMethod.DeclaringType);
                    args[0] = fn.BinOp("i_add", args[0], fn.Icon(NcirType.Ptr, vl.BoxedPayloadOffset));
                }
                if (rawRets.Length > 0)
                    fn.Return(fn.Call(callee, true, args)!.Value);
                else
                {
                    fn.Call(callee, false, args);
                    fn.Return();
                }
            }
            else
            {
                // Static target: prepend ignored `target_obj: Ptr` as param 0
                fn.Params.Add(NcirType.Ptr);
                foreach (var p in rawParams) fn.Params.Add(p);
                foreach (var r in rawRets) fn.Returns.Add(r);
                for (int i = 0; i < fn.Params.Count; i++) fn.DeclareVar(fn.Params[i]);
                var b0 = fn.CreateBlock();
                fn.SwitchToBlock(b0);
                uint[] args = new uint[rawParams.Length];
                for (int i = 0; i < rawParams.Length; i++) args[i] = fn.UseVar((uint)(i + 1));
                if (rawRets.Length > 0)
                    fn.Return(fn.Call(directSym, true, args)!.Value);
                else
                {
                    fn.Call(directSym, false, args);
                    fn.Return();
                }
            }

            Module.Functions.Add(fn);
            tableData.Relocs.Add(new NcirDataReloc((uint)(id * 8), "func", trampName));
        }

        Module.AddData(tableData);
    }

    private void EmitFinalizerDispatcher()
    {
        // Exported symbol overriding weak netwasm_managed_finalize(object, type_id) -> u32
        var fn = new NcirFunction { Name = "netwasm_managed_finalize", Exported = true };
        fn.Params.Add(NcirType.Ptr);
        fn.Params.Add(NcirType.I32);
        fn.Returns.Add(NcirType.I32);
        fn.DeclareVar(NcirType.Ptr);
        fn.DeclareVar(NcirType.I32);

        var bEntry = fn.CreateBlock();
        fn.SwitchToBlock(bEntry);
        uint obj = fn.UseVar(0);
        uint tid = fn.UseVar(1);

        var bDone = fn.CreateBlock();
        foreach (var (dt, fin) in World.Finalizers)
        {
            int cid = TryGetTypeId(dt);
            if (cid == 0) continue;
            var bCall = fn.CreateBlock();
            var bNext = fn.CreateBlock();
            uint eq = fn.ICmp("eq", tid, fn.Icon(NcirType.I32, cid));
            fn.BrIf(eq, bCall, bNext);

            fn.SwitchToBlock(bCall);
            fn.Call(GetMethodSymbol(fin), false, obj);
            fn.Jump(bDone);

            fn.SwitchToBlock(bNext);
        }
        fn.Jump(bDone);

        fn.SwitchToBlock(bDone);
        fn.Return(fn.Icon(NcirType.I32, 0));
        Module.Functions.Add(fn);
    }

    private void EmitStackTraceRegistration(NcirFunction fn)
    {
        // Locate System.Exception._stackTrace field offset
        var exLayout = Layout.GetLayout(Universe.ExceptionType);
        int stackTraceFieldOffset = 0;
        foreach (var fl in exLayout.InstanceFields)
        {
            if (fl.Field.Name == "_stackTrace")
            {
                stackTraceFieldOffset = fl.Offset;
                break;
            }
        }
        if (stackTraceFieldOffset == 0) return;

        int strTid = GetTypeId(Universe.StringType);
        fn.Call("stack_trace_initialize", false,
            fn.Icon(NcirType.I32, stackTraceFieldOffset),
            fn.Icon(NcirType.I32, strTid));

        // Pack all UTF-16LE method names into one rodata blob + one compact descriptor table:
        // entry[i] = { u32 method_id, u32 byte_offset, u32 char_len } (12 bytes)
        int totalChars = 0;
        foreach (var (_, name) in _stackTraceEntries) totalChars += name.Length;
        var charBytes = new byte[Math.Max(2, totalChars * 2)];
        var descBytes = new byte[_stackTraceEntries.Count * 12];
        int charPos = 0;
        for (int i = 0; i < _stackTraceEntries.Count; i++)
        {
            var (id, name) = _stackTraceEntries[i];
            int byteOff = charPos * 2;
            for (int c = 0; c < name.Length; c++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(charBytes.AsSpan((charPos + c) * 2, 2), name[c]);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(descBytes.AsSpan(i * 12 + 0, 4), (uint)id);
            BinaryPrimitives.WriteUInt32LittleEndian(descBytes.AsSpan(i * 12 + 4, 4), (uint)byteOff);
            BinaryPrimitives.WriteUInt32LittleEndian(descBytes.AsSpan(i * 12 + 8, 4), (uint)name.Length);
            charPos += name.Length;
        }

        Module.AddData(new NcirDataObject
        {
            Name = StackTraceCharsSymbol,
            Writable = false,
            Align = 2,
            Bytes = charBytes
        });
        Module.AddData(new NcirDataObject
        {
            Name = StackTraceTableSymbol,
            Writable = false,
            Align = 4,
            Bytes = descBytes
        });

        // Emit compact startup loop registering all method symbols
        uint idxVar = fn.DeclareVar(NcirType.I32);
        fn.DefVar(idxVar, fn.Icon(NcirType.I32, 0));
        var bLoop = fn.CreateBlock();
        var bBody = fn.CreateBlock();
        var bDone = fn.CreateBlock();
        fn.Jump(bLoop);

        fn.SwitchToBlock(bLoop);
        uint cur = fn.UseVar(idxVar);
        fn.BrIf(fn.ICmp("ult", cur, fn.Icon(NcirType.I32, _stackTraceEntries.Count)), bBody, bDone);

        fn.SwitchToBlock(bBody);
        uint entryOff = fn.BinOp("i_mul", fn.Conv("u_extend", NcirType.Ptr, cur), fn.Icon(NcirType.Ptr, 12));
        uint entryPtr = fn.BinOp("i_add", fn.GlobalAddr(StackTraceTableSymbol), entryOff);
        uint mid = fn.Load(NcirType.I32, entryPtr, 0, NcirMemFlags.RodataTable);
        uint boff = fn.Conv("u_extend", NcirType.Ptr, fn.Load(NcirType.I32, entryPtr, 4, NcirMemFlags.RodataTable));
        uint clen = fn.Load(NcirType.I32, entryPtr, 8, NcirMemFlags.RodataTable);
        uint charsPtr = fn.BinOp("i_add", fn.GlobalAddr(StackTraceCharsSymbol), boff);
        fn.Call("stack_trace_register_symbol", false, mid, charsPtr, clen);
        fn.DefVar(idxVar, fn.BinOp("i_add", cur, fn.Icon(NcirType.I32, 1)));
        fn.Jump(bLoop);

        fn.SwitchToBlock(bDone);
    }

    private void EmitManagedMain()
    {
        // Count static GC root words across all reachable static fields
        var staticRootList = new List<(string Symbol, int ByteOffset)>();
        foreach (var sf in World.ReachableStaticFields)
        {
            string sym = EnsureStaticField(sf);
            if (sf.FieldType.IsReferenceType || sf.FieldType.IsByRef)
            {
                staticRootList.Add((sym, 0));
            }
            else if (sf.FieldType.IsStruct)
            {
                var fl = Layout.GetLayout(sf.FieldType);
                for (int w = 0; w < fl.ValueRefBitmap.Length; w++)
                {
                    if (fl.ValueRefBitmap[w])
                        staticRootList.Add((sym, w * TargetLayoutEngine.PointerSize));
                }
            }
        }

        var fn = new NcirFunction { Name = "netcrane_managed_main", Exported = true };
        fn.Returns.Add(NcirType.I32);
        var b0 = fn.CreateBlock();
        fn.SwitchToBlock(b0);

        // 1. initialize(static_data_limit=0, type_capacity, static_root_capacity)
        fn.Call("initialize", false,
            fn.Icon(NcirType.Ptr, 0),
            fn.Icon(NcirType.I32, TypeTable.Capacity),
            fn.Icon(NcirType.I32, Math.Max(1, staticRootList.Count)));

        // 2. register_types(nc_runtime_type_table) + register_string_type
        fn.Call("register_types", false, fn.GlobalAddr(TypeTableSymbol));
        fn.Call("register_string_type", false, fn.Icon(NcirType.I32, GetTypeId(Universe.StringType)));

        // 3. register_type_objects(nc_static_type_objects, count, 16) — pay-for-play when RuntimeType is used
        if (_emittedStaticTypeObjectCount > 0)
        {
            fn.Call("register_type_objects", false,
                fn.GlobalAddr(StaticTypeObjectsSymbol),
                fn.Icon(NcirType.I32, _emittedStaticTypeObjectCount),
                fn.Icon(NcirType.I32, TargetLayoutEngine.RuntimeTypeObjectSize));
        }

        // 3b. Pay-for-play managed stack trace initialization & symbol table registration
        if (World.NeedsStackTraces && _stackTraceEntries.Count > 0)
        {
            EmitStackTraceRegistration(fn);
        }

        // 4. initialize_finalization()
        if (World.Finalizers.Count > 0)
        {
            fn.Call("initialize_finalization", false);
        }

        // 5. Register all static GC roots
        foreach (var (sym, byteOff) in staticRootList)
        {
            uint addr = fn.GlobalAddr(sym);
            if (byteOff != 0) addr = fn.BinOp("i_add", addr, fn.Icon(NcirType.Ptr, byteOff));
            fn.Call("register_static_root", false, addr);
        }

        // 6. Run entry point's declaring type .cctor if any
        if (World.EntryPoint.DeclaringType is DefinedTypeDesc epDt)
        {
            var cctorGuard = GetCctorGuardSymbol(epDt);
            if (cctorGuard is not null) fn.Call(cctorGuard, false);
        }

        // 7. Call managed Main (void Main(), int Main(), void Main(string[]), int Main(string[]))
        var ep = World.EntryPoint;
        uint[] epArgs;
        if (ep.ParamTypes.Length == 1 && !World.EntryPointUsesArgs)
        {
            epArgs = new[] { fn.Icon(NcirType.Ptr, 0) };
        }
        else if (ep.ParamTypes.Length == 1)
        {
            // Obtain command line args via Environment.GetCommandLineArgs() or allocate empty string[]
            var envType = Universe.TryResolveCoreType("System.Environment");
            var getArgs = envType is not null
                ? Universe.GetDeclaredMethods(envType).FirstOrDefault(m => m.Name == "GetCommandLineArgs" && m.ParamTypes.Length == 0 && World.ReachableMethods.Contains(m))
                : null;
            var strArrTy = Universe.MakeSzArray(Universe.StringType);
            int strArrTid = GetTypeId(strArrTy);
            int strTid = GetTypeId(Universe.StringType);
            uint argsArr;
            if (getArgs is not null)
            {
                var envCctor = GetCctorGuardSymbol(envType!);
                if (envCctor is not null) fn.Call(envCctor, false);
                uint rawArgs = fn.Call(getArgs.SymbolName, true)!.Value;
                // Standard C# Main(string[] args) omits argv[0] (program name)
                uint rf = fn.Call("root_frame_enter", true, fn.Icon(NcirType.I32, 1))!.Value;
                fn.Store(rawArgs, rf, 0);
                uint fullLen = fn.Load(NcirType.I32, rawArgs, TargetLayoutEngine.ArrayLengthOffset);
                uint hasArgs = fn.ICmp("sgt", fullLen, fn.Icon(NcirType.I32, 1));
                uint newLen = fn.Select(hasArgs, fn.BinOp("i_sub", fullLen, fn.Icon(NcirType.I32, 1)), fn.Icon(NcirType.I32, 0));
                uint sliced = fn.Call("allocate_reference_array", true,
                    newLen,
                    fn.Icon(NcirType.I32, strArrTid),
                    fn.Icon(NcirType.I32, strTid))!.Value;
                rawArgs = fn.Load(NcirType.Ptr, rf, 0);
                var bCopy = fn.CreateBlock();
                var bDone = fn.CreateBlock();
                fn.BrIf(hasArgs, bCopy, bDone);
                fn.SwitchToBlock(bCopy);
                uint srcData = fn.BinOp("i_add",
                    fn.Load(NcirType.Ptr, rawArgs, TargetLayoutEngine.ArrayDataPointerOffset),
                    fn.Icon(NcirType.Ptr, 8));
                uint dstData = fn.Load(NcirType.Ptr, sliced, TargetLayoutEngine.ArrayDataPointerOffset);
                uint byteLen = fn.BinOp("i_mul", fn.Conv("u_extend", NcirType.Ptr, newLen), fn.Icon(NcirType.Ptr, 8));
                fn.MemCopy(dstData, srcData, byteLen);
                if (EmitWriteBarriers)
                    fn.Call("record_reference_writes", false, dstData, byteLen);
                fn.Jump(bDone);
                fn.SwitchToBlock(bDone);
                fn.Call("root_frame_leave", false, rf);
                argsArr = sliced;
            }
            else
            {
                argsArr = fn.Call("allocate_reference_array", true,
                    fn.Icon(NcirType.I32, 0),
                    fn.Icon(NcirType.I32, strArrTid),
                    fn.Icon(NcirType.I32, strTid))!.Value;
            }
            epArgs = new[] { argsArr };
        }
        else
        {
            epArgs = Array.Empty<uint>();
        }

        if (ep.ReturnType.Primitive == PrimitiveKind.Int32)
        {
            uint rc = fn.Call(ep.SymbolName, true, epArgs)!.Value;
            fn.Return(rc);
        }
        else
        {
            fn.Call(ep.SymbolName, false, epArgs);
            fn.Return(fn.Icon(NcirType.I32, 0));
        }

        Module.Functions.Add(fn);
    }
}
