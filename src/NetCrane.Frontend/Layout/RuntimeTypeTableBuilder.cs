// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Layout;

/// <summary>
/// Clean-room encoder for the NetWasm RuntimeTypeTable bit stream consumed by
/// native_runtime.c (register_types) and NetWasm.CoreLib's RuntimeTypeTable.cs.
/// </summary>
public sealed class RuntimeTypeTableBuilder
{
    public const int HeaderFieldCount = 21;
    public const int HeaderBits = HeaderFieldCount * 32;

    // RuntimeTypeFactsFlags matching NetWasm.CoreLib/Type.cs + native_runtime.c
    private const uint FlagValueType = 1u << 0;
    private const uint FlagEnum = 1u << 1;
    private const uint FlagInterface = 1u << 2;
    private const uint FlagByReference = 1u << 3;
    private const uint FlagPointer = 1u << 4;
    private const uint FlagContainsGenericParameters = 1u << 5;
    private const uint FlagGenericTypeDefinition = 1u << 6;
    private const uint FlagGenericType = 1u << 7;
    private const uint FlagArray = 1u << 8;
    private const uint FlagSzArray = 1u << 9;
    private const uint FlagClass = 1u << 10;
    private const uint FlagSealed = 1u << 11;
    private const uint FlagNullable = 1u << 12;
    private const uint FlagAbstract = 1u << 13;
    private const uint FlagByRefLike = 1u << 16;
    private const uint FlagHasFinalizer = 1u << 29;
    private const uint FlagHasValueLayout = 1u << 30;

    public sealed record BuiltTypeTable(
        byte[] TableBytes,
        int Capacity,
        IReadOnlyDictionary<TypeDesc, int> TypeIds,
        IReadOnlyList<TypeDesc> OrderedTypes);

    public static BuiltTypeTable Build(
        AssemblyUniverse universe,
        TargetLayoutEngine layoutEngine,
        IEnumerable<TypeDesc> reachableTypes)
    {
        var ordered = new List<TypeDesc>();
        var typeIds = new Dictionary<TypeDesc, int>();

        void AddType(TypeDesc t)
        {
            if (t.ContainsGenericParameters) return;
            if (typeIds.ContainsKey(t)) return;
            int id = ordered.Count + 1; // 1-based IDs; 0 is unused
            ordered.Add(t);
            typeIds[t] = id;

            // Ensure base types, interfaces, element types, and generic args also have IDs
            if (t is DefinedTypeDesc dt)
            {
                var bt = universe.GetBaseType(dt);
                if (bt is not null) AddType(bt);
                foreach (var iface in universe.GetAllInterfaces(dt)) AddType(iface);
                foreach (var ga in dt.TypeArgs) AddType(ga);
                if (dt.DeclaringType is not null) AddType(dt.DeclaringType);
            }
            else if (t is SzArrayTypeDesc sz)
            {
                AddType(universe.ArrayType);
                AddType(sz.ElementType);
                foreach (var iface in universe.GetAllInterfaces(sz)) AddType(iface);
            }
            else if (t is MdArrayTypeDesc md)
            {
                AddType(universe.ArrayType);
                AddType(md.ElementType);
                foreach (var iface in universe.GetAllInterfaces(md)) AddType(iface);
            }
            else if (t is ByRefTypeDesc br) AddType(br.ElementType);
            else if (t is PointerTypeDesc pt) AddType(pt.ElementType);
        }

        // Always register core types first
        AddType(universe.ObjectType);
        AddType(universe.StringType);
        AddType(universe.ArrayType);
        AddType(universe.ValueTypeType);
        AddType(universe.EnumType);
        AddType(universe.TypeType);
        AddType(universe.RuntimeTypeType);
        AddType(universe.VoidType);
        AddType(universe.BooleanType);
        AddType(universe.CharType);
        AddType(universe.SByteType);
        AddType(universe.ByteType);
        AddType(universe.Int16Type);
        AddType(universe.UInt16Type);
        AddType(universe.Int32Type);
        AddType(universe.UInt32Type);
        AddType(universe.Int64Type);
        AddType(universe.UInt64Type);
        AddType(universe.SingleType);
        AddType(universe.DoubleType);
        AddType(universe.IntPtrType);
        AddType(universe.UIntPtrType);

        foreach (var t in reachableTypes) AddType(t);

        int capacity = ordered.Count + 1;
        int idBits = BitsNeeded((uint)capacity);

        // 1. Collect unique flag words (index 0 = 0 for unregistered)
        var flagWords = new List<uint> { 0 };
        var flagWordToIdx = new Dictionary<uint, int> { [0] = 0 };

        // 2. Collect unique reference bitmaps (1-based; 0 = no references)
        var bitmaps = new List<bool[]>();
        var bitmapKeyToIdx = new Dictionary<string, int>();

        int InternBitmap(bool[] bm)
        {
            int lastSet = -1;
            for (int i = 0; i < bm.Length; i++) if (bm[i]) lastSet = i;
            if (lastSet < 0) return 0;
            bool[] trimmed = bm[..(lastSet + 1)];
            string key = string.Concat(trimmed.Select(b => b ? '1' : '0'));
            if (bitmapKeyToIdx.TryGetValue(key, out int idx)) return idx;
            bitmaps.Add(trimmed);
            idx = bitmaps.Count; // 1-based
            bitmapKeyToIdx[key] = idx;
            return idx;
        }

        // 3. Collect unique layouts
        var layouts = new List<(uint Size, int RefBmIdx, uint ValSize, uint BoxedPayload, int ValRefBmIdx)>();
        var layoutToIdx = new Dictionary<(uint, int, uint, uint, int), int>();
        // Dummy layout 0
        layouts.Add((0, 0, 0, 0, 0));
        layoutToIdx[(0, 0, 0, 0, 0)] = 0;

        // 4. Collect unique shapes (index 0 = unregistered)
        var shapes = new List<(int FlagIdx, int LayoutIdx)>();
        var shapeToIdx = new Dictionary<(int, int), int>();
        shapes.Add((0, 0));
        shapeToIdx[(0, 0)] = 0;

        var shapeIdxByType = new int[capacity];
        var baseIdByType = new int[capacity];
        var assignableByType = new List<(int Id, bool IsDirectIface)>?[capacity];
        var relatedByType = new int[capacity];

        uint maxSize = 1;
        uint maxPayload = 1;
        int maxAssignableCount = 1;

        for (int i = 0; i < ordered.Count; i++)
        {
            var t = ordered[i];
            int id = i + 1;
            var layout = layoutEngine.GetLayout(t);

            uint flags = ComputeFlags(universe, t);
            if (!flagWordToIdx.TryGetValue(flags, out int flagIdx))
            {
                flagIdx = flagWords.Count;
                flagWords.Add(flags);
                flagWordToIdx[flags] = flagIdx;
            }

            uint objSize = (uint)layout.ObjectSize;
            int objBmIdx = InternBitmap(layout.ObjectRefBitmap);
            uint valSize = t.IsValueType ? (uint)layout.StorageSize : 0u;
            uint boxedPayload = t.IsValueType ? (uint)layout.BoxedPayloadOffset : 0u;
            int valBmIdx = t.IsValueType ? InternBitmap(layout.ValueRefBitmap) : 0;

            if (objSize > maxSize) maxSize = objSize;
            if (valSize > maxSize) maxSize = valSize;
            if (boxedPayload > maxPayload) maxPayload = boxedPayload;

            var lKey = (objSize, objBmIdx, valSize, boxedPayload, valBmIdx);
            if (!layoutToIdx.TryGetValue(lKey, out int layoutIdx))
            {
                layoutIdx = layouts.Count;
                layouts.Add(lKey);
                layoutToIdx[lKey] = layoutIdx;
            }

            var sKey = (flagIdx, layoutIdx);
            if (!shapeToIdx.TryGetValue(sKey, out int shapeIdx))
            {
                shapeIdx = shapes.Count;
                shapes.Add(sKey);
                shapeToIdx[sKey] = shapeIdx;
            }
            shapeIdxByType[id] = shapeIdx;

            // Base type
            if (t is DefinedTypeDesc dt)
            {
                var bt = universe.GetBaseType(dt);
                baseIdByType[id] = bt is not null && typeIds.TryGetValue(bt, out int bid) ? bid : 0;

                // Related type: Nullable<T> -> T, nested -> DeclaringType
                if (dt.IsNullable && typeIds.TryGetValue(dt.TypeArgs[0], out int uId))
                    relatedByType[id] = uId;
                else if (dt.DeclaringType is not null && typeIds.TryGetValue(dt.DeclaringType, out int dId))
                    relatedByType[id] = dId;
            }
            else if (t is SzArrayTypeDesc sz)
            {
                baseIdByType[id] = typeIds[universe.ArrayType];
                relatedByType[id] = typeIds[sz.ElementType];
            }
            else if (t is MdArrayTypeDesc md)
            {
                baseIdByType[id] = typeIds[universe.ArrayType];
                relatedByType[id] = typeIds[md.ElementType];
            }
            else if (t is ByRefTypeDesc br && typeIds.TryGetValue(br.ElementType, out int brEl))
            {
                relatedByType[id] = brEl;
            }
            else if (t is PointerTypeDesc pt && typeIds.TryGetValue(pt.ElementType, out int ptEl))
            {
                relatedByType[id] = ptEl;
            }

            // Extra assignable IDs (all implemented interfaces + covariant array targets)
            var extra = new List<(int Id, bool IsDirectIface)>();
            var directIfaces = t is DefinedTypeDesc dt2
                ? new HashSet<DefinedTypeDesc>(universe.GetDirectInterfaces(dt2))
                : new HashSet<DefinedTypeDesc>();
            foreach (var iface in universe.GetAllInterfaces(t))
            {
                if (typeIds.TryGetValue(iface, out int iid))
                {
                    extra.Add((iid, directIfaces.Contains(iface)));
                }
            }
            // Array covariance: T[] assignable to U[] when T,U ref types and T assignable to U
            if (t is SzArrayTypeDesc szT && szT.ElementType.IsReferenceType)
            {
                for (int j = 0; j < ordered.Count; j++)
                {
                    if (j != i && ordered[j] is SzArrayTypeDesc szU &&
                        szU.ElementType.IsReferenceType &&
                        universe.IsAssignableTo(szT.ElementType, szU.ElementType))
                    {
                        extra.Add((j + 1, false));
                    }
                }
            }
            if (extra.Count > 0)
            {
                assignableByType[id] = extra;
                if (extra.Count > maxAssignableCount) maxAssignableCount = extra.Count;
            }
        }

        // Compute bit widths
        int flagIndexBits = BitsNeeded((uint)flagWords.Count);
        int layoutIndexBits = BitsNeeded((uint)layouts.Count);
        int shapeIndexBits = BitsNeeded((uint)shapes.Count);
        int genDefBits = 0;
        int shapeBits = flagIndexBits + layoutIndexBits + genDefBits;
        int countBits = BitsNeeded((uint)(maxAssignableCount + 1));
        int sizeBits = BitsNeeded(maxSize + 1);
        int bitmapIndexBits = BitsNeeded((uint)(bitmaps.Count + 1));
        int payloadBits = BitsNeeded(maxPayload + 1);

        int maxBmLen = bitmaps.Count == 0 ? 1 : bitmaps.Max(b => b.Length);
        int bmLenBits = BitsNeeded((uint)(maxBmLen + 1));
        var bmOffsets = new int[bitmaps.Count];
        int bmCursor = 0;
        for (int i = 0; i < bitmaps.Count; i++)
        {
            bmOffsets[i] = bmCursor;
            bmCursor += bmLenBits + bitmaps[i].Length;
        }
        int bmOffsetBits = BitsNeeded((uint)(bmCursor + 1));

        var bw = new BitWriter();
        var header = new uint[HeaderFieldCount];

        // Reserve header bits (written at the end)
        bw.WriteZeros(HeaderBits);

        // Immediately after header: flag words (32 bits each)
        header[4] = (uint)flagWords.Count;
        foreach (uint fw in flagWords) bw.WriteBits(fw, 32);

        // Header[5]: default base by flag index (all 0; we encode all bases in explicit_bases)
        header[5] = (uint)bw.BitPosition;
        for (int i = 0; i < flagWords.Count; i++) bw.WriteBits(0, idBits);

        // Header[6]: shape index by type id
        header[6] = (uint)bw.BitPosition;
        for (int id = 0; id < capacity; id++) bw.WriteBits((uint)shapeIdxByType[id], shapeIndexBits);

        // Header[7]: assembly runs section (single run mapping all IDs to assembly 1)
        header[7] = (uint)bw.BitPosition;
        int asmBits = BitsNeeded((uint)(universe.Assemblies.Count + 1));
        bw.WriteBits((uint)asmBits, 6);
        bw.WriteBits((uint)universe.EntryAssembly.Index, asmBits);
        bw.WriteBits(1, idBits + 1); // 1 run
        bw.WriteBits(0, idBits);     // start id 0
        bw.WriteBits((uint)universe.EntryAssembly.Index, asmBits);

        // Header[8]: shapes table
        header[8] = (uint)bw.BitPosition;
        foreach (var (fi, li) in shapes)
        {
            bw.WriteBits((uint)fi, flagIndexBits);
            bw.WriteBits((uint)li, layoutIndexBits);
        }

        // Header[9] & Header[10]: layouts table
        header[9] = (uint)layouts.Count;
        header[10] = (uint)bw.BitPosition;
        foreach (var (sz, rbm, vsz, bpay, vrbm) in layouts)
        {
            bw.WriteBits(sz, sizeBits);
            bw.WriteBits((uint)rbm, bitmapIndexBits);
            bw.WriteBits(vsz, sizeBits);
            bw.WriteBits(bpay, payloadBits);
            bw.WriteBits((uint)vrbm, bitmapIndexBits);
        }

        // Header[12], [13], [14]: bitmaps section
        header[12] = (uint)bitmaps.Count;
        header[13] = (uint)bw.BitPosition;
        header[14] = (uint)bmOffsetBits | ((uint)bmLenBits << 6);
        for (int i = 0; i < bitmaps.Count; i++) bw.WriteBits((uint)bmOffsets[i], bmOffsetBits);
        for (int i = 0; i < bitmaps.Count; i++)
        {
            bw.WriteBits((uint)bitmaps[i].Length, bmLenBits);
            foreach (bool b in bitmaps[i]) bw.WriteBits(b ? 1u : 0u, 1);
        }

        // Header[15]: explicit bases
        header[15] = (uint)bw.BitPosition;
        for (int id = 0; id < capacity; id++) bw.WriteBits(baseIdByType[id] != 0 ? 1u : 0u, 1);
        for (int id = 0; id < capacity; id++)
        {
            if (baseIdByType[id] != 0) bw.WriteBits((uint)baseIdByType[id], idBits);
        }

        // Header[16]: assignable lists + trailing direct-interface flags
        header[16] = (uint)bw.BitPosition;
        for (int id = 0; id < capacity; id++) bw.WriteBits(assignableByType[id] is not null ? 1u : 0u, 1);
        var directFlags = new List<bool>();
        for (int id = 0; id < capacity; id++)
        {
            var list = assignableByType[id];
            if (list is null) continue;
            bw.WriteBits((uint)list.Count, countBits);
            foreach (var (targetId, isDirect) in list)
            {
                bw.WriteBits((uint)targetId, idBits);
                directFlags.Add(isDirect);
            }
        }
        foreach (bool df in directFlags) bw.WriteBits(df ? 1u : 0u, 1);

        // Header[17]/[18]: generic arguments section (omitted if 0)
        header[17] = 0;
        header[18] = 0;

        // Header[19]: related type section (with rank blocks of 256 bits)
        int rankBits = BitsNeeded((uint)(capacity + 1));
        bool anyRelated = relatedByType.Any(x => x != 0);
        if (anyRelated)
        {
            header[19] = (uint)bw.BitPosition;
            // Dictionary count = 0 => values are raw type IDs of width idBits
            bw.WriteBits(0, idBits + 1);
            // Presence bitmap
            for (int id = 0; id < capacity; id++) bw.WriteBits(relatedByType[id] != 0 ? 1u : 0u, 1);
            // Rank block directory (every 256 bits)
            int runningRank = 0;
            int blockCount = (capacity + 255) / 256;
            for (int blk = 0; blk < blockCount; blk++)
            {
                bw.WriteBits((uint)runningRank, rankBits);
                int end = Math.Min(capacity, (blk + 1) * 256);
                for (int id = blk * 256; id < end; id++)
                {
                    if (relatedByType[id] != 0) runningRank++;
                }
            }
            // Values
            for (int id = 0; id < capacity; id++)
            {
                if (relatedByType[id] != 0) bw.WriteBits((uint)relatedByType[id], idBits);
            }
        }
        else
        {
            header[19] = 0;
        }

        header[20] = 0; // assembly blob omitted unless needed

        header[0] = 1;
        header[1] = (uint)capacity;
        header[2] = (uint)idBits
            | ((uint)shapeIndexBits << 6)
            | ((uint)flagIndexBits << 12)
            | ((uint)layoutIndexBits << 18)
            | ((uint)shapeBits << 24);
        header[3] = (uint)countBits
            | (0u << 6)
            | ((uint)rankBits << 12)
            | (0u << 18)
            | ((uint)genDefBits << 24);
        header[11] = (uint)sizeBits
            | ((uint)bitmapIndexBits << 6)
            | ((uint)payloadBits << 12);

        // Add 8 bytes of trailing zero padding so 64-bit unaligned reads never overrun
        bw.WriteZeros(64);
        byte[] bytes = bw.ToByteArray();

        // Patch 21 header u32 words at offset 0
        for (int i = 0; i < HeaderFieldCount; i++)
        {
            uint v = header[i];
            int off = i * 4;
            bytes[off + 0] = (byte)(v & 0xFF);
            bytes[off + 1] = (byte)((v >> 8) & 0xFF);
            bytes[off + 2] = (byte)((v >> 16) & 0xFF);
            bytes[off + 3] = (byte)((v >> 24) & 0xFF);
        }

        return new BuiltTypeTable(bytes, capacity, typeIds, ordered);
    }

    private static uint ComputeFlags(AssemblyUniverse u, TypeDesc t)
    {
        uint f = 0;
        if (t.IsValueType) f |= FlagValueType | FlagHasValueLayout;
        if (t.IsEnum) f |= FlagEnum;
        if (t.IsInterface) f |= FlagInterface;
        if (t.IsByRef) f |= FlagByReference;
        if (t.IsPointer) f |= FlagPointer;
        if (t.ContainsGenericParameters) f |= FlagContainsGenericParameters;
        if (t.IsArray) f |= FlagArray;
        if (t.IsSzArray) f |= FlagSzArray | FlagClass | FlagSealed | (1u << 17);
        if (t is MdArrayTypeDesc md) f |= FlagClass | FlagSealed | ((uint)(md.Rank & 0x3f) << 17);
        if (t.IsByRefLike) f |= FlagByRefLike;
        if (t is DefinedTypeDesc dt)
        {
            if (dt.IsGenericInstance) f |= FlagGenericType;
            if (dt.IsNullable) f |= FlagNullable;
            if (!dt.IsValueType && !dt.IsInterface) f |= FlagClass;
            if (dt.IsSealed) f |= FlagSealed;
            if (dt.IsAbstract) f |= FlagAbstract;
            if (u.FindFinalizer(dt) is not null) f |= FlagHasFinalizer;
        }
        return f;
    }

    private static int BitsNeeded(uint maxExclusive)
    {
        if (maxExclusive <= 1) return 1;
        uint v = maxExclusive - 1;
        int bits = 0;
        while (v != 0) { bits++; v >>= 1; }
        return Math.Max(1, bits);
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = new();
        public int BitPosition { get; private set; }

        public void WriteBits(uint value, int width)
        {
            for (int i = 0; i < width; i++)
            {
                int byteIdx = BitPosition >> 3;
                int bitIdx = BitPosition & 7;
                while (_bytes.Count <= byteIdx) _bytes.Add(0);
                if (((value >> i) & 1u) != 0)
                {
                    _bytes[byteIdx] |= (byte)(1 << bitIdx);
                }
                BitPosition++;
            }
        }

        public void WriteZeros(int bitCount)
        {
            BitPosition += bitCount;
            int neededBytes = (BitPosition + 7) >> 3;
            while (_bytes.Count < neededBytes) _bytes.Add(0);
        }

        public byte[] ToByteArray() => _bytes.ToArray();
    }
}
