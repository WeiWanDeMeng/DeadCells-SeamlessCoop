using System.Runtime.CompilerServices;
using dc.en.inter.zdoor;
using dc.pr;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    // These entrances are ZDoors, not ordinary doors. An AxeStatue decrements
    // the counter on its own antichamber. Only the exact transition to zero
    // unlocks it, and one room may have more than one guardian.
    private const string TumulusOpen = "state_tumulus_open";
    private readonly ConditionalWeakTable<Level, HashSet<(int X, int Y)>> _openedTumulusDoors = new();

    private void InstallTumulusHooks()
    {
        Hook_TumulusAntichamberZDoor.decrementNbOfDefenders += (orig, door) =>
        {
            var net = LobbySession.NetRef;
            if (net is not { IsAlive: true } || door._level is not { } level ||
                level.map?.id?.ToString() != "Tumulus")
            {
                orig(door);
                return;
            }

            // A client can miss a culled guardian's onDie, or finish it after
            // the unlock arrived. Replaying that decrement would close the door
            // again at -1. Only the host counts, and peers receive the result.
            if (!net.IsHost || door.currentNumberOfDefenders <= 0) return;
            orig(door);
            if (door.currentNumberOfDefenders != 0) return;
            _openedTumulusDoors.GetOrCreateValue(level).Add((door.cx, door.cy));
            if (net.HasRemote && IsNetReadyForSend(net) && FixtureRoom(level) is { Length: > 0 } room)
                net.SendInterDoor(net.id, door.cx, door.cy, TumulusOpen, false, room);
        };
    }

    private void BroadcastTumulusDoors(NetNode net, Level here)
    {
        // The host may already be inside the loot room when a peer finishes loading.
        void Resend(Level layer)
        {
            if (!_openedTumulusDoors.TryGetValue(layer, out var doors) ||
                FixtureRoom(layer) is not { Length: > 0 } room) return;
            foreach (var cell in doors)
                net.SendInterDoor(net.id, cell.X, cell.Y, TumulusOpen, false, room);
        }

        Resend(here);
        if (here.game?.subLevels is not { } layers) return;
        for (int i = 0; i < layers.length; i++)
            if (layers.getDyn(i) is Level other && !WorldSync.SameRuntimeObject(other, here))
                Resend(other);
    }

    private static void ApplyTumulusDoor(Level level, InterDoorEvent ev)
    {
        if (ev.UserId != WorldSync.MultiplayerHostAssignedId || ev.Broken ||
            level.map?.id?.ToString() != "Tumulus" || !ValidCell(level, ev.X, ev.Y) ||
            level.entities is not { } entities) return;
        for (int i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not TumulusAntichamberZDoor { destroyed: false } door ||
                door.cx != ev.X || door.cy != ev.Y) continue;
            if (door.currentNumberOfDefenders == 0) return;
            door.currentNumberOfDefenders = 0;
            // Use the native animation and its completion callback, which
            // enables the Enter prompt. Do not enter or claim items remotely.
            door.checkChallengeCondition();
            return;
        }
    }
}
