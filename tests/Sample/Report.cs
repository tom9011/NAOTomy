using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sample;

/// <summary>
/// Ground truth for tests/RuntimeCompare.cs: MethodTables, field offsets and static addresses as the running program
/// sees them. The arguments are GC static cells (RVAs) whose current values to print.
/// </summary>
static unsafe class Report
{
    // Lets code read the first field of any object: it sits right after the MethodTable pointer.
    sealed class RawObject
    {
        public byte Data = 0;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    static extern nint GetModuleHandleW(string name);

    static nint _module;

    public static int Run(string[] cells)
    {
        _module = GetModuleHandleW(null);

        var player = new Player();
        var crate = new Crate();
        var vec = new Vec3(1, 2, 3);
        var slot = new Pool<Zombie>.Slot();

        World.TickThread = 1;
        World.TickTarget = player;

        MethodTable("Sample.Player", typeof(Player));
        MethodTable("Sample.Vec3", typeof(Vec3));
        MethodTable("System.Collections.Generic.List<Sample.Entity>", typeof(List<Entity>));
        MethodTable("Sample.Pool<Sample.Zombie>+Slot", typeof(Pool<Zombie>.Slot));

        Field("Sample.Entity.Name", Offset(player, ref player.Name));
        Field("Sample.Entity.Id", Offset(player, ref player.Id));
        Field("Sample.Entity.Health", Offset(player, ref player.Health));
        Field("Sample.Entity.Position", Offset(player, ref player.Position));
        Field("Sample.Player.Score", Offset(player, ref player.Score));
        Field("Sample.Player.Inventory", Offset(player, ref player.Inventory));
        Field("Sample.Crate.Owner", Offset(crate, ref crate.Owner));
        Field("Sample.Vec3.Y", Unsafe.ByteOffset(ref Unsafe.As<Vec3, byte>(ref vec), ref Unsafe.As<float, byte>(ref vec.Y)));

        // Instantiations over reference types share one layout, listed under the canonical form.
        Field("Sample.Pool<System.__Canon>+Slot.Generation", Offset(slot, ref slot.Generation));

        Address("static", "Sample.World.Frame", (nint)Unsafe.AsPointer(ref World.Frame) - _module);
        Address("static", "Sample.World.Seed", (nint)Unsafe.AsPointer(ref World.Seed) - _module);
        Address("static", "Sample.World.GodMode", (nint)Unsafe.AsPointer(ref World.GodMode) - _module);
        Address("gcstatic", "Sample.World.LocalPlayer", (nint)Unsafe.AsPointer(ref World.LocalPlayer));
        Address("gcstatic", "Sample.World.Entities", (nint)Unsafe.AsPointer(ref Unsafe.AsRef(in World.Entities)));
        Address("gcstatic", "Sample.World.OnTick", (nint)Unsafe.AsPointer(ref World.OnTick));
        Address("threadstatic", "Sample.World.TickThread", (nint)Unsafe.AsPointer(ref World.TickThread));
        Address("threadstatic", "Sample.World.TickTarget", (nint)Unsafe.AsPointer(ref World.TickTarget));

        foreach (var cell in cells)
            Console.WriteLine($"cell {cell} 0x{*(nint*)(_module + nint.Parse(cell.AsSpan(2), NumberStyles.HexNumber)):X}");

        return 0;
    }

    static void MethodTable(string type, Type t) => Console.WriteLine($"mt {type} 0x{t.TypeHandle.Value - _module:X}");

    static void Field(string field, nint offset) => Console.WriteLine($"field {field} 0x{offset:X}");

    static void Address(string kind, string field, nint value) => Console.WriteLine($"{kind} {field} 0x{value:X}");

    static nint Offset<T>(object o, ref T field) =>
        Unsafe.ByteOffset(ref Unsafe.As<RawObject>(o).Data, ref Unsafe.As<T, byte>(ref field)) + IntPtr.Size;
}
