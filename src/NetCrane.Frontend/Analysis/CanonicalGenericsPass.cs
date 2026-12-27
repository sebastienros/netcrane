// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using NetCrane.Frontend.IL;
using NetCrane.Frontend.Layout;
using NetCrane.Frontend.Lowering;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Analysis;

public enum CanonDictSlotKind : byte
{
    TypeId = 0,
    ArrayAndElemTid = 1,
    StaticFieldAddr = 2,
    CalleeDictAddr = 3
}

public sealed record CanonDictSlot(
    int LocalSlotIndex,
    CanonDictSlotKind Kind,
    int Width = 1);

public sealed class CanonicalMethodGroup
{
    public required string CanonicalKey { get; init; }
    public required string CanonicalSymbol { get; init; }
    public required string? CanonDeclaringTypeKey { get; init; }
    public required MethodDesc Representative { get; init; }
    public required List<MethodDesc> Members { get; init; }
    public bool NeedsDictionary { get; set; }
    /// <summary>True when dictionary is loaded via nc_generic_dict_by_type[*(u32*)this]; false when passed as an explicit hidden Ptr argument.</summary>
    public bool DictFromThis { get; set; }
    /// <summary>For DictFromThis groups, base slot index within the declaring canonical type's shared dictionary.</summary>
    public int TypeDictBaseSlot { get; set; }
    public int LocalDictSlots { get; set; }
    public Dictionary<int, CanonDictSlot> DictSlotsByOffset { get; } = new();
    /// <summary>Concrete dictionary slot descriptors per member, aligned to [0..LocalDictSlots-1].</summary>
    public Dictionary<MethodDesc, List<CanonDictEntryValue>> MemberDictEntries { get; } = new();
}

public sealed record CanonDictEntryValue(
    CanonDictSlotKind Kind,
    TypeDesc? Type = null,
    TypeDesc? ElemType = null,
    FieldDesc? StaticField = null,
    MethodDesc? CalleeMethod = null);

public sealed class CanonicalGenericsPlan
{
    public static readonly CanonicalGenericsPlan Empty = new();

    public Dictionary<MethodDesc, CanonicalMethodGroup> MethodToGroup { get; } = new();
    public HashSet<MethodDesc> Representatives { get; } = new();
    public List<CanonicalMethodGroup> Groups { get; } = new();
    /// <summary>Explicit dictionary data symbol per concrete member for static/method-generic dict-taking groups.</summary>
    public Dictionary<MethodDesc, string> ExplicitDictSymbols { get; } = new();
    /// <summary>Canonical declaring type key -> ordered DictFromThis groups sharing that type's runtime dictionary.</summary>
    public Dictionary<string, List<CanonicalMethodGroup>> TypeDictGroupsByCanonType { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> TypeDictSlotCounts { get; } = new(StringComparer.Ordinal);
    /// <summary>Concrete allocated type -> canonical declaring type key whose runtime dictionary it populates.</summary>
    public Dictionary<DefinedTypeDesc, (string CanonTypeKey, DefinedTypeDesc MatchedGenericBase)> ConcreteTypeDictBindings { get; } = new();

    public bool HasTypeDictionaries => TypeDictGroupsByCanonType.Count > 0;
    public int DeduplicatedMethodCount => MethodToGroup.Count - Representatives.Count;

    public bool TryGetGroup(MethodDesc method, out CanonicalMethodGroup group) =>
        MethodToGroup.TryGetValue(method, out group!);

    public bool IsSkippedDuplicate(MethodDesc method) =>
        MethodToGroup.ContainsKey(method) && !Representatives.Contains(method);

    public string GetMethodSymbol(MethodDesc method) =>
        MethodToGroup.TryGetValue(method, out var g) ? g.CanonicalSymbol : method.SymbolName;

    public bool NeedsExplicitDictParam(MethodDesc method) =>
        MethodToGroup.TryGetValue(method, out var g) && g.NeedsDictionary && !g.DictFromThis;
}

/// <summary>
/// Whole-program canonical generic sharing pass (__Canon):
/// identifies generic method instantiations differing only in reference-type generic arguments
/// (with >= 2 reachable concrete instantiations) and merges them into a single shared NCIR function.
/// Context-free methods share with zero overhead; runtime-type-dependent methods (typeof(T), new T[],
/// isinst/castclass T, new Box&lt;T&gt;, static generic fields) use compact read-only per-type or per-method dictionaries.
/// </summary>
public static class CanonicalGenericsPass
{
    public static CanonicalGenericsPlan Build(
        AssemblyUniverse u,
        ClosedWorld world,
        TargetLayoutEngine layout,
        GcKind gc)
    {
        var plan = new CanonicalGenericsPlan();

        // Precompute methods that appear as virtual/interface dispatch targets (must keep exact ABI, no extra param)
        var virtualDispatchImpls = new HashSet<MethodDesc>();
        foreach (var kv in world.DispatchMap)
        {
            foreach (var (_, impl) in kv.Value)
                virtualDispatchImpls.Add(impl);
        }

        // Precompute allocated subtypes per open generic type def to avoid multi-level generic dict conflicts
        var allocatedDefinedTypes = world.AllocatedTypes.OfType<DefinedTypeDesc>().ToList();

        // 1. Group candidate reachable methods by canonical shape
        var buckets = new Dictionary<string, List<MethodDesc>>(StringComparer.Ordinal);
        foreach (var m in world.ReachableMethods)
        {
            if (!IsCandidateMethod(world, m, out string canonKey, out _))
                continue;
            if (!buckets.TryGetValue(canonKey, out var list))
            {
                list = new List<MethodDesc>();
                buckets[canonKey] = list;
            }
            list.Add(m);
        }

        // Keep only groups with >= 2 concrete members sharing identical managed ABI signature
        var activeGroups = new Dictionary<string, CanonicalMethodGroup>(StringComparer.Ordinal);
        var methodToActive = new Dictionary<MethodDesc, CanonicalMethodGroup>();
        int nextCanonId = 1;

        foreach (var (canonKey, members) in buckets)
        {
            if (members.Count < 2) continue;
            members.Sort((a, b) => string.CompareOrdinal(a.SymbolName, b.SymbolName));
            var rep = members[0];
            if (!AllMembersHaveCompatibleSignature(rep, members, layout))
                continue;

            string? canonDeclKey = GetCanonicalDeclaringTypeKey(rep.DeclaringType);
            string sym = $"nc_canon_{nextCanonId++}_{SanitizeShort(rep.DeclaringType is DefinedTypeDesc d ? d.Name : "T")}_{SanitizeShort(rep.Name)}";
            var group = new CanonicalMethodGroup
            {
                CanonicalKey = canonKey,
                CanonicalSymbol = sym,
                CanonDeclaringTypeKey = canonDeclKey,
                Representative = rep,
                Members = members
            };
            activeGroups[canonKey] = group;
            foreach (var m in members) methodToActive[m] = group;
        }

        if (activeGroups.Count == 0)
            return plan;

        // 2. Fixed-point validation across all active groups
        bool changed = true;
        while (changed)
        {
            changed = false;
            var toRemove = new List<string>();

            foreach (var (canonKey, group) in activeGroups)
            {
                bool prevNeedsDict = group.NeedsDictionary;
                bool prevDictFromThis = group.DictFromThis;

                if (!AnalyzeGroup(u, world, layout, gc, group, methodToActive, virtualDispatchImpls))
                {
                    toRemove.Add(canonKey);
                    changed = true;
                }
                else if (group.NeedsDictionary != prevNeedsDict || group.DictFromThis != prevDictFromThis)
                {
                    changed = true;
                }
            }

            foreach (var k in toRemove)
            {
                var g = activeGroups[k];
                activeGroups.Remove(k);
                foreach (var m in g.Members) methodToActive.Remove(m);
            }
        }

        if (activeGroups.Count == 0)
            return plan;

        // 3. Check type-dictionary hierarchy conflicts: if an allocated type inherits from TWO distinct
        // canonical generic types that BOTH want DictFromThis, drop the derived class's DictFromThis groups.
        var canonTypesWantingDict = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in activeGroups.Values)
        {
            if (g.NeedsDictionary && g.DictFromThis && g.CanonDeclaringTypeKey is not null)
                canonTypesWantingDict.Add(g.CanonDeclaringTypeKey);
        }

        if (canonTypesWantingDict.Count > 0)
        {
            var conflictedCanonTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var allocDt in allocatedDefinedTypes)
            {
                if (allocDt.IsValueType || allocDt.IsInterface) continue;
                int matches = 0;
                string? firstMatch = null;
                for (DefinedTypeDesc? cur = allocDt; cur is not null; cur = u.GetBaseType(cur))
                {
                    string? ck = GetCanonicalDeclaringTypeKey(cur);
                    if (ck is not null && canonTypesWantingDict.Contains(ck))
                    {
                        matches++;
                        firstMatch ??= ck;
                    }
                }
                if (matches > 1 && firstMatch is not null)
                {
                    conflictedCanonTypes.Add(firstMatch);
                }
            }

            if (conflictedCanonTypes.Count > 0)
            {
                var dropKeys = activeGroups
                    .Where(kv => kv.Value.NeedsDictionary && kv.Value.DictFromThis &&
                                 kv.Value.CanonDeclaringTypeKey is not null &&
                                 conflictedCanonTypes.Contains(kv.Value.CanonDeclaringTypeKey))
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var dk in dropKeys)
                {
                    var g = activeGroups[dk];
                    activeGroups.Remove(dk);
                    foreach (var m in g.Members) methodToActive.Remove(m);
                }
                // Re-run quick fixed point if anything depended on dropped groups
                bool rechanged = true;
                while (rechanged)
                {
                    rechanged = false;
                    var toRemove = new List<string>();
                    foreach (var (ck, g) in activeGroups)
                    {
                        if (!AnalyzeGroup(u, world, layout, gc, g, methodToActive, virtualDispatchImpls))
                        {
                            toRemove.Add(ck);
                            rechanged = true;
                        }
                    }
                    foreach (var k in toRemove)
                    {
                        var g = activeGroups[k];
                        activeGroups.Remove(k);
                        foreach (var m in g.Members) methodToActive.Remove(m);
                    }
                }
            }
        }

        // 4. Finalize plan: assign type-dict base slots and explicit method-dict symbols
        int nextDictSymId = 1;
        foreach (var group in activeGroups.Values.OrderBy(g => g.CanonicalSymbol, StringComparer.Ordinal))
        {
            plan.Groups.Add(group);
            plan.Representatives.Add(group.Representative);
            foreach (var m in group.Members)
            {
                plan.MethodToGroup[m] = group;
            }

            if (group.NeedsDictionary)
            {
                if (group.DictFromThis)
                {
                    string ck = group.CanonDeclaringTypeKey!;
                    if (!plan.TypeDictGroupsByCanonType.TryGetValue(ck, out var glist))
                    {
                        glist = new List<CanonicalMethodGroup>();
                        plan.TypeDictGroupsByCanonType[ck] = glist;
                        plan.TypeDictSlotCounts[ck] = 0;
                    }
                    group.TypeDictBaseSlot = plan.TypeDictSlotCounts[ck];
                    plan.TypeDictSlotCounts[ck] += group.LocalDictSlots;
                    glist.Add(group);
                }
                else
                {
                    foreach (var m in group.Members)
                    {
                        plan.ExplicitDictSymbols[m] = $"nc_mdict_{nextDictSymId++}";
                    }
                }
            }
        }

        // Bind every allocated concrete reference type to its canonical type dictionary (including subclasses!)
        if (plan.HasTypeDictionaries)
        {
            foreach (var allocDt in allocatedDefinedTypes)
            {
                if (allocDt.IsValueType || allocDt.IsInterface) continue;
                for (DefinedTypeDesc? cur = allocDt; cur is not null; cur = u.GetBaseType(cur))
                {
                    string? ck = GetCanonicalDeclaringTypeKey(cur);
                    if (ck is not null && plan.TypeDictGroupsByCanonType.ContainsKey(ck))
                    {
                        plan.ConcreteTypeDictBindings[allocDt] = (ck, cur);
                        break;
                    }
                }
            }
        }

        return plan;
    }

    private static bool IsCandidateMethod(ClosedWorld world, MethodDesc m, out string canonKey, out string? canonDeclKey)
    {
        canonKey = "";
        canonDeclKey = null;
        if (m.Equals(world.EntryPoint)) return false;
        if (m.Handle.IsNil || m.IsAbstract || m.IsInternalCall || m.IsPInvoke || m.IsRuntimeImpl ||
            m.IsSyntheticArrayMethod || m.IsStaticConstructor)
            return false;
        if (ReachabilityAnalyzer.IsReplacedIntrinsic(m)) return false;
        if (m.DeclaringType is not DefinedTypeDesc ddt) return false;

        bool hasRefTypeArg = false;
        foreach (var a in ddt.TypeArgs)
        {
            if (a.IsReferenceType) { hasRefTypeArg = true; break; }
        }
        if (!hasRefTypeArg)
        {
            foreach (var a in m.MethodTypeArgs)
            {
                if (a.IsReferenceType) { hasRefTypeArg = true; break; }
            }
        }
        if (!hasRefTypeArg) return false;

        var md = m.Assembly.Reader.GetMethodDefinition(m.Handle);
        if (md.RelativeVirtualAddress == 0) return false;

        canonDeclKey = GetCanonicalDeclaringTypeKey(ddt);
        string mArgsKey = FormatCanonicalArgs(m.MethodTypeArgs);
        canonKey = $"{canonDeclKey}::{MetadataTokens.GetRowNumber(m.Handle)}<{mArgsKey}>";
        return true;
    }

    public static string? GetCanonicalDeclaringTypeKey(TypeDesc declType)
    {
        if (declType is not DefinedTypeDesc ddt || ddt.TypeArgs.Length == 0) return null;
        bool hasRef = false;
        foreach (var a in ddt.TypeArgs)
        {
            if (a.IsReferenceType) { hasRef = true; break; }
        }
        if (!hasRef) return null;
        return $"{ddt.Assembly.Index}:{MetadataTokens.GetRowNumber(ddt.Handle)}<{FormatCanonicalArgs(ddt.TypeArgs)}>";
    }

    private static string FormatCanonicalArgs(TypeDesc[] args)
    {
        if (args.Length == 0) return "";
        var parts = new string[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            parts[i] = args[i].IsReferenceType ? "__Canon" : args[i].FullName;
        }
        return string.Join(",", parts);
    }

    private static bool AllMembersHaveCompatibleSignature(MethodDesc rep, List<MethodDesc> members, TargetLayoutEngine layout)
    {
        if (rep.HasThis && rep.DeclaringType.IsValueType)
        {
            var repL = layout.GetLayout(rep.DeclaringType);
            for (int i = 1; i < members.Count; i++)
            {
                var ml = layout.GetLayout(members[i].DeclaringType);
                if (ml.StorageSize != repL.StorageSize || !ml.ValueRefBitmap.SequenceEqual(repL.ValueRefBitmap))
                    return false;
            }
        }
        for (int i = 1; i < members.Count; i++)
        {
            var m = members[i];
            if (m.HasThis != rep.HasThis || m.ParamTypes.Length != rep.ParamTypes.Length) return false;
            if (!TypesHaveSameAbi(rep.ReturnType, m.ReturnType, layout)) return false;
            for (int p = 0; p < rep.ParamTypes.Length; p++)
            {
                if (!TypesHaveSameAbi(rep.ParamTypes[p], m.ParamTypes[p], layout)) return false;
            }
        }
        return true;
    }

    private static bool TypesHaveSameAbi(TypeDesc a, TypeDesc b, TargetLayoutEngine layout)
    {
        if (a.Equals(b)) return true;
        if (a.IsReferenceType && b.IsReferenceType) return true;
        if (a.IsByRef && b.IsByRef) return TypesHaveSameAbi(((ByRefTypeDesc)a).ElementType, ((ByRefTypeDesc)b).ElementType, layout);
        if (a.IsPointer && b.IsPointer) return true;
        if (a.IsStruct && b.IsStruct)
        {
            var la = layout.GetLayout(a);
            var lb = layout.GetLayout(b);
            return la.StorageSize == lb.StorageSize && la.ValueRefBitmap.SequenceEqual(lb.ValueRefBitmap);
        }
        return false;
    }

    private static bool TrimInfosMatch(MethodTrimInfo? a, MethodTrimInfo? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.ReachableOffsets.Count != b.ReachableOffsets.Count) return false;
        if (a.ForcedBranches.Count != b.ForcedBranches.Count) return false;
        if (a.ReachableExceptionRegions.Count != b.ReachableExceptionRegions.Count) return false;
        foreach (int off in a.ReachableOffsets)
        {
            if (!b.ReachableOffsets.Contains(off)) return false;
        }
        foreach (var kv in a.ForcedBranches)
        {
            if (!b.ForcedBranches.TryGetValue(kv.Key, out int target) || target != kv.Value)
                return false;
        }
        foreach (int eh in a.ReachableExceptionRegions)
        {
            if (!b.ReachableExceptionRegions.Contains(eh)) return false;
        }
        return true;
    }

    private static bool AnalyzeGroup(
        AssemblyUniverse u,
        ClosedWorld world,
        TargetLayoutEngine layout,
        GcKind gc,
        CanonicalMethodGroup group,
        Dictionary<MethodDesc, CanonicalMethodGroup> methodToActive,
        HashSet<MethodDesc> virtualDispatchImpls)
    {
        var members = group.Members;
        var rep = group.Representative;
        var md = rep.Assembly.Reader.GetMethodDefinition(rep.Handle);
        var insts = u.GetDecodedIl(rep.Assembly, rep.Handle, md.RelativeVirtualAddress);
        var body = rep.Assembly.PeReader.GetMethodBody(md.RelativeVirtualAddress);

        var genCtxs = new GenericContext[members.Count];
        for (int i = 0; i < members.Count; i++)
        {
            var dt = (DefinedTypeDesc)members[i].DeclaringType;
            genCtxs[i] = new GenericContext(u, dt.TypeArgs, members[i].MethodTypeArgs);
        }

        // Verify all members agree on compile-time CFG trimming (ReachableOffsets, ForcedBranches, ReachableExceptionRegions)
        // so that lowering the Representative with its MethodTrimInfo is 100% sound for every member in the group.
        var repTrim = world.MethodTrimInfos.GetValueOrDefault(rep);
        for (int i = 1; i < members.Count; i++)
        {
            var mTrim = world.MethodTrimInfos.GetValueOrDefault(members[i]);
            if (!TrimInfosMatch(repTrim, mTrim)) return false;
        }

        // Verify local variable layouts match across all members
        if (!body.LocalSignature.IsNil)
        {
            var repLocals = u.DecodeLocalVariables(rep.Assembly, body.LocalSignature, genCtxs[0]);
            for (int i = 1; i < members.Count; i++)
            {
                var mLocals = u.DecodeLocalVariables(rep.Assembly, body.LocalSignature, genCtxs[i]);
                if (mLocals.Length != repLocals.Length) return false;
                for (int l = 0; l < repLocals.Length; l++)
                {
                    if (!TypesHaveSameAbi(repLocals[l], mLocals[l], layout)) return false;
                }
            }
        }

        // Reject if any reachable catch handler type differs across members
        for (int ehi = 0; ehi < body.ExceptionRegions.Length; ehi++)
        {
            if (repTrim is not null && !repTrim.ReachableExceptionRegions.Contains(ehi)) continue;
            var eh = body.ExceptionRegions[ehi];
            if (eh.Kind == ExceptionRegionKind.Catch && !eh.CatchType.IsNil)
            {
                var c0 = u.ResolveTypeEntity(rep.Assembly, eh.CatchType, genCtxs[0]);
                for (int i = 1; i < members.Count; i++)
                {
                    var ci = u.ResolveTypeEntity(rep.Assembly, eh.CatchType, genCtxs[i]);
                    if (!ci.Equals(c0)) return false;
                }
            }
        }

        group.DictSlotsByOffset.Clear();
        group.MemberDictEntries.Clear();
        foreach (var m in members) group.MemberDictEntries[m] = new List<CanonDictEntryValue>();
        int nextSlot = 0;

        bool[] constrainedRef = new bool[members.Count];
        TypeDesc?[] constrainedTypes = new TypeDesc?[members.Count];

        for (int idx = 0; idx < insts.Count; idx++)
        {
            var ins = insts[idx];
            if (repTrim is not null && !repTrim.ReachableOffsets.Contains(ins.Offset))
            {
                Array.Clear(constrainedTypes);
                Array.Clear(constrainedRef);
                continue;
            }
            if (ins.OpCode == IlOpCode.Constrained)
            {
                var h = MetadataTokens.EntityHandle(ins.Token);
                for (int i = 0; i < members.Count; i++)
                {
                    constrainedTypes[i] = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[i]);
                    constrainedRef[i] = constrainedTypes[i]!.IsReferenceType;
                }
                bool allSame = true;
                bool allRef = true;
                for (int i = 0; i < members.Count; i++)
                {
                    if (!constrainedTypes[i]!.Equals(constrainedTypes[0])) allSame = false;
                    if (!constrainedRef[i]) allRef = false;
                }
                if (!allSame && !allRef) return false;
                continue;
            }
            if (ins.OpCode is IlOpCode.Volatile or IlOpCode.Unaligned or IlOpCode.Readonly or IlOpCode.Tail)
            {
                continue;
            }

            switch (ins.OpCode)
            {
                case IlOpCode.Ldfld:
                case IlOpCode.Ldflda:
                case IlOpCode.Stfld:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var f0 = u.ResolveFieldEntity(rep.Assembly, h, genCtxs[0]);
                    int off0 = layout.GetLayout(f0.DeclaringType).GetFieldOffset(f0);
                    for (int i = 1; i < members.Count; i++)
                    {
                        var fi = u.ResolveFieldEntity(rep.Assembly, h, genCtxs[i]);
                        int offi = layout.GetLayout(fi.DeclaringType).GetFieldOffset(fi);
                        if (offi != off0 || !TypesHaveSameAbi(f0.FieldType, fi.FieldType, layout))
                            return false;
                    }
                    break;
                }

                case IlOpCode.Ldsfld:
                case IlOpCode.Ldsflda:
                case IlOpCode.Stsfld:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var f0 = u.ResolveFieldEntity(rep.Assembly, h, genCtxs[0]);
                    bool allSame = true;
                    for (int i = 1; i < members.Count; i++)
                    {
                        var fi = u.ResolveFieldEntity(rep.Assembly, h, genCtxs[i]);
                        if (!fi.Equals(f0)) allSame = false;
                        if (!TypesHaveSameAbi(f0.FieldType, fi.FieldType, layout)) return false;
                    }
                    if (!allSame)
                    {
                        // Allow dictionary-backed static field address only if none have distinct .cctors and not a folded constant
                        if (ins.OpCode == IlOpCode.Ldsfld && CompileTimeConstants.TryEvalConstantStaticField(f0, out _))
                            return false;
                        for (int i = 0; i < members.Count; i++)
                        {
                            var fi = u.ResolveFieldEntity(rep.Assembly, h, genCtxs[i]);
                            if (world.StaticConstructors.ContainsKey(fi.DeclaringType))
                                return false;
                        }
                        group.DictSlotsByOffset[ins.Offset] = new CanonDictSlot(nextSlot++, CanonDictSlotKind.StaticFieldAddr);
                        for (int i = 0; i < members.Count; i++)
                        {
                            var fi = u.ResolveFieldEntity(rep.Assembly, h, genCtxs[i]);
                            group.MemberDictEntries[members[i]].Add(new CanonDictEntryValue(CanonDictSlotKind.StaticFieldAddr, StaticField: fi));
                        }
                    }
                    break;
                }

                case IlOpCode.Ldtoken:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    if (h.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                    {
                        var t0 = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[0]);
                        bool allSame = true;
                        for (int i = 1; i < members.Count; i++)
                        {
                            var ti = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[i]);
                            if (!ti.Equals(t0)) allSame = false;
                        }
                        if (!allSame)
                        {
                            group.DictSlotsByOffset[ins.Offset] = new CanonDictSlot(nextSlot++, CanonDictSlotKind.TypeId);
                            for (int i = 0; i < members.Count; i++)
                            {
                                var ti = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[i]);
                                group.MemberDictEntries[members[i]].Add(new CanonDictEntryValue(CanonDictSlotKind.TypeId, Type: ti));
                            }
                        }
                    }
                    else
                    {
                        // Field or method token must be identical across all members
                        for (int i = 1; i < members.Count; i++)
                        {
                            if (h.Kind is HandleKind.FieldDefinition or HandleKind.MemberReference)
                            {
                                try
                                {
                                    var f0 = u.ResolveFieldEntity(rep.Assembly, h, genCtxs[0]);
                                    var fi = u.ResolveFieldEntity(rep.Assembly, h, genCtxs[i]);
                                    if (!fi.Equals(f0)) return false;
                                }
                                catch { return false; }
                            }
                            else
                            {
                                var m0 = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[0]);
                                var mi = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[i]);
                                if (!mi.Equals(m0)) return false;
                            }
                        }
                    }
                    break;
                }

                case IlOpCode.Isinst:
                case IlOpCode.Castclass:
                case IlOpCode.Unbox_Any:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var t0 = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[0]);
                    bool allSame = true;
                    bool allRef = t0.IsReferenceType;
                    for (int i = 1; i < members.Count; i++)
                    {
                        var ti = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[i]);
                        if (!ti.Equals(t0)) allSame = false;
                        if (!ti.IsReferenceType) allRef = false;
                    }
                    if (!allSame)
                    {
                        if (!allRef) return false;
                        group.DictSlotsByOffset[ins.Offset] = new CanonDictSlot(nextSlot++, CanonDictSlotKind.TypeId);
                        for (int i = 0; i < members.Count; i++)
                        {
                            var ti = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[i]);
                            group.MemberDictEntries[members[i]].Add(new CanonDictEntryValue(CanonDictSlotKind.TypeId, Type: ti));
                        }
                    }
                    break;
                }

                case IlOpCode.Box:
                case IlOpCode.Sizeof:
                case IlOpCode.Initobj:
                case IlOpCode.Ldobj:
                case IlOpCode.Stobj:
                case IlOpCode.Cpobj:
                case IlOpCode.Ldelem:
                case IlOpCode.Stelem:
                case IlOpCode.Ldelema:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var t0 = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[0]);
                    bool allSame = true;
                    bool allRef = t0.IsReferenceType;
                    for (int i = 1; i < members.Count; i++)
                    {
                        var ti = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[i]);
                        if (!ti.Equals(t0)) allSame = false;
                        if (!ti.IsReferenceType) allRef = false;
                    }
                    if (!allSame && !allRef) return false;
                    break;
                }

                case IlOpCode.Unbox:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var t0 = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[0]);
                    for (int i = 1; i < members.Count; i++)
                    {
                        if (!u.ResolveTypeEntity(rep.Assembly, h, genCtxs[i]).Equals(t0)) return false;
                    }
                    break;
                }

                case IlOpCode.Newarr:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var el0 = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[0]);
                    bool allSame = true;
                    bool allRef = el0.IsReferenceType;
                    for (int i = 1; i < members.Count; i++)
                    {
                        var eli = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[i]);
                        if (!eli.Equals(el0)) allSame = false;
                        if (!eli.IsReferenceType) allRef = false;
                    }
                    if (!allSame)
                    {
                        if (!allRef) return false;
                        group.DictSlotsByOffset[ins.Offset] = new CanonDictSlot(nextSlot, CanonDictSlotKind.ArrayAndElemTid, Width: 2);
                        nextSlot += 2;
                        for (int i = 0; i < members.Count; i++)
                        {
                            var eli = u.ResolveTypeEntity(rep.Assembly, h, genCtxs[i]);
                            group.MemberDictEntries[members[i]].Add(
                                new CanonDictEntryValue(CanonDictSlotKind.ArrayAndElemTid, Type: u.MakeSzArray(eli), ElemType: eli));
                        }
                    }
                    break;
                }

                case IlOpCode.Newobj:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var c0 = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[0]);
                    bool allSame = true;
                    for (int i = 1; i < members.Count; i++)
                    {
                        var ci = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[i]);
                        if (!ci.Equals(c0)) allSame = false;
                    }
                    if (!allSame)
                    {
                        if (c0.DeclaringType == u.StringType || c0.DeclaringType.IsValueType) return false;
                        if (!methodToActive.TryGetValue(c0, out var ctorGroup)) return false;
                        if (ctorGroup.NeedsDictionary && !ctorGroup.DictFromThis) return false;
                        var l0 = layout.GetLayout(c0.DeclaringType);
                        bool hasRef0 = l0.ObjectRefBitmap.Any(b => b);

                        for (int i = 0; i < members.Count; i++)
                        {
                            var ci = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[i]);
                            if (!methodToActive.TryGetValue(ci, out var cg) || cg != ctorGroup) return false;
                            if (ci.DeclaringType is DefinedTypeDesc dti &&
                                (world.Finalizers.ContainsKey(dti) || world.StaticConstructors.ContainsKey(dti)))
                                return false;
                            var li = layout.GetLayout(ci.DeclaringType);
                            if (li.ObjectSize != l0.ObjectSize || li.ObjectRefBitmap.Any(b => b) != hasRef0)
                                return false;
                        }
                        group.DictSlotsByOffset[ins.Offset] = new CanonDictSlot(nextSlot++, CanonDictSlotKind.TypeId);
                        for (int i = 0; i < members.Count; i++)
                        {
                            var ci = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[i]);
                            group.MemberDictEntries[members[i]].Add(new CanonDictEntryValue(CanonDictSlotKind.TypeId, Type: ci.DeclaringType));
                        }
                    }
                    break;
                }

                case IlOpCode.Call:
                case IlOpCode.Callvirt:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var t0 = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[0]);

                    // Constant-folded calls: only share if ALL members fold to the exact same value
                    long cv0 = 0;
                    string cs0 = "";
                    bool zeroFold0 = constrainedTypes[0] is null && CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, gc, t0, out cv0, rep);
                    bool strFold0 = constrainedTypes[0] is null && CompileTimeConstants.TryEvalConstantStringCall(u, layout, gc, t0, out cs0);
                    if (zeroFold0 || strFold0)
                    {
                        for (int i = 1; i < members.Count; i++)
                        {
                            var ti = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[i]);
                            if (zeroFold0)
                            {
                                if (constrainedTypes[i] is not null || !CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, gc, ti, out long cvi, members[i]) || cvi != cv0)
                                    return false;
                            }
                            else
                            {
                                if (constrainedTypes[i] is not null || !CompileTimeConstants.TryEvalConstantStringCall(u, layout, gc, ti, out string csi) || csi != cs0)
                                    return false;
                            }
                        }
                        Array.Clear(constrainedTypes);
                        break;
                    }

                    bool allSame = true;
                    for (int i = 1; i < members.Count; i++)
                    {
                        var ti = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[i]);
                        if (!ti.Equals(t0)) allSame = false;
                    }

                    if (allSame)
                    {
                        // Even if target is identical, if target is a shared explicit-dict method, that shouldn't happen since allSame implies same concrete target
                        Array.Clear(constrainedTypes);
                        break;
                    }

                    // Targets differ across members: virtual call cannot share unless exact same vcall
                    if (ins.OpCode == IlOpCode.Callvirt && t0.IsVirtual)
                        return false;
                    if (constrainedTypes[0] is not null)
                        return false;

                    // All targets must resolve to the SAME surviving canonical method group!
                    if (!methodToActive.TryGetValue(t0, out var calleeGroup))
                        return false;
                    for (int i = 1; i < members.Count; i++)
                    {
                        var ti = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[i]);
                        if (!methodToActive.TryGetValue(ti, out var cgi) || cgi != calleeGroup)
                            return false;
                    }

                    if (calleeGroup.NeedsDictionary && !calleeGroup.DictFromThis)
                    {
                        group.DictSlotsByOffset[ins.Offset] = new CanonDictSlot(nextSlot++, CanonDictSlotKind.CalleeDictAddr);
                        for (int i = 0; i < members.Count; i++)
                        {
                            var ti = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[i]);
                            group.MemberDictEntries[members[i]].Add(new CanonDictEntryValue(CanonDictSlotKind.CalleeDictAddr, CalleeMethod: ti));
                        }
                    }
                    Array.Clear(constrainedTypes);
                    break;
                }

                case IlOpCode.Ldftn:
                case IlOpCode.Ldvirtftn:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var t0 = u.ResolveMethodEntity(rep.Assembly, h, genCtxs[0]);
                    for (int i = 1; i < members.Count; i++)
                    {
                        if (!u.ResolveMethodEntity(rep.Assembly, h, genCtxs[i]).Equals(t0))
                            return false;
                    }
                    break;
                }

                default:
                    Array.Clear(constrainedTypes);
                    break;
            }
        }

        group.LocalDictSlots = nextSlot;
        group.NeedsDictionary = nextSlot > 0;
        if (!group.NeedsDictionary)
        {
            group.DictFromThis = false;
            return true;
        }

        // Dictionary is needed: prefer DictFromThis (zero ABI change!) for instance methods on generic ref types
        if (rep.HasThis && !rep.DeclaringType.IsValueType && rep.MethodTypeArgs.Length == 0 && group.CanonDeclaringTypeKey is not null)
        {
            group.DictFromThis = true;
            return true;
        }

        // Otherwise use an explicit hidden Ptr dictionary parameter (allowed only for non-virtual, non-delegate targets)
        if (rep.IsVirtual) return false;
        foreach (var m in members)
        {
            if (world.DelegateTargets.Contains(m) || world.FunctionPointerTargets.Contains(m) || virtualDispatchImpls.Contains(m))
                return false;
        }
        group.DictFromThis = false;
        return true;
    }

    private static string SanitizeShort(string s)
    {
        var chars = new char[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            chars[i] = char.IsLetterOrDigit(c) ? c : '_';
        }
        return new string(chars);
    }
}
