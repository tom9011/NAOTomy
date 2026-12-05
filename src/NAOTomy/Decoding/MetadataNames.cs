using Internal.Metadata.NativeFormat;

namespace NAOTomy.Decoding;

/// <summary>Turns NativeFormat metadata handles into C#-style names.</summary>
internal sealed class MetadataNames
{
    readonly MetadataReader _md;
    readonly Dictionary<TypeDefinitionHandle, (string Assembly, string Name)> _typeDefinitions = [];

    public MetadataNames(MetadataReader md)
    {
        _md = md;
        foreach (ScopeDefinitionHandle h in md.ScopeDefinitions)
        {
            var scope = h.GetScopeDefinition(md);
            AddNamespace(scope.RootNamespaceDefinition, "", String(scope.Name));
        }
    }

    public IEnumerable<TypeDefinitionHandle> TypeDefinitions => _typeDefinitions.Keys;

    public string String(ConstantStringValueHandle h) => h.IsNil ? "" : h.GetConstantStringValue(_md).Value;

    public (string Assembly, string Name) Definition(TypeDefinitionHandle h) => _typeDefinitions.GetValueOrDefault(h, ("", "?"));

    /// <summary>Assembly and name for a definition; other handles (instantiations, references) have no assembly.</summary>
    public (string Assembly, string Name) Owner(Handle h) =>
        h.HandleType == HandleType.TypeDefinition ? Definition(h.ToTypeDefinitionHandle(_md)) : ("", Type(h));

    /// <summary>The type definition behind a definition or a generic instantiation of one; default otherwise.</summary>
    public TypeDefinitionHandle DefinitionOf(Handle h) => h.HandleType switch
    {
        HandleType.TypeDefinition => h.ToTypeDefinitionHandle(_md),
        HandleType.TypeSpecification => DefinitionOf(h.ToTypeSpecificationHandle(_md).GetTypeSpecification(_md).Signature),
        HandleType.TypeInstantiationSignature => DefinitionOf(h.ToTypeInstantiationSignatureHandle(_md).GetTypeInstantiationSignature(_md).GenericType),
        _ => default,
    };

    public string Type(TypeDefinitionHandle h) => Definition(h).Name;

    public string Type(Handle h) => h.HandleType switch
    {
        HandleType.TypeDefinition => Type(h.ToTypeDefinitionHandle(_md)),
        HandleType.TypeReference => TypeReference(h.ToTypeReferenceHandle(_md).GetTypeReference(_md)),
        HandleType.TypeSpecification => Type(h.ToTypeSpecificationHandle(_md).GetTypeSpecification(_md).Signature),
        HandleType.TypeInstantiationSignature => Instantiation(h.ToTypeInstantiationSignatureHandle(_md).GetTypeInstantiationSignature(_md)),
        HandleType.SZArraySignature => Type(h.ToSZArraySignatureHandle(_md).GetSZArraySignature(_md).ElementType) + "[]",
        HandleType.ArraySignature => Array(h.ToArraySignatureHandle(_md).GetArraySignature(_md)),
        HandleType.ByReferenceSignature => Type(h.ToByReferenceSignatureHandle(_md).GetByReferenceSignature(_md).Type) + "&",
        HandleType.PointerSignature => Type(h.ToPointerSignatureHandle(_md).GetPointerSignature(_md).Type) + "*",
        HandleType.TypeVariableSignature => "!" + h.ToTypeVariableSignatureHandle(_md).GetTypeVariableSignature(_md).Number,
        HandleType.MethodTypeVariableSignature => "!!" + h.ToMethodTypeVariableSignatureHandle(_md).GetMethodTypeVariableSignature(_md).Number,
        HandleType.ModifiedType => Type(h.ToModifiedTypeHandle(_md).GetModifiedType(_md).Type),
        HandleType.FunctionPointerSignature => "fnptr",
        _ => h.HandleType.ToString(),
    };

    public string FieldType(FieldSignatureHandle h) => Type(h.GetFieldSignature(_md).Type);

    public (string ReturnType, string[] Parameters, bool IsInstance) Signature(MethodSignatureHandle h)
    {
        if (h.IsNil)
            return ("?", [], true);

        var sig = h.GetMethodSignature(_md);
        var parameters = new List<string>();
        foreach (Handle p in sig.Parameters)
            parameters.Add(Type(p));

        return (Type(sig.ReturnType), [.. parameters], (sig.CallingConvention & SignatureCallingConvention.HasThis) != 0);
    }

    public string StringArray(ConstantStringArrayHandle h)
    {
        var items = new List<string>();
        foreach (Handle s in h.GetConstantStringArray(_md).Value)
            items.Add(String(s.ToConstantStringValueHandle(_md)));

        return string.Join(",", items);
    }

    /// <summary>Spreads the arguments over the arity of each name part: "Outer`1+Inner`1" with [A, B] gives "Outer&lt;A&gt;+Inner&lt;B&gt;".</summary>
    public static string GenericName(string definition, IReadOnlyList<string> args)
    {
        var parts = definition.Split('+');
        int used = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            int tick = parts[i].IndexOf('`');
            if (tick < 0 || !int.TryParse(parts[i].AsSpan(tick + 1), out int arity) || used + arity > args.Count)
                continue;

            parts[i] = parts[i][..tick] + "<" + string.Join(",", args.Skip(used).Take(arity)) + ">";
            used += arity;
        }

        string name = string.Join("+", parts);
        return used == args.Count ? name : name + "<" + string.Join(",", args.Skip(used)) + ">";
    }

    void AddNamespace(NamespaceDefinitionHandle h, string parent, string assembly)
    {
        var ns = h.GetNamespaceDefinition(_md);
        string name = Join(parent, String(ns.Name));

        foreach (TypeDefinitionHandle type in ns.TypeDefinitions)
            AddType(type, name.Length == 0 ? "" : name + ".", assembly);

        foreach (NamespaceDefinitionHandle child in ns.NamespaceDefinitions)
            AddNamespace(child, name, assembly);
    }

    void AddType(TypeDefinitionHandle h, string prefix, string assembly)
    {
        var type = h.GetTypeDefinition(_md);
        string name = prefix + String(type.Name);
        _typeDefinitions[h] = (assembly, name);

        foreach (TypeDefinitionHandle nested in type.NestedTypes)
            AddType(nested, name + "+", assembly);
    }

    string TypeReference(TypeReference r)
    {
        var parent = r.ParentNamespaceOrType;
        string prefix = parent.HandleType switch
        {
            HandleType.TypeReference => Type(parent) + "+",
            HandleType.NamespaceReference => NamespaceReference(parent.ToNamespaceReferenceHandle(_md)),
            _ => "",
        };

        return prefix + String(r.TypeName);
    }

    string NamespaceReference(NamespaceReferenceHandle h)
    {
        var ns = h.GetNamespaceReference(_md);
        string name = String(ns.Name);
        if (name.Length == 0)
            return "";

        var parent = ns.ParentScopeOrNamespace;
        string prefix = parent.HandleType == HandleType.NamespaceReference ? NamespaceReference(parent.ToNamespaceReferenceHandle(_md)) : "";
        return prefix + name + ".";
    }

    string Instantiation(TypeInstantiationSignature s)
    {
        var args = new List<string>();
        foreach (Handle a in s.GenericTypeArguments)
            args.Add(Type(a));

        return GenericName(Type(s.GenericType), args);
    }

    string Array(ArraySignature a) => Type(a.ElementType) + "[" + new string(',', a.Rank - 1) + "]";

    static string Join(string parent, string name) => parent.Length == 0 ? name : name.Length == 0 ? parent : parent + "." + name;
}
