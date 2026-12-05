// Checks a NAOTomy JSON dump against what the running Sample reports about itself (Sample.exe --report).
// usage: dotnet run tests/RuntimeCompare.cs -- <Sample.exe> <dump.json>
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

using var json = JsonDocument.Parse(File.ReadAllBytes(args[1]));
var types = json.RootElement.GetProperty("types").EnumerateArray()
    .GroupBy(t => t.GetProperty("name").GetString()!)
    .ToDictionary(g => g.Key, g => g.First());

// The sample reads the GC static cells it is given, so pass every cell of its own types.
var cells = types.Values
    .Where(t => t.GetProperty("name").GetString()!.StartsWith("Sample."))
    .SelectMany(t => t.GetProperty("fields").EnumerateArray())
    .Where(f => U(f, "storage") == 2)
    .Select(f => $"0x{U(f, "staticBase"):X}")
    .Distinct();

var sample = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]), ["--report", .. cells]) { RedirectStandardOutput = true })!;
var lines = sample.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
sample.WaitForExit();

var cellValues = new Dictionary<uint, long>();
foreach (var line in lines.Where(l => l.StartsWith("cell ")))
    cellValues[(uint)Hex(line.Split(' ')[1])] = Hex(line.Split(' ')[2]);

int checks = 0, failures = 0;
var threadStatics = new List<(string Name, long BlockStart)>();
foreach (var line in lines.Where(l => !l.StartsWith("cell ")))
{
    var parts = line.Split(' ');
    string kind = parts[0], name = parts[1];
    long value = Hex(parts[2]);

    if (kind == "mt")
    {
        bool found = types.TryGetValue(name, out var t);
        Check(found && U(t, "methodTable") == value, $"{line} (dump: {(found ? $"0x{U(t, "methodTable"):X}" : "no type")})");
        continue;
    }

    if (FieldOf(name) is not { } f)
    {
        Check(false, $"{line} (no such field in the dump)");
        continue;
    }

    switch (kind)
    {
        case "field":
            Check(U(f, "offset") == value, $"{line} (dump: 0x{U(f, "offset"):X})");
            break;

        case "static":
            Check(U(f, "staticBase") == value, $"{line} (dump: 0x{U(f, "staticBase"):X})");
            break;

        case "gcstatic":
            bool known = cellValues.TryGetValue(U(f, "staticBase"), out long statics);
            Check(known && statics + U(f, "offset") == value, $"{line} (dump: cell 0x{U(f, "staticBase"):X} + 0x{U(f, "offset"):X})");
            break;

        case "threadstatic":
            threadStatics.Add((name, value - U(f, "offset")));
            break;
    }
}

// Thread statics live in a per-thread block: fields of one type must sit at the same block start.
foreach (var block in threadStatics.GroupBy(t => t.Name[..t.Name.LastIndexOf('.')]))
    Check(block.Select(b => b.BlockStart).Distinct().Count() == 1, $"thread statics of {block.Key} disagree on their block start");

// Interface calls in the sample that need real dispatch; .NET 11 lists their cells.
if (int.Parse(json.RootElement.GetProperty("format").GetString()!.Split('.')[0]) >= 26)
{
    var cellNames = json.RootElement.GetProperty("dispatchCells").EnumerateArray()
        .Select(c => $"{c.GetProperty("interface").GetString()}::{(c.TryGetProperty("method", out var m) ? m.GetString() : "?")}")
        .ToHashSet();

    foreach (var expected in new[] { "Sample.IDamageable::TakeDamage", "Sample.IDamageable::get_IsAlive", "Sample.IDescribable::Describe" })
        Check(cellNames.Contains(expected), $"no dispatch cell for {expected}");
}

Console.WriteLine($"runtime: {checks - failures}/{checks} facts match the dump");
return failures == 0 && checks > 0 ? 0 : 1;

void Check(bool ok, string what)
{
    checks++;
    if (ok)
        return;

    failures++;
    Console.WriteLine("  mismatch: " + what);
}

JsonElement? FieldOf(string qualified)
{
    int dot = qualified.LastIndexOf('.');
    if (!types.TryGetValue(qualified[..dot], out var type))
        return null;

    foreach (var f in type.GetProperty("fields").EnumerateArray())
    {
        if (f.GetProperty("name").GetString() == qualified[(dot + 1)..])
            return f;
    }

    return null;
}

static uint U(JsonElement e, string property) => e.GetProperty(property).GetUInt32();

static long Hex(string s) => long.Parse(s.AsSpan(2), NumberStyles.HexNumber);
