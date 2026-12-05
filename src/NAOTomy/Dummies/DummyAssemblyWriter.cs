using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using NF = Internal.Metadata.NativeFormat;

namespace NAOTomy.Dummies;

/// <summary>Writes one dummy assembly: its types and members, in the row order the ECMA-335 tables require.</summary>
internal sealed partial class DummyAssemblyWriter
{
    public const string AddressAssembly = "NAOTomy";
    const string CoreLib = "System.Private.CoreLib";
    static readonly Version AddressVersion = new(1, 0, 0, 0);
    static readonly string[] AddressFields = ["RVA", "Offset", "Slot", "SealedSlot", "Entry", "MethodTable", "Instantiation"];

    readonly AotImage _image;
    readonly NF.MetadataReader _nf;
    readonly TypeIndex _index;
    readonly NF.ScopeDefinitionHandle _scope;
    readonly MetadataBuilder _md = new();
    readonly BlobBuilder _il = new();
    readonly MethodBodyStreamEncoder _bodies;
    readonly int _throwingBody;
    string _name = "";

    readonly Dictionary<NF.TypeDefinitionHandle, TypeDefinitionHandle> _typeRows = [];
    readonly Dictionary<(NF.TypeDefinitionHandle, NF.MethodHandle), MethodDefinitionHandle> _methodRows = [];
    readonly List<(EntityHandle Owner, int Number, GenericParameterAttributes Flags, string Name, NF.HandleCollection? Constraints)> _genericParameters = [];
    MemberReferenceHandle _addressConstructor;

    public DummyAssemblyWriter(AotImage image, TypeIndex index, NF.ScopeDefinitionHandle scope)
    {
        _image = image;
        _nf = image.Metadata;
        _index = index;
        _scope = scope;

        var il = new InstructionEncoder(new BlobBuilder());
        il.OpCode(ILOpCode.Ldnull);
        il.OpCode(ILOpCode.Throw);
        _bodies = new MethodBodyStreamEncoder(_il);
        _throwingBody = _bodies.AddMethodBody(il);
    }

    public string Write(string directory)
    {
        var scope = _scope.GetScopeDefinition(_nf);
        _name = S(scope.Name);
        var mvid = Bytes(scope.Mvid);   // the original module's id, so the output is the same on every run
        _md.AddModule(0, _md.GetOrAddString(_name + ".dll"), _md.GetOrAddGuid(mvid.Length == 16 ? new Guid(mvid) : default), default, default);
        _md.AddAssembly(_md.GetOrAddString(_name), Version(scope.MajorVersion, scope.MinorVersion, scope.BuildNumber, scope.RevisionNumber),
            String(S(scope.Culture)), Blob(Bytes(scope.PublicKey)), (AssemblyFlags)(uint)scope.Flags, AssemblyHashAlgorithm.Sha1);

        // Rows: <Module>, then the assembly's types in index order, then synthetic types.
        var types = _index.TypesOf[_scope];
        for (int i = 0; i < types.Count; i++)
            _typeRows[types[i]] = MetadataTokens.TypeDefinitionHandle(i + 2);

        foreach (var type in types)
        {
            var e = _index[type];
            _localTypes[(e.Enclosing.IsNil ? default : _typeRows[e.Enclosing], e.Namespace, e.Name)] = _typeRows[type];
        }

        _md.AddTypeDefinition(default, default, _md.GetOrAddString("<Module>"), default, NextField(), NextMethod());
        foreach (var type in types)
            AddType(type);
        AddSyntheticTypes();
        AddGenericParameters();

        Attributes(EntityHandle.AssemblyDefinition, scope.CustomAttributes);
        Attributes(EntityHandle.ModuleDefinition, scope.ModuleCustomAttributes);
        AddCustomAttributes();

        return Save(directory);
    }

    // NAOTomy.dll: public sealed class NAOTomy.AddressAttribute : System.Attribute { public string RVA, Offset, ...; }
    public string WriteAddressAssembly(string directory)
    {
        _name = AddressAssembly;
        _md.AddModule(0, _md.GetOrAddString(_name + ".dll"), _md.GetOrAddGuid(new Guid(SHA256.HashData("NAOTomy.dll"u8)[..16])), default, default);
        _md.AddAssembly(_md.GetOrAddString(_name), AddressVersion, default, default, 0, AssemblyHashAlgorithm.Sha1);
        _md.AddTypeDefinition(default, default, _md.GetOrAddString("<Module>"), default, NextField(), NextMethod());

        var attribute = CoreType("System", "Attribute");
        _md.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _md.GetOrAddString(AddressAssembly), _md.GetOrAddString("AddressAttribute"), attribute, NextField(), NextMethod());

        var stringField = new BlobBuilder();
        new BlobEncoder(stringField).Field().Type().String();
        foreach (string field in AddressFields)
            _md.AddFieldDefinition(FieldAttributes.Public, _md.GetOrAddString(field), _md.GetOrAddBlob(stringField));

        // A real constructor, unlike the dummies' bodies: the attribute can be instantiated through reflection.
        var il = new InstructionEncoder(new BlobBuilder());
        il.OpCode(ILOpCode.Ldarg_0);
        il.Call(_md.AddMemberReference(attribute, _md.GetOrAddString(".ctor"), ConstructorSignature()));
        il.OpCode(ILOpCode.Ret);

        _md.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            MethodImplAttributes.IL, _md.GetOrAddString(".ctor"), ConstructorSignature(), _bodies.AddMethodBody(il), NextParameter());

        return Save(directory);
    }

    string Save(string directory)
    {
        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll | Characteristics.ExecutableImage),
            new MetadataRootBuilder(_md), _il, flags: CorFlags.ILOnly, deterministicIdProvider: ContentId);
        var blob = new BlobBuilder();
        pe.Serialize(blob);

        string path = Path.Combine(directory, _name + ".dll");
        using var file = File.Create(path);
        blob.WriteContentTo(file);
        return path;
    }

    void AddType(NF.TypeDefinitionHandle h)
    {
        var type = h.GetTypeDefinition(_nf);
        var entry = _index[h];
        var row = _md.AddTypeDefinition(type.Flags, String(entry.Namespace), _md.GetOrAddString(entry.Name),
            type.BaseType.IsNil ? default : TypeEntity(type.BaseType), NextField(), NextMethod());
        if (!entry.Enclosing.IsNil)
            _md.AddNestedType(row, _typeRows[entry.Enclosing]);
        Attributes(row, type.CustomAttributes);

        var interfaces = new List<EntityHandle>();
        foreach (NF.Handle iface in type.Interfaces)
            interfaces.Add(TypeEntity(iface));
        foreach (var iface in interfaces.OrderBy(CodedIndex.TypeDefOrRefOrSpec))
            _md.AddInterfaceImplementation(row, iface);
        AddGenericParameters(row, type.GenericParameters);

        foreach (NF.FieldHandle field in type.Fields)
            AddField(h, field);

        var methods = new HashSet<(StringHandle, BlobHandle)>();
        foreach (NF.MethodHandle method in type.Methods)
            methods.Add(AddMethod(h, method));
        foreach (var (name, signature, bodies) in _image.UnboundMethodsOf(h))
            AddUnboundMethod(h, name, signature, bodies.ToList(), methods);

        AddProperties(h, row, type.Properties);
        AddEvents(h, row, type.Events);

        if (_image.MethodTableOf(h) is var mt and not 0)
            Address(row, ("MethodTable", Hex(mt)));
    }

    void AddField(NF.TypeDefinitionHandle declaringType, NF.FieldHandle h)
    {
        var field = h.GetField(_nf);
        var (hasConstant, constant) = Constant(field.DefaultValue);
        var flags = field.Flags & ~(FieldAttributes.HasFieldRVA | FieldAttributes.HasFieldMarshal | FieldAttributes.PinvokeImpl);
        flags = hasConstant ? flags | FieldAttributes.HasDefault : flags & ~(FieldAttributes.HasDefault | FieldAttributes.Literal);

        var sig = new BlobBuilder();
        Encode(new BlobEncoder(sig).Field().Type(), field.Signature.GetFieldSignature(_nf).Type);
        var row = _md.AddFieldDefinition(flags, _md.GetOrAddString(S(field.Name)), _md.GetOrAddBlob(sig));
        if (hasConstant)
            _md.AddConstant(row, constant);
        Attributes(row, field.CustomAttributes);

        if (_image.FieldOf(declaringType, h) is { } f)
        {
            Address(row, f.Storage switch
            {
                FieldStorage.Instance => [("Offset", Hex(f.Offset))],
                FieldStorage.Static => [("RVA", Hex(f.StaticBase))],
                _ => [("RVA", Hex(f.StaticBase)), ("Offset", Hex(f.Offset))],
            });
        }
    }

    (StringHandle, BlobHandle) AddMethod(NF.TypeDefinitionHandle declaringType, NF.MethodHandle h)
    {
        var method = h.GetMethod(_nf);
        var flags = method.Flags & ~MethodAttributes.PinvokeImpl;
        var impl = method.ImplFlags & (MethodImplAttributes.NoInlining | MethodImplAttributes.AggressiveInlining |
                                       MethodImplAttributes.NoOptimization | MethodImplAttributes.AggressiveOptimization);

        var parameters = NextParameter();
        var records = new List<NF.Parameter>();
        foreach (NF.ParameterHandle p in method.Parameters)
            records.Add(p.GetParameter(_nf));

        foreach (var p in records.OrderBy(p => p.Sequence))
        {
            var (hasDefault, value) = Constant(p.DefaultValue);
            var pflags = hasDefault ? p.Flags | ParameterAttributes.HasDefault : p.Flags & ~(ParameterAttributes.HasDefault | ParameterAttributes.HasFieldMarshal);
            var row = _md.AddParameter(pflags, String(S(p.Name)), p.Sequence);
            if (hasDefault)
                _md.AddConstant(row, value);
            Attributes(row, p.CustomAttributes);
        }

        var name = _md.GetOrAddString(S(method.Name));
        var signature = MethodSignature(method.Signature);
        var methodRow = _methodRows[(declaringType, h)] = _md.AddMethodDefinition(flags, impl, name, signature,
            (flags & MethodAttributes.Abstract) != 0 ? -1 : _throwingBody, parameters);

        AddGenericParameters(methodRow, method.GenericParameters);
        Attributes(methodRow, method.CustomAttributes);
        AddBodies(methodRow, _index.FullName(declaringType), S(method.Name), _image.BodiesOf(declaringType, h));
        return (name, signature);
    }

    // A method known only from stack-trace data: modifiers beyond static/virtual and parameter names are not recorded.
    void AddUnboundMethod(NF.TypeDefinitionHandle declaringType, string name, NF.MethodSignatureHandle h, List<AotMethod> bodies,
        HashSet<(StringHandle, BlobHandle)> methods)
    {
        var nameHandle = _md.GetOrAddString(name);
        var signature = MethodSignature(h);
        if (!methods.Add((nameHandle, signature)))
            return;

        var sig = h.GetMethodSignature(_nf);
        var flags = MethodAttributes.Public | MethodAttributes.HideBySig;
        if ((sig.CallingConvention & NF.SignatureCallingConvention.HasThis) == 0)
            flags |= MethodAttributes.Static;
        if (bodies.Any(b => b.VtableSlot >= 0 || b.SealedSlot >= 0))
            flags |= MethodAttributes.Virtual;
        if (name is ".ctor" or ".cctor")
            flags |= MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;

        var row = _md.AddMethodDefinition(flags, MethodImplAttributes.IL, nameHandle, signature, _throwingBody, NextParameter());
        for (int i = 0; i < sig.GenericParameterCount; i++)
            _genericParameters.Add((row, i, GenericParameterAttributes.None, sig.GenericParameterCount == 1 ? "T" : $"T{i + 1}", null));

        AddBodies(row, _index.FullName(declaringType), name, bodies);
    }

    void AddBodies(MethodDefinitionHandle row, string declaringName, string name, IEnumerable<AotMethod> bodies)
    {
        foreach (var body in bodies)
        {
            var args = new List<(string, string)> { ("RVA", Hex(body.Rva)) };
            if (body.VtableSlot >= 0)
                args.Add(("Slot", body.VtableSlot.ToString()));
            if (body.SealedSlot >= 0)
                args.Add(("SealedSlot", body.SealedSlot.ToString()));
            if (body.EntryRva is { } entry)
                args.Add(("Entry", Hex(entry)));
            if (body.DeclaringType != declaringName || body.Name != name)
                args.Add(("Instantiation", $"{body.DeclaringType}::{body.Name}"));

            Address(row, [.. args]);
        }
    }

    void AddProperties(NF.TypeDefinitionHandle declaringType, TypeDefinitionHandle type, NF.PropertyHandleCollection properties)
    {
        if (properties.Count == 0)
            return;

        _md.AddPropertyMap(type, MetadataTokens.PropertyDefinitionHandle(_md.GetRowCount(TableIndex.Property) + 1));
        foreach (NF.PropertyHandle h in properties)
        {
            var property = h.GetProperty(_nf);
            var sig = property.Signature.GetPropertySignature(_nf);
            var blob = new BlobBuilder();
            new BlobEncoder(blob).PropertySignature((sig.CallingConvention & CallingConventions.HasThis) != 0)
                .Parameters(sig.Parameters.Count, out var returnType, out var parameters);
            Encode(returnType.Type(), sig.Type);
            foreach (NF.Handle p in sig.Parameters)
                Encode(parameters.AddParameter().Type(), p);

            var row = _md.AddProperty(property.Flags & ~PropertyAttributes.HasDefault, _md.GetOrAddString(S(property.Name)), _md.GetOrAddBlob(blob));
            AddSemantics(declaringType, row, property.MethodSemantics);
            Attributes(row, property.CustomAttributes);
        }
    }

    void AddEvents(NF.TypeDefinitionHandle declaringType, TypeDefinitionHandle type, NF.EventHandleCollection events)
    {
        if (events.Count == 0)
            return;

        _md.AddEventMap(type, MetadataTokens.EventDefinitionHandle(_md.GetRowCount(TableIndex.Event) + 1));
        foreach (NF.EventHandle h in events)
        {
            var e = h.GetEvent(_nf);
            var row = _md.AddEvent(e.Flags, _md.GetOrAddString(S(e.Name)), TypeEntity(e.Type));
            AddSemantics(declaringType, row, e.MethodSemantics);
            Attributes(row, e.CustomAttributes);
        }
    }

    void AddSemantics(NF.TypeDefinitionHandle declaringType, EntityHandle association, NF.MethodSemanticsHandleCollection semantics)
    {
        foreach (NF.MethodSemanticsHandle h in semantics)
        {
            var s = h.GetMethodSemantics(_nf);
            if (_methodRows.TryGetValue((declaringType, s.Method), out var method))
                _md.AddMethodSemantics(association, (System.Reflection.MethodSemanticsAttributes)s.Attributes, method);
        }
    }

    void AddGenericParameters(EntityHandle owner, NF.GenericParameterHandleCollection parameters)
    {
        foreach (NF.GenericParameterHandle h in parameters)
        {
            var p = h.GetGenericParameter(_nf);
            _genericParameters.Add((owner, p.Number, p.Flags, S(p.Name), p.Constraints));
        }
    }

    // GenericParam must be sorted by owner, GenericParamConstraint by parameter: add them all at the end.
    void AddGenericParameters()
    {
        var rows = _genericParameters
            .OrderBy(p => CodedIndex.TypeOrMethodDef(p.Owner)).ThenBy(p => p.Number)
            .Select(p => (Row: _md.AddGenericParameter(p.Owner, p.Flags, _md.GetOrAddString(p.Name), p.Number), p.Constraints))
            .ToList();

        foreach (var (row, constraints) in rows)
        {
            if (constraints is not { } list)
                continue;

            foreach (NF.Handle constraint in list)
                _md.AddGenericParameterConstraint(row, TypeEntity(constraint));
        }
    }

    void Address(EntityHandle target, params (string Field, string Value)[] args)
    {
        if (_addressConstructor.IsNil)
        {
            var attribute = TypeRef(AssemblyRef(AddressAssembly, AddressVersion, "", [], false), AddressAssembly, "AddressAttribute");
            _addressConstructor = _md.AddMemberReference(attribute, _md.GetOrAddString(".ctor"), ConstructorSignature());
        }

        var blob = new BlobBuilder();
        new BlobEncoder(blob).CustomAttributeSignature(out _, out var named);

        var arguments = named.Count(args.Length);
        foreach (var (field, value) in args)
        {
            arguments.AddArgument(isField: true, out var type, out var name, out var literal);
            type.ScalarType().String();
            name.Name(field);
            literal.Scalar().Constant(value);
        }

        _md.AddCustomAttribute(target, _addressConstructor, _md.GetOrAddBlob(blob));
    }

    (bool, object?) Constant(NF.Handle h) => h.HandleType switch
    {
        NF.HandleType.ConstantBooleanValue => (true, h.ToConstantBooleanValueHandle(_nf).GetConstantBooleanValue(_nf).Value),
        NF.HandleType.ConstantCharValue => (true, h.ToConstantCharValueHandle(_nf).GetConstantCharValue(_nf).Value),
        NF.HandleType.ConstantSByteValue => (true, h.ToConstantSByteValueHandle(_nf).GetConstantSByteValue(_nf).Value),
        NF.HandleType.ConstantByteValue => (true, h.ToConstantByteValueHandle(_nf).GetConstantByteValue(_nf).Value),
        NF.HandleType.ConstantInt16Value => (true, h.ToConstantInt16ValueHandle(_nf).GetConstantInt16Value(_nf).Value),
        NF.HandleType.ConstantUInt16Value => (true, h.ToConstantUInt16ValueHandle(_nf).GetConstantUInt16Value(_nf).Value),
        NF.HandleType.ConstantInt32Value => (true, h.ToConstantInt32ValueHandle(_nf).GetConstantInt32Value(_nf).Value),
        NF.HandleType.ConstantUInt32Value => (true, h.ToConstantUInt32ValueHandle(_nf).GetConstantUInt32Value(_nf).Value),
        NF.HandleType.ConstantInt64Value => (true, h.ToConstantInt64ValueHandle(_nf).GetConstantInt64Value(_nf).Value),
        NF.HandleType.ConstantUInt64Value => (true, h.ToConstantUInt64ValueHandle(_nf).GetConstantUInt64Value(_nf).Value),
        NF.HandleType.ConstantSingleValue => (true, h.ToConstantSingleValueHandle(_nf).GetConstantSingleValue(_nf).Value),
        NF.HandleType.ConstantDoubleValue => (true, h.ToConstantDoubleValueHandle(_nf).GetConstantDoubleValue(_nf).Value),
        NF.HandleType.ConstantStringValue => (true, h.ToConstantStringValueHandle(_nf).GetConstantStringValue(_nf).Value),
        NF.HandleType.ConstantReferenceValue => (true, null),
        NF.HandleType.ConstantEnumValue => Constant(h.ToConstantEnumValueHandle(_nf).GetConstantEnumValue(_nf).Value),
        _ => (false, null),
    };

    BlobHandle ConstructorSignature()
    {
        var blob = new BlobBuilder();
        new BlobEncoder(blob).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), _ => { });
        return _md.GetOrAddBlob(blob);
    }

    FieldDefinitionHandle NextField() => MetadataTokens.FieldDefinitionHandle(_md.GetRowCount(TableIndex.Field) + 1);
    MethodDefinitionHandle NextMethod() => MetadataTokens.MethodDefinitionHandle(_md.GetRowCount(TableIndex.MethodDef) + 1);
    ParameterHandle NextParameter() => MetadataTokens.ParameterHandle(_md.GetRowCount(TableIndex.Param) + 1);

    string S(NF.ConstantStringValueHandle h) => h.IsNil ? "" : h.GetConstantStringValue(_nf).Value;
    StringHandle String(string s) => s.Length == 0 ? default : _md.GetOrAddString(s);
    BlobHandle Blob(byte[] bytes) => bytes.Length == 0 ? default : _md.GetOrAddBlob(bytes);

    static byte[] Bytes(NF.ByteCollection bytes)
    {
        var result = new List<byte>();
        foreach (byte b in bytes)
            result.Add(b);

        return [.. result];
    }

    // The PE id and timestamp come from a hash of the content, as deterministic builds do.
    static BlobContentId ContentId(IEnumerable<Blob> content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var blob in content)
            hash.AppendData(blob.GetBytes());

        return BlobContentId.FromHash(hash.GetHashAndReset());
    }

    static Version Version(ushort major, ushort minor, ushort build, ushort revision) => new(major, minor, build, revision);

    static string Hex(uint value) => $"0x{value:X}";
}
