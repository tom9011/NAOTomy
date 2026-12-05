namespace NAOTomy;

public sealed class AotType(string assembly, string name)
{
    public string Assembly { get; } = assembly;
    public string Name { get; } = name;
    public string? BaseType { get; internal set; }

    public uint MethodTable { get; internal set; }
    public uint BaseSize { get; internal set; }
    public int VtableSlots { get; internal set; }
    public bool IsValueType { get; internal set; }

    /// <summary>Value types: the size of the value. Classes: the object from its MethodTable pointer on (fixed part for strings and arrays).</summary>
    public uint Size { get; internal set; }

    public List<AotField> Fields { get; } = [];
    public List<AotMethod> Methods { get; } = [];
    public List<AotSlot> UnnamedSlots { get; } = [];
}

public enum FieldStorage { Instance, Static, GCStatic, ThreadStatic }

/// <param name="Offset">Instance: offset from the object start (the MethodTable pointer is at 0). GC/thread statics: offset into the statics block.</param>
/// <param name="StaticBase">RVA of the static field (non-GC) or of the cell that points to the statics block (GC, thread).</param>
public sealed record AotField(string Name, string Type, FieldStorage Storage, uint Offset, uint StaticBase);

/// <param name="Parameters">Parameter types; generic parameters appear as !0 (type) and !!0 (method).</param>
/// <param name="Rva">The method body.</param>
/// <param name="EntryRva">The address the runtime hands out, when it is a stub that forwards to <paramref name="Rva"/>.</param>
/// <param name="IsSharedGeneric">Shared code for several instantiations; takes a hidden generic-context argument.</param>
public sealed record AotMethod(
    string DeclaringType, string Name, string ReturnType, IReadOnlyList<string> Parameters, bool IsInstance,
    uint Rva, uint? EntryRva = null, bool IsSharedGeneric = false)
{
    public string Signature => $"{ReturnType} {Name}({string.Join(", ", Parameters)})";

    public int VtableSlot { get; init; } = -1;

    /// <summary>Index in the sealed vtable: final methods (mostly interface implementations) reached through interface dispatch.</summary>
    public int SealedSlot { get; init; } = -1;
}

/// <summary>A vtable or sealed vtable slot whose target has no name in the binary.</summary>
public sealed record AotSlot(int Slot, bool IsSealed, uint Rva);

/// <param name="Rva">The string object: what code loads to reference the literal.</param>
public sealed record AotString(uint Rva, string Value);

/// <summary>An interface call site's cell: code loads its address and calls through it.</summary>
/// <param name="Method">The interface method, when an implementation names the slot.</param>
public sealed record AotDispatchCell(uint Rva, string Interface, int Slot, string? Method);
