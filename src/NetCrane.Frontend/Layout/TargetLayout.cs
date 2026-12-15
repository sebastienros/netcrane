// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Reflection.Metadata;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Layout;

public sealed record FieldLayout(FieldDesc Field, int Offset, int Size, int Alignment);

public sealed class TypeLayoutInfo
{
    public required TypeDesc Type { get; init; }
    /// <summary>Size when stored inline (value size for structs/primitives/enums; 8 for reference types).</summary>
    public required int StorageSize { get; init; }
    public required int StorageAlignment { get; init; }
    /// <summary>Heap object size for reference types or boxed value types (includes 8-byte header).</summary>
    public required int ObjectSize { get; init; }
    /// <summary>Offset of payload inside boxed object (value types only).</summary>
    public required int BoxedPayloadOffset { get; init; }
    /// <summary>Instance field layouts (for classes: offsets from object start including 8-byte header; for structs: offsets from struct start 0).</summary>
    public required IReadOnlyList<FieldLayout> InstanceFields { get; init; }
    /// <summary>Exact GC reference bitmap for heap object (1 bit per 8-byte word from offset 0).</summary>
    public required bool[] ObjectRefBitmap { get; init; }
    /// <summary>Exact GC reference bitmap for unboxed value type (1 bit per 8-byte word from offset 0).</summary>
    public required bool[] ValueRefBitmap { get; init; }
    public bool ContainsReferences => ValueRefBitmap.Any(b => b) || ObjectRefBitmap.Any(b => b);
    public bool ValueContainsReferences => ValueRefBitmap.Any(b => b);

    public int GetFieldOffset(FieldDesc field)
    {
        foreach (var fl in InstanceFields)
        {
            if (fl.Field.Equals(field)) return fl.Offset;
        }
        throw new InvalidOperationException($"Field '{field}' not found in layout of '{Type.FullName}'");
    }
}

public sealed class TargetLayoutEngine
{
    public const int PointerSize = 8;
    public const int ObjectHeaderSize = 8;
    public const int StringLengthOffset = 8;
    public const int StringDataOffset = 12;
    public const int StringMinObjectSize = 16; // align(12, 8) = 16
    public const int ArrayLengthOffset = 8;
    public const int ArrayDataPointerOffset = 16;
    public const int ArrayElementTypeIdOffset = 24;
    public const int ArrayObjectSize = 32;
    public const int ArrayInlineDataOffset = 32;
    public const int RuntimeTypeObjectSize = 16; // align(8 + 4, 8) = 16

    private readonly AssemblyUniverse _universe;
    private readonly Dictionary<TypeDesc, TypeLayoutInfo> _cache = new();

    public TargetLayoutEngine(AssemblyUniverse universe) => _universe = universe;

    public static int AlignUp(int value, int alignment)
    {
        if (alignment <= 1) return value;
        return (value + alignment - 1) & ~(alignment - 1);
    }

    public TypeLayoutInfo GetLayout(TypeDesc type)
    {
        if (_cache.TryGetValue(type, out var existing)) return existing;
        var computed = ComputeLayout(type);
        _cache[type] = computed;
        return computed;
    }

    private TypeLayoutInfo ComputeLayout(TypeDesc type)
    {
        if (type.IsByRef || type.IsPointer)
        {
            return new TypeLayoutInfo
            {
                Type = type,
                StorageSize = PointerSize,
                StorageAlignment = PointerSize,
                ObjectSize = ObjectHeaderSize,
                BoxedPayloadOffset = ObjectHeaderSize,
                InstanceFields = Array.Empty<FieldLayout>(),
                ObjectRefBitmap = Array.Empty<bool>(),
                ValueRefBitmap = type.IsByRef ? new[] { true } : Array.Empty<bool>()
            };
        }

        if (type.IsSzArray || type.IsMdArray)
        {
            // Array object header + fields = 32 bytes (elements inline at +32; traced specially via NETWASM_OBJECT_DATA_ARRAY)
            return new TypeLayoutInfo
            {
                Type = type,
                StorageSize = PointerSize,
                StorageAlignment = PointerSize,
                ObjectSize = ArrayObjectSize,
                BoxedPayloadOffset = ObjectHeaderSize,
                InstanceFields = Array.Empty<FieldLayout>(),
                ObjectRefBitmap = new bool[ArrayObjectSize / PointerSize],
                ValueRefBitmap = new[] { true }
            };
        }

        if (type is not DefinedTypeDesc dt)
            throw new InvalidOperationException($"Cannot compute layout for '{type.FullName}'");

        // Special-case System.String: matches native_target.h NETWASM_STRING_MIN_OBJECT_SIZE aligned to 8
        if (dt == _universe.StringType)
        {
            return new TypeLayoutInfo
            {
                Type = dt,
                StorageSize = PointerSize,
                StorageAlignment = PointerSize,
                ObjectSize = StringMinObjectSize,
                BoxedPayloadOffset = ObjectHeaderSize,
                InstanceFields = Array.Empty<FieldLayout>(),
                ObjectRefBitmap = new bool[StringMinObjectSize / PointerSize],
                ValueRefBitmap = new[] { true }
            };
        }

        // Special-case System.Type / System.RuntimeType: header(8) + SemanticTypeId(4) + pad(4) = 16
        if (dt == _universe.TypeType || dt == _universe.RuntimeTypeType)
        {
            var semField = _universe.GetDeclaredFields(_universe.TypeType)
                .FirstOrDefault(f => !f.IsStatic && f.Name == "SemanticTypeId");
            var fList = semField is not null
                ? new[] { new FieldLayout(semField, ObjectHeaderSize, 4, 4) }
                : Array.Empty<FieldLayout>();
            return new TypeLayoutInfo
            {
                Type = dt,
                StorageSize = PointerSize,
                StorageAlignment = PointerSize,
                ObjectSize = RuntimeTypeObjectSize,
                BoxedPayloadOffset = ObjectHeaderSize,
                InstanceFields = fList,
                ObjectRefBitmap = new bool[RuntimeTypeObjectSize / PointerSize],
                ValueRefBitmap = new[] { true }
            };
        }

        // Primitive scalar types & enums
        if (dt.IsPrimitiveScalar || dt.IsEnum)
        {
            PrimitiveKind pk = dt.IsEnum ? dt.EnumUnderlyingType!.Primitive : dt.Primitive;
            int sz = PrimitiveByteSize(pk);
            int align = sz;
            int boxedPayload = AlignUp(ObjectHeaderSize, align);
            int objSz = AlignUp(boxedPayload + sz, PointerSize);
            var fields = new List<FieldLayout>();
            foreach (var f in _universe.GetDeclaredFields(dt))
            {
                if (!f.IsStatic) fields.Add(new FieldLayout(f, 0, sz, align));
            }
            return new TypeLayoutInfo
            {
                Type = dt,
                StorageSize = sz,
                StorageAlignment = align,
                ObjectSize = objSz,
                BoxedPayloadOffset = boxedPayload,
                InstanceFields = fields,
                ObjectRefBitmap = new bool[objSz / PointerSize],
                ValueRefBitmap = Array.Empty<bool>()
            };
        }

        if (dt.Primitive == PrimitiveKind.Void)
        {
            return new TypeLayoutInfo
            {
                Type = dt,
                StorageSize = 0,
                StorageAlignment = 1,
                ObjectSize = ObjectHeaderSize,
                BoxedPayloadOffset = ObjectHeaderSize,
                InstanceFields = Array.Empty<FieldLayout>(),
                ObjectRefBitmap = Array.Empty<bool>(),
                ValueRefBitmap = Array.Empty<bool>()
            };
        }

        if (dt.IsInterface)
        {
            return new TypeLayoutInfo
            {
                Type = dt,
                StorageSize = PointerSize,
                StorageAlignment = PointerSize,
                ObjectSize = ObjectHeaderSize,
                BoxedPayloadOffset = ObjectHeaderSize,
                InstanceFields = Array.Empty<FieldLayout>(),
                ObjectRefBitmap = Array.Empty<bool>(),
                ValueRefBitmap = new[] { true }
            };
        }

        if (dt.IsValueType)
        {
            return ComputeStructLayout(dt);
        }

        return ComputeClassLayout(dt);
    }

    private TypeLayoutInfo ComputeStructLayout(DefinedTypeDesc dt)
    {
        var td = dt.GetTypeDefinition();
        var typeLayout = td.GetLayout();
        int pack = typeLayout.PackingSize > 0 ? typeLayout.PackingSize : PointerSize;
        int explicitSize = typeLayout.Size;
        bool isExplicit = (dt.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;

        // Check for [InlineArray(N)]
        int inlineArrayLen = GetInlineArrayLength(dt);

        var instanceFields = _universe.GetDeclaredFields(dt).Where(f => !f.IsStatic).ToList();
        var fieldLayouts = new List<FieldLayout>();
        int maxAlign = 1;
        int cursor = 0;

        foreach (var f in instanceFields)
        {
            var (fsz, falign) = GetFieldStorageSizeAndAlign(f.FieldType);
            int effAlign = Math.Min(falign, pack);
            if (effAlign < 1) effAlign = 1;
            if (falign > maxAlign) maxAlign = Math.Min(falign, pack);
            // Reference/byref fields always require PointerSize alignment for exact GC word bitmaps!
            if (FieldContainsGcPointers(f.FieldType))
            {
                effAlign = Math.Max(effAlign, PointerSize);
                maxAlign = Math.Max(maxAlign, PointerSize);
            }

            int off;
            if (isExplicit && f.ExplicitOffset.HasValue)
            {
                off = f.ExplicitOffset.Value;
                cursor = Math.Max(cursor, off + fsz);
            }
            else
            {
                off = AlignUp(cursor, effAlign);
                cursor = off + fsz;
            }
            fieldLayouts.Add(new FieldLayout(f, off, fsz, effAlign));
        }

        int totalSize = cursor;
        if (inlineArrayLen > 1 && fieldLayouts.Count == 1)
        {
            int elemStride = AlignUp(fieldLayouts[0].Size, fieldLayouts[0].Alignment);
            totalSize = elemStride * inlineArrayLen;
        }
        if (explicitSize > totalSize) totalSize = explicitSize;
        if (totalSize == 0) totalSize = 1; // Empty struct has size 1 in .NET
        totalSize = AlignUp(totalSize, maxAlign);

        // Compute value reference bitmap (1 bit per 8-byte word)
        int valWords = (totalSize + PointerSize - 1) / PointerSize;
        var valBitmap = new bool[valWords];
        if (inlineArrayLen > 1 && fieldLayouts.Count == 1)
        {
            int elemStride = AlignUp(fieldLayouts[0].Size, fieldLayouts[0].Alignment);
            for (int i = 0; i < inlineArrayLen; i++)
            {
                MarkFieldReferences(valBitmap, i * elemStride, fieldLayouts[0].Field.FieldType);
            }
        }
        else
        {
            foreach (var fl in fieldLayouts)
            {
                MarkFieldReferences(valBitmap, fl.Offset, fl.Field.FieldType);
            }
        }

        int boxedPayload = AlignUp(ObjectHeaderSize, maxAlign);
        int objSize = AlignUp(boxedPayload + totalSize, PointerSize);
        int objWords = objSize / PointerSize;
        var objBitmap = new bool[objWords];
        int payloadWordBase = boxedPayload / PointerSize;
        for (int i = 0; i < valBitmap.Length && payloadWordBase + i < objBitmap.Length; i++)
        {
            if (valBitmap[i]) objBitmap[payloadWordBase + i] = true;
        }

        return new TypeLayoutInfo
        {
            Type = dt,
            StorageSize = totalSize,
            StorageAlignment = maxAlign,
            ObjectSize = objSize,
            BoxedPayloadOffset = boxedPayload,
            InstanceFields = fieldLayouts,
            ObjectRefBitmap = objBitmap,
            ValueRefBitmap = valBitmap
        };
    }

    private TypeLayoutInfo ComputeClassLayout(DefinedTypeDesc dt)
    {
        // Build inheritance chain from System.Object down to dt
        var chain = new List<DefinedTypeDesc>();
        for (var cur = dt; cur is not null; cur = _universe.GetBaseType(cur))
        {
            chain.Add(cur);
        }
        chain.Reverse();

        var fieldLayouts = new List<FieldLayout>();
        int cursor = ObjectHeaderSize;

        foreach (var layer in chain)
        {
            var td = layer.GetTypeDefinition();
            var tl = td.GetLayout();
            int pack = tl.PackingSize > 0 ? tl.PackingSize : PointerSize;
            bool isExplicit = (layer.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;
            int layerBase = cursor;

            foreach (var f in _universe.GetDeclaredFields(layer))
            {
                if (f.IsStatic) continue;
                var (fsz, falign) = GetFieldStorageSizeAndAlign(f.FieldType);
                int effAlign = Math.Min(falign, pack);
                if (effAlign < 1) effAlign = 1;
                if (FieldContainsGcPointers(f.FieldType))
                {
                    effAlign = Math.Max(effAlign, PointerSize);
                }
                int off = isExplicit && f.ExplicitOffset.HasValue
                    ? layerBase + f.ExplicitOffset.Value
                    : AlignUp(cursor, effAlign);
                cursor = Math.Max(cursor, off + fsz);
                fieldLayouts.Add(new FieldLayout(f, off, fsz, effAlign));
            }
        }

        int objSize = AlignUp(cursor, PointerSize);
        if (objSize < ObjectHeaderSize) objSize = ObjectHeaderSize;
        var objBitmap = new bool[objSize / PointerSize];
        foreach (var fl in fieldLayouts)
        {
            MarkFieldReferences(objBitmap, fl.Offset, fl.Field.FieldType);
        }

        return new TypeLayoutInfo
        {
            Type = dt,
            StorageSize = PointerSize,
            StorageAlignment = PointerSize,
            ObjectSize = objSize,
            BoxedPayloadOffset = ObjectHeaderSize,
            InstanceFields = fieldLayouts,
            ObjectRefBitmap = objBitmap,
            ValueRefBitmap = new[] { true }
        };
    }

    private (int Size, int Align) GetFieldStorageSizeAndAlign(TypeDesc ft)
    {
        if (ft.IsReferenceType || ft.IsByRef || ft.IsPointer)
            return (PointerSize, PointerSize);
        var layout = GetLayout(ft);
        return (layout.StorageSize, layout.StorageAlignment);
    }

    private bool FieldContainsGcPointers(TypeDesc ft)
    {
        if (ft.IsReferenceType || ft.IsByRef) return true;
        if (ft.IsPointer || ft.IsPrimitiveScalar || ft.IsEnum) return false;
        return GetLayout(ft).ValueContainsReferences;
    }

    private void MarkFieldReferences(bool[] bitmap, int byteOffset, TypeDesc ft)
    {
        if (ft.IsReferenceType || ft.IsByRef)
        {
            int word = byteOffset / PointerSize;
            if (word >= 0 && word < bitmap.Length) bitmap[word] = true;
            return;
        }
        if (ft.IsPointer || ft.IsPrimitiveScalar || ft.IsEnum) return;
        var sub = GetLayout(ft);
        for (int i = 0; i < sub.ValueRefBitmap.Length; i++)
        {
            if (sub.ValueRefBitmap[i])
            {
                int word = (byteOffset / PointerSize) + i;
                if (word >= 0 && word < bitmap.Length) bitmap[word] = true;
            }
        }
    }

    private static int GetInlineArrayLength(DefinedTypeDesc dt)
    {
        var r = dt.Assembly.Reader;
        var td = dt.GetTypeDefinition();
        foreach (var cah in td.GetCustomAttributes())
        {
            var ca = r.GetCustomAttribute(cah);
            string name = AssemblyUniverse.GetCustomAttributeTypeName(r, ca);
            if (name == "System.Runtime.CompilerServices.InlineArrayAttribute")
            {
                var blob = r.GetBlobReader(ca.Value);
                if (blob.Length >= 6 && blob.ReadUInt16() == 1)
                {
                    return blob.ReadInt32();
                }
            }
        }
        return 0;
    }

    public static int PrimitiveByteSize(PrimitiveKind pk) => pk switch
    {
        PrimitiveKind.Boolean or PrimitiveKind.SByte or PrimitiveKind.Byte => 1,
        PrimitiveKind.Char or PrimitiveKind.Int16 or PrimitiveKind.UInt16 => 2,
        PrimitiveKind.Int32 or PrimitiveKind.UInt32 or PrimitiveKind.Single => 4,
        PrimitiveKind.Int64 or PrimitiveKind.UInt64 or PrimitiveKind.Double => 8,
        PrimitiveKind.IntPtr or PrimitiveKind.UIntPtr => PointerSize,
        PrimitiveKind.String or PrimitiveKind.Object => PointerSize,
        PrimitiveKind.TypedReference => PointerSize * 2,
        _ => 0
    };
}
