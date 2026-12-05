# NAOTomy

Reads the types, methods, fields, string literals and interface calls out of .NET NativeAOT binaries, without symbols,
and rebuilds the original assemblies as reference DLLs.

NativeAOT compiles .NET to native code, but the binary still carries reflection metadata and the runtime's lookup tables.
NAOTomy decodes them into names and addresses: MethodTables (generic instantiations and arrays included), field offsets
and statics, method bodies, vtable slots, string literals and interface dispatch cells. It also writes C layouts and
prototypes for disassemblers, and dummy assemblies with the original types, members and attributes.

```
$ naotomy Sample.exe
type Sample.Player : Sample.Entity  [Sample]  MT=0x129a80 size=0x40 vslots=5
    +0x2c System.Int32 Score
    +0x30 System.Collections.Generic.List<System.String> Inventory
    0x00002500 System.Void TakeDamage(System.Int32, Sample.Entity)  [vslot 3]
    0x00002560 System.Void Heal(System.Int32)
type Sample.World : System.Object  [Sample]  MT=0x129c48 size=0x18 vslots=3
    static 0x194348 System.Int32 Frame
    static [0x194720]+0x8 Sample.Player LocalPlayer
    threadstatic [0x1222c0]+0x8 System.Int32 TickThread
string 0x00187568 "Hero"
cell 0x001958a0 Sample.IDamageable::TakeDamage
```

Addresses are RVAs: add the image base to get the address a disassembler shows.

## Usage

```
naotomy <image.exe> [options]

  -o <file>          text dump (stdout if no output is given)
  --json <file>      JSON dump, with symbols, C declarations and prototypes for the disassembler scripts
  --header <file>    C++ header with RVAs and offsets
  --types <file>     C declarations of the types' memory layouts
  --dummy <dir>      reference DLLs rebuilt from the metadata, with [Address] attributes
  --filter <prefix>  only types whose name starts with <prefix>
  --verify <map>     check against an MSVC linker map of the same build
```

[Releases](../../releases) have `naotomy.exe` for win-x64, with the disassembler scripts. To build from source, as a
`dotnet tool`:

```
dotnet pack -c Release -o out/pkg
dotnet tool install -g NAOTomy.Tool --add-source out/pkg
```

or as a single native executable (NAOTomy is itself a NativeAOT binary, and can dump itself):

```
dotnet publish src/NAOTomy.Cli -c Release -r win-x64 -p:PublishAot=true -o out/aot
```

The library is the `NAOTomy` package: `AotImage.Load(path)` exposes `Types`, `Methods`, `Strings` and `DispatchCells`,
and `DummyAssemblies.Write(image, directory)` writes the dummy assemblies.

### Dummy assemblies

`--dummy <dir>` writes one DLL per assembly in the binary, like Il2CppDumper's DummyDll: the same types, fields,
methods, properties, events, generic parameters, enum constants, parameter names and custom attributes, with method
bodies that throw. Open them in ILSpy or dnSpy, or compile against them: reference the dummies of the program's own
assemblies together with the real framework of the same .NET version (the dummies of framework assemblies hold only
what the binary kept). Addresses are attached as `[NAOTomy.Address]` attributes, declared in a `NAOTomy.dll` written
next to the dummies:

```csharp
[Address(MethodTable = "0x129A80")]
public sealed class Player : Entity
{
    [Address(Offset = "0x2C")] public int Score;
    [Address(RVA = "0x2500", Slot = "3")] public override void TakeDamage(int amount, Entity source) => throw null;
}
```

- `RVA`: the method body, or a static field. GC and thread statics have `RVA` (a cell pointing to the statics block) and `Offset`.
- `Offset`: an instance field, from the object start (structs: from the value's start).
- `Slot`: the vtable slot, 8-byte pointers after the MethodTable header.
- `SealedSlot`: the index in the sealed vtable, 4-byte relative pointers for final methods (such as interface
  implementations) reached through interface dispatch.
- `Entry`: the stub the runtime calls through: an unboxing stub for struct methods, or a jump that gives a shared body
  its own address.
- `Instantiation`: the generic instantiation a body was compiled for, such as `List<System.Int32>::Add`, or
  `List<System.__Canon>::Add` for the code shared by all reference types.

A virtual method without a slot has none in the binary: NativeAOT drops a slot when no call in the program needs it and
calls the method directly instead. Hook such methods at their `RVA`, not through a vtable. Instantiations whose code
came out identical share one body, so hooking that `RVA` affects all of them. Methods the binary knows only from
stack-trace data appear as public methods without parameter names, since their other modifiers are not recorded.

### Disassemblers

The JSON dump includes a flat `symbols` list (address, kind, name, comment, C type) and the C declarations of the types.
The scripts in [scripts/](scripts) apply them:

| Tool | Script | How | Applies |
|---|---|---|---|
| IDA | `ida_naotomy.py` | File > Script file | names, comments, struct layouts, prototypes |
| Binary Ninja | `binja_naotomy.py` | Scripting console | names, comments, struct layouts, prototypes |
| Ghidra | `ghidra_naotomy.py` | Script Manager (Jython or PyGhidra) | names and comments; import `--types` with File > Parse C Source |

They name methods (`Sample.Player::Heal`), MethodTables, static fields, string literals, interface dispatch cells
(`cell_Sample.IDamageable::TakeDamage`) and vtable slots without metadata. Struct layouts are checked by compiling them
(see below). Prototypes follow the managed x64 convention (`this`, return buffer, generic context, arguments) and are
best effort, since the binary does not record calling details. For a large binary, `--filter` keeps the declarations
to the types you need. The scripts are tested against stubbed APIs only so far; reports from real use are welcome.

## Accuracy

Every CI run compiles [tests/Sample](tests/Sample) with NativeAOT for each supported .NET version and checks NAOTomy's
output against three independent sources of truth:

| Check | Against | .NET 10 | .NET 11 |
|---|---|---|---|
| Method bodies, MethodTables, string literals | linker map of the build | 3753 / 1937 / 800 | 3884 / 1877 / 752 |
| `[Address]` on dummy methods | linker map | 2768 | 2769 |
| Field offsets, static and thread-static addresses, MethodTables, dispatch cells | the running program ([RuntimeCompare](tests/RuntimeCompare.cs)) | 20 facts | 23 facts |
| Dummy types, members, signatures, flags, parameter names, attributes | the original IL assembly ([ShapeCompare](tests/ShapeCompare.cs)) | 132 members, 20 attributes | 132 members, 20 attributes |
| C layouts and prototypes | MSVC with `offsetof` asserts ([LayoutCheck](tests/LayoutCheck.cs)) | compiles | compiles |
| Code compiled against the dummies | the C# compiler ([Mod.cs](tests/Mod.cs)) | compiles | compiles |

All checks match exactly. A .NET 12 preview job runs the same checks as an early warning.

On a 190 MB production .NET 11 binary without symbols, all 380,972 decoded method addresses start a function in the
binary's own unwind table, every MethodTable gets a name, and the rebuilt game assembly holds 99.6% of the members of
the shipped IL version of the same assembly, with its own attributes (console variables, RPC markers) intact.

### What a build keeps

- Reflection cannot be switched off on .NET 10 (`IlcDisableReflection` produces an identical binary). Types and
  reflection-visible members always keep their metadata.
- `StackTraceSupport=false` (about 10% smaller) drops the names of all other methods: the sample keeps its types but
  only 18 named methods. NAOTomy still lists their vtable slots, unnamed.
- Custom attributes are kept only where the program can read them: attributes on fields survive only if the program
  reflects over field attributes somewhere, as a console that discovers its variables does.

## How it works

1. Find the NativeAOT module header (`RTR`) and its section table.
2. Read the embedded metadata with .NET's own NativeFormat reader.
3. Join the metadata with the runtime's lookup tables:
   - TypeMap: type definition → MethodTable
   - InvokeMap: reflection-invokable methods → code
   - stack-trace map: every other compiled method → code
   - FieldAccessMap: fields → offsets and static bases
   - GenericsHashtable and ArrayMap: every generic instantiation and array type
4. Name MethodTables without metadata from their structure (generic definition and arguments, element types), or by
   the name hash they store (`System.__Canon`, trimmed generic definitions such as `Func`1`).
5. Follow unboxing stubs and jump thunks to the real bodies; match vtable and sealed vtable slots (the sealed vtable's
   length comes from the interface dispatch map).
6. Walk the frozen object region for string literals, and the dispatch cell region (.NET 11) for interface call sites.
7. For `--dummy`, write ECMA-335 assemblies with `System.Reflection.Metadata`'s `MetadataBuilder`.

## Limitations and roadmap

- win-x64 binaries only. ARM64 and Linux/macOS (ELF, Mach-O) need other stub patterns, unwind formats and file readers.
- .NET 10 and later. .NET 8/9 differ in the metadata handle layout (8+24 instead of 7+25 bits), keep generic details in
  compressed optional fields of the MethodTable, and lay out InvokeMap and FieldAccessMap entries differently.
- Interface dispatch cells are read for .NET 11; .NET 10 scatters them through the data without a table.

## Building

```
dotnet build -c Release
```

Running the checks locally needs Windows with the Visual Studio C++ build tools, and `vswhere.exe` on `PATH`
(`C:\Program Files (x86)\Microsoft Visual Studio\Installer`). The steps are those of [CI](.github/workflows/ci.yml):

```
dotnet publish tests/Sample -c Release -r win-x64 -o out
dotnet run --project src/NAOTomy.Cli -c Release -- out/Sample.exe --json out/dump.json --dummy out/dummy --verify out/Sample.map
dotnet run tests/RuntimeCompare.cs -- out/Sample.exe out/dump.json
dotnet run tests/ShapeCompare.cs -- tests/Sample/bin/Release/net10.0/win-x64/Sample.dll out/dummy/Sample.dll
dotnet run tests/LayoutCheck.cs -- out/dump.json
```

Pass `-p:SampleTfm=net11.0` to build the sample for another .NET version.

```
src/NAOTomy/          the library: AotImage (the entry point) and the model it returns
  Decoding/           PE image, module header, MethodTables, metadata names
  Dummies/            the dummy assembly writer
  NativeFormat/       .NET's metadata reader, copied unchanged from dotnet/runtime
src/NAOTomy.Cli/      the naotomy tool: text, JSON and C output, and the linker map check
scripts/              disassembler scripts that apply the JSON dump
tests/                the sample program and the checks run against it
```

## Related projects

- [ghidra-nativeaot](https://github.com/Washi1337/ghidra-nativeaot): Ghidra plugin that reconstructs MethodTables, vtables and frozen objects.
- [NativeAot2IL](https://github.com/SamboyCoding/NativeAot2IL), [Naotilus](https://github.com/BadRyuner/Naotilus), [NativeAotDumper](https://github.com/larkliy/NativeAotDumper): earlier metadata dumpers.

## License

MIT. Includes code from dotnet/runtime, see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
NAOTomy is meant for debugging, interoperability and security research; respect the license terms of the software you analyze.
