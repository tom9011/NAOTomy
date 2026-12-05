using NAOTomy;
using NAOTomy.Cli;
using NAOTomy.Dummies;

const string Usage = """
    usage: naotomy <image.exe> [options]

      -o <file>          text dump (stdout if no output is given)
      --json <file>      JSON dump
      --header <file>    C++ header with RVAs and offsets
      --types <file>     C declarations of the types' memory layouts
      --dummy <dir>      reference DLLs rebuilt from the metadata, with [Address] attributes
      --filter <prefix>  only types whose name starts with <prefix>
      --verify <map>     check against an MSVC linker map of the same build

    """;

string[] options = ["-o", "--json", "--header", "--types", "--dummy", "--filter", "--verify"];
bool valid = args.Length % 2 == 1 && !args[0].StartsWith('-');
for (int i = 1; i < args.Length; i += 2)
    valid &= options.Contains(args[i]);

if (!valid)
{
    Console.Error.Write(Usage);
    return 2;
}

string? Option(string name) => Array.IndexOf(args, name) is var i and > 0 ? args[i + 1] : null;

AotImage image;
try
{
    image = AotImage.Load(args[0]);
}
catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or BadImageFormatException)
{
    Console.Error.WriteLine($"naotomy: {e.Message}");
    return 1;
}

string filter = Option("--filter") ?? "";
var types = image.Types
    .Where(t => t.Name.StartsWith(filter, StringComparison.Ordinal))
    .OrderBy(t => t.Name, StringComparer.Ordinal).ThenBy(t => t.Assembly, StringComparer.Ordinal)
    .ToList();

string? textPath = Option("-o");
bool writesFiles = new[] { "-o", "--json", "--header", "--types", "--dummy" }.Any(o => Option(o) is not null);
if (textPath is not null || !writesFiles)
{
    using var w = textPath is null ? new StreamWriter(Console.OpenStandardOutput()) : File.CreateText(textPath);
    Output.Text(w, image, types);
}

if (Option("--json") is { } jsonPath)
    Output.Json(jsonPath, image, types);
if (Option("--header") is { } headerPath)
    Output.Header(headerPath, types);
if (Option("--types") is { } typesPath)
    Output.Types(typesPath, image, types);

string? dummyDirectory = Option("--dummy");
if (dummyDirectory is not null)
    Console.Error.WriteLine($"dummy: {DummyAssemblies.Write(image, dummyDirectory).Count} assemblies in {dummyDirectory}");

var methods = image.Methods.ToList();
Console.Error.WriteLine($"format v{image.FormatVersion}: {image.Types.Count} types, {methods.Count} methods " +
                        $"({methods.Count(m => image.IsFunctionStart(m.Rva))} at function starts), {image.Strings.Count} strings");

return Option("--verify") is { } mapPath ? Verify.Against(mapPath, image, dummyDirectory) : 0;
