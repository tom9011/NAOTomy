using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using NF = Internal.Metadata.NativeFormat;

namespace NAOTomy.Dummies;

/// <summary>Custom attributes, re-encoded from metadata constants into ECMA-335 attribute blobs.</summary>
internal sealed partial class DummyAssemblyWriter
{
    // An argument of System.Type, encoded as its serialized name.
    sealed record TypeValue(string? Name);

    static readonly Dictionary<string, PrimitiveSerializationTypeCode> SerializationTypes = new()
    {
        ["System.Boolean"] = PrimitiveSerializationTypeCode.Boolean, ["System.Char"] = PrimitiveSerializationTypeCode.Char,
        ["System.SByte"] = PrimitiveSerializationTypeCode.SByte, ["System.Byte"] = PrimitiveSerializationTypeCode.Byte,
        ["System.Int16"] = PrimitiveSerializationTypeCode.Int16, ["System.UInt16"] = PrimitiveSerializationTypeCode.UInt16,
        ["System.Int32"] = PrimitiveSerializationTypeCode.Int32, ["System.UInt32"] = PrimitiveSerializationTypeCode.UInt32,
        ["System.Int64"] = PrimitiveSerializationTypeCode.Int64, ["System.UInt64"] = PrimitiveSerializationTypeCode.UInt64,
        ["System.Single"] = PrimitiveSerializationTypeCode.Single, ["System.Double"] = PrimitiveSerializationTypeCode.Double,
    };

    readonly List<(EntityHandle Parent, NF.CustomAttributeHandleCollection Attributes)> _attributes = [];
    readonly Dictionary<NF.Handle, (EntityHandle Constructor, List<NF.Handle> Parameters)?> _constructors = [];

    void Attributes(EntityHandle parent, NF.CustomAttributeHandleCollection attributes)
    {
        if (attributes.Count > 0)
            _attributes.Add((parent, attributes));
    }

    // Runs after every method has its row, since an attribute's constructor can be declared further down.
    void AddCustomAttributes()
    {
        foreach (var (parent, attributes) in _attributes)
        {
            foreach (NF.CustomAttributeHandle h in attributes)
            {
                var attribute = h.GetCustomAttribute(_nf);
                if (Constructor(attribute.Constructor) is not { } constructor)
                    continue;

                try
                {
                    _md.AddCustomAttribute(parent, constructor.Constructor, AttributeValue(attribute, constructor.Parameters));
                }
                catch (NotSupportedException)
                {
                    // an argument kind the encoder doesn't handle: leave the attribute out rather than write it wrong
                }
            }
        }
    }

    (EntityHandle Constructor, List<NF.Handle> Parameters)? Constructor(NF.Handle h)
    {
        if (_constructors.TryGetValue(h, out var known))
            return known;

        NF.MethodSignatureHandle signature;
        EntityHandle constructor;
        switch (h.HandleType)
        {
            case NF.HandleType.QualifiedMethod:
                var qualified = h.ToQualifiedMethodHandle(_nf).GetQualifiedMethod(_nf);
                signature = qualified.Method.GetMethod(_nf).Signature;
                constructor = _methodRows.TryGetValue((qualified.EnclosingType, qualified.Method), out var row)
                    ? row
                    : _md.AddMemberReference(DefinitionEntity(qualified.EnclosingType), _md.GetOrAddString(".ctor"), MethodSignature(signature));
                break;

            case NF.HandleType.MemberReference:
                var reference = h.ToMemberReferenceHandle(_nf).GetMemberReference(_nf);
                if (reference.Signature.HandleType != NF.HandleType.MethodSignature)
                    return _constructors[h] = null;

                signature = reference.Signature.ToMethodSignatureHandle(_nf);
                constructor = _md.AddMemberReference(TypeEntity(reference.Parent), _md.GetOrAddString(S(reference.Name)), MethodSignature(signature));
                break;

            default:
                return _constructors[h] = null;
        }

        var parameters = new List<NF.Handle>();
        foreach (NF.Handle p in signature.GetMethodSignature(_nf).Parameters)
            parameters.Add(p);

        return _constructors[h] = (constructor, parameters);
    }

    BlobHandle AttributeValue(NF.CustomAttribute attribute, List<NF.Handle> parameters)
    {
        var blob = new BlobBuilder();
        new BlobEncoder(blob).CustomAttributeSignature(out var fixedArguments, out var namedArguments);

        int i = 0;
        foreach (NF.Handle value in attribute.FixedArguments)
            Literal(fixedArguments.AddArgument(), parameters[i++], Value(value));

        var named = namedArguments.Count(attribute.NamedArguments.Count);
        foreach (NF.NamedArgumentHandle h in attribute.NamedArguments)
        {
            var argument = h.GetNamedArgument(_nf);
            named.AddArgument(argument.Flags == NF.NamedArgumentMemberKind.Field, out var type, out var name, out var literal);
            NamedType(type, argument.Type);
            name.Name(S(argument.Name));
            Literal(literal, argument.Type, Value(argument.Value));
        }

        return _md.GetOrAddBlob(blob);
    }

    void Literal(LiteralEncoder e, NF.Handle declaredType, object? value)
    {
        if (ElementType(declaredType) is { } element)
        {
            if (value is null)
            {
                e.Builder.WriteUInt32(uint.MaxValue);
                return;
            }

            var items = (object?[])value;
            var vector = e.Vector().Count(items.Length);
            foreach (var item in items)
                Literal(vector.AddLiteral(), element, item);
            return;
        }

        switch (DeclaredName(declaredType))
        {
            case "System.Type":
                e.Scalar().SystemType((value as TypeValue)?.Name);
                break;
            case "System.Object":
                Tagged(e, value);
                break;
            default:
                e.Scalar().Constant(value);   // an enum's value is already its underlying primitive
                break;
        }
    }

    // A System.Object argument carries its own type tag.
    static void Tagged(LiteralEncoder e, object? value)
    {
        if (value is object?[] items)
        {
            e.TaggedVector(out var arrayType, out var vector);
            arrayType.ObjectArray();
            var literals = vector.Count(items.Length);
            foreach (var item in items)
                Tagged(literals.AddLiteral(), item);
            return;
        }

        e.TaggedScalar(out var type, out var scalar);
        switch (value)
        {
            case TypeValue t:
                type.SystemType();
                scalar.SystemType(t.Name);
                break;
            case null or string:
                type.String();
                scalar.Constant(value);
                break;
            default:
                type.PrimitiveType(SerializationTypes[$"System.{value.GetType().Name}"]);
                scalar.Constant(value);
                break;
        }
    }

    void NamedType(NamedArgumentTypeEncoder type, NF.Handle declaredType)
    {
        if (ElementType(declaredType) is { } element)
        {
            var array = type.SZArray();
            if (DeclaredName(element) == "System.Object")
                array.ObjectArray();
            else
                Scalar(array.ElementType(), element);
            return;
        }

        if (DeclaredName(declaredType) == "System.Object")
            type.Object();
        else
            Scalar(type.ScalarType(), declaredType);
    }

    void Scalar(CustomAttributeElementTypeEncoder e, NF.Handle type)
    {
        string name = DeclaredName(type);
        if (name == "System.Type")
            e.SystemType();
        else if (name == "System.String")
            e.String();
        else if (SerializationTypes.TryGetValue(name, out var code))
            e.PrimitiveType(code);
        else
            e.Enum(SerializedName(type));   // the only other argument types attributes allow are enums
    }

    object? Value(NF.Handle h) => h.HandleType switch
    {
        NF.HandleType.TypeDefinition or NF.HandleType.TypeReference or NF.HandleType.TypeSpecification => new TypeValue(SerializedName(h)),
        NF.HandleType.ConstantStringArray => Values(h.ToConstantStringArrayHandle(_nf).GetConstantStringArray(_nf).Value),
        NF.HandleType.ConstantHandleArray => Values(h.ToConstantHandleArrayHandle(_nf).GetConstantHandleArray(_nf).Value),
        NF.HandleType.ConstantEnumArray => Value(h.ToConstantEnumArrayHandle(_nf).GetConstantEnumArray(_nf).Value),
        NF.HandleType.ConstantInt32Array => Box(h.ToConstantInt32ArrayHandle(_nf).GetConstantInt32Array(_nf).Value),
        NF.HandleType.ConstantByteArray => Box(h.ToConstantByteArrayHandle(_nf).GetConstantByteArray(_nf).Value),
        NF.HandleType.ConstantBooleanArray => Box(h.ToConstantBooleanArrayHandle(_nf).GetConstantBooleanArray(_nf).Value),
        _ => Constant(h) is (true, var value) ? value : throw new NotSupportedException(h.HandleType.ToString()),
    };

    object?[] Values(NF.HandleCollection handles)
    {
        var values = new List<object?>();
        foreach (NF.Handle h in handles)
            values.Add(Value(h));

        return [.. values];
    }

    static object?[] Box(NF.Int32Collection c)
    {
        var values = new List<object?>();
        foreach (int v in c)
            values.Add(v);

        return [.. values];
    }

    static object?[] Box(NF.ByteCollection c)
    {
        var values = new List<object?>();
        foreach (byte v in c)
            values.Add(v);

        return [.. values];
    }

    static object?[] Box(NF.BooleanCollection c)
    {
        var values = new List<object?>();
        foreach (bool v in c)
            values.Add(v);

        return [.. values];
    }

    NF.Handle? ElementType(NF.Handle type)
    {
        if (type.HandleType == NF.HandleType.TypeSpecification)
            type = type.ToTypeSpecificationHandle(_nf).GetTypeSpecification(_nf).Signature;

        return type.HandleType == NF.HandleType.SZArraySignature ? type.ToSZArraySignatureHandle(_nf).GetSZArraySignature(_nf).ElementType : null;
    }

    string DeclaredName(NF.Handle type) =>
        type.HandleType is NF.HandleType.TypeDefinition or NF.HandleType.TypeReference ? FullName(type) : "";

    /// <summary>A type name as attribute blobs store it: assembly-qualified unless the type is in this assembly or CoreLib.</summary>
    string SerializedName(NF.Handle h)
    {
        if (h.HandleType == NF.HandleType.TypeSpecification)
            h = h.ToTypeSpecificationHandle(_nf).GetTypeSpecification(_nf).Signature;

        switch (h.HandleType)
        {
            case NF.HandleType.SZArraySignature:
                return SerializedName(h.ToSZArraySignatureHandle(_nf).GetSZArraySignature(_nf).ElementType) + "[]";

            case NF.HandleType.TypeInstantiationSignature:
                var s = h.ToTypeInstantiationSignatureHandle(_nf).GetTypeInstantiationSignature(_nf);
                var args = new List<string>();
                foreach (NF.Handle a in s.GenericTypeArguments)
                    args.Add("[" + Qualified(a) + "]");
                return SerializedName(s.GenericType) + "[" + string.Join(",", args) + "]";

            case NF.HandleType.TypeDefinition or NF.HandleType.TypeReference:
                string assembly = AssemblyOf(h);
                return assembly == S(_scope.GetScopeDefinition(_nf).Name) || assembly == CoreLib ? FullName(h) : FullName(h) + ", " + assembly;

            default:
                throw new NotSupportedException(h.HandleType.ToString());
        }

        string Qualified(NF.Handle a) => SerializedName(a) is var name && name.Contains(", ") ? name : name + ", " + AssemblyOf(a);
    }

    string AssemblyOf(NF.Handle h)
    {
        if (h.HandleType == NF.HandleType.TypeDefinition)
            return S(_index[h.ToTypeDefinitionHandle(_nf)].Scope.GetScopeDefinition(_nf).Name);
        if (h.HandleType != NF.HandleType.TypeReference)
            return CoreLib;

        var parent = h.ToTypeReferenceHandle(_nf).GetTypeReference(_nf).ParentNamespaceOrType;
        while (parent.HandleType == NF.HandleType.NamespaceReference)
            parent = parent.ToNamespaceReferenceHandle(_nf).GetNamespaceReference(_nf).ParentScopeOrNamespace;

        return parent.HandleType switch
        {
            NF.HandleType.TypeReference => AssemblyOf(parent),
            NF.HandleType.ScopeReference => S(parent.ToScopeReferenceHandle(_nf).GetScopeReference(_nf).Name),
            _ => CoreLib,
        };
    }
}
