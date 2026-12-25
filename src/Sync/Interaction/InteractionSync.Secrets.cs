using System.Runtime.CompilerServices;
using dc.en.inter;
using dc.level;
using dc.libs;
using SeamlessCoop.Ghost;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    // Each peer reports its own cumulative hits. Two simultaneous first
    // strikes count twice, while a retry of the same strike counts once.
    private sealed class WallDamage
    {
        internal readonly int[] Hits = new int[CoopParty.Capacity + 1];
    }

    private readonly ConditionalWeakTable<HiddenBlock, WallDamage> _wallDamage = new();

    private void ReceiveWallHits(InterBreakableGroundEvent ev)
    {
        if (ev.UserId == LobbySession.NetRef?.id || WorldSync.me?._level is not { } here ||
            FindFixtureLayer(here, ev.LevelId) is not { } layer || !ValidCell(layer, ev.X, ev.Y) ||
            FixtureAt<HiddenBlock>(layer, (int)ev.X, (int)ev.Y) is not { life: > 0, item: not null } wall ||
            ev.WallHits >= wall.maxLife) return;

        var hits = _wallDamage.GetOrCreateValue(wall).Hits;
        var delta = ev.WallHits - hits[ev.UserId];
        if (delta <= 0) return;
        hits[ev.UserId] = ev.WallHits;
        if (delta < wall.life)
            wall.life -= delta;
        else
            // If concurrent hits finish the wall, use the normal deferred
            // break path so a suspended room never spawns loot in this room.
            ReceiveFixture(FixtureKind.SecretWall, ev.LevelId, ev.X, ev.Y);
    }

    private void InstallSecretHooks()
    {
        // LootGen uses its personal loot RNG both to build the set of hiding
        // places and to remove a random spot from it for each reward. A single
        // extra roll before either operation can turn a wall into a floor
        // elsewhere. Keep only these two operations on a shared placement seed.
        var placement = new ConditionalWeakTable<LootGen, Rand>();
        Hook_LootGen.initHiddenBlocks += (orig, generator) =>
        {
            if (LobbySession.NetRef is not { IsAlive: true, HasRemote: true })
            {
                orig(generator);
                return;
            }

            var personal = generator.rseed;
            var positions = new Rand(generator.baseSeed);
            placement.AddOrUpdate(generator, positions);
            generator.rseed = positions;
            try { orig(generator); }
            finally { generator.rseed = personal; }
        };
        Hook_LootGen.addItemInHiddenBlock += (orig, generator, item, spots) =>
        {
            if (!placement.TryGetValue(generator, out var positions))
                return orig(generator, item, spots);
            var personal = generator.rseed;
            generator.rseed = positions;
            try { return orig(generator, item, spots); }
            finally { generator.rseed = personal; }
        };

        Hook_HiddenBlock.onDamage += (orig, wall, attack) =>
        {
            orig(wall, attack);
            var net = LobbySession.NetRef;
            // Native walls lose one point per successful attack regardless
            // of weapon damage. The finishing blow is sent by onDie instead.
            if (net is not { IsAlive: true, HasRemote: true } || !CoopParty.IsPlayer(net.id) ||
                wall.life <= 0 || wall.life >= wall.maxLife || wall.item == null ||
                KingWeaponHooks.IsKingWeaponAttack(attack) ||
                wall._level is not { } level || FixtureRoom(level) is not { Length: > 0 } room) return;
            var hits = _wallDamage.GetOrCreateValue(wall).Hits;
            net.SendInterBreakableGround(wall.cx, wall.cy, room, BreakableKind.SecretWall, ++hits[net.id]);
        };
        Hook_HiddenBlock.onDie += (orig, wall) =>
        {
            orig(wall);
            PublishFixture(wall, FixtureKind.SecretWall);
        };
        Hook_HiddenGroundBlock.onDie += (orig, floor) =>
        {
            orig(floor);
            PublishFixture(floor, FixtureKind.SecretFloor);
        };
    }
}
