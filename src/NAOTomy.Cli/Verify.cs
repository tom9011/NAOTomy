using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace NAOTomy.Cli;

/// <summary>
/// Checks a dump against the MSVC linker map of the same build: each method body, MethodTable and string literal
/// (__Str_*) must have a symbol at the decoded address whose mangled name contains the decoded name.
/// </summary>
static partial class Verify
{
    public static int Against(string mapPath, AotImage image, string? dummyDirectory)
    {
        var symbols = ReadMap(mapPath);

        bool HasSymbol(uint rva, params IEnumerable<string> parts) =>
            symbols.TryGetValue(image.ImageBase + rva, out var names) && names.Any(s => parts.All(p => s.Contains(Normalize(p))));

        string Found(uint rva) => symbols.TryGetValue(image.ImageBase + rva, out var names) ? string.Join(" | ", names) : "no symbol";

        var methods = image.Methods.ToList();
        var types = image.Types.Where(t => t.MethodTable != 0).ToList();
        var badMethods = methods.Where(m => !HasSymbol(m.Rva, m.Name.Split('<')[0])).ToList();
        var badTypes = types.Where(t => !HasSymbol(t.MethodTable, SimpleNames(t.Name))).ToList();
        var badStrings = image.Strings.Where(s => !HasSymbol(s.Rva, "Str" + new string(s.Value.Where(char.IsAsciiLetterOrDigit).Take(8).ToArray()))).ToList();

        Console.Error.WriteLine($"verify: methods {methods.Count - badMethods.Count}/{methods.Count}, " +
                                $"MethodTables {types.Count - badTypes.Count}/{types.Count}, " +
                                $"strings {image.Strings.Count - badStrings.Count}/{image.Strings.Count}");
        foreach (var m in badMethods.Take(10))
            Console.Error.WriteLine($"  method {m.DeclaringType}::{m.Name} at 0x{m.Rva:x}: {Found(m.Rva)}");
        foreach (var t in badTypes.Take(10))
            Console.Error.WriteLine($"  type {t.Name} at 0x{t.MethodTable:x}: {Found(t.MethodTable)}");
        foreach (var s in badStrings.Take(10))
            Console.Error.WriteLine($"  string \"{s.Value}\" at 0x{s.Rva:x}: {Found(s.Rva)}");

        int badDummies = dummyDirectory is null ? 0 : Dummies(dummyDirectory, (rva, type, method) => HasSymbol(rva, type, method));
        return badMethods.Count == 0 && badTypes.Count == 0 && badStrings.Count == 0 && badDummies == 0 ? 0 : 1;
    }

    // " 0001:00000650       Sample_Player__Heal 0000000140001650     Sample.obj"
    static Dictionary<ulong, List<string>> ReadMap(string path)
    {
        var symbols = new Dictionary<ulong, List<string>>();
        foreach (var line in File.ReadLines(path))
        {
            var match = MapLine().Match(line);
            if (!match.Success)
                continue;

            ulong va = Convert.ToUInt64(match.Groups[2].Value, 16);
            (symbols.TryGetValue(va, out var names) ? names : symbols[va] = []).Add(Normalize(match.Groups[1].Value));
        }

        return symbols;
    }

    // Every [Address(RVA)] on a dummy method (instantiations aside) must point at that type's method.
    static int Dummies(string directory, Func<uint, string, string, bool> hasSymbol)
    {
        int total = 0, bad = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.dll"))
        {
            using var pe = new PEReader(File.OpenRead(path));
            foreach (var (type, method, fields) in MethodAddresses(pe.GetMetadataReader()))
            {
                if (!fields.TryGetValue("RVA", out var rva) || fields.ContainsKey("Instantiation"))
                    continue;

                total++;
                if (hasSymbol(Convert.ToUInt32(rva, 16), type, method))
                    continue;

                bad++;
                Console.Error.WriteLine($"  dummy {Path.GetFileName(path)}: {type}::{method} has RVA {rva}");
            }
        }

        Console.Error.WriteLine($"verify: dummy method addresses {total - bad}/{total}");
        return bad;
    }

    static IEnumerable<(string Type, string Method, Dictionary<string, string> Fields)> MethodAddresses(MetadataReader md)
    {
        foreach (var t in md.TypeDefinitions.Select(md.GetTypeDefinition))
        {
            foreach (var m in t.GetMethods().Select(md.GetMethodDefinition))
            {
                foreach (var a in m.GetCustomAttributes().Select(md.GetCustomAttribute).Where(a => IsAddress(md, a)))
                    yield return (Mangled(md.GetString(t.Name)), md.GetString(m.Name), AttributeFields(md, a));
            }
        }
    }

    static bool IsAddress(MetadataReader md, CustomAttribute attribute)
    {
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
            return false;

        var parent = md.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
        if (parent.Kind != HandleKind.TypeReference)
            return false;

        var type = md.GetTypeReference((TypeReferenceHandle)parent);
        return md.GetString(type.Namespace) == "NAOTomy" && md.GetString(type.Name) == "AddressAttribute";
    }

    // [Address] has named string fields only: prolog, count, then {kind, type, name, value} per argument.
    static Dictionary<string, string> AttributeFields(MetadataReader md, CustomAttribute attribute)
    {
        var blob = md.GetBlobReader(attribute.Value);
        blob.ReadUInt16();

        var fields = new Dictionary<string, string>();
        for (int i = blob.ReadUInt16(); i > 0; i--)
        {
            blob.ReadByte();
            blob.ReadByte();
            fields[blob.ReadSerializedString()!] = blob.ReadSerializedString()!;
        }

        return fields;
    }

    // "List<Sample.Entity>[]" -> List, Entity.
    static IEnumerable<string> SimpleNames(string type) =>
        TypeSeparators().Split(type).Where(p => p.Length > 0).Select(p => Mangled(p.Split('.', '+')[^1]));

    // ILC mangles a few primitives by their IL names.
    static string Mangled(string simpleName) => simpleName.Split('`')[0] switch
    {
        "Boolean" => "Bool",
        "Byte" => "UInt8",
        "SByte" => "Int8",
        var name => name,
    };

    static string Normalize(string s) => NonAlphanumeric().Replace(s, "");

    [GeneratedRegex(@"^\s*[0-9a-f]{4}:[0-9a-f]{8}\s+(\S+)\s+([0-9a-f]{16})\s")]
    private static partial Regex MapLine();

    [GeneratedRegex(@"[<>,\[\]&*]")]
    private static partial Regex TypeSeparators();

    [GeneratedRegex("[^A-Za-z0-9]")]
    private static partial Regex NonAlphanumeric();
}
