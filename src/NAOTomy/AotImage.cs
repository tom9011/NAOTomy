using Internal.Metadata.NativeFormat;
using Internal.NativeFormat;
using NAOTomy.Decoding;

namespace NAOTomy;

/// <summary>
/// A NativeAOT binary, decoded. Map layouts follow ILCompiler's TypeMetadataMapNode, ReflectionInvokeMapNode,
/// ReflectionFieldMapNode and StackTraceMethodMappingNode.
/// </summary>
public sealed unsafe class AotImage
{
    // .NET 9 and older use a different metadata schema than the bundled reader.
    const int MinimumFormat = 16;

    readonly PEImage _image;
    readonly ModuleHeader _header;
    readonly MetadataReader _md;
    readonly MetadataNames _names;
    readonly MethodTables _methodTables;
    readonly uint _fixups;
    readonly uint _nativeReferences;

    readonly Dictionary<(string Assembly, string Name), AotType> _types = [];
    readonly Dictionary<uint, AotType> _byMethodTable = [];
    readonly List<AotString> _strings = [];
    readonly List<AotDispatchCell> _dispatchCells = [];
    Dictionary<string, bool>? _valueTypes;

    // Addresses by metadata handle, for rebuilding assemblies. Identical member records are shared between
    // types (Player.Tick and Zombie.Tick are one Method record), so members are keyed with their declaring type.
    readonly Dictionary<TypeDefinitionHandle, uint> _methodTableOf = [];
    readonly Dictionary<uint, TypeDefinitionHandle> _definitionOf = [];
    readonly Dictionary<(TypeDefinitionHandle, MethodHandle), List<(AotType Owner, int Index)>> _bodiesOf = [];
    readonly Dictionary<(TypeDefinitionHandle, FieldHandle), AotField> _fieldOf = [];

    // Methods known only from stack-trace data: a name and signature on a type, without a Method record.
    readonly Dictionary<TypeDefinitionHandle, Dictionary<(string, MethodSignatureHandle), List<(AotType Owner, int Index)>>> _unboundOf = [];

    AotImage(PEImage image)
    {
        _image = image;
        _header = ModuleHeader.Find(image);
        if (_header.Version.Major < MinimumFormat)
            throw new NotSupportedException($"NativeAOT format v{_header.Version} is from .NET 9 or older; NAOTomy reads .NET 10 (v{MinimumFormat}) and later.");
        if (!_header.TryGet(SectionId.EmbeddedMetadata, out var metadata) || !_header.TryGet(SectionId.CommonFixupsTable, out var fixups))
            throw new InvalidDataException("The image has no reflection metadata.");

        _md = new MetadataReader((IntPtr)(image.Base + metadata.Rva), (int)metadata.Size);
        _names = new MetadataNames(_md);
        _fixups = fixups.Rva;
        _nativeReferences = _header.TryGet(SectionId.NativeReferences, out var references) ? references.Rva : 0;

        ReadTypeMap();
        _methodTables = new MethodTables(image, _byMethodTable.ToDictionary(e => e.Key, e => e.Value.Name), _names.TypeDefinitions.Select(_names.Type));

        ReadInvokeMap();
        ReadFieldMap();
        ReadStackTraceMap();
        ReadInstantiations();
        ReadMethodTables();
        ReadFrozenStrings();
        ReadDispatchCells();
    }

    public static AotImage Load(string path) => new(new PEImage(path));

    public ulong ImageBase => _image.ImageBase;
    public Version FormatVersion => _header.Version;
    public IReadOnlyCollection<AotType> Types => _types.Values;
    public IEnumerable<AotMethod> Methods => _types.Values.SelectMany(t => t.Methods);
    public IReadOnlyList<AotString> Strings => _strings;
    public IReadOnlyList<AotDispatchCell> DispatchCells => _dispatchCells;

    public bool IsFunctionStart(uint rva) => _image.IsFunctionStart(rva);

    internal MetadataReader Metadata => _md;

    internal uint MethodTableOf(TypeDefinitionHandle type) => _methodTableOf.GetValueOrDefault(type);

    internal AotField? FieldOf(TypeDefinitionHandle type, FieldHandle field) => _fieldOf.GetValueOrDefault((type, field));

    internal IEnumerable<AotMethod> BodiesOf(TypeDefinitionHandle type, MethodHandle method) =>
        _bodiesOf.TryGetValue((type, method), out var bodies) ? bodies.Select(b => b.Owner.Methods[b.Index]) : [];

    internal IEnumerable<(string Name, MethodSignatureHandle Signature, IEnumerable<AotMethod> Bodies)> UnboundMethodsOf(TypeDefinitionHandle type) =>
        _unboundOf.TryGetValue(type, out var methods)
            ? methods.Select(m => (m.Key.Item1, m.Key.Item2, m.Value.Select(b => b.Owner.Methods[b.Index])))
            : [];

    /// <summary>Whether the type of this name is a value type, as far as its MethodTable tells.</summary>
    internal bool IsValueTypeName(string name)
    {
        _valueTypes ??= _byMethodTable.Values.GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.First().IsValueType);
        return _valueTypes.GetValueOrDefault(name);
    }

    // Entries are {fixup index of the MethodTable, TypeDefinition handle}.
    void ReadTypeMap()
    {
        foreach (var entry in Hashtable(SectionId.TypeMap))
        {
            var p = entry;
            uint methodTable = Fixup(p.GetUnsigned());
            var handle = Handle.FromIntToken((int)p.GetUnsigned());
            if (handle.HandleType != HandleType.TypeDefinition)
                continue;

            var definition = handle.ToTypeDefinitionHandle(_md);
            var type = Type(_names.Definition(definition));
            type.MethodTable = methodTable;
            _byMethodTable[methodTable] = type;
            _methodTableOf[definition] = methodTable;
            _definitionOf[methodTable] = definition;
        }
    }

    // Reflection-invokable methods. Entries are {flags, method handle, declaring type, [entry point], ...}.
    // ILC leaves these out of the stack-trace map, so both maps are needed for a complete picture.
    void ReadInvokeMap()
    {
        const uint HasEntrypoint = 0x20, RequiresInstArg = 0x10;

        foreach (var entry in Hashtable(SectionId.InvokeMap))
        {
            var p = entry;
            uint flags = p.GetUnsigned();
            var handle = new Handle(HandleType.Method, (int)p.GetUnsigned()).ToMethodHandle(_md);
            uint ownerMethodTable = Fixup(p.GetUnsigned());
            var owner = TypeAt(ownerMethodTable);
            if ((flags & HasEntrypoint) == 0)
                continue;

            var method = handle.GetMethod(_md);
            var body = Method(owner.Name, _names.String(method.Name), method.Signature, Fixup(p.GetUnsigned()), (flags & RequiresInstArg) != 0);
            owner.Methods.Add(body);
            Index(_bodiesOf, (DefinitionAt(ownerMethodTable), handle), owner);
        }
    }

    // Entries are {flags, declaring type, field handle, then an offset and/or a statics fixup}.
    void ReadFieldMap()
    {
        const uint StorageMask = 0x03, OffsetEncodedDirectly = 0x20;

        foreach (var entry in Hashtable(SectionId.FieldAccessMap))
        {
            var p = entry;
            uint flags = p.GetUnsigned();
            uint ownerMethodTable = Fixup(p.GetUnsigned());
            var handle = new Handle(HandleType.Field, (int)p.GetUnsigned()).ToFieldHandle(_md);
            var storage = (FieldStorage)(flags & StorageMask);

            uint offset = 0, staticBase = 0;
            if (storage == FieldStorage.Instance || (flags & OffsetEncodedDirectly) != 0)
                offset = p.GetUnsigned();
            else if (storage == FieldStorage.Static)
                staticBase = Fixup(p.GetUnsigned());
            else
                (staticBase, offset) = (Fixup(p.GetUnsigned()), p.GetUnsigned());

            var field = handle.GetField(_md);
            var aotField = new AotField(_names.String(field.Name), _names.FieldType(field.Signature), storage, offset, staticBase);
            TypeAt(ownerMethodTable).Fields.Add(aotField);
            _fieldOf.TryAdd((DefinitionAt(ownerMethodTable), handle), aotField);
        }
    }

    // Every other compiled method with metadata: int count, then per method a command byte, the handles that
    // changed since the previous entry, and a relative pointer to the code.
    void ReadStackTraceMap()
    {
        const byte UpdateOwningType = 0x01, UpdateName = 0x02, UpdateSignature = 0x04, UpdateGenericSignature = 0x08;
        if (!_header.TryGet(SectionId.StackTraceMethodRvaToTokenMapping, out var map) || map.Size <= 4)
            return;

        var methodsByName = new Dictionary<(TypeDefinitionHandle, string, MethodSignatureHandle), MethodHandle>();
        foreach (var type in _names.TypeDefinitions)
        {
            foreach (MethodHandle h in type.GetTypeDefinition(_md).Methods)
            {
                var method = h.GetMethod(_md);
                methodsByName.TryAdd((type, _names.String(method.Name), method.Signature), h);
            }
        }

        byte* p = _image.Base + map.Rva + 4, end = _image.Base + map.Rva + map.Size;
        var owner = Type(("", "?"));
        TypeDefinitionHandle ownerDefinition = default;
        string name = "", instantiation = "";
        MethodSignatureHandle signature = default;
        while (p < end)
        {
            byte command = *p++;
            if ((command & UpdateOwningType) != 0)
            {
                var ownerHandle = Handle.FromIntToken((int)NativePrimitiveDecoder.ReadUInt32(ref p));
                owner = Type(_names.Owner(ownerHandle));
                ownerDefinition = _names.DefinitionOf(ownerHandle);
            }

            if ((command & UpdateName) != 0)
                name = _names.String(new Handle(HandleType.ConstantStringValue, (int)NativePrimitiveDecoder.DecodeUnsigned(ref p)).ToConstantStringValueHandle(_md));

            if ((command & (UpdateSignature | UpdateGenericSignature)) != 0)
            {
                signature = new Handle(HandleType.MethodSignature, (int)NativePrimitiveDecoder.DecodeUnsigned(ref p)).ToMethodSignatureHandle(_md);
                instantiation = "";
            }

            if ((command & UpdateGenericSignature) != 0)
                instantiation = "<" + _names.StringArray(new Handle(HandleType.ConstantStringArray, (int)NativePrimitiveDecoder.DecodeUnsigned(ref p)).ToConstantStringArrayHandle(_md)) + ">";

            uint entryPoint = _image.RelPtr32((uint)(p - _image.Base));
            p += 4;

            owner.Methods.Add(Method(owner.Name, name + instantiation, signature, entryPoint, false));
            if (methodsByName.TryGetValue((ownerDefinition, name, signature), out var handle))
                Index(_bodiesOf, (ownerDefinition, handle), owner);
            else if (!ownerDefinition.IsNil)
                Index(_unboundOf.TryGetValue(ownerDefinition, out var methods) ? methods : _unboundOf[ownerDefinition] = [], (name, signature), owner);
        }
    }

    // Every generic instantiation (GenericsHashtable) and array type (ArrayMap) the program has a MethodTable for,
    // including those no map entry refers to.
    void ReadInstantiations()
    {
        foreach (var entry in Hashtable(SectionId.GenericsHashtable))
        {
            var p = entry;
            TypeAt(_image.RelPtr32(_nativeReferences + 4 * p.GetUnsigned()));
        }

        foreach (var entry in Hashtable(SectionId.ArrayMap))
        {
            var p = entry;
            TypeAt(Fixup(p.GetUnsigned()));
        }
    }

    void ReadMethodTables()
    {
        var named = new HashSet<uint>();
        foreach (var m in Methods)
        {
            named.Add(m.Rva);
            if (m.EntryRva is { } entry)
                named.Add(entry);
        }

        foreach (var type in _byMethodTable.Values)
        {
            uint mt = type.MethodTable;
            type.BaseSize = _methodTables.BaseSize(mt);
            type.IsValueType = _methodTables.IsValueType(mt);
            type.Size = _methodTables.InstanceSize(mt);
            type.VtableSlots = _methodTables.VtableSlots(mt);
            type.BaseType = _methodTables.BaseTypeName(mt);

            // Slots a type inherits unchanged belong to its base type; arrays introduce none of their own.
            bool isArray = type.BaseType == "System.Array";
            var inherited = !isArray && _methodTables.Related(mt) is var parent and not 0
                ? _methodTables.Slots(parent).Where(s => !s.Sealed).ToDictionary(s => s.Slot, s => s.Target)
                : [];

            // A slot points at the body or at a stub in front of it; a generic class's dictionary slot points at data.
            var slots = new Dictionary<uint, (int Slot, bool Sealed)>();
            foreach (var (target, slot, isSealed) in _methodTables.Slots(mt))
            {
                uint body = FollowStubs(target);
                slots.TryAdd(target, (slot, isSealed));
                slots.TryAdd(body, (slot, isSealed));

                bool isCode = body != target || _image.IsFunctionStart(target);
                bool isOwn = isSealed || inherited.GetValueOrDefault(slot) != target;
                if (isCode && isOwn && !isArray && !named.Contains(target) && !named.Contains(body))
                    type.UnnamedSlots.Add(new AotSlot(slot, isSealed, body));
            }

            for (int i = 0; i < type.Methods.Count; i++)
            {
                var m = type.Methods[i];
                if (slots.TryGetValue(m.EntryRva ?? m.Rva, out var s) || slots.TryGetValue(m.Rva, out s))
                    type.Methods[i] = s.Sealed ? m with { SealedSlot = s.Slot } : m with { VtableSlot = s.Slot };
            }
        }
    }

    // Preinitialized objects, string literals among them: each is {object header, MethodTable*, contents},
    // padded to 24 bytes and 8-byte aligned; a null MethodTable ends the region.
    void ReadFrozenStrings()
    {
        if (!_header.TryGet(SectionId.FrozenObjectRegion, out var region) ||
            !_types.TryGetValue(("System.Private.CoreLib", "System.String"), out var stringType))
            return;

        try
        {
            for (uint o = region.Rva, end = region.Rva + region.Size; o + 16 <= end;)
            {
                ulong va = _image.U64(o + 8);
                if (va == 0)
                    break;

                uint mt = _image.ToRva(va);
                uint componentSize = _methodTables.ComponentSize(mt);
                uint length = componentSize == 0 ? 0 : _image.U32(o + 16);
                ulong size = Math.Max(24, _methodTables.BaseSize(mt) + (ulong)length * componentSize);
                if (size > end - o)
                    break;

                if (mt == stringType.MethodTable)
                    _strings.Add(new AotString(o + 8, _image.Utf16(o + 20, length)));
                o += (uint)((size + 7) & ~7ul);
            }
        }
        catch (InvalidDataException)
        {
            // keep what was read before the malformed object
        }
    }

    // .NET 11: interface call sites share one region of 16-byte cells. Their targets are in a sparse array, indexed by
    // cell, of {interface (native reference), slot}; a cell without an entry uses the nearest entry before it.
    // .NET 10 scatters the cells through the data instead, so they are not read there.
    void ReadDispatchCells()
    {
        const int MaxLookback = 100;
        if (!_header.TryGet(SectionId.InterfaceDispatchCellInfoRegion, out var info) || !_header.TryGet(SectionId.InterfaceDispatchCellRegion, out var cells))
            return;

        var targets = new NativeArray(new NativeParser(new NativeReader(_image.Base + info.Rva, info.Size), 0));
        var slotNames = InterfaceSlotNames();
        for (uint i = 0; i < cells.Size / 16; i++)
        {
            for (uint j = i; j + MaxLookback > i; j--)
            {
                if (targets.TryGetAt(j, out var p))
                {
                    uint iface = _image.RelPtr32(_nativeReferences + 4 * p.GetUnsigned());
                    int slot = (int)p.GetUnsigned();
                    string? method = slotNames.GetValueOrDefault((_methodTables.GenericDefinition(iface), slot));
                    _dispatchCells.Add(new AotDispatchCell(cells.Rva + 16 * i, _methodTables.Name(iface), slot, method));
                    break;
                }

                if (j == 0)
                    break;
            }
        }
    }

    // Interface slots have no names of their own: take the name of a method that implements the slot.
    Dictionary<(uint Interface, int Slot), string> InterfaceSlotNames()
    {
        var methodAt = new Dictionary<uint, string>();
        foreach (var m in Methods)
            methodAt.TryAdd(m.EntryRva ?? m.Rva, m.Name);

        var names = new Dictionary<(uint, int), string>();
        foreach (var type in _byMethodTable.Values)
        {
            try
            {
                var slots = _methodTables.Slots(type.MethodTable).ToList();
                foreach (var (iface, interfaceSlot, implementation) in _methodTables.InterfaceImplementations(type.MethodTable))
                {
                    var target = implementation < type.VtableSlots
                        ? slots.FirstOrDefault(s => !s.Sealed && s.Slot == implementation)
                        : slots.FirstOrDefault(s => s.Sealed && s.Slot == implementation - type.VtableSlots);
                    if (target.Target != 0 && methodAt.TryGetValue(target.Target, out var name))
                        names.TryAdd((_methodTables.GenericDefinition(iface), interfaceSlot), name[(name.LastIndexOf('.') + 1)..]);
                }
            }
            catch (InvalidDataException)
            {
                // a malformed dispatch map names nothing
            }
        }

        return names;
    }

    AotMethod Method(string owner, string name, MethodSignatureHandle signature, uint entryPoint, bool isSharedGeneric)
    {
        uint body = FollowStubs(entryPoint);
        var (returnType, parameters, isInstance) = _names.Signature(signature);
        return new AotMethod(owner, name, returnType, parameters, isInstance, body, body == entryPoint ? null : entryPoint, isSharedGeneric);
    }

    // x64 entry points can be an unboxing stub (add rcx, 8; jmp body) or a bare jmp thunk.
    uint FollowStubs(uint rva)
    {
        for (int hop = 0; hop < 3; hop++)
        {
            if ((_image.U64(rva) & 0xFF_FFFF_FFFF) == 0xE9_08C1_8348)
                rva = _image.RelPtr32(rva + 5) + 4;
            else if (_image.U8(rva) == 0xE9 && !_image.IsFunctionStart(rva))
                rva = _image.RelPtr32(rva + 1) + 4;
            else
                break;
        }

        return rva;
    }

    // Records the owner's last added method under key.
    static void Index<TKey>(Dictionary<TKey, List<(AotType, int)>> index, TKey key, AotType owner) where TKey : notnull
    {
        if (!index.TryGetValue(key, out var bodies))
            index[key] = bodies = [];

        bodies.Add((owner, owner.Methods.Count - 1));
    }

    uint Fixup(uint index) => _image.RelPtr32(_fixups + 4 * index);

    TypeDefinitionHandle DefinitionAt(uint methodTable) => _definitionOf.GetValueOrDefault(_methodTables.GenericDefinition(methodTable));

    AotType Type((string Assembly, string Name) key) =>
        _types.TryGetValue(key, out var t) ? t : _types[key] = new AotType(key.Assembly, key.Name);

    AotType TypeAt(uint methodTable)
    {
        if (_byMethodTable.TryGetValue(methodTable, out var type))
            return type;

        type = Type(("", _methodTables.Name(methodTable)));
        type.MethodTable = methodTable;
        return _byMethodTable[methodTable] = type;
    }

    List<NativeParser> Hashtable(SectionId id)
    {
        var entries = new List<NativeParser>();
        if (!_header.TryGet(id, out var s))
            return entries;

        var table = new NativeHashtable(new NativeParser(new NativeReader(_image.Base + s.Rva, s.Size), 0));
        var e = table.EnumerateAllEntries();
        for (var p = e.GetNext(); !p.IsNull; p = e.GetNext())
            entries.Add(p);

        return entries;
    }
}
