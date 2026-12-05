namespace NAOTomy.Decoding;

internal enum SectionId
{
    FrozenObjectRegion = 206,
    InterfaceDispatchCellInfoRegion = 209,
    InterfaceDispatchCellRegion = 210,
    TypeMap = 301,
    ArrayMap = 302,
    InvokeMap = 306,
    CommonFixupsTable = 308,
    FieldAccessMap = 309,
    EmbeddedMetadata = 313,
    StackTraceMethodRvaToTokenMapping = 327,
    NativeReferences = 331,
    GenericsHashtable = 332,
}

/// <summary>
/// The NativeAOT module header ("RTR"): {u32 signature, u16 major, u16 minor, u32 flags, u16 count, u8 entrySize, u8 entryType}
/// followed by the section table.
/// </summary>
internal sealed class ModuleHeader
{
    readonly Dictionary<int, (uint Rva, uint Size)> _sections = [];

    ModuleHeader(Version version) => Version = version;

    public Version Version { get; }

    public static ModuleHeader Find(PEImage image)
    {
        var span = image.Span;
        for (int i = 0, hit; (hit = span[i..].IndexOf("RTR\0"u8)) >= 0; i += hit + 4)
        {
            uint at = (uint)(i + hit);
            int count = image.U16(at + 12), entrySize = image.U8(at + 14), entryType = image.U8(at + 15);
            if (count is 0 or > 400 || entrySize is not (16 or 24) || entryType != 1 || image.U32(at + 16) is < 200 or >= 400)
                continue;

            var header = new ModuleHeader(new Version(image.U16(at + 4), image.U16(at + 6)));
            for (uint e = at + 16; e < at + 16 + count * entrySize; e += (uint)entrySize)
                header._sections[(int)image.U32(e)] = ReadEntry(image, e, entrySize);

            return header;
        }

        throw new InvalidDataException("No NativeAOT module header found.");
    }

    public bool TryGet(SectionId id, out (uint Rva, uint Size) section) =>
        _sections.TryGetValue((int)id, out section) && section.Size > 0;

    // .NET 10 (v16): {u32 id, u32 flags, u64 start, u64 end}; .NET 11 (v26): {u32 id, u32 size, u64 start}
    static (uint, uint) ReadEntry(PEImage image, uint e, int entrySize)
    {
        uint start = image.ToRva(image.U64(e + 8));
        if (entrySize == 16)
            return (start, image.U32(e + 4));

        bool hasEnd = (image.U32(e + 4) & 1) != 0;
        return (start, hasEnd ? image.ToRva(image.U64(e + 16)) - start : 0);
    }
}
