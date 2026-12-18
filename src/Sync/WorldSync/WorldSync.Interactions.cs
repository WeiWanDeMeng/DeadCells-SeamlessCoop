using dc.cine;
using SeamlessCoop.Ghost.GhostBase;

namespace SeamlessCoop;

public partial class WorldSync
{
    private bool _sampleCarry;

    // These lock one player's controls on the current map. Room transitions,
    // scripted fights, death and endings keep their normal snapshot barriers.
    private static bool IsPersonalInteraction(dc.GameCinematic cine) =>
        !cine.destroyed && cine is HealFountain or TierItemFound or TierItemFoundScoring or
            TwitchUpItemFound or MajorItemFound or BossCellFound or Teleportation or TeleportationRoR or
            RedTeleportation or SubTeleportation or TreasureOpening or CursedTreasureOpening or
            BRChestOpening or BankAtm or MeetBlacksmith or MeetSmallBS or MeetScribe or
            MeetCollector or MeetCollectorIntern or LeaveCollector;

    private void UpdateInteractionVisuals()
    {
        if (_localFakeDead || _ghost == null || _net is not { IsAlive: true, HasRemote: true } ||
            IsRemoteKingTransitionActive || IsRemoteKingCreationBlocked ||
            game is not { destroyed: false, hero: { } hero } active) return;

        // A map or a choice panel alone still gets normal hero updates. Only
        // fill in the missing updates while a personal cinematic is running.
        var cine = active.curCine;
        if (cine == null && !_sampleCarry && _lastAnimSent != InteractionReplay.InTransit) return;
        if (!SameRuntimeObject(hero, me) || !SameRuntimeObject(hero, _ghostOwnerHero) ||
            !IsHeroRuntimeReadyForCoop(active, hero, allowInteraction: true)) return;

        if (_sampleCarry)
        {
            _sampleCarry = false;
            if (InteractionReplay.Current(hero.spr?._animManager) is { } item &&
                item.group?.ToString() == "carryItem")
                SendHeroAnim(InteractionReplay.Carry, item.speed >= 2 ? 2 : 1, item.reverse);
        }

        if (cine is Teleportation or TeleportationRoR && !hero.visible)
            SendHeroAnim(InteractionReplay.InTransit, null, null);
        else if (_lastAnimSent == InteractionReplay.InTransit && hero.visible)
        {
            var current = InteractionReplay.Current(hero.spr?._animManager);
            if (current?.group?.ToString() == "teleport")
                SendHeroAnim(InteractionReplay.Arrival, current.animCursor, null);
            else
                SendHeroAnim("idle", null, null);
        }

        if (cine == null) return;
        SendHeroCoords();
        ReceiveGhostCoords();
        ReceiveGhostWeapons();
        ReceiveGhostAttacks();
        UpdateGhostWeapons();
        UpdateGhostHeads();
    }
}
