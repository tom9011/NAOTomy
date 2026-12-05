// Checks that a NAOTomy dummy has the shape of the original assembly: types, fields, methods, properties, events,
// and that every attribute the dummy carries is the original's.
// usage: dotnet run tests/ShapeCompare.cs -- <original.dll> <dummy.dll>
// Field RVA data and P/Invoke targets are not in the binary's metadata, so those two flags are not compared.
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

var (original, originalAttributes) = Shape(args[0]);
var (dummy, dummyAttributes) = Shape(args[1]);

var missing = original.Except(dummy).Order().ToList();
Console.WriteLine($"{original.Count - missing.Count}/{original.Count} members of {Path.GetFileName(args[0])} found in the dummy");
foreach (var line in missing.Take(25))
    Console.WriteLine("  missing: " + line);

// The binary keeps only some attributes, so check the other way round: whatever the dummy has must be in the original.
var wrong = dummyAttributes.Except(originalAttributes).Order().ToList();
Console.WriteLine($"{dummyAttributes.Count - wrong.Count}/{dummyAttributes.Count} attributes of the dummy match the original");
foreach (var line in wrong.Take(25))
    Console.WriteLine("  differs: " + line);

return missing.Count == 0 && wrong.Count == 0 && (originalAttributes.Count == 0 || dummyAttributes.Count > 0) ? 0 : 1;

static (HashSet<string> Members, HashSet<string> Attributes) Shape(string path)
{
    using var pe = new PEReader(File.OpenRead(path));
    var md = pe.GetMetadataReader();
    var names = new Names(md);
    var shape = new HashSet<string>();
    var attributes = new HashSet<string>();

    void Attributes(string target, CustomAttributeHandleCollection handles)
    {
        foreach (var a in handles.Select(md.GetCustomAttribute))
        {
            string type = names.AttributeType(a);
            if (type == "NAOTomy.AddressAttribute")
                continue;

            try
            {
                var value = a.DecodeValue(names);
                var args = value.FixedArguments.Select(x => Format(x.Value)).Concat(value.NamedArguments.Select(n => $"{n.Name} = {Format(n.Value)}"));
                attributes.Add($"{target} [{type}({string.Join(", ", args)})]");
            }
            catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or KeyNotFoundException)
            {
                attributes.Add($"{target} [{type}(undecodable)]");
            }
        }
    }

    Attributes("assembly", md.GetAssemblyDefinition().GetCustomAttributes());

    foreach (var h in md.TypeDefinitions)
    {
        var t = md.GetTypeDefinition(h);
        string type = names.GetTypeFromDefinition(md, h, 0);
        if (type == "<Module>")
            continue;

        shape.Add($"type {type} : {(t.BaseType.IsNil ? "" : names.Entity(t.BaseType))} [{t.Attributes}]");
        Attributes(type, t.GetCustomAttributes());

        foreach (var i in t.GetInterfaceImplementations())
            shape.Add($"{type} implements {names.Entity(md.GetInterfaceImplementation(i).Interface)}");

        foreach (var g in t.GetGenericParameters())
            shape.Add($"{type} <{md.GetString(md.GetGenericParameter(g).Name)}>");

        foreach (var f in t.GetFields().Select(md.GetFieldDefinition))
        {
            shape.Add($"{type}.{md.GetString(f.Name)} : {f.DecodeSignature(names, null)} [{f.Attributes & ~FieldAttributes.HasFieldRVA}]");
            Attributes($"{type}.{md.GetString(f.Name)}", f.GetCustomAttributes());
        }

        foreach (var m in t.GetMethods().Select(md.GetMethodDefinition))
        {
            var sig = m.DecodeSignature(names, null);
            var parameters = m.GetParameters().Select(md.GetParameter).Where(p => p.SequenceNumber > 0).Select(p => md.GetString(p.Name));
            string method = $"{type}::{md.GetString(m.Name)}({string.Join(", ", sig.ParameterTypes)})";
            shape.Add($"{method} : {sig.ReturnType} [{m.Attributes & ~MethodAttributes.PinvokeImpl}] ({string.Join(", ", parameters)}) generic={sig.GenericParameterCount}");

            Attributes(method, m.GetCustomAttributes());
            foreach (var p in m.GetParameters().Select(md.GetParameter))
                Attributes($"{method}#{p.SequenceNumber}", p.GetCustomAttributes());
        }

        foreach (var p in t.GetProperties().Select(md.GetPropertyDefinition))
        {
            shape.Add($"{type} property {md.GetString(p.Name)} : {p.DecodeSignature(names, null).ReturnType}");
            Attributes($"{type} property {md.GetString(p.Name)}", p.GetCustomAttributes());
        }

        foreach (var e in t.GetEvents().Select(md.GetEventDefinition))
        {
            shape.Add($"{type} event {md.GetString(e.Name)} : {names.Entity(e.Type)}");
            Attributes($"{type} event {md.GetString(e.Name)}", e.GetCustomAttributes());
        }
    }

    return (shape, attributes);
}

static string Format(object? value) => value switch
{
    null => "null",
    string s => $"\"{s}\"",
    IEnumerable<CustomAttributeTypedArgument<string>> items => "[" + string.Join(", ", items.Select(i => Format(i.Value))) + "]",
    IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
    _ => value.ToString()!,
};

sealed class Names(MetadataReader md) : ISignatureTypeProvider<string, object?>, ICustomAttributeTypeProvider<string>
{
    public string AttributeType(CustomAttribute a) => a.Constructor.Kind == HandleKind.MethodDefinition
        ? GetTypeFromDefinition(md, md.GetMethodDefinition((MethodDefinitionHandle)a.Constructor).GetDeclaringType(), 0)
        : Entity(md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent);

    public string Entity(EntityHandle h) => h.Kind switch
    {
        HandleKind.TypeDefinition => GetTypeFromDefinition(md, (TypeDefinitionHandle)h, 0),
        HandleKind.TypeReference => GetTypeFromReference(md, (TypeReferenceHandle)h, 0),
        _ => GetTypeFromSpecification(md, null, (TypeSpecificationHandle)h, 0),
    };

    public string GetSystemType() => "System.Type";
    public bool IsSystemType(string type) => type == "System.Type";
    public string GetTypeFromSerializedName(string name) => name.Split(',')[0];

    // Enums of this assembly are resolved through their value__ field; enums of other assemblies are assumed to be int.
    public PrimitiveTypeCode GetUnderlyingEnumType(string type)
    {
        foreach (var h in md.TypeDefinitions.Where(h => GetTypeFromDefinition(md, h, 0) == type))
        {
            foreach (var f in md.GetTypeDefinition(h).GetFields().Select(md.GetFieldDefinition))
            {
                if (md.GetString(f.Name) == "value__")
                    return Enum.Parse<PrimitiveTypeCode>(f.DecodeSignature(this, null));
            }
        }

        return PrimitiveTypeCode.Int32;
    }

    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind)
    {
        var t = r.GetTypeDefinition(h);
        var enclosing = t.GetDeclaringType();
        return enclosing.IsNil ? Join(r.GetString(t.Namespace), r.GetString(t.Name)) : GetTypeFromDefinition(r, enclosing, 0) + "+" + r.GetString(t.Name);
    }

    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind)
    {
        var t = r.GetTypeReference(h);
        return t.ResolutionScope.Kind == HandleKind.TypeReference
            ? GetTypeFromReference(r, (TypeReferenceHandle)t.ResolutionScope, 0) + "+" + r.GetString(t.Name)
            : Join(r.GetString(t.Namespace), r.GetString(t.Name));
    }

    public string GetTypeFromSpecification(MetadataReader r, object? context, TypeSpecificationHandle h, byte kind) =>
        r.GetTypeSpecification(h).DecodeSignature(this, context);

    public string GetPrimitiveType(PrimitiveTypeCode code) => code.ToString();
    public string GetSZArrayType(string element) => element + "[]";
    public string GetArrayType(string element, ArrayShape shape) => element + "[" + new string(',', shape.Rank - 1) + "]";
    public string GetByReferenceType(string element) => element + "&";
    public string GetPointerType(string element) => element + "*";
    public string GetPinnedType(string element) => element;
    public string GetGenericInstantiation(string type, ImmutableArray<string> args) => type + "<" + string.Join(",", args) + ">";
    public string GetGenericTypeParameter(object? context, int index) => "!" + index;
    public string GetGenericMethodParameter(object? context, int index) => "!!" + index;
    public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
    public string GetModifiedType(string modifier, string unmodified, bool isRequired) => unmodified;

    static string Join(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;
}
