// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using NetCrane.Frontend.IL;

namespace NetCrane.Frontend.TypeSystem;

public sealed class AssemblyUniverse : IDisposable
{
    private readonly List<LoadedAssembly> _assemblies = new();
    private readonly Dictionary<string, LoadedAssembly> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _searchDirs = new();
    private readonly Dictionary<string, string> _depsDllPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _exportedForwardsCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _sharedFrameworkDir;

    private readonly Dictionary<(int AsmIdx, TypeDefinitionHandle Handle, string ArgKey), DefinedTypeDesc> _definedTypes = new();
    private readonly Dictionary<TypeDesc, SzArrayTypeDesc> _szArrays = new();
    private readonly Dictionary<(TypeDesc, int), MdArrayTypeDesc> _mdArrays = new();
    private readonly Dictionary<TypeDesc, ByRefTypeDesc> _byRefs = new();
    private readonly Dictionary<TypeDesc, PointerTypeDesc> _pointers = new();
    private readonly Dictionary<(bool, int), GenericParamTypeDesc> _genericParams = new();

    private readonly Dictionary<DefinedTypeDesc, DefinedTypeDesc?> _baseTypeCache = new();
    private readonly Dictionary<DefinedTypeDesc, List<DefinedTypeDesc>> _interfacesCache = new();
    private readonly Dictionary<TypeDesc, HashSet<DefinedTypeDesc>> _allInterfacesCache = new();
    private readonly Dictionary<DefinedTypeDesc, List<FieldDesc>> _fieldsCache = new();
    private readonly Dictionary<DefinedTypeDesc, List<MethodDesc>> _methodsCache = new();
    private readonly Dictionary<DefinedTypeDesc, List<(MethodDesc Decl, MethodDesc Impl)>> _explicitImplsCache = new();
    private readonly Dictionary<(DefinedTypeDesc, MethodDesc), MethodDesc?> _resolveVirtualCache = new();
    private readonly Dictionary<(TypeDesc, TypeDesc), bool> _assignableCache = new();
    private readonly Dictionary<(int AsmIdx, TypeReferenceHandle Handle), DefinedTypeDesc> _typeRefCache = new();
    private readonly Dictionary<(DefinedTypeDesc, MethodDefinitionHandle), MethodDesc> _nonGenericMethodCache = new();
    private readonly Dictionary<(DefinedTypeDesc, MethodDefinitionHandle, string), MethodDesc> _genericMethodCache = new();
    private readonly Dictionary<(int AsmIdx, MethodDefinitionHandle Handle), List<IlInstruction>> _decodedIlCache = new();
    private readonly Dictionary<MethodDesc, MethodDesc> _methodIntern = new();

    public LoadedAssembly CoreLib { get; private set; } = null!;
    public LoadedAssembly EntryAssembly { get; private set; } = null!;
    public IReadOnlyList<LoadedAssembly> Assemblies => _assemblies;
    public string? SharedFrameworkDir => _sharedFrameworkDir;

    // Well-known core types
    public DefinedTypeDesc VoidType { get; private set; } = null!;
    public DefinedTypeDesc ObjectType { get; private set; } = null!;
    public DefinedTypeDesc StringType { get; private set; } = null!;
    public DefinedTypeDesc ValueTypeType { get; private set; } = null!;
    public DefinedTypeDesc EnumType { get; private set; } = null!;
    public DefinedTypeDesc ArrayType { get; private set; } = null!;
    public DefinedTypeDesc DelegateType { get; private set; } = null!;
    public DefinedTypeDesc MulticastDelegateType { get; private set; } = null!;
    public DefinedTypeDesc TypeType { get; private set; } = null!;
    public DefinedTypeDesc RuntimeTypeType { get; private set; } = null!;
    public DefinedTypeDesc BooleanType { get; private set; } = null!;
    public DefinedTypeDesc CharType { get; private set; } = null!;
    public DefinedTypeDesc SByteType { get; private set; } = null!;
    public DefinedTypeDesc ByteType { get; private set; } = null!;
    public DefinedTypeDesc Int16Type { get; private set; } = null!;
    public DefinedTypeDesc UInt16Type { get; private set; } = null!;
    public DefinedTypeDesc Int32Type { get; private set; } = null!;
    public DefinedTypeDesc UInt32Type { get; private set; } = null!;
    public DefinedTypeDesc Int64Type { get; private set; } = null!;
    public DefinedTypeDesc UInt64Type { get; private set; } = null!;
    public DefinedTypeDesc SingleType { get; private set; } = null!;
    public DefinedTypeDesc DoubleType { get; private set; } = null!;
    public DefinedTypeDesc IntPtrType { get; private set; } = null!;
    public DefinedTypeDesc UIntPtrType { get; private set; } = null!;
    public DefinedTypeDesc TypedReferenceType { get; private set; } = null!;
    public DefinedTypeDesc ExceptionType { get; private set; } = null!;

    public void Load(string coreLibPath, string entryAssemblyPath, IEnumerable<string>? extraAssemblies = null)
    {
        AddSearchDir(Path.GetDirectoryName(Path.GetFullPath(coreLibPath)));
        AddSearchDir(Path.GetDirectoryName(Path.GetFullPath(entryAssemblyPath)));

        string runtimeLoc = typeof(object).Assembly.Location;
        if (!string.IsNullOrEmpty(runtimeLoc))
        {
            string? fwDir = Path.GetDirectoryName(runtimeLoc);
            if (!string.IsNullOrEmpty(fwDir) && Directory.Exists(fwDir))
                _sharedFrameworkDir = fwDir;
        }

        LoadDepsJson(entryAssemblyPath);

        CoreLib = LoadAssemblyFile(coreLibPath);
        InitWellKnownTypes();

        if (extraAssemblies is not null)
        {
            foreach (var p in extraAssemblies)
            {
                AddSearchDir(Path.GetDirectoryName(Path.GetFullPath(p)));
                LoadAssemblyFile(p);
            }
        }

        EntryAssembly = LoadAssemblyFile(entryAssemblyPath);
    }

    private void LoadDepsJson(string entryAssemblyPath)
    {
        string fullEntry = Path.GetFullPath(entryAssemblyPath);
        string? entryDir = Path.GetDirectoryName(fullEntry);
        if (string.IsNullOrEmpty(entryDir)) return;

        string baseName = Path.GetFileNameWithoutExtension(fullEntry);
        string depsPath = Path.Combine(entryDir, baseName + ".deps.json");
        if (!File.Exists(depsPath)) return;

        string? nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrWhiteSpace(nugetRoot))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
                nugetRoot = Path.Combine(home, ".nuget", "packages");
        }

        try
        {
            using var stream = File.OpenRead(depsPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            var libPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("libraries", out var libsEl) && libsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var lib in libsEl.EnumerateObject())
                {
                    if (lib.Value.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                    {
                        string? p = pEl.GetString();
                        if (!string.IsNullOrEmpty(p)) libPaths[lib.Name] = p;
                    }
                }
            }

            if (root.TryGetProperty("targets", out var targetsEl) && targetsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var target in targetsEl.EnumerateObject())
                {
                    if (target.Value.ValueKind != JsonValueKind.Object) continue;
                    foreach (var pkg in target.Value.EnumerateObject())
                    {
                        if (pkg.Value.ValueKind != JsonValueKind.Object) continue;
                        libPaths.TryGetValue(pkg.Name, out string? pkgRelPath);

                        if (pkg.Value.TryGetProperty("runtime", out var rtEl) && rtEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var asset in rtEl.EnumerateObject())
                            {
                                RegisterDepsAsset(asset.Name, entryDir, nugetRoot, pkgRelPath);
                            }
                        }
                        if (pkg.Value.TryGetProperty("runtimeTargets", out var rtTargetsEl) && rtTargetsEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var asset in rtTargetsEl.EnumerateObject())
                            {
                                if (asset.Value.TryGetProperty("assetType", out var atEl) &&
                                    !string.Equals(atEl.GetString(), "runtime", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                RegisterDepsAsset(asset.Name, entryDir, nugetRoot, pkgRelPath);
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed or partial .deps.json files; fall back to normal directory probing
        }
    }

    private void RegisterDepsAsset(string assetRelPath, string entryDir, string? nugetRoot, string? pkgRelPath)
    {
        if (!assetRelPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return;
        string normalized = assetRelPath.Replace('/', Path.DirectorySeparatorChar);
        string fileName = Path.GetFileName(normalized);
        string asmName = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrEmpty(asmName) || _depsDllPaths.ContainsKey(asmName)) return;

        string localFlat = Path.Combine(entryDir, fileName);
        if (File.Exists(localFlat))
        {
            _depsDllPaths[asmName] = localFlat;
            return;
        }
        string localRel = Path.Combine(entryDir, normalized);
        if (File.Exists(localRel))
        {
            _depsDllPaths[asmName] = localRel;
            return;
        }
        if (!string.IsNullOrEmpty(nugetRoot) && !string.IsNullOrEmpty(pkgRelPath))
        {
            string nugetCandidate = Path.Combine(nugetRoot, pkgRelPath.Replace('/', Path.DirectorySeparatorChar), normalized);
            if (File.Exists(nugetCandidate))
            {
                _depsDllPaths[asmName] = nugetCandidate;
            }
        }
    }

    private void AddSearchDir(string? dir)
    {
        if (!string.IsNullOrEmpty(dir) && !_searchDirs.Contains(dir))
            _searchDirs.Add(dir);
    }

    public LoadedAssembly LoadAssemblyFile(string path)
    {
        string full = Path.GetFullPath(path);
        var stream = File.OpenRead(full);
        var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        string asmName = reader.GetString(reader.GetAssemblyDefinition().Name);
        if (_byName.TryGetValue(asmName, out var existing))
        {
            pe.Dispose();
            return existing;
        }
        var asm = new LoadedAssembly
        {
            Name = asmName,
            Path = full,
            PeReader = pe,
            Reader = reader,
            Index = _assemblies.Count + 1
        };
        foreach (var tdh in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(tdh);
            string fullName = GetRawTypeDefFullName(reader, td);
            asm.TypesByFullName[fullName] = tdh;
        }
        _assemblies.Add(asm);
        _byName[asmName] = asm;
        return asm;
    }

    private static string GetRawTypeDefFullName(MetadataReader r, TypeDefinition td)
    {
        string name = r.GetString(td.Name);
        var enc = td.GetDeclaringType();
        if (!enc.IsNil)
        {
            return $"{GetRawTypeDefFullName(r, r.GetTypeDefinition(enc))}+{name}";
        }
        string ns = r.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private void InitWellKnownTypes()
    {
        VoidType = ResolveCoreType("System.Void");
        ObjectType = ResolveCoreType("System.Object");
        StringType = ResolveCoreType("System.String");
        ValueTypeType = ResolveCoreType("System.ValueType");
        EnumType = ResolveCoreType("System.Enum");
        ArrayType = ResolveCoreType("System.Array");
        DelegateType = ResolveCoreType("System.Delegate");
        MulticastDelegateType = ResolveCoreType("System.MulticastDelegate");
        TypeType = ResolveCoreType("System.Type");
        RuntimeTypeType = ResolveCoreType("System.RuntimeType");
        BooleanType = ResolveCoreType("System.Boolean");
        CharType = ResolveCoreType("System.Char");
        SByteType = ResolveCoreType("System.SByte");
        ByteType = ResolveCoreType("System.Byte");
        Int16Type = ResolveCoreType("System.Int16");
        UInt16Type = ResolveCoreType("System.UInt16");
        Int32Type = ResolveCoreType("System.Int32");
        UInt32Type = ResolveCoreType("System.UInt32");
        Int64Type = ResolveCoreType("System.Int64");
        UInt64Type = ResolveCoreType("System.UInt64");
        SingleType = ResolveCoreType("System.Single");
        DoubleType = ResolveCoreType("System.Double");
        IntPtrType = ResolveCoreType("System.IntPtr");
        UIntPtrType = ResolveCoreType("System.UIntPtr");
        TypedReferenceType = ResolveCoreType("System.TypedReference");
        ExceptionType = ResolveCoreType("System.Exception");
    }

    public DefinedTypeDesc ResolveCoreType(string fullName)
    {
        if (CoreLib.TypesByFullName.TryGetValue(fullName, out var h))
            return GetDefinedType(CoreLib, h, Array.Empty<TypeDesc>());
        throw new InvalidOperationException($"CoreLib is missing required type '{fullName}'");
    }

    public DefinedTypeDesc? TryResolveCoreType(string fullName)
    {
        if (CoreLib.TypesByFullName.TryGetValue(fullName, out var h))
            return GetDefinedType(CoreLib, h, Array.Empty<TypeDesc>());
        return null;
    }

    public DefinedTypeDesc GetDefinedType(LoadedAssembly asm, TypeDefinitionHandle handle, TypeDesc[] typeArgs)
    {
        string key = typeArgs.Length == 0 ? "" : string.Join("|", typeArgs.Select(t => t.UniqueKey));
        if (_definedTypes.TryGetValue((asm.Index, handle, key), out var cached))
            return cached;

        var r = asm.Reader;
        var td = r.GetTypeDefinition(handle);
        string ns = r.GetString(td.Namespace);
        string name = r.GetString(td.Name);
        var declHandle = td.GetDeclaringType();
        DefinedTypeDesc? declType = null;
        if (!declHandle.IsNil)
        {
            var declTd = r.GetTypeDefinition(declHandle);
            int declArity = declTd.GetGenericParameters().Count;
            var declArgs = declArity > 0 && typeArgs.Length >= declArity
                ? typeArgs[..declArity]
                : Array.Empty<TypeDesc>();
            declType = GetDefinedType(asm, declHandle, declArgs);
        }

        var desc = new DefinedTypeDesc
        {
            Assembly = asm,
            Handle = handle,
            Namespace = ns,
            Name = name,
            TypeArgs = typeArgs,
            Attributes = td.Attributes,
            DeclaringType = declType,
            GenericParameterCount = td.GetGenericParameters().Count
        };

        // Insert into cache BEFORE classifying to break cycles (e.g., System.Object / System.Enum)
        _definedTypes[(asm.Index, handle, key)] = desc;
        ClassifyDefinedType(desc, td);
        return desc;
    }

    private void ClassifyDefinedType(DefinedTypeDesc desc, TypeDefinition td)
    {
        PrimitiveKind prim = PrimitiveKind.None;
        if (desc.Assembly == CoreLib && desc.DeclaringType is null && desc.Namespace == "System" && desc.TypeArgs.Length == 0)
        {
            prim = desc.Name switch
            {
                "Void" => PrimitiveKind.Void,
                "Boolean" => PrimitiveKind.Boolean,
                "Char" => PrimitiveKind.Char,
                "SByte" => PrimitiveKind.SByte,
                "Byte" => PrimitiveKind.Byte,
                "Int16" => PrimitiveKind.Int16,
                "UInt16" => PrimitiveKind.UInt16,
                "Int32" => PrimitiveKind.Int32,
                "UInt32" => PrimitiveKind.UInt32,
                "Int64" => PrimitiveKind.Int64,
                "UInt64" => PrimitiveKind.UInt64,
                "Single" => PrimitiveKind.Single,
                "Double" => PrimitiveKind.Double,
                "IntPtr" => PrimitiveKind.IntPtr,
                "UIntPtr" => PrimitiveKind.UIntPtr,
                "String" => PrimitiveKind.String,
                "Object" => PrimitiveKind.Object,
                "TypedReference" => PrimitiveKind.TypedReference,
                _ => PrimitiveKind.None
            };
        }

        bool isValueType = false;
        bool isEnum = false;
        bool isDelegate = false;
        bool isByRefLike = false;
        DefinedTypeDesc? enumUnderlying = null;

        if (!td.BaseType.IsNil)
        {
            string baseRaw = GetRawEntityName(desc.Assembly.Reader, td.BaseType);
            if (baseRaw == "System.ValueType" && !(desc.Namespace == "System" && desc.Name == "Enum"))
            {
                isValueType = true;
            }
            else if (baseRaw == "System.Enum")
            {
                isValueType = true;
                isEnum = true;
            }
            else if (baseRaw == "System.MulticastDelegate" || baseRaw == "System.Delegate")
            {
                isDelegate = true;
            }
        }

        // Check for IsByRefLikeAttribute
        var r = desc.Assembly.Reader;
        foreach (var cah in td.GetCustomAttributes())
        {
            var ca = r.GetCustomAttribute(cah);
            string attrType = GetCustomAttributeTypeName(r, ca);
            if (attrType == "System.Runtime.CompilerServices.IsByRefLikeAttribute")
            {
                isByRefLike = true;
                break;
            }
        }

        if (isEnum)
        {
            foreach (var fh in td.GetFields())
            {
                var fd = r.GetFieldDefinition(fh);
                if ((fd.Attributes & FieldAttributes.Static) == 0)
                {
                    var ft = fd.DecodeSignature(new SigProvider(this, desc.Assembly), GenericContext.Empty(this));
                    if (ft is DefinedTypeDesc dft) enumUnderlying = dft;
                    break;
                }
            }
            enumUnderlying ??= Int32Type;
        }

        desc.SetClassification(prim, isValueType, isEnum, isDelegate, isByRefLike, enumUnderlying);
    }

    public static string GetCustomAttributeTypeName(MetadataReader r, CustomAttribute ca)
    {
        if (ca.Constructor.Kind == HandleKind.MemberReference)
        {
            var mr = r.GetMemberReference((MemberReferenceHandle)ca.Constructor);
            return GetRawEntityName(r, mr.Parent);
        }
        if (ca.Constructor.Kind == HandleKind.MethodDefinition)
        {
            var md = r.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor);
            return GetRawTypeDefFullName(r, r.GetTypeDefinition(md.GetDeclaringType()));
        }
        return "";
    }

    private static string GetRawEntityName(MetadataReader r, EntityHandle h)
    {
        if (h.Kind == HandleKind.TypeDefinition)
            return GetRawTypeDefFullName(r, r.GetTypeDefinition((TypeDefinitionHandle)h));
        if (h.Kind == HandleKind.TypeReference)
        {
            var tr = r.GetTypeReference((TypeReferenceHandle)h);
            string name = r.GetString(tr.Name);
            if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
                return $"{GetRawEntityName(r, tr.ResolutionScope)}+{name}";
            string ns = r.GetString(tr.Namespace);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }
        return "";
    }

    public DefinedTypeDesc MakeGenericType(DefinedTypeDesc openOrClosed, TypeDesc[] typeArgs) =>
        GetDefinedType(openOrClosed.Assembly, openOrClosed.Handle, typeArgs);

    public SzArrayTypeDesc MakeSzArray(TypeDesc elem)
    {
        if (!_szArrays.TryGetValue(elem, out var arr))
        {
            arr = new SzArrayTypeDesc(elem);
            _szArrays[elem] = arr;
        }
        return arr;
    }

    public MdArrayTypeDesc MakeMdArray(TypeDesc elem, int rank)
    {
        if (!_mdArrays.TryGetValue((elem, rank), out var arr))
        {
            arr = new MdArrayTypeDesc(elem, rank);
            _mdArrays[(elem, rank)] = arr;
        }
        return arr;
    }

    public ByRefTypeDesc MakeByRef(TypeDesc elem)
    {
        if (!_byRefs.TryGetValue(elem, out var br))
        {
            br = new ByRefTypeDesc(elem);
            _byRefs[elem] = br;
        }
        return br;
    }

    public PointerTypeDesc MakePointer(TypeDesc elem)
    {
        if (!_pointers.TryGetValue(elem, out var p))
        {
            p = new PointerTypeDesc(elem);
            _pointers[elem] = p;
        }
        return p;
    }

    public GenericParamTypeDesc MakeGenericParam(bool isMethod, int index)
    {
        if (!_genericParams.TryGetValue((isMethod, index), out var gp))
        {
            gp = new GenericParamTypeDesc(isMethod, index);
            _genericParams[(isMethod, index)] = gp;
        }
        return gp;
    }

    public DefinedTypeDesc? GetBaseType(DefinedTypeDesc type)
    {
        if (_baseTypeCache.TryGetValue(type, out var cached)) return cached;
        var td = type.GetTypeDefinition();
        if (td.BaseType.IsNil)
        {
            _baseTypeCache[type] = null;
            return null;
        }
        var ctx = new GenericContext(this, type.TypeArgs, Array.Empty<TypeDesc>());
        var resolved = ResolveTypeEntity(type.Assembly, td.BaseType, ctx) as DefinedTypeDesc;
        _baseTypeCache[type] = resolved;
        return resolved;
    }

    public IReadOnlyList<DefinedTypeDesc> GetDirectInterfaces(DefinedTypeDesc type)
    {
        if (_interfacesCache.TryGetValue(type, out var cached)) return cached;
        var list = new List<DefinedTypeDesc>();
        var td = type.GetTypeDefinition();
        var ctx = new GenericContext(this, type.TypeArgs, Array.Empty<TypeDesc>());
        var r = type.Assembly.Reader;
        foreach (var iih in td.GetInterfaceImplementations())
        {
            var ii = r.GetInterfaceImplementation(iih);
            if (ResolveTypeEntity(type.Assembly, ii.Interface, ctx) is DefinedTypeDesc iface)
                list.Add(iface);
        }
        _interfacesCache[type] = list;
        return list;
    }

    public IReadOnlySet<DefinedTypeDesc> GetAllInterfaces(TypeDesc type)
    {
        if (_allInterfacesCache.TryGetValue(type, out var cached)) return cached;
        var seen = new HashSet<DefinedTypeDesc>();
        if (type is DefinedTypeDesc dt)
        {
            CollectInterfaces(dt, seen);
        }
        else if (type is SzArrayTypeDesc sz)
        {
            // T[] implements System.Array's interfaces + IList<T>, ICollection<T>, IEnumerable<T>, IReadOnlyList<T>, IReadOnlyCollection<T>
            CollectInterfaces(ArrayType, seen);
            foreach (var ifaceName in new[]
            {
                "System.Collections.Generic.IList`1",
                "System.Collections.Generic.ICollection`1",
                "System.Collections.Generic.IEnumerable`1",
                "System.Collections.Generic.IReadOnlyList`1",
                "System.Collections.Generic.IReadOnlyCollection`1"
            })
            {
                var open = TryResolveCoreType(ifaceName);
                if (open is not null)
                {
                    var closed = MakeGenericType(open, new[] { sz.ElementType });
                    if (seen.Add(closed)) CollectInterfaces(closed, seen);
                }
            }
        }
        else if (type is MdArrayTypeDesc)
        {
            CollectInterfaces(ArrayType, seen);
        }
        _allInterfacesCache[type] = seen;
        return seen;
    }

    private void CollectInterfaces(DefinedTypeDesc dt, HashSet<DefinedTypeDesc> seen)
    {
        for (var cur = dt; cur is not null; cur = GetBaseType(cur))
        {
            foreach (var iface in GetDirectInterfaces(cur))
            {
                if (seen.Add(iface)) CollectInterfaces(iface, seen);
            }
        }
    }

    public IReadOnlyList<FieldDesc> GetDeclaredFields(DefinedTypeDesc type)
    {
        if (_fieldsCache.TryGetValue(type, out var cached)) return cached;
        var list = new List<FieldDesc>();
        var td = type.GetTypeDefinition();
        var r = type.Assembly.Reader;
        var ctx = new GenericContext(this, type.TypeArgs, Array.Empty<TypeDesc>());
        var sigProvider = new SigProvider(this, type.Assembly);

        foreach (var fh in td.GetFields())
        {
            var fd = r.GetFieldDefinition(fh);
            var ft = fd.DecodeSignature(sigProvider, ctx);
            int offset = fd.GetOffset();
            int rva = (fd.Attributes & FieldAttributes.HasFieldRVA) != 0 ? fd.GetRelativeVirtualAddress() : 0;
            list.Add(new FieldDesc
            {
                DeclaringType = type,
                Assembly = type.Assembly,
                Handle = fh,
                Name = r.GetString(fd.Name),
                FieldType = ft,
                Attributes = fd.Attributes,
                ExplicitOffset = offset >= 0 ? offset : null,
                FieldRva = rva
            });
        }
        _fieldsCache[type] = list;
        return list;
    }

    public IReadOnlyList<MethodDesc> GetDeclaredMethods(DefinedTypeDesc type)
    {
        if (_methodsCache.TryGetValue(type, out var cached)) return cached;
        var list = new List<MethodDesc>();
        var td = type.GetTypeDefinition();
        var r = type.Assembly.Reader;
        foreach (var mh in td.GetMethods())
        {
            var md = r.GetMethodDefinition(mh);
            int mGenCount = md.GetGenericParameters().Count;
            if (mGenCount == 0)
            {
                list.Add(GetMethod(type, mh, Array.Empty<TypeDesc>()));
            }
        }
        _methodsCache[type] = list;
        return list;
    }

    public MethodDesc GetMethod(DefinedTypeDesc declaringType, MethodDefinitionHandle mh, TypeDesc[] methodTypeArgs)
    {
        string? mKey = null;
        if (methodTypeArgs.Length == 0)
        {
            if (_nonGenericMethodCache.TryGetValue((declaringType, mh), out var cachedNg))
                return cachedNg;
        }
        else
        {
            mKey = string.Join("|", methodTypeArgs.Select(t => t.UniqueKey));
            if (_genericMethodCache.TryGetValue((declaringType, mh, mKey), out var cachedG))
                return cachedG;
        }

        var r = declaringType.Assembly.Reader;
        var md = r.GetMethodDefinition(mh);
        var ctx = new GenericContext(this, declaringType.TypeArgs, methodTypeArgs);
        var sig = md.DecodeSignature(new SigProvider(this, declaringType.Assembly), ctx);
        string name = r.GetString(md.Name);

        string? dllMod = null;
        string? dllEntry = null;
        bool dllSetLastError = false;
        if ((md.Attributes & MethodAttributes.PinvokeImpl) != 0)
        {
            var imp = md.GetImport();
            if (!imp.Module.IsNil)
            {
                dllMod = r.GetString(r.GetModuleReference(imp.Module).Name);
                dllEntry = r.GetString(imp.Name);
                if (string.IsNullOrEmpty(dllEntry)) dllEntry = name;
                dllSetLastError = (imp.Attributes & MethodImportAttributes.SetLastError) != 0;
            }
        }

        var candidate = new MethodDesc
        {
            DeclaringType = declaringType,
            Assembly = declaringType.Assembly,
            Handle = mh,
            Name = name,
            MethodTypeArgs = methodTypeArgs,
            ReturnType = sig.ReturnType,
            ParamTypes = sig.ParameterTypes.ToArray(),
            Attributes = md.Attributes,
            ImplAttributes = md.ImplAttributes,
            HasThis = sig.Header.IsInstance,
            DllImportModule = dllMod,
            DllImportEntryPoint = dllEntry,
            DllImportSetLastError = dllSetLastError
        };
        if (!_methodIntern.TryGetValue(candidate, out var interned))
        {
            _methodIntern[candidate] = candidate;
            interned = candidate;
        }
        if (methodTypeArgs.Length == 0)
            _nonGenericMethodCache[(declaringType, mh)] = interned;
        else
            _genericMethodCache[(declaringType, mh, mKey!)] = interned;
        return interned;
    }

    /// <summary>
    /// Distinguishes the two meanings of <c>ldftn</c>: a delegate construction (<c>ldftn; newobj SomeDelegate::.ctor</c>),
    /// which carries a MethodId, and a raw function pointer (<c>delegate*&lt;...&gt; p = &amp;M</c>), which must be a code address.
    /// </summary>
    public bool IsDelegateLdftn(LoadedAssembly asm, List<IlInstruction> insts, int index, GenericContext ctx)
    {
        if (index + 1 >= insts.Count || insts[index + 1].OpCode != IlOpCode.Newobj) return false;
        var ctor = ResolveMethodEntity(asm, System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(insts[index + 1].Token), ctx);
        return ctor.DeclaringType.IsDelegate;
    }

    public TypeDesc ResolveTypeEntity(LoadedAssembly scopeAsm, EntityHandle handle, GenericContext ctx)
    {
        var r = scopeAsm.Reader;
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
            {
                var tdh = (TypeDefinitionHandle)handle;
                var td = r.GetTypeDefinition(tdh);
                int gpCount = td.GetGenericParameters().Count;
                var args = gpCount == 0 ? Array.Empty<TypeDesc>() :
                    (ctx.TypeArgs.Length == gpCount ? ctx.TypeArgs : Enumerable.Range(0, gpCount).Select(i => (TypeDesc)MakeGenericParam(false, i)).ToArray());
                return GetDefinedType(scopeAsm, tdh, args);
            }
            case HandleKind.TypeReference:
                return ResolveTypeReference(scopeAsm, (TypeReferenceHandle)handle);
            case HandleKind.TypeSpecification:
            {
                var ts = r.GetTypeSpecification((TypeSpecificationHandle)handle);
                return ts.DecodeSignature(new SigProvider(this, scopeAsm), ctx);
            }
            default:
                throw new NotSupportedException($"Unsupported type handle kind: {handle.Kind}");
        }
    }

    public DefinedTypeDesc ResolveTypeReference(LoadedAssembly scopeAsm, TypeReferenceHandle trh)
    {
        var key = (scopeAsm.Index, trh);
        if (_typeRefCache.TryGetValue(key, out var cached)) return cached;
        var resolved = ResolveTypeReferenceCore(scopeAsm, trh);
        _typeRefCache[key] = resolved;
        return resolved;
    }

    private DefinedTypeDesc ResolveTypeReferenceCore(LoadedAssembly scopeAsm, TypeReferenceHandle trh)
    {
        var r = scopeAsm.Reader;
        var tr = r.GetTypeReference(trh);
        string fullName = GetRawEntityName(r, trh);

        // Determine target assembly name
        EntityHandle topScope = tr.ResolutionScope;
        while (topScope.Kind == HandleKind.TypeReference)
        {
            topScope = r.GetTypeReference((TypeReferenceHandle)topScope).ResolutionScope;
        }

        string? targetAsmName = null;
        if (topScope.Kind == HandleKind.AssemblyReference)
        {
            targetAsmName = r.GetString(r.GetAssemblyReference((AssemblyReferenceHandle)topScope).Name);
        }

        // 1. Always unify CoreLib types first when referenced through a standard BCL facade
        if (targetAsmName is not null && IsCoreLibFacadeName(targetAsmName) &&
            CoreLib.TypesByFullName.TryGetValue(fullName, out var coreFirst))
        {
            return GetDefinedType(CoreLib, coreFirst, Array.Empty<TypeDesc>());
        }

        // 2. Check specific assembly: already loaded -> .deps.json -> search dirs -> upstream pure-IL shared framework
        if (targetAsmName is not null)
        {
            var found = TryResolveFromAssemblyName(targetAsmName, fullName, depth: 0);
            if (found is not null) return found;
        }

        // 3. Fallback to CoreLib (handles System.Runtime, System.Console, System.Private.CoreLib, mscorlib, netstandard!)
        if (CoreLib.TypesByFullName.TryGetValue(fullName, out var coreH))
        {
            return GetDefinedType(CoreLib, coreH, Array.Empty<TypeDesc>());
        }

        // 4. Fallback search across all loaded assemblies
        foreach (var asm in _assemblies)
        {
            if (asm.TypesByFullName.TryGetValue(fullName, out var h3))
                return GetDefinedType(asm, h3, Array.Empty<TypeDesc>());
        }

        throw new InvalidOperationException($"Could not resolve TypeReference '{fullName}' (from assembly '{targetAsmName ?? scopeAsm.Name}')");
    }

    private DefinedTypeDesc? TryResolveFromAssemblyName(string asmName, string fullName, int depth)
    {
        if (depth > 4) return null;

        // Already loaded?
        if (_byName.TryGetValue(asmName, out var loaded))
        {
            if (loaded.TypesByFullName.TryGetValue(fullName, out var h1))
                return GetDefinedType(loaded, h1, Array.Empty<TypeDesc>());
            var fwd = TryFollowExportedType(loaded.Path, asmName, fullName, depth);
            if (fwd is not null) return fwd;
        }

        // NuGet / local runtime asset from .deps.json
        if (_depsDllPaths.TryGetValue(asmName, out var depsPath) && File.Exists(depsPath))
        {
            var newly = LoadAssemblyFile(depsPath);
            if (newly.TypesByFullName.TryGetValue(fullName, out var hd))
                return GetDefinedType(newly, hd, Array.Empty<TypeDesc>());
            var fwd = TryFollowExportedType(depsPath, asmName, fullName, depth);
            if (fwd is not null) return fwd;
        }

        // Local search directories (if not a standard CoreLib facade)
        if (!IsCoreLibFacadeName(asmName))
        {
            foreach (var dir in _searchDirs)
            {
                string candidate = Path.Combine(dir, asmName + ".dll");
                if (File.Exists(candidate))
                {
                    var newly = LoadAssemblyFile(candidate);
                    if (newly.TypesByFullName.TryGetValue(fullName, out var h2))
                        return GetDefinedType(newly, h2, Array.Empty<TypeDesc>());
                }
            }
        }

        // Selective upstream pure-IL shared framework assembly loading (e.g., System.Linq, System.Text.RegularExpressions,
        // System.Collections.Immutable, System.Collections.Specialized) — NEVER loads System.Private.CoreLib / mscorlib.
        if (_sharedFrameworkDir is not null && !IsForbiddenUpstreamCoreName(asmName))
        {
            string fwCandidate = Path.Combine(_sharedFrameworkDir, asmName + ".dll");
            if (File.Exists(fwCandidate))
            {
                // First follow ECMA-335 ExportedType type-forwarders without loading pure facades into _assemblies
                var fwd = TryFollowExportedType(fwCandidate, asmName, fullName, depth);
                if (fwd is not null) return fwd;

                if (!IsPureCoreFacadeOnly(asmName))
                {
                    var newly = LoadAssemblyFile(fwCandidate);
                    if (newly.TypesByFullName.TryGetValue(fullName, out var hfw))
                        return GetDefinedType(newly, hfw, Array.Empty<TypeDesc>());
                }
            }
        }

        return null;
    }

    private DefinedTypeDesc? TryFollowExportedType(string dllPath, string asmName, string fullName, int depth)
    {
        var forwards = GetExportedTypeForwards(dllPath, asmName);
        int plusIdx = fullName.IndexOf('+');
        string topName = plusIdx >= 0 ? fullName[..plusIdx] : fullName;
        if (!forwards.TryGetValue(topName, out string? targetAsm) ||
            targetAsm.Equals(asmName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (CoreLib.TypesByFullName.TryGetValue(fullName, out var coreH))
            return GetDefinedType(CoreLib, coreH, Array.Empty<TypeDesc>());

        return TryResolveFromAssemblyName(targetAsm, fullName, depth + 1);
    }

    private Dictionary<string, string> GetExportedTypeForwards(string dllPath, string asmName)
    {
        if (_exportedForwardsCache.TryGetValue(asmName, out var cached))
            return cached;

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        _exportedForwardsCache[asmName] = map;
        try
        {
            using var fs = File.OpenRead(dllPath);
            using var pe = new PEReader(fs);
            var r = pe.GetMetadataReader();
            foreach (var eth in r.ExportedTypes)
            {
                var et = r.GetExportedType(eth);
                if (!et.IsForwarder || et.Implementation.Kind != HandleKind.AssemblyReference) continue;
                string ns = r.GetString(et.Namespace);
                string name = r.GetString(et.Name);
                string full = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                string targetAsm = r.GetString(r.GetAssemblyReference((AssemblyReferenceHandle)et.Implementation).Name);
                map[full] = targetAsm;
            }
        }
        catch
        {
            // Ignore unreadable metadata
        }
        return map;
    }

    private static bool IsForbiddenUpstreamCoreName(string asmName) =>
        asmName.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("NetWasm.CoreLib", StringComparison.OrdinalIgnoreCase);

    private static bool IsPureCoreFacadeOnly(string asmName) =>
        asmName.Equals("System.Runtime", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("netstandard", StringComparison.OrdinalIgnoreCase);

    private static bool IsCoreLibFacadeName(string asmName) =>
        asmName.Equals("System.Runtime", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("NetWasm.CoreLib", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("System.Console", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("System.Collections", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("System.Memory", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("System.Threading", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("System.Runtime.Extensions", StringComparison.OrdinalIgnoreCase) ||
        asmName.Equals("System.Runtime.InteropServices", StringComparison.OrdinalIgnoreCase);

    public MethodDesc ResolveMethodEntity(LoadedAssembly scopeAsm, EntityHandle handle, GenericContext ctx)
    {
        var r = scopeAsm.Reader;
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var mh = (MethodDefinitionHandle)handle;
                var md = r.GetMethodDefinition(mh);
                var tdh = md.GetDeclaringType();
                var td = r.GetTypeDefinition(tdh);
                int tGen = td.GetGenericParameters().Count;
                var tArgs = tGen == 0 ? Array.Empty<TypeDesc>() :
                    (ctx.TypeArgs.Length >= tGen ? ctx.TypeArgs[..tGen] : Array.Empty<TypeDesc>());
                var decl = GetDefinedType(scopeAsm, tdh, tArgs);
                int mGen = md.GetGenericParameters().Count;
                var mArgs = mGen == 0 ? Array.Empty<TypeDesc>() :
                    (ctx.MethodTypeArgs.Length >= mGen
                        ? ctx.MethodTypeArgs[..mGen]
                        : Enumerable.Range(0, mGen).Select(i => (TypeDesc)MakeGenericParam(true, i)).ToArray());
                return GetMethod(decl, mh, mArgs);
            }
            case HandleKind.MemberReference:
                return ResolveMemberRefMethod(scopeAsm, (MemberReferenceHandle)handle, Array.Empty<TypeDesc>(), ctx);
            case HandleKind.MethodSpecification:
            {
                var ms = r.GetMethodSpecification((MethodSpecificationHandle)handle);
                var mArgs = ms.DecodeSignature(new SigProvider(this, scopeAsm), ctx).ToArray();
                if (ms.Method.Kind == HandleKind.MethodDefinition)
                {
                    var mh = (MethodDefinitionHandle)ms.Method;
                    var md = r.GetMethodDefinition(mh);
                    var tdh = md.GetDeclaringType();
                    var td = r.GetTypeDefinition(tdh);
                    int tGen = td.GetGenericParameters().Count;
                    var tArgs = tGen == 0 ? Array.Empty<TypeDesc>() : ctx.TypeArgs[..tGen];
                    var decl = GetDefinedType(scopeAsm, tdh, tArgs);
                    return GetMethod(decl, mh, mArgs);
                }
                if (ms.Method.Kind == HandleKind.MemberReference)
                {
                    return ResolveMemberRefMethod(scopeAsm, (MemberReferenceHandle)ms.Method, mArgs, ctx);
                }
                throw new NotSupportedException($"Unsupported MethodSpec target: {ms.Method.Kind}");
            }
            default:
                throw new NotSupportedException($"Unsupported method handle kind: {handle.Kind}");
        }
    }

    private MethodDesc ResolveMemberRefMethod(
        LoadedAssembly scopeAsm,
        MemberReferenceHandle mrh,
        TypeDesc[] methodTypeArgs,
        GenericContext ctx)
    {
        var r = scopeAsm.Reader;
        var mr = r.GetMemberReference(mrh);
        string name = r.GetString(mr.Name);
        var parentType = ResolveTypeEntity(scopeAsm, mr.Parent, ctx);

        // Decode raw MemberRef signature with parent type args + methodTypeArgs
        var parentArgs = parentType is DefinedTypeDesc pd ? pd.TypeArgs : Array.Empty<TypeDesc>();
        var refSig = mr.DecodeMethodSignature(
            new SigProvider(this, scopeAsm),
            new GenericContext(this, parentArgs, methodTypeArgs));

        TypeDesc[] effectiveMethodArgs = methodTypeArgs;
        if (effectiveMethodArgs.Length == 0 && refSig.GenericParameterCount > 0)
        {
            effectiveMethodArgs = Enumerable.Range(0, refSig.GenericParameterCount)
                .Select(i => (TypeDesc)MakeGenericParam(true, i))
                .ToArray();
            refSig = mr.DecodeMethodSignature(
                new SigProvider(this, scopeAsm),
                new GenericContext(this, parentArgs, effectiveMethodArgs));
        }

        if (parentType is SzArrayTypeDesc or MdArrayTypeDesc)
        {
            // Synthetic array methods: .ctor, Get, Set, Address
            if (name is ".ctor" or "Get" or "Set" or "Address")
            {
                return new MethodDesc
                {
                    DeclaringType = parentType,
                    Assembly = CoreLib,
                    Handle = default,
                    Name = name,
                    MethodTypeArgs = Array.Empty<TypeDesc>(),
                    ReturnType = refSig.ReturnType,
                    ParamTypes = refSig.ParameterTypes.ToArray(),
                    Attributes = MethodAttributes.Public,
                    ImplAttributes = MethodImplAttributes.Runtime,
                    HasThis = true,
                    IsSyntheticArrayMethod = true
                };
            }
            // Otherwise resolve on System.Array
            parentType = ArrayType;
        }

        if (parentType is not DefinedTypeDesc decl)
            throw new InvalidOperationException($"Cannot resolve method '{name}' on non-defined type '{parentType.FullName}'");

        // Walk inheritance chain to find matching MethodDefinition
        for (var cur = decl; cur is not null; cur = GetBaseType(cur))
        {
            var cr = cur.Assembly.Reader;
            var td = cur.GetTypeDefinition();
            foreach (var mh in td.GetMethods())
            {
                var md = cr.GetMethodDefinition(mh);
                if (cr.GetString(md.Name) != name) continue;
                int mGenCount = md.GetGenericParameters().Count;
                if (mGenCount != effectiveMethodArgs.Length) continue;

                var cand = GetMethod(cur, mh, effectiveMethodArgs);
                if (cand.HasThis != refSig.Header.IsInstance) continue;
                if (cand.ParamTypes.Length != refSig.ParameterTypes.Length) continue;
                if (!cand.ReturnType.Equals(refSig.ReturnType)) continue;
                bool paramsMatch = true;
                for (int i = 0; i < cand.ParamTypes.Length; i++)
                {
                    if (!cand.ParamTypes[i].Equals(refSig.ParameterTypes[i]))
                    {
                        paramsMatch = false;
                        break;
                    }
                }
                if (paramsMatch) return cand;
            }
        }

        throw new InvalidOperationException(
            $"Method '{decl.FullName}::{name}({string.Join(", ", refSig.ParameterTypes)}) -> {refSig.ReturnType}' not found");
    }

    public FieldDesc ResolveFieldEntity(LoadedAssembly scopeAsm, EntityHandle handle, GenericContext ctx)
    {
        var r = scopeAsm.Reader;
        if (handle.Kind == HandleKind.FieldDefinition)
        {
            var fh = (FieldDefinitionHandle)handle;
            var fd = r.GetFieldDefinition(fh);
            var tdh = fd.GetDeclaringType();
            var td = r.GetTypeDefinition(tdh);
            int tGen = td.GetGenericParameters().Count;
            var tArgs = tGen == 0 ? Array.Empty<TypeDesc>() : ctx.TypeArgs[..tGen];
            var decl = GetDefinedType(scopeAsm, tdh, tArgs);
            return GetDeclaredFields(decl).First(f => f.Handle == fh);
        }
        if (handle.Kind == HandleKind.MemberReference)
        {
            var mr = r.GetMemberReference((MemberReferenceHandle)handle);
            string name = r.GetString(mr.Name);
            var parentType = (DefinedTypeDesc)ResolveTypeEntity(scopeAsm, mr.Parent, ctx);
            for (var cur = parentType; cur is not null; cur = GetBaseType(cur))
            {
                var found = GetDeclaredFields(cur).FirstOrDefault(f => f.Name == name);
                if (found is not null) return found;
            }
            throw new InvalidOperationException($"Field '{parentType.FullName}::{name}' not found");
        }
        throw new NotSupportedException($"Unsupported field handle kind: {handle.Kind}");
    }

    public MethodDesc? FindStaticConstructor(DefinedTypeDesc type)
    {
        return GetDeclaredMethods(type).FirstOrDefault(m => m.IsStaticConstructor);
    }

    public MethodDesc? FindFinalizer(DefinedTypeDesc type)
    {
        if (type.IsValueType || type.IsInterface) return null;
        for (var cur = type; cur is not null && cur != ObjectType; cur = GetBaseType(cur))
        {
            var fin = GetDeclaredMethods(cur).FirstOrDefault(m =>
                m.Name == "Finalize" && m.HasThis && m.IsVirtual && m.ParamTypes.Length == 0 && m.ReturnType == VoidType);
            if (fin is not null) return fin;
        }
        return null;
    }

    public MethodDesc ResolveEntryPoint()
    {
        var pe = EntryAssembly.PeReader;
        var cor = pe.PEHeaders.CorHeader ?? throw new InvalidOperationException("Entry assembly has no COR header");
        int token = cor.EntryPointTokenOrRelativeVirtualAddress;
        if (token == 0) throw new InvalidOperationException("Entry assembly has no managed entry point");
        var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(token);
        return ResolveMethodEntity(EntryAssembly, handle, GenericContext.Empty(this));
    }

    /// <summary>
    /// Resolve explicit MethodImpl overrides (e.g., explicit interface implementations) on a concrete type.
    /// Returns mapping: overridden declaration -> implementing method on this type.
    /// </summary>
    public List<IlInstruction> GetDecodedIl(LoadedAssembly asm, MethodDefinitionHandle mh, int rva)
    {
        var key = (asm.Index, mh);
        if (_decodedIlCache.TryGetValue(key, out var cached)) return cached;
        var body = asm.PeReader.GetMethodBody(rva);
        var insts = IlDecoder.Decode(body.GetILBytes()!);
        _decodedIlCache[key] = insts;
        return insts;
    }

    public List<(MethodDesc Decl, MethodDesc Impl)> GetExplicitMethodImpls(DefinedTypeDesc type)
    {
        if (_explicitImplsCache.TryGetValue(type, out var cached)) return cached;
        var result = new List<(MethodDesc, MethodDesc)>();
        var td = type.GetTypeDefinition();
        var r = type.Assembly.Reader;
        var ctx = new GenericContext(this, type.TypeArgs, Array.Empty<TypeDesc>());
        foreach (var mih in td.GetMethodImplementations())
        {
            var mi = r.GetMethodImplementation(mih);
            var decl = ResolveMethodEntity(type.Assembly, mi.MethodDeclaration, ctx);
            var body = ResolveMethodEntity(type.Assembly, mi.MethodBody, ctx);
            result.Add((decl, body));
        }
        _explicitImplsCache[type] = result;
        return result;
    }

    public bool IsAssignableTo(TypeDesc candidate, TypeDesc target)
    {
        if (candidate.Equals(target)) return true;
        if (target == ObjectType) return !candidate.IsByRef && !candidate.IsPointer;
        var key = (candidate, target);
        if (_assignableCache.TryGetValue(key, out bool cached)) return cached;
        bool res = ComputeIsAssignableTo(candidate, target);
        _assignableCache[key] = res;
        return res;
    }

    private bool ComputeIsAssignableTo(TypeDesc candidate, TypeDesc target)
    {
        if (candidate is DefinedTypeDesc cd && target is DefinedTypeDesc td)
        {
            if (td.IsInterface)
            {
                return GetAllInterfaces(cd).Contains(td);
            }
            for (var cur = GetBaseType(cd); cur is not null; cur = GetBaseType(cur))
            {
                if (cur.Equals(td)) return true;
            }
            return false;
        }
        if (candidate is SzArrayTypeDesc ca)
        {
            if (target == ArrayType) return true;
            if (target is DefinedTypeDesc ti && ti.IsInterface)
                return GetAllInterfaces(ca).Contains(ti);
            if (target is SzArrayTypeDesc ta)
            {
                // Array covariance for reference element types
                return ca.ElementType.IsReferenceType && ta.ElementType.IsReferenceType &&
                       IsAssignableTo(ca.ElementType, ta.ElementType);
            }
        }
        if (candidate is MdArrayTypeDesc cm)
        {
            if (target == ArrayType) return true;
            if (target is DefinedTypeDesc ti && ti.IsInterface)
                return GetAllInterfaces(cm).Contains(ti);
        }
        return false;
    }

    public MethodDesc? ResolveVirtualMethod(DefinedTypeDesc concreteType, MethodDesc virtualOrIfaceMethod)
    {
        var key = (concreteType, virtualOrIfaceMethod);
        if (_resolveVirtualCache.TryGetValue(key, out var cached)) return cached;
        var resolved = ComputeResolveVirtualMethod(concreteType, virtualOrIfaceMethod);
        _resolveVirtualCache[key] = resolved;
        return resolved;
    }

    private MethodDesc? ComputeResolveVirtualMethod(DefinedTypeDesc concreteType, MethodDesc virtualOrIfaceMethod)
    {
        // 1. Check explicit MethodImpl overrides along inheritance chain
        for (var cur = concreteType; cur is not null; cur = GetBaseType(cur))
        {
            foreach (var (decl, impl) in GetExplicitMethodImpls(cur))
            {
                var matched = TryMatchExplicitMethodImpl(decl, impl, virtualOrIfaceMethod);
                if (matched is not null) return matched;
            }
        }

        // 2. Name + signature lookup walking up from concreteType
        for (var cur = concreteType; cur is not null; cur = GetBaseType(cur))
        {
            var cr = cur.Assembly.Reader;
            var td = cur.GetTypeDefinition();
            foreach (var mh in td.GetMethods())
            {
                var md = cr.GetMethodDefinition(mh);
                if (cr.GetString(md.Name) != virtualOrIfaceMethod.Name) continue;
                if (md.GetGenericParameters().Count != virtualOrIfaceMethod.MethodTypeArgs.Length) continue;
                if ((md.Attributes & MethodAttributes.Virtual) == 0 && !virtualOrIfaceMethod.DeclaringType.IsInterface)
                    continue;

                var cand = GetMethod(cur, mh, virtualOrIfaceMethod.MethodTypeArgs);
                if (cand.HasThis != virtualOrIfaceMethod.HasThis) continue;
                if (SignaturesMatchForOverride(cand, virtualOrIfaceMethod))
                {
                    if (virtualOrIfaceMethod.DeclaringType.IsInterface || cand.IsVirtual)
                        return cand;
                }
            }
        }

        // 3. Default Interface Methods (DIM): check explicit overrides on implemented interfaces,
        // then fall back to the interface method itself if non-abstract.
        if (virtualOrIfaceMethod.DeclaringType.IsInterface)
        {
            foreach (var iface in GetAllInterfaces(concreteType))
            {
                foreach (var (decl, impl) in GetExplicitMethodImpls(iface))
                {
                    var matched = TryMatchExplicitMethodImpl(decl, impl, virtualOrIfaceMethod);
                    if (matched is not null) return matched;
                }
            }
            if (!virtualOrIfaceMethod.IsAbstract)
                return virtualOrIfaceMethod;
        }
        return null;
    }

    private MethodDesc? TryMatchExplicitMethodImpl(MethodDesc decl, MethodDesc impl, MethodDesc target)
    {
        if (!decl.DeclaringType.Equals(target.DeclaringType) || decl.Name != target.Name)
            return null;
        if (decl.HasThis != target.HasThis)
            return null;

        var candDecl = decl;
        if (target.MethodTypeArgs.Length > 0)
        {
            if (decl.MethodTypeArgs.Length != target.MethodTypeArgs.Length) return null;
            if (!decl.Handle.IsNil && decl.DeclaringType is DefinedTypeDesc ddt)
                candDecl = GetMethod(ddt, decl.Handle, target.MethodTypeArgs);
        }
        else if (decl.MethodTypeArgs.Length > 0)
        {
            return null;
        }

        if (!SignaturesMatchForOverride(candDecl, target))
            return null;

        if (target.MethodTypeArgs.Length > 0 && !impl.Handle.IsNil)
            return GetMethod((DefinedTypeDesc)impl.DeclaringType, impl.Handle, target.MethodTypeArgs);
        return impl;
    }

    private static bool SignaturesMatchForOverride(MethodDesc a, MethodDesc b)
    {
        if (a.ParamTypes.Length != b.ParamTypes.Length) return false;
        if (!a.ReturnType.Equals(b.ReturnType)) return false;
        for (int i = 0; i < a.ParamTypes.Length; i++)
        {
            if (!a.ParamTypes[i].Equals(b.ParamTypes[i])) return false;
        }
        return true;
    }

    public ImmutableArray<TypeDesc> DecodeLocalVariables(LoadedAssembly asm, StandaloneSignatureHandle sigHandle, GenericContext ctx)
    {
        var sig = asm.Reader.GetStandaloneSignature(sigHandle);
        return sig.DecodeLocalSignature(new SigProvider(this, asm), ctx);
    }

    public MethodSignature<TypeDesc> DecodeStandaloneMethodSig(LoadedAssembly asm, StandaloneSignatureHandle sigHandle, GenericContext ctx)
    {
        var sig = asm.Reader.GetStandaloneSignature(sigHandle);
        return sig.DecodeMethodSignature(new SigProvider(this, asm), ctx);
    }

    public void Dispose()
    {
        foreach (var asm in _assemblies) asm.PeReader.Dispose();
    }

    private sealed class SigProvider(AssemblyUniverse u, LoadedAssembly asm) : ISignatureTypeProvider<TypeDesc, GenericContext>
    {
        public TypeDesc GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
        {
            PrimitiveTypeCode.Void => u.VoidType,
            PrimitiveTypeCode.Boolean => u.BooleanType,
            PrimitiveTypeCode.Char => u.CharType,
            PrimitiveTypeCode.SByte => u.SByteType,
            PrimitiveTypeCode.Byte => u.ByteType,
            PrimitiveTypeCode.Int16 => u.Int16Type,
            PrimitiveTypeCode.UInt16 => u.UInt16Type,
            PrimitiveTypeCode.Int32 => u.Int32Type,
            PrimitiveTypeCode.UInt32 => u.UInt32Type,
            PrimitiveTypeCode.Int64 => u.Int64Type,
            PrimitiveTypeCode.UInt64 => u.UInt64Type,
            PrimitiveTypeCode.Single => u.SingleType,
            PrimitiveTypeCode.Double => u.DoubleType,
            PrimitiveTypeCode.IntPtr => u.IntPtrType,
            PrimitiveTypeCode.UIntPtr => u.UIntPtrType,
            PrimitiveTypeCode.String => u.StringType,
            PrimitiveTypeCode.Object => u.ObjectType,
            PrimitiveTypeCode.TypedReference => u.TypedReferenceType,
            _ => throw new NotSupportedException($"PrimitiveTypeCode: {typeCode}")
        };

        public TypeDesc GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
            => u.GetDefinedType(asm, handle, Array.Empty<TypeDesc>());

        public TypeDesc GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            => u.ResolveTypeReference(asm, handle);

        public TypeDesc GetTypeFromSpecification(MetadataReader reader, GenericContext genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public TypeDesc GetSZArrayType(TypeDesc elementType) => u.MakeSzArray(elementType);
        public TypeDesc GetArrayType(TypeDesc elementType, ArrayShape shape) => u.MakeMdArray(elementType, shape.Rank);
        public TypeDesc GetByReferenceType(TypeDesc elementType) => u.MakeByRef(elementType);
        public TypeDesc GetPointerType(TypeDesc elementType) => u.MakePointer(elementType);
        public TypeDesc GetPinnedType(TypeDesc elementType) => elementType;
        public TypeDesc GetModifiedType(TypeDesc modifier, TypeDesc unmodifiedType, bool isRequired) => unmodifiedType;

        public TypeDesc GetFunctionPointerType(MethodSignature<TypeDesc> signature)
            => new FunctionPointerTypeDesc(signature.ReturnType, signature.ParameterTypes.ToArray());

        public TypeDesc GetGenericInstantiation(TypeDesc genericType, ImmutableArray<TypeDesc> typeArguments)
        {
            if (genericType is DefinedTypeDesc dt)
                return u.MakeGenericType(dt, typeArguments.ToArray());
            throw new InvalidOperationException($"Cannot instantiate non-defined generic type {genericType}");
        }

        public TypeDesc GetGenericTypeParameter(GenericContext genericContext, int index)
            => index < genericContext.TypeArgs.Length ? genericContext.TypeArgs[index] : u.MakeGenericParam(false, index);

        public TypeDesc GetGenericMethodParameter(GenericContext genericContext, int index)
            => index < genericContext.MethodTypeArgs.Length ? genericContext.MethodTypeArgs[index] : u.MakeGenericParam(true, index);
    }
}
