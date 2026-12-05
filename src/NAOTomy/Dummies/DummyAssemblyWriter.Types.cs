using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using NF = Internal.Metadata.NativeFormat;

namespace NAOTomy.Dummies;

/// <summary>Signatures and type references: how metadata handles become ECMA-335 blobs and table rows.</summary>
internal sealed partial class DummyAssemblyWriter
{
    // Element types written directly into signatures, as ECMA-335 requires for these.
    static readonly Dictionary<string, SignatureTypeCode> Primitives = new()
    {
        ["System.Void"] = SignatureTypeCode.Void, ["System.Boolean"] = SignatureTypeCode.Boolean,
        ["System.Char"] = SignatureTypeCode.Char, ["System.SByte"] = SignatureTypeCode.SByte,
        ["System.Byte"] = SignatureTypeCode.Byte, ["System.Int16"] = SignatureTypeCode.Int16,
        ["System.UInt16"] = SignatureTypeCode.UInt16, ["System.Int32"] = SignatureTypeCode.Int32,
        ["System.UInt32"] = SignatureTypeCode.UInt32, ["System.Int64"] = SignatureTypeCode.Int64,
        ["System.UInt64"] = SignatureTypeCode.UInt64, ["System.Single"] = SignatureTypeCode.Single,
        ["System.Double"] = SignatureTypeCode.Double, ["System.String"] = SignatureTypeCode.String,
        ["System.IntPtr"] = SignatureTypeCode.IntPtr, ["System.UIntPtr"] = SignatureTypeCode.UIntPtr,
        ["System.Object"] = SignatureTypeCode.Object, ["System.TypedReference"] = SignatureTypeCode.TypedReference,
    };

    readonly Dictionary<NF.Handle, EntityHandle> _entities = [];
    readonly Dictionary<string, AssemblyReferenceHandle> _assemblyRefs = [];
    readonly Dictionary<(EntityHandle, string, string), TypeReferenceHandle> _typeRefs = [];

    // Types the metadata references in this assembly without defining them get empty definitions, so the assembly
    // stays self-contained (a core library must not reference any assembly, itself included).
    readonly Dictionary<(TypeDefinitionHandle Enclosing, string Namespace, string Name), TypeDefinitionHandle> _localTypes = [];
    readonly List<(string Namespace, string Name, TypeDefinitionHandle Enclosing, string FullName)> _synthetic = [];

    BlobHandle MethodSignature(NF.MethodSignatureHandle h)
    {
        var sig = h.GetMethodSignature(_nf);
        var blob = new BlobBuilder();
        new BlobEncoder(blob)
            .MethodSignature((SignatureCallingConvention)((byte)sig.CallingConvention & 0x0F), sig.GenericParameterCount,
                (sig.CallingConvention & NF.SignatureCallingConvention.HasThis) != 0)
            .Parameters(sig.Parameters.Count, out var returnType, out var parameters);

        Encode(returnType.Type(), sig.ReturnType);
        foreach (NF.Handle p in sig.Parameters)
            Encode(parameters.AddParameter().Type(), p);

        return _md.GetOrAddBlob(blob);
    }

    void Encode(SignatureTypeEncoder e, NF.Handle h)
    {
        switch (h.HandleType)
        {
            case NF.HandleType.TypeDefinition or NF.HandleType.TypeReference:
                if (Primitives.TryGetValue(FullName(h), out var code))
                    e.Builder.WriteByte((byte)code);
                else
                    e.Type(TypeEntity(h), IsValueType(h));
                break;

            case NF.HandleType.TypeSpecification:
                Encode(e, h.ToTypeSpecificationHandle(_nf).GetTypeSpecification(_nf).Signature);
                break;

            case NF.HandleType.TypeInstantiationSignature:
                var s = h.ToTypeInstantiationSignatureHandle(_nf).GetTypeInstantiationSignature(_nf);
                var args = e.GenericInstantiation(TypeEntity(s.GenericType), s.GenericTypeArguments.Count, IsValueType(s.GenericType));
                foreach (NF.Handle a in s.GenericTypeArguments)
                    Encode(args.AddArgument(), a);
                break;

            case NF.HandleType.SZArraySignature:
                Encode(e.SZArray(), h.ToSZArraySignatureHandle(_nf).GetSZArraySignature(_nf).ElementType);
                break;

            case NF.HandleType.ArraySignature:
                var array = h.ToArraySignatureHandle(_nf).GetArraySignature(_nf);
                e.Array(out var element, out var shape);
                Encode(element, array.ElementType);
                shape.Shape(array.Rank, ImmutableArray<int>.Empty, ImmutableArray<int>.Empty);
                break;

            case NF.HandleType.ByReferenceSignature:
                e.Builder.WriteByte((byte)SignatureTypeCode.ByReference);
                Encode(e, h.ToByReferenceSignatureHandle(_nf).GetByReferenceSignature(_nf).Type);
                break;

            case NF.HandleType.PointerSignature:
                Encode(e.Pointer(), h.ToPointerSignatureHandle(_nf).GetPointerSignature(_nf).Type);
                break;

            case NF.HandleType.TypeVariableSignature:
                e.GenericTypeParameter(h.ToTypeVariableSignatureHandle(_nf).GetTypeVariableSignature(_nf).Number);
                break;

            case NF.HandleType.MethodTypeVariableSignature:
                e.GenericMethodTypeParameter(h.ToMethodTypeVariableSignatureHandle(_nf).GetMethodTypeVariableSignature(_nf).Number);
                break;

            case NF.HandleType.ModifiedType:
                Encode(e, h.ToModifiedTypeHandle(_nf).GetModifiedType(_nf).Type);
                break;

            default:
                e.IntPtr();
                break;
        }
    }

    EntityHandle TypeEntity(NF.Handle h)
    {
        if (_entities.TryGetValue(h, out var entity))
            return entity;

        return _entities[h] = h.HandleType switch
        {
            NF.HandleType.TypeDefinition => DefinitionEntity(h.ToTypeDefinitionHandle(_nf)),
            NF.HandleType.TypeReference => ReferenceEntity(h.ToTypeReferenceHandle(_nf).GetTypeReference(_nf)),
            _ => TypeSpecification(h),
        };
    }

    EntityHandle DefinitionEntity(NF.TypeDefinitionHandle h)
    {
        var e = _index[h];
        if (e.Scope.Equals(_scope))
            return _typeRows[h];

        var scope = e.Enclosing.IsNil ? AssemblyRef(e.Scope.GetScopeDefinition(_nf)) : DefinitionEntity(e.Enclosing);
        return TypeRef(scope, e.Namespace, e.Name);
    }

    EntityHandle ReferenceEntity(NF.TypeReference r)
    {
        string name = S(r.TypeName);
        var (scope, ns) = ReferenceScope(r.ParentNamespaceOrType);
        return scope switch
        {
            null => Local(ns, name, default),
            { Kind: HandleKind.TypeDefinition } enclosing => Local("", name, (TypeDefinitionHandle)enclosing),
            { } other => TypeRef(other, ns, name),
        };
    }

    // The scope of a type reference: an enclosing type, another assembly, or null for this assembly.
    (EntityHandle? Scope, string Namespace) ReferenceScope(NF.Handle parent)
    {
        if (parent.HandleType == NF.HandleType.TypeReference)
            return (ReferenceEntity(parent.ToTypeReferenceHandle(_nf).GetTypeReference(_nf)), "");

        string ns = Namespace(ref parent);
        if (parent.HandleType != NF.HandleType.ScopeReference)
            return (AssemblyRef(CoreLib, new Version(0, 0), "", [], false), ns);

        var reference = parent.ToScopeReferenceHandle(_nf).GetScopeReference(_nf);
        return (S(reference.Name) == _name ? null : AssemblyRef(reference), ns);
    }

    // A type of this assembly: its definition, or an empty one made up for a type the metadata only references.
    TypeDefinitionHandle Local(string ns, string name, TypeDefinitionHandle enclosing)
    {
        if (_localTypes.TryGetValue((enclosing, ns, name), out var row))
            return row;

        row = MetadataTokens.TypeDefinitionHandle(_index.TypesOf[_scope].Count + 2 + _synthetic.Count);
        _localTypes[(enclosing, ns, name)] = row;

        string enclosingName = enclosing.IsNil ? "" : _synthetic.FirstOrDefault(s => _localTypes[(s.Enclosing, s.Namespace, s.Name)] == enclosing).FullName ?? "";
        string fullName = !enclosing.IsNil ? enclosingName + "+" + name : ns.Length == 0 ? name : ns + "." + name;
        _synthetic.Add((ns, name, enclosing, fullName));
        return row;
    }

    void AddSyntheticTypes()
    {
        for (int i = 0; i < _synthetic.Count; i++)
        {
            var (ns, name, enclosing, fullName) = _synthetic[i];
            bool isValueType = _image.IsValueTypeName(fullName);
            var flags = (enclosing.IsNil ? TypeAttributes.Public : TypeAttributes.NestedPublic) |
                        (isValueType ? TypeAttributes.Sealed | TypeAttributes.SequentialLayout : 0);

            var row = _md.AddTypeDefinition(flags, String(ns), _md.GetOrAddString(name),
                CoreType("System", isValueType ? "ValueType" : "Object"), NextField(), NextMethod());
            if (!enclosing.IsNil)
                _md.AddNestedType(row, enclosing);

            int tick = name.IndexOf('`');
            int arity = tick > 0 && int.TryParse(name.AsSpan(tick + 1), out int n) ? n : 0;
            for (int g = 0; g < arity; g++)
                _genericParameters.Add((row, g, GenericParameterAttributes.None, $"T{g}", null));
        }
    }

    EntityHandle CoreType(string ns, string name)
    {
        if (_name == CoreLib)
            return Local(ns, name, default);

        var coreLib = _index.Scopes.FirstOrDefault(s => S(s.GetScopeDefinition(_nf).Name) == CoreLib);
        var scope = coreLib.IsNil ? AssemblyRef(CoreLib, new Version(0, 0), "", [], false) : AssemblyRef(coreLib.GetScopeDefinition(_nf));
        return TypeRef(scope, ns, name);
    }

    EntityHandle TypeRef(EntityHandle scope, string ns, string name)
    {
        if (!_typeRefs.TryGetValue((scope, ns, name), out var handle))
            _typeRefs[(scope, ns, name)] = handle = _md.AddTypeReference(scope, String(ns), _md.GetOrAddString(name));

        return handle;
    }

    EntityHandle TypeSpecification(NF.Handle h)
    {
        var blob = new BlobBuilder();
        Encode(new BlobEncoder(blob).TypeSpecificationSignature(), h);
        return _md.AddTypeSpecification(_md.GetOrAddBlob(blob));
    }

    AssemblyReferenceHandle AssemblyRef(NF.ScopeDefinition s) =>
        AssemblyRef(S(s.Name), Version(s.MajorVersion, s.MinorVersion, s.BuildNumber, s.RevisionNumber), S(s.Culture), Bytes(s.PublicKey), true);

    AssemblyReferenceHandle AssemblyRef(NF.ScopeReference s) =>
        AssemblyRef(S(s.Name), Version(s.MajorVersion, s.MinorVersion, s.BuildNumber, s.RevisionNumber), S(s.Culture),
            Bytes(s.PublicKeyOrToken), ((uint)s.Flags & (uint)AssemblyFlags.PublicKey) != 0);

    AssemblyReferenceHandle AssemblyRef(string name, Version version, string culture, byte[] key, bool isFullKey)
    {
        if (!_assemblyRefs.TryGetValue(name, out var handle))
        {
            _assemblyRefs[name] = handle = _md.AddAssemblyReference(_md.GetOrAddString(name), version, String(culture), Blob(key),
                isFullKey && key.Length > 0 ? AssemblyFlags.PublicKey : 0, default);
        }

        return handle;
    }

    string FullName(NF.Handle h)
    {
        if (h.HandleType == NF.HandleType.TypeDefinition)
            return _index.FullName(h.ToTypeDefinitionHandle(_nf));

        var r = h.ToTypeReferenceHandle(_nf).GetTypeReference(_nf);
        string name = S(r.TypeName);
        var parent = r.ParentNamespaceOrType;
        if (parent.HandleType == NF.HandleType.TypeReference)
            return FullName(parent) + "+" + name;

        string ns = Namespace(ref parent);
        return ns.Length == 0 ? name : ns + "." + name;
    }

    // Joins the namespace references up from a type reference; leaves parent at what follows them (a scope reference).
    string Namespace(ref NF.Handle parent)
    {
        var parts = new List<string>();
        while (parent.HandleType == NF.HandleType.NamespaceReference)
        {
            var ns = parent.ToNamespaceReferenceHandle(_nf).GetNamespaceReference(_nf);
            if (S(ns.Name) is { Length: > 0 } part)
                parts.Insert(0, part);
            parent = ns.ParentScopeOrNamespace;
        }

        return string.Join(".", parts);
    }

    bool IsValueType(NF.Handle h)
    {
        if (h.HandleType == NF.HandleType.TypeReference)
            return _image.IsValueTypeName(FullName(h));
        if (h.HandleType != NF.HandleType.TypeDefinition)
            return false;

        var baseType = h.ToTypeDefinitionHandle(_nf).GetTypeDefinition(_nf).BaseType;
        if (baseType.IsNil || baseType.HandleType is not (NF.HandleType.TypeDefinition or NF.HandleType.TypeReference))
            return false;

        string baseName = FullName(baseType);
        return baseName == "System.Enum" || baseName == "System.ValueType" && FullName(h) != "System.Enum";
    }
}
