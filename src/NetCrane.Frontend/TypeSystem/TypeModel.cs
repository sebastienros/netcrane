// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace NetCrane.Frontend.TypeSystem;

public enum PrimitiveKind
{
    None,
    Void,
    Boolean,
    Char,
    SByte,
    Byte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Single,
    Double,
    IntPtr,
    UIntPtr,
    String,
    Object,
    TypedReference
}

public sealed class LoadedAssembly
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required PEReader PeReader { get; init; }
    public required MetadataReader Reader { get; init; }
    public required int Index { get; init; } // 1-based assembly index
    public Dictionary<string, TypeDefinitionHandle> TypesByFullName { get; } = new(StringComparer.Ordinal);
}

public abstract class TypeDesc : IEquatable<TypeDesc>
{
    public abstract string FullName { get; }
    public virtual string UniqueKey => FullName;
    public virtual PrimitiveKind Primitive => PrimitiveKind.None;
    public virtual bool IsValueType => false;
    public virtual bool IsEnum => false;
    public virtual bool IsInterface => false;
    public virtual bool IsAbstract => false;
    public virtual bool IsSealed => false;
    public virtual bool IsByRef => false;
    public virtual bool IsPointer => false;
    public virtual bool IsSzArray => false;
    public virtual bool IsMdArray => false;
    public virtual bool IsArray => IsSzArray || IsMdArray;
    public virtual bool IsByRefLike => false;
    public virtual bool IsDelegate => false;
    public virtual bool IsGenericParam => false;
    public virtual bool ContainsGenericParameters => false;

    public bool IsReferenceType => !IsValueType && !IsByRef && !IsPointer && Primitive != PrimitiveKind.Void && !IsGenericParam;
    public bool IsPrimitiveScalar => Primitive is PrimitiveKind.Boolean or PrimitiveKind.Char
        or PrimitiveKind.SByte or PrimitiveKind.Byte or PrimitiveKind.Int16 or PrimitiveKind.UInt16
        or PrimitiveKind.Int32 or PrimitiveKind.UInt32 or PrimitiveKind.Int64 or PrimitiveKind.UInt64
        or PrimitiveKind.Single or PrimitiveKind.Double or PrimitiveKind.IntPtr or PrimitiveKind.UIntPtr;

    public bool IsStruct => IsValueType && !IsPrimitiveScalar && !IsEnum && Primitive != PrimitiveKind.Void;

    public virtual TypeDesc Substitute(GenericContext ctx) => this;

    public abstract bool Equals(TypeDesc? other);
    public override bool Equals(object? obj) => obj is TypeDesc td && Equals(td);
    public abstract override int GetHashCode();
    public override string ToString() => FullName;
}

public sealed class DefinedTypeDesc : TypeDesc
{
    public required LoadedAssembly Assembly { get; init; }
    public required TypeDefinitionHandle Handle { get; init; }
    public required string Namespace { get; init; }
    public required string Name { get; init; }
    public required TypeDesc[] TypeArgs { get; init; }
    public required TypeAttributes Attributes { get; init; }
    public DefinedTypeDesc? DeclaringType { get; init; }
    public int GenericParameterCount { get; init; }

    private PrimitiveKind _primitive = PrimitiveKind.None;
    private bool _isValueType;
    private bool _isEnum;
    private bool _isDelegate;
    private bool _isByRefLike;
    private DefinedTypeDesc? _enumUnderlyingType;
    private string? _fullName;
    private string? _uniqueKey;
    private int _hashCode;

    public override PrimitiveKind Primitive => _primitive;
    public override bool IsValueType => _isValueType;
    public override bool IsEnum => _isEnum;
    public override bool IsInterface => (Attributes & TypeAttributes.Interface) != 0;
    public override bool IsAbstract => (Attributes & TypeAttributes.Abstract) != 0;
    public override bool IsSealed => (Attributes & TypeAttributes.Sealed) != 0;
    public override bool IsDelegate => _isDelegate;
    public override bool IsByRefLike => _isByRefLike;
    public DefinedTypeDesc? EnumUnderlyingType => _enumUnderlyingType;
    public bool IsGenericInstance => TypeArgs.Length > 0;
    public bool IsGenericTypeDefinition => GenericParameterCount > TypeArgs.Length;
    public bool IsNullable => Namespace == "System" && Name == "Nullable`1" && TypeArgs.Length == 1;

    public override bool ContainsGenericParameters
    {
        get
        {
            if (GenericParameterCount > TypeArgs.Length) return true;
            foreach (var t in TypeArgs)
            {
                if (t.ContainsGenericParameters) return true;
            }
            return false;
        }
    }

    internal void SetClassification(
        PrimitiveKind primitive,
        bool isValueType,
        bool isEnum,
        bool isDelegate,
        bool isByRefLike,
        DefinedTypeDesc? enumUnderlyingType)
    {
        _primitive = primitive;
        _isValueType = isValueType;
        _isEnum = isEnum;
        _isDelegate = isDelegate;
        _isByRefLike = isByRefLike;
        _enumUnderlyingType = enumUnderlyingType;
    }

    public override string FullName
    {
        get
        {
            if (_fullName is not null) return _fullName;
            string baseName = DeclaringType is not null
                ? $"{DeclaringType.BaseFullName}+{Name}"
                : string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
            if (TypeArgs.Length == 0)
            {
                _fullName = baseName;
            }
            else
            {
                _fullName = $"{baseName}<{string.Join(", ", TypeArgs.Select(a => a.FullName))}>";
            }
            return _fullName;
        }
    }

    public override string UniqueKey
    {
        get
        {
            if (_uniqueKey is not null) return _uniqueKey;
            int tok = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(Handle);
            string baseKey = $"[{Assembly.Index}:{tok:x8}]{BaseFullName}";
            _uniqueKey = TypeArgs.Length == 0
                ? baseKey
                : $"{baseKey}<{string.Join(", ", TypeArgs.Select(a => a.UniqueKey))}>";
            return _uniqueKey;
        }
    }

    public string BaseFullName => DeclaringType is not null
        ? $"{DeclaringType.BaseFullName}+{Name}"
        : string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";

    public TypeDefinition GetTypeDefinition() => Assembly.Reader.GetTypeDefinition(Handle);

    public override TypeDesc Substitute(GenericContext ctx)
    {
        if (TypeArgs.Length == 0) return this;
        bool changed = false;
        var newArgs = new TypeDesc[TypeArgs.Length];
        for (int i = 0; i < TypeArgs.Length; i++)
        {
            newArgs[i] = TypeArgs[i].Substitute(ctx);
            if (!ReferenceEquals(newArgs[i], TypeArgs[i])) changed = true;
        }
        return changed ? ctx.Universe.MakeGenericType(this, newArgs) : this;
    }

    public override bool Equals(TypeDesc? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is not DefinedTypeDesc d) return false;
        if (Assembly != d.Assembly || Handle != d.Handle || TypeArgs.Length != d.TypeArgs.Length) return false;
        for (int i = 0; i < TypeArgs.Length; i++)
        {
            if (!TypeArgs[i].Equals(d.TypeArgs[i])) return false;
        }
        return true;
    }

    public override int GetHashCode()
    {
        if (_hashCode != 0) return _hashCode;
        var hc = new HashCode();
        hc.Add(Assembly.Index);
        hc.Add(Handle);
        foreach (var t in TypeArgs) hc.Add(t);
        _hashCode = hc.ToHashCode();
        if (_hashCode == 0) _hashCode = 1;
        return _hashCode;
    }
}

public sealed class SzArrayTypeDesc : TypeDesc
{
    public TypeDesc ElementType { get; }
    public SzArrayTypeDesc(TypeDesc elementType) => ElementType = elementType;
    public override string FullName => $"{ElementType.FullName}[]";
    public override string UniqueKey => $"{ElementType.UniqueKey}[]";
    public override bool IsSzArray => true;
    public override bool IsSealed => true;
    public override bool ContainsGenericParameters => ElementType.ContainsGenericParameters;
    public override TypeDesc Substitute(GenericContext ctx)
    {
        var el = ElementType.Substitute(ctx);
        return ReferenceEquals(el, ElementType) ? this : ctx.Universe.MakeSzArray(el);
    }
    public override bool Equals(TypeDesc? other) => other is SzArrayTypeDesc a && ElementType.Equals(a.ElementType);
    public override int GetHashCode() => HashCode.Combine(17, ElementType);
}

public sealed class MdArrayTypeDesc : TypeDesc
{
    public TypeDesc ElementType { get; }
    public int Rank { get; }
    public MdArrayTypeDesc(TypeDesc elementType, int rank) { ElementType = elementType; Rank = rank; }
    public override string FullName => $"{ElementType.FullName}[{new string(',', Math.Max(0, Rank - 1))}]";
    public override string UniqueKey => $"{ElementType.UniqueKey}[{new string(',', Math.Max(0, Rank - 1))}]";
    public override bool IsMdArray => true;
    public override bool IsSealed => true;
    public override bool ContainsGenericParameters => ElementType.ContainsGenericParameters;
    public override TypeDesc Substitute(GenericContext ctx)
    {
        var el = ElementType.Substitute(ctx);
        return ReferenceEquals(el, ElementType) ? this : ctx.Universe.MakeMdArray(el, Rank);
    }
    public override bool Equals(TypeDesc? other) => other is MdArrayTypeDesc a && Rank == a.Rank && ElementType.Equals(a.ElementType);
    public override int GetHashCode() => HashCode.Combine(23, Rank, ElementType);
}

public sealed class ByRefTypeDesc : TypeDesc
{
    public TypeDesc ElementType { get; }
    public ByRefTypeDesc(TypeDesc elementType) => ElementType = elementType;
    public override string FullName => $"{ElementType.FullName}&";
    public override string UniqueKey => $"{ElementType.UniqueKey}&";
    public override bool IsByRef => true;
    public override bool ContainsGenericParameters => ElementType.ContainsGenericParameters;
    public override TypeDesc Substitute(GenericContext ctx)
    {
        var el = ElementType.Substitute(ctx);
        return ReferenceEquals(el, ElementType) ? this : ctx.Universe.MakeByRef(el);
    }
    public override bool Equals(TypeDesc? other) => other is ByRefTypeDesc b && ElementType.Equals(b.ElementType);
    public override int GetHashCode() => HashCode.Combine(31, ElementType);
}

public sealed class PointerTypeDesc : TypeDesc
{
    public TypeDesc ElementType { get; }
    public PointerTypeDesc(TypeDesc elementType) => ElementType = elementType;
    public override string FullName => $"{ElementType.FullName}*";
    public override string UniqueKey => $"{ElementType.UniqueKey}*";
    public override bool IsPointer => true;
    public override bool ContainsGenericParameters => ElementType.ContainsGenericParameters;
    public override TypeDesc Substitute(GenericContext ctx)
    {
        var el = ElementType.Substitute(ctx);
        return ReferenceEquals(el, ElementType) ? this : ctx.Universe.MakePointer(el);
    }
    public override bool Equals(TypeDesc? other) => other is PointerTypeDesc p && ElementType.Equals(p.ElementType);
    public override int GetHashCode() => HashCode.Combine(37, ElementType);
}

public sealed class FunctionPointerTypeDesc : TypeDesc
{
    public TypeDesc ReturnType { get; }
    public TypeDesc[] ParamTypes { get; }
    public FunctionPointerTypeDesc(TypeDesc returnType, TypeDesc[] paramTypes)
    {
        ReturnType = returnType;
        ParamTypes = paramTypes;
    }
    public override string FullName => $"delegate*<{string.Join(", ", ParamTypes.Select(p => p.FullName).Append(ReturnType.FullName))}>";
    public override string UniqueKey => $"delegate*<{string.Join(", ", ParamTypes.Select(p => p.UniqueKey).Append(ReturnType.UniqueKey))}>";
    public override bool IsPointer => true;
    public override bool ContainsGenericParameters => ReturnType.ContainsGenericParameters || ParamTypes.Any(p => p.ContainsGenericParameters);
    public override TypeDesc Substitute(GenericContext ctx)
    {
        var r = ReturnType.Substitute(ctx);
        var ps = ParamTypes.Select(p => p.Substitute(ctx)).ToArray();
        return new FunctionPointerTypeDesc(r, ps);
    }
    public override bool Equals(TypeDesc? other) => other is FunctionPointerTypeDesc fp && ReturnType.Equals(fp.ReturnType) && ParamTypes.SequenceEqual(fp.ParamTypes);
    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(41);
        hc.Add(ReturnType);
        foreach (var p in ParamTypes) hc.Add(p);
        return hc.ToHashCode();
    }
}

public sealed class GenericParamTypeDesc : TypeDesc
{
    public bool IsMethodParam { get; }
    public int Index { get; }
    public GenericParamTypeDesc(bool isMethodParam, int index) { IsMethodParam = isMethodParam; Index = index; }
    public override string FullName => IsMethodParam ? $"!!{Index}" : $"!{Index}";
    public override bool IsGenericParam => true;
    public override bool ContainsGenericParameters => true;

    public override TypeDesc Substitute(GenericContext ctx)
    {
        if (IsMethodParam)
        {
            if (Index < ctx.MethodTypeArgs.Length) return ctx.MethodTypeArgs[Index];
            return this;
        }
        else
        {
            if (Index < ctx.TypeArgs.Length) return ctx.TypeArgs[Index];
            return this;
        }
    }

    public override bool Equals(TypeDesc? other) => other is GenericParamTypeDesc g && IsMethodParam == g.IsMethodParam && Index == g.Index;
    public override int GetHashCode() => HashCode.Combine(43, IsMethodParam, Index);
}

public readonly record struct GenericContext(AssemblyUniverse Universe, TypeDesc[] TypeArgs, TypeDesc[] MethodTypeArgs)
{
    public static GenericContext Empty(AssemblyUniverse u) => new(u, Array.Empty<TypeDesc>(), Array.Empty<TypeDesc>());
}

public sealed class MethodDesc : IEquatable<MethodDesc>
{
    public required TypeDesc DeclaringType { get; init; }
    public required LoadedAssembly Assembly { get; init; }
    public required MethodDefinitionHandle Handle { get; init; } // Nil for synthetic array methods
    public required string Name { get; init; }
    public required TypeDesc[] MethodTypeArgs { get; init; }
    public required TypeDesc ReturnType { get; init; }
    public required TypeDesc[] ParamTypes { get; init; }
    public required MethodAttributes Attributes { get; init; }
    public required MethodImplAttributes ImplAttributes { get; init; }
    public required bool HasThis { get; init; }
    public string? DllImportModule { get; init; }
    public string? DllImportEntryPoint { get; init; }
    public bool DllImportSetLastError { get; init; }
    public bool IsSyntheticArrayMethod { get; init; }

    public bool IsStatic => !HasThis;
    public bool IsVirtual => (Attributes & MethodAttributes.Virtual) != 0;
    public bool IsAbstract => (Attributes & MethodAttributes.Abstract) != 0;
    public bool IsNewSlot => (Attributes & MethodAttributes.NewSlot) != 0;
    public bool IsInternalCall => (ImplAttributes & MethodImplAttributes.InternalCall) != 0;
    public bool IsRuntimeImpl => (ImplAttributes & MethodImplAttributes.Runtime) != 0;
    public bool IsPInvoke => (Attributes & MethodAttributes.PinvokeImpl) != 0 && DllImportEntryPoint is not null;
    public bool IsConstructor => Name == ".ctor";
    public bool IsStaticConstructor => Name == ".cctor";

    private int _hashCode;
    private string? _symbolName;

    public string FullDisplayName
    {
        get
        {
            string margs = MethodTypeArgs.Length > 0 ? $"<{string.Join(",", MethodTypeArgs.Select(a => a.FullName))}>" : "";
            return $"{DeclaringType.FullName}::{Name}{margs}({string.Join(",", ParamTypes.Select(p => p.FullName))})->{ReturnType.FullName}";
        }
    }

    public string UniqueDisplayName
    {
        get
        {
            string margs = MethodTypeArgs.Length > 0 ? $"<{string.Join(",", MethodTypeArgs.Select(a => a.UniqueKey))}>" : "";
            int mtok = Handle.IsNil ? 0 : System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(Handle);
            return $"[{Assembly.Index}:{mtok:x8}]{DeclaringType.UniqueKey}::{Name}{margs}({string.Join(",", ParamTypes.Select(p => p.UniqueKey))})->{ReturnType.UniqueKey}";
        }
    }

    public string SymbolName => _symbolName ??= ComputeSymbolName();

    private string ComputeSymbolName()
    {
        // Deterministic, valid ELF symbol name with stable 64-bit FNV-1a hash suffix to avoid collisions
        ulong h = 14695981039346656037UL;
        foreach (char c in UniqueDisplayName)
        {
            h ^= c;
            h *= 1099511628211UL;
        }
        int typeLen = Math.Min(40, DeclaringType.FullName.Length);
        int nameLen = Math.Min(23, Name.Length);
        Span<char> clean = stackalloc char[typeLen + 1 + nameLen];
        int pos = 0;
        for (int i = 0; i < typeLen; i++)
        {
            char c = DeclaringType.FullName[i];
            clean[pos++] = char.IsAsciiLetterOrDigit(c) ? c : '_';
        }
        clean[pos++] = '_';
        for (int i = 0; i < nameLen; i++)
        {
            char c = Name[i];
            clean[pos++] = char.IsAsciiLetterOrDigit(c) ? c : '_';
        }
        return $"nc_{new string(clean[..pos])}_{h:x16}";
    }

    public bool Equals(MethodDesc? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        if (IsSyntheticArrayMethod != other.IsSyntheticArrayMethod) return false;
        if (IsSyntheticArrayMethod)
        {
            return Name == other.Name && DeclaringType.Equals(other.DeclaringType) && ParamTypes.SequenceEqual(other.ParamTypes);
        }
        if (Assembly != other.Assembly || Handle != other.Handle || !DeclaringType.Equals(other.DeclaringType) || MethodTypeArgs.Length != other.MethodTypeArgs.Length)
            return false;
        for (int i = 0; i < MethodTypeArgs.Length; i++)
        {
            if (!MethodTypeArgs[i].Equals(other.MethodTypeArgs[i])) return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is MethodDesc m && Equals(m);

    public override int GetHashCode()
    {
        if (_hashCode != 0) return _hashCode;
        var hc = new HashCode();
        hc.Add(DeclaringType);
        hc.Add(Assembly.Index);
        hc.Add(Handle);
        hc.Add(Name);
        foreach (var t in MethodTypeArgs) hc.Add(t);
        _hashCode = hc.ToHashCode();
        if (_hashCode == 0) _hashCode = 1;
        return _hashCode;
    }

    public override string ToString() => FullDisplayName;
}

public sealed class FieldDesc : IEquatable<FieldDesc>
{
    public required DefinedTypeDesc DeclaringType { get; init; }
    public required LoadedAssembly Assembly { get; init; }
    public required FieldDefinitionHandle Handle { get; init; }
    public required string Name { get; init; }
    public required TypeDesc FieldType { get; init; }
    public required FieldAttributes Attributes { get; init; }
    public int? ExplicitOffset { get; init; }
    public int FieldRva { get; init; }

    public bool IsStatic => (Attributes & FieldAttributes.Static) != 0;
    public bool IsLiteral => (Attributes & FieldAttributes.Literal) != 0;
    public bool HasFieldRva => (Attributes & FieldAttributes.HasFieldRVA) != 0;

    public string StaticSymbolName
    {
        get
        {
            int ftok = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(Handle);
            string key = $"[{Assembly.Index}:{ftok:x8}]{DeclaringType.UniqueKey}::{Name}";
            ulong h = 14695981039346656037UL;
            foreach (char c in key) { h ^= c; h *= 1099511628211UL; }
            return $"nc_sf_{Sanitize(Name)}_{h:x16}";
        }
    }

    private static string Sanitize(string s)
    {
        var chars = s.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').Take(32).ToArray();
        return new string(chars);
    }

    public bool Equals(FieldDesc? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return Assembly == other.Assembly && Handle == other.Handle && DeclaringType.Equals(other.DeclaringType);
    }

    public override bool Equals(object? obj) => obj is FieldDesc f && Equals(f);
    public override int GetHashCode() => HashCode.Combine(DeclaringType, Assembly.Index, Handle);
    public override string ToString() => $"{DeclaringType.FullName}::{Name}";
}
