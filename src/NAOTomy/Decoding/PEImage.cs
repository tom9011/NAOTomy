using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace NAOTomy.Decoding;

/// <summary>A PE file laid out by RVA, the way the loader maps it.</summary>
internal sealed unsafe class PEImage
{
    readonly byte[] _image;
    readonly HashSet<uint> _functionStarts = [];

    public PEImage(string path)
    {
        var file = File.ReadAllBytes(path);
        var headers = new PEHeaders(new MemoryStream(file));
        var pe = headers.PEHeader ?? throw new InvalidDataException("Not a PE image.");

        ImageBase = pe.ImageBase;
        _image = GC.AllocateArray<byte>(pe.SizeOfImage, pinned: true);
        Base = (byte*)Marshal.UnsafeAddrOfPinnedArrayElement(_image, 0);
        foreach (var s in headers.SectionHeaders)
            Array.Copy(file, s.PointerToRawData, _image, s.VirtualAddress, Math.Min(s.SizeOfRawData, s.VirtualSize));

        // RUNTIME_FUNCTION entries: {begin, end, unwind}
        var pdata = pe.ExceptionTableDirectory;
        for (uint o = (uint)pdata.RelativeVirtualAddress; o < pdata.RelativeVirtualAddress + pdata.Size; o += 12)
            _functionStarts.Add(U32(o));
    }

    public byte* Base { get; }
    public ulong ImageBase { get; }
    public ReadOnlySpan<byte> Span => _image;

    public byte U8(uint rva) => At(rva, 1)[0];
    public ushort U16(uint rva) => BinaryPrimitives.ReadUInt16LittleEndian(At(rva, 2));
    public uint U32(uint rva) => BinaryPrimitives.ReadUInt32LittleEndian(At(rva, 4));
    public ulong U64(uint rva) => BinaryPrimitives.ReadUInt64LittleEndian(At(rva, 8));
    public uint RelPtr32(uint rva) => (uint)(rva + BinaryPrimitives.ReadInt32LittleEndian(At(rva, 4)));

    public string Utf16(uint rva, uint length) => length <= int.MaxValue / 2
        ? new(MemoryMarshal.Cast<byte, char>(At(rva, (int)length * 2)))
        : throw new InvalidDataException("Bad string length.");

    public uint ToRva(ulong va) => (uint)(va - ImageBase);

    public bool IsFunctionStart(uint rva) => _functionStarts.Contains(rva);

    ReadOnlySpan<byte> At(uint rva, int size) => rva <= (uint)(_image.Length - size)
        ? _image.AsSpan((int)rva, size)
        : throw new InvalidDataException($"RVA 0x{rva:x} is outside the image.");
}
