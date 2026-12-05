using System.Numerics;

namespace NAOTomy.Decoding;

/// <summary>
/// Reads MethodTables: {u32 flags, u32 baseSize, MethodTable* related, u16 vtableSlots, u16 interfaces, u32 hash,
/// vtable[], interfaces[], then optional relative pointers}. Names types that have no metadata entry of their own
/// (generic instantiations, arrays, pointers) from their structure.
/// </summary>
internal sealed class MethodTables(PEImage image, IReadOnlyDictionary<uint, string> definitions, IEnumerable<string> knownNames)
{
    const uint KindMask = 0x0003_0000, FunctionPointerKind = 0x0001_0000, ParameterizedKind = 0x0002_0000, GenericDefinitionKind = 0x0003_0000;
    const uint HasDispatchMap = 0x0004_0000, HasFinalizer = 0x0010_0000, HasSealedVTableEntries = 0x0040_0000;
    const uint IsGeneric = 0x0200_0000, HasComponentSize = 0x8000_0000;

    readonly Dictionary<uint, string> _names = [];
    List<(string Namespace, string Stem)>? _stems;

    public uint Flags(uint mt) => image.U32(mt);

    /// <summary>Includes the 8-byte object header that precedes the MethodTable pointer.</summary>
    public uint BaseSize(uint mt) => image.U32(mt + 4);

    public uint ComponentSize(uint mt) => (Flags(mt) & HasComponentSize) != 0 ? Flags(mt) & 0xFFFF : 0;

    public uint Related(uint mt) => image.U64(mt + 8) is var va and not 0 ? image.ToRva(va) : 0;

    public int VtableSlots(uint mt) => image.U16(mt + 16);

    /// <summary>Primitives, structs and enums (element types Boolean to Nullable), not strings or arrays.</summary>
    public bool IsValueType(uint mt)
    {
        uint flags = Flags(mt);
        return (flags & KindMask) == 0 && (flags & HasComponentSize) == 0 && ((flags >> 26) & 0x1F) is >= 0x02 and <= 0x12;
    }

    /// <summary>
    /// Value types: the value's size, the base size less object header, MethodTable pointer and the padding stored in
    /// the extended flags (bits 5-7). Classes: the object from its MethodTable pointer on. Zero for types without
    /// instances (interfaces, generic definitions, whose base size holds their arity).
    /// </summary>
    public uint InstanceSize(uint mt)
    {
        if ((Flags(mt) & KindMask) != 0 || BaseSize(mt) < 16)
            return 0;

        return IsValueType(mt) ? BaseSize(mt) - 16 - ((Flags(mt) >> 5) & 7) : BaseSize(mt) - 8;
    }

    /// <summary>The base type's name; for arrays, whose related type is the element type, System.Array.</summary>
    public string? BaseTypeName(uint mt)
    {
        uint flags = Flags(mt);
        if ((flags & KindMask) == ParameterizedKind)
            return ((flags >> 26) & 0x1F) is 0x17 or 0x18 ? "System.Array" : null;

        uint parent = Related(mt);
        return parent == 0 ? null : Name(parent);
    }

    /// <summary>
    /// The code each slot points to: the vtable (8-byte pointers), then the sealed vtable (4-byte relative pointers)
    /// that holds final methods reached through interface dispatch. Its length comes from the dispatch map
    /// ({u16 counts x4, then {interface, interface slot, implementation slot} entries}).
    /// </summary>
    public IEnumerable<(uint Target, int Slot, bool Sealed)> Slots(uint mt)
    {
        int vtableSlots = VtableSlots(mt);
        for (int i = 0; i < vtableSlots; i++)
            if (image.U64(mt + 24 + 8 * (uint)i) is var target and not 0)
                yield return (image.ToRva(target), i, false);

        uint flags = Flags(mt);
        if ((flags & HasSealedVTableEntries) == 0 || (flags & HasDispatchMap) == 0)
            yield break;

        uint dispatchMap = image.RelPtr32(OptionalField(mt, flags, HasDispatchMap));
        uint sealedTable = image.RelPtr32(OptionalField(mt, flags, HasSealedVTableEntries));
        int sealedSlots = 0;
        for (uint e = 0, entries = (uint)image.U16(dispatchMap) + image.U16(dispatchMap + 2); e < entries; e++)
            sealedSlots = Math.Max(sealedSlots, image.U16(dispatchMap + 8 + 6 * e + 4) - vtableSlots + 1);

        for (int i = 0; i < sealedSlots; i++)
            yield return (image.RelPtr32(sealedTable + 4 * (uint)i), i, true);
    }

    /// <summary>
    /// The interface implementations from the dispatch map: which slot of the type implements which interface slot.
    /// Entries index the interface map, the MethodTable pointers that follow the vtable.
    /// </summary>
    public IEnumerable<(uint Interface, int InterfaceSlot, int ImplementationSlot)> InterfaceImplementations(uint mt)
    {
        uint flags = Flags(mt);
        if ((flags & KindMask) != 0 || (flags & HasDispatchMap) == 0)
            yield break;

        // A MethodTable that is never constructed can omit its interface map while sharing a dispatch map that has entries.
        uint interfaces = mt + 24 + 8 * (uint)VtableSlots(mt);
        int interfaceCount = image.U16(mt + 18);
        uint dispatchMap = image.RelPtr32(OptionalField(mt, flags, HasDispatchMap));
        for (uint e = 0, entries = (uint)image.U16(dispatchMap) + image.U16(dispatchMap + 2); e < entries; e++)
        {
            uint entry = dispatchMap + 8 + 6 * e;
            int index = image.U16(entry);
            if (index < interfaceCount)
                yield return (image.ToRva(image.U64(interfaces + 8 * (uint)index)), image.U16(entry + 2), image.U16(entry + 4));
        }
    }

    /// <summary>The generic definition's MethodTable for an instantiation; the MethodTable itself otherwise.</summary>
    public uint GenericDefinition(uint mt)
    {
        uint flags = Flags(mt);
        return (flags & KindMask) == 0 && (flags & IsGeneric) != 0 ? image.RelPtr32(OptionalField(mt, flags, IsGeneric)) : mt;
    }

    public string Name(uint mt)
    {
        if (_names.TryGetValue(mt, out var name))
            return name;

        _names[mt] = $"MT_{mt:x}";
        try
        {
            return _names[mt] = Decode(mt);
        }
        catch (InvalidDataException)
        {
            return _names[mt];
        }
    }

    string Decode(uint mt)
    {
        if (definitions.TryGetValue(mt, out var definition))
            return definition;

        uint flags = Flags(mt);
        switch (flags & KindMask)
        {
            case FunctionPointerKind:
                return "fnptr";

            case ParameterizedKind:
                string element = Name(Related(mt));
                return ((flags >> 26) & 0x1F) switch
                {
                    0x17 => element + "[" + new string(',', (int)(BaseSize(mt) - 0x18) / 8 - 1) + "]",
                    0x18 => element + "[]",
                    0x19 => element + "&",
                    0x1A => element + "*",
                    _ => $"MT_{mt:x}",
                };

            case GenericDefinitionKind:
                return NameFromHash(mt, (int)BaseSize(mt)) ?? $"MT_{mt:x}";   // a generic definition stores its arity as base size
        }

        if ((flags & IsGeneric) == 0)
            return NameFromHash(mt, 0) ?? $"MT_{mt:x}";

        // GenericDefinition, then GenericComposition: the argument itself for one argument, else an array of them.
        uint genericDefinition = OptionalField(mt, flags, IsGeneric);
        uint typeDefinition = image.RelPtr32(genericDefinition);
        uint composition = image.RelPtr32(genericDefinition + 4);
        uint arity = BaseSize(typeDefinition);
        var args = new string[arity];
        for (uint i = 0; i < arity; i++)
            args[i] = Name(arity == 1 ? composition : image.RelPtr32(composition + 4 * i));

        return MetadataNames.GenericName(Name(typeDefinition), args);
    }

    /// <summary>
    /// Names a type the metadata has no entry for (System.__Canon, or a generic definition trimmed away such as
    /// Func`1) by the name hash in its MethodTable. Candidates are the known names with the type's arity, so
    /// Func`2 in the metadata gives Func`1. .NET 10 hashes "Namespace.Name", .NET 11 hashes the two parts separately.
    /// </summary>
    string? NameFromHash(uint mt, int arity)
    {
        _stems ??= knownNames.Append("System.__Canon")
            .Where(n => !n.Contains('+'))
            .Select(n => (Namespace: n[..Math.Max(0, n.LastIndexOf('.'))], Name: n[(n.LastIndexOf('.') + 1)..]))
            .Select(n => (n.Namespace, Stem: n.Name.Split('`')[0]))
            .Distinct()
            .ToList();

        uint hash = image.U32(mt + 20);
        string? match = null;
        foreach (var (ns, stem) in _stems)
        {
            string name = arity == 0 ? stem : $"{stem}`{arity}";
            string full = ns.Length == 0 ? name : ns + "." + name;
            if (NameHash(full) != hash && (NameHash(ns) ^ NameHash(name)) != hash)
                continue;
            if (match != null && match != full)
                return null;

            match = full;
        }

        return match;
    }

    static uint NameHash(string s)
    {
        if (s.Length == 0)
            return 0;

        uint hash1 = 0x6DA3B944, hash2 = 0;
        for (int i = 0; i < s.Length; i += 2)
        {
            hash1 = (hash1 + BitOperations.RotateLeft(hash1, 5)) ^ s[i];
            if (i + 1 < s.Length)
                hash2 = (hash2 + BitOperations.RotateLeft(hash2, 5)) ^ s[i + 1];
        }

        return (hash1 + BitOperations.RotateLeft(hash1, 8)) ^ (hash2 + BitOperations.RotateLeft(hash2, 8));
    }

    // Optional fields follow the interface map as 4-byte relative pointers: TypeManager, WritableData, then
    // DispatchMap, Finalizer and SealedVirtualSlots when their flag is set, then GenericDefinition (field = IsGeneric).
    uint OptionalField(uint mt, uint flags, uint field)
    {
        uint at = mt + 24 + 8 * (uint)VtableSlots(mt) + 8 * (uint)image.U16(mt + 18) + 8;
        foreach (uint present in (ReadOnlySpan<uint>)[HasDispatchMap, HasFinalizer, HasSealedVTableEntries])
        {
            if (present == field)
                return at;
            if ((flags & present) != 0)
                at += 4;
        }

        return at;
    }
}
