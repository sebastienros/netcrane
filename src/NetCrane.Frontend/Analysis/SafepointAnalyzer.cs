// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using NetCrane.Frontend.IL;
using NetCrane.Frontend.Lowering;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Analysis;

/// <summary>
/// Closed-world interprocedural safepoint analysis.
/// Computes the set of reachable managed methods proven never to trigger a garbage collection
/// on any normal returning path (MayGcAndReturn == false).
///
/// Soundness:
/// - Any method with reachable exception handlers is excluded (it could catch an exception whose
///   allocation triggered GC and then resume/return normally).
/// - Any method that allocates on a returning path (newobj of ref type, newarr, box, calli,
///   localloc, or calling a static constructor / allocating callee) is marked MayGc.
/// - Optimistic backward fixed-point propagation over the closed-world call graph marks every
///   transitive caller of a MayGc method as MayGc, while preserving pure recursive cycles
///   (such as BenchNode.Check or TreeNode.CheckSum) as NoGc.
/// - Callers ONLY elide safepoints for calls to NoGcMethods when the caller itself has no
///   reachable exception handlers (if the caller has a catch/finally, a throwing callee that
///   allocates an exception object must still be treated as a safepoint).
/// </summary>
public static class SafepointAnalyzer
{
    public static HashSet<MethodDesc> ComputeNoGcMethods(CompilationContext ctx)
    {
        var u = ctx.Universe;
        var world = ctx.World;

        var candidates = new HashSet<MethodDesc>();
        foreach (var m in world.ReachableMethods)
        {
            if (m.IsSyntheticArrayMethod || m.Handle.IsNil || m.IsAbstract ||
                m.IsInternalCall || m.IsPInvoke || m.IsRuntimeImpl ||
                ReachabilityAnalyzer.IsReplacedIntrinsic(m))
                continue;

            var md = m.Assembly.Reader.GetMethodDefinition(m.Handle);
            if (md.RelativeVirtualAddress == 0) continue;

            if (!world.MethodTrimInfos.TryGetValue(m, out var trimInfo))
                continue;
            if (trimInfo.ReachableExceptionRegions.Count > 0)
                continue;

            candidates.Add(m);
        }

        var mayGc = new HashSet<MethodDesc>();
        var reverseCallers = new Dictionary<MethodDesc, List<MethodDesc>>();

        void AddEdge(MethodDesc caller, MethodDesc callee)
        {
            if (callee.Equals(caller)) return;
            if (!candidates.Contains(callee))
            {
                mayGc.Add(caller);
                return;
            }
            if (!reverseCallers.TryGetValue(callee, out var list))
            {
                list = new List<MethodDesc>();
                reverseCallers[callee] = list;
            }
            list.Add(caller);
        }

        foreach (var m in candidates)
        {
            var md = m.Assembly.Reader.GetMethodDefinition(m.Handle);
            var insts = u.GetDecodedIl(m.Assembly, m.Handle, md.RelativeVirtualAddress);
            var trimInfo = world.MethodTrimInfos[m];
            var typeArgs = m.DeclaringType is DefinedTypeDesc dt ? dt.TypeArgs : Array.Empty<TypeDesc>();
            var genCtx = new GenericContext(u, typeArgs, m.MethodTypeArgs);

            TypeDesc? constrainedType = null;
            bool methodMayGc = false;

            for (int i = 0; i < insts.Count && !methodMayGc; i++)
            {
                var ins = insts[i];
                if (!trimInfo.ReachableOffsets.Contains(ins.Offset))
                {
                    constrainedType = null;
                    continue;
                }

                switch (ins.OpCode)
                {
                    case IlOpCode.Constrained:
                        constrainedType = u.ResolveTypeEntity(m.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                        continue;
                    case IlOpCode.Volatile:
                    case IlOpCode.Unaligned:
                    case IlOpCode.Readonly:
                    case IlOpCode.Tail:
                        continue;

                    case IlOpCode.Call:
                    case IlOpCode.Callvirt:
                    {
                        var target = u.ResolveMethodEntity(m.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                        if (constrainedType is null &&
                            (CompileTimeConstants.TryEvalZeroArgConstantCall(u, ctx.Layout, ctx.Gc, target, out _) ||
                             CompileTimeConstants.TryEvalConstantStringCall(u, ctx.Layout, ctx.Gc, target, out _)))
                        {
                            break;
                        }

                        bool isVirtual = ins.OpCode == IlOpCode.Callvirt && target.IsVirtual;
                        if (constrainedType is not null)
                        {
                            if (!target.HasThis)
                            {
                                if (constrainedType is DefinedTypeDesc scdt)
                                {
                                    var direct = u.ResolveVirtualMethod(scdt, target);
                                    if (direct is not null) target = direct;
                                }
                                isVirtual = false;
                            }
                            else if (constrainedType.IsValueType && constrainedType is DefinedTypeDesc cdt)
                            {
                                var direct = u.ResolveVirtualMethod(cdt, target);
                                if (direct is not null && direct.DeclaringType.Equals(cdt))
                                {
                                    target = direct;
                                    isVirtual = false;
                                }
                                else
                                {
                                    // Boxes value type
                                    methodMayGc = true;
                                    break;
                                }
                            }
                            constrainedType = null;
                        }

                        if (isVirtual)
                        {
                            if (!world.DispatchMap.TryGetValue(target, out var impls))
                            {
                                // No concrete implementations -> throws / unreachable
                                break;
                            }
                            foreach (var impl in impls)
                            {
                                if (impl.ConcreteType.IsValueType)
                                {
                                    methodMayGc = true;
                                    break;
                                }
                                AddEdge(m, impl.Impl);
                                if (mayGc.Contains(m)) { methodMayGc = true; break; }
                            }
                            break;
                        }

                        if (InlineIntrinsics.CanInlineDirect(ctx, target)) break;
                        if (IsNeverReturningThrowHelper(target)) break;

                        if (!target.HasThis && target.DeclaringType is DefinedTypeDesc tdt &&
                            world.StaticConstructors.TryGetValue(tdt, out var cctor))
                        {
                            if (!(m.IsStaticConstructor && m.DeclaringType.Equals(tdt)))
                            {
                                AddEdge(m, cctor);
                                if (mayGc.Contains(m)) { methodMayGc = true; break; }
                            }
                        }

                        AddEdge(m, target);
                        if (mayGc.Contains(m)) methodMayGc = true;
                        break;
                    }

                    case IlOpCode.Newobj:
                    {
                        var ctor = u.ResolveMethodEntity(m.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                        if (!ctor.DeclaringType.IsValueType)
                        {
                            methodMayGc = true;
                        }
                        else if (!InlineIntrinsics.CanInlineDirect(ctx, ctor))
                        {
                            AddEdge(m, ctor);
                            if (mayGc.Contains(m)) methodMayGc = true;
                        }
                        constrainedType = null;
                        break;
                    }

                    case IlOpCode.Ldsfld:
                    case IlOpCode.Stsfld:
                    case IlOpCode.Ldsflda:
                    {
                        var f = u.ResolveFieldEntity(m.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                        if (!(ins.OpCode == IlOpCode.Ldsfld && CompileTimeConstants.TryEvalConstantStaticField(f, out _)) &&
                            world.StaticConstructors.TryGetValue(f.DeclaringType, out var cctor))
                        {
                            if (!(m.IsStaticConstructor && m.DeclaringType.Equals(f.DeclaringType)))
                            {
                                AddEdge(m, cctor);
                                if (mayGc.Contains(m)) methodMayGc = true;
                            }
                        }
                        constrainedType = null;
                        break;
                    }

                    case IlOpCode.Calli:
                    case IlOpCode.Newarr:
                    case IlOpCode.Box:
                    case IlOpCode.Localloc:
                        methodMayGc = true;
                        constrainedType = null;
                        break;

                    default:
                        constrainedType = null;
                        break;
                }
            }

            if (methodMayGc) mayGc.Add(m);
        }

        // Backward fixed-point propagation
        var worklist = new Queue<MethodDesc>(mayGc);
        while (worklist.Count > 0)
        {
            var cur = worklist.Dequeue();
            if (!reverseCallers.TryGetValue(cur, out var callers)) continue;
            foreach (var caller in callers)
            {
                if (mayGc.Add(caller))
                {
                    worklist.Enqueue(caller);
                }
            }
        }

        var noGc = new HashSet<MethodDesc>();
        foreach (var m in candidates)
        {
            if (!mayGc.Contains(m)) noGc.Add(m);
        }
        return noGc;
    }

    private static bool IsNeverReturningThrowHelper(MethodDesc target)
    {
        if (target.ReturnType.Primitive != PrimitiveKind.Void) return false;
        if (target.DeclaringType is not DefinedTypeDesc dt) return false;
        return dt.Name == "ThrowHelper" &&
               target.Name.StartsWith("Throw", StringComparison.Ordinal) &&
               !target.Name.StartsWith("ThrowIf", StringComparison.Ordinal);
    }
}
