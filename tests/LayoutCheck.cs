// Compiles NAOTomy's C declarations with MSVC: every prototype must parse, and every Sample field must sit at its
// decoded offset (which tests/RuntimeCompare.cs checks against the running program).
// usage: dotnet run tests/LayoutCheck.cs -- <dump.json>
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using var json = JsonDocument.Parse(File.ReadAllBytes(args[0]));
var root = json.RootElement;

var c = new StringBuilder("#include <stddef.h>\n\n");
c.Append(root.GetProperty("declarations").GetString()).Append('\n');

// Every prototype becomes a declaration of its own.
int prototypes = 0;
foreach (var s in root.GetProperty("symbols").EnumerateArray())
{
    if (s.TryGetProperty("type", out var type))
        c.Append(type.GetString()!.Replace(" f(", $" f{prototypes++}(")).Append(";\n");
}

int asserts = 0;
foreach (var t in root.GetProperty("types").EnumerateArray())
{
    string name = t.GetProperty("name").GetString()!;
    if (!name.StartsWith("Sample.") || t.GetProperty("methodTable").GetUInt32() == 0)
        continue;

    if (t.GetProperty("isValueType").GetBoolean())
    {
        c.Append($"_Static_assert(sizeof({Id(name)}) == {t.GetProperty("size").GetUInt32()}, \"size of {name}\");\n");
        asserts++;
    }

    foreach (var f in t.GetProperty("fields").EnumerateArray().Where(f => f.GetProperty("storage").GetInt32() == 0))
    {
        c.Append($"_Static_assert(offsetof({Id(name)}, {Id(f.GetProperty("name").GetString()!)}) == {f.GetProperty("offset").GetUInt32()}, \"{name}.{f.GetProperty("name").GetString()}\");\n");
        asserts++;
    }
}

string dir = Directory.CreateTempSubdirectory("naotomy-layout").FullName;
File.WriteAllText(Path.Combine(dir, "check.c"), c.ToString());

string vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
string vs = Run(vswhere, "-latest -property installationPath").Output.Trim();
var cl = Run("cmd", $"/c \"\"{vs}\\VC\\Auxiliary\\Build\\vcvars64.bat\" >nul && cl /nologo /c /TC /std:c11 check.c\"", dir);

Console.WriteLine(cl.ExitCode == 0
    ? $"layout: header compiles with {prototypes} prototypes and {asserts} layout assertions"
    : "layout: MSVC rejected the generated header\n" + string.Join("\n", cl.Output.Split('\n').Where(l => l.Contains("error")).Take(20)));
return cl.ExitCode;

static string Id(string name) => Regex.Replace(name, "[^A-Za-z0-9_]", "_");

(int ExitCode, string Output) Run(string file, string arguments, string? directory = null)
{
    var info = new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, WorkingDirectory = directory ?? "" };
    info.Environment["PATH"] += ";" + Path.GetDirectoryName(vswhere);   // vcvars64.bat looks for vswhere on PATH

    var p = Process.Start(info)!;
    string output = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return (p.ExitCode, output);
}
