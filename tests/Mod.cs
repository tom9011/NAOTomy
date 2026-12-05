// Compiled in CI against the dummy Sample.dll and the real System.Private.CoreLib: the dummies must work as references.

using Sample;

public static class Mod
{
    public static int Run(Player player)
    {
        player.Heal(5);
        player.TakeDamage(1, player);
        player.Damaged += (entity, amount) => { };
        string first = player[0];

        World.LocalPlayer = player;
        var slot = World.Zombies.Add(new Zombie());

        return player.Score + World.Frame + (int)Faction.Bandits + slot.Generation + first.Length;
    }
}
