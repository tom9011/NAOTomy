using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sample;

[Flags]
public enum Faction : byte
{
    None = 0,
    Survivors = 1,
    Bandits = 2,
    Scientists = 4,
}

[AttributeUsage(AttributeTargets.Field | AttributeTargets.Method)]
public sealed class ConsoleVarAttribute(string name, int level = 0) : Attribute
{
    public string Name { get; } = name;
    public int Level { get; } = level;
    public Faction Visibility { get; set; }
    public string Help;
    public Type Owner;
    public string[] Tags;
}

public delegate void TickHandler(float dt);

public struct Vec3(float x, float y, float z) : IDescribable
{
    public float X = x, Y = y, Z = z;

    public override readonly string ToString() => $"({X:0.0}, {Y:0.0}, {Z:0.0})";

    public readonly string Describe() => "position " + ToString();
}

public interface IDamageable
{
    void TakeDamage(int amount, Entity source);

    bool IsAlive { get; }
}

public interface IInteractable
{
    void Interact(Player player);
}

public interface IDescribable
{
    // default implementation: types that don't override it share this body
    string Describe() => "something";
}

public abstract class Entity : IDamageable, IDescribable
{
    public int Id;
    public string Name;
    public Vec3 Position;
    public int Health = 100;

    public event Action<Entity, int> Damaged;

    public bool IsAlive => Health > 0;

    public virtual void TakeDamage(int amount, Entity source)
    {
        Health -= amount;
        Damaged?.Invoke(this, amount);
    }

    // generic virtual method: dispatched through the GVM tables, not a vtable slot
    public virtual T Loot<T>() where T : new() => new T();

    public abstract void Tick(float dt);
}

public sealed class Player : Entity
{
    public int Score;
    public List<string> Inventory = new();

    public string this[int slot] => Inventory[slot];

    public override void TakeDamage(int amount, Entity source)
    {
        base.TakeDamage(amount, source);
        if (!IsAlive)
            Console.WriteLine($"  {Name} was killed by {source.Name}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Heal(int amount) => Health = Math.Min(100, Health + amount);

    public override void Tick(float dt)
    {
        Position.X += dt;
        if (World.Frame % 50 == 0)
            Heal(5);
    }
}

public sealed class Zombie : Entity
{
    public IDamageable Target;
    public int Damage = 7;

    public override void Tick(float dt)
    {
        Position.X += dt * 0.5f;
        if (Target != null && Target.IsAlive && World.Frame % 10 == 0)
            Target.TakeDamage(Damage, this);
    }
}

public sealed class Crate : Entity, IInteractable
{
    public Faction Owner = Faction.Bandits;

    void IInteractable.Interact(Player player) => player.Inventory.Add("scrap");

    public override T Loot<T>() => default;

    public override void Tick(float dt)
    {
    }
}

// Implements IDamageable outside the Entity hierarchy, so calls through IDamageable need real interface dispatch.
public sealed class Barricade : IDamageable
{
    public int Durability = 50;

    public bool IsAlive => Durability > 0;

    public void TakeDamage(int amount, Entity source) => Durability -= amount;
}

public sealed class Pool<T> where T : class
{
    public sealed class Slot
    {
        public T Value;
        public int Generation;
    }

    public readonly List<Slot> Slots = new();

    public Slot Add(T value)
    {
        var slot = new Slot { Value = value, Generation = Slots.Count };
        Slots.Add(slot);
        return slot;
    }
}

public static class World
{
    public static int Frame;
    public static int Seed = 1337;
    public static Player LocalPlayer;
    public static readonly List<Entity> Entities = new();
    public static readonly Pool<Zombie> Zombies = new();
    public static TickHandler OnTick;

    [ThreadStatic] public static int TickThread;
    [ThreadStatic] public static Entity TickTarget;

    [ConsoleVar("god", 2, Help = "No damage", Visibility = Faction.Survivors, Owner = typeof(Player), Tags = ["cheat", "admin"])]
    public static bool GodMode;

    public static T Spawn<T>(T e) where T : Entity
    {
        e.Id = Entities.Count + 1;
        Entities.Add(e);
        return e;
    }
}

public static class Program
{
    public static int Main(string[] args)
    {
        if (args is ["--report", .. var cells])
            return Report.Run(cells);

        int frames = args.Length > 0 ? int.Parse(args[0]) : int.MaxValue;
        var player = World.LocalPlayer = World.Spawn(new Player { Name = "Hero" });
        player.Inventory.Add("rock");
        player.Inventory.Add("torch");
        player.Damaged += (_, amount) => player.Score -= amount;

        var barricade = new Barricade();
        for (int i = 0; i < 3; i++)
            World.Zombies.Add(World.Spawn(new Zombie { Name = $"zombie{i}", Target = i == 0 ? barricade : player, Position = new Vec3(10 + i, 0, 0) }));

        // A console that finds its variables by reflection, as games do: this keeps field attributes in the binary.
        foreach (var field in typeof(World).GetFields())
            if (field.GetCustomAttribute<ConsoleVarAttribute>() is { } cvar)
                Console.WriteLine($"convar {cvar.Name} ({cvar.Help})");

        Entity crate = World.Spawn(new Crate { Name = "crate" });
        ((IInteractable)crate).Interact(player);
        World.OnTick = dt => World.TickThread++;

        foreach (IDescribable d in new IDescribable[] { crate, player.Position })
            Console.WriteLine(d.Describe());

        Console.WriteLine($"Sample pid={Environment.ProcessId} {crate.Loot<Vec3>()} {player.Loot<Vec3>()}");

        for (World.Frame = 1; World.Frame <= frames && player.IsAlive; World.Frame++)
        {
            foreach (var e in World.Entities)
            {
                World.TickTarget = e;
                e.Tick(0.1f);
            }

            World.OnTick(0.1f);
            if (World.Frame % 20 == 0)
                Console.WriteLine($"frame {World.Frame}: {player.Name} hp={player.Health} pos={player.Position} items={string.Join(",", player.Inventory)} first={player[0]}");
            if (World.Frame % 100 == 0)
                GC.Collect();

            Thread.Sleep(50);
        }

        Console.WriteLine(player.IsAlive ? "survived" : "game over");
        return player.IsAlive ? 0 : 1;
    }
}
