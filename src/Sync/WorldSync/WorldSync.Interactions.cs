using System.Diagnostics;
using dc.cine;
using SeamlessCoop.Ghost.GhostBase;
using SeamlessCoop.MultiplayerModUI.lifeUI;

namespace SeamlessCoop;

public partial class WorldSync
{
    private bool _sampleCarry;

    // A door's approach and walk-out run on the old layer. The arrival runs
    // on the new one. Never tick a ghost during the native layer swap itself.
    private static bool IsDoorInteraction(dc.GameCinematic? cine) =>
        cine is UseZDoor or UseChallengeZDoor or UseRunicZDoor or AfterZDoor;

    private static bool IsPersonalInteraction(dc.GameCinematic cine) =>
        !cine.destroyed && (IsDoorInteraction(cine) || cine is HealFountain or TierItemFound or TierItemFoundScoring or
            TwitchUpItemFound or MajorItemFound or BossCellFound or Teleportation or TeleportationRoR or
            RedTeleportation or SubTeleportation or TreasureOpening or CursedTreasureOpening or
            BRChestOpening or BankAtm or MeetBlacksmith or MeetSmallBS or MeetScribe or
            MeetCollector or MeetCollectorIntern or LeaveCollector);

    private void UpdateInteractionVisuals()
    {
        if (_ghost == null || _net is not { IsAlive: true, HasRemote: true } net ||
            IsRemoteKingTransitionActive ||
            game is not { destroyed: false, hero: { } hero } active) return;

        // A map or a choice panel alone still gets normal hero updates.
        var cine = active.curCine;
        if (cine == null && !_sampleCarry && _lastAnimSent != InteractionReplay.InTransit) return;
        if (cine is { destroyed: true } or LevelTransition or ExitLevelStairs || EndingSync.HideTeammates) return;
        if (!SameRuntimeObject(hero, me) || !SameRuntimeObject(hero, _ghostOwnerHero) ||
            !IsHeroRuntimeReadyForCoop(active, hero, allowCinematic: true)) return;

        if (cine != null) MultiplayerUI.RefreshDuringScene(hero);
        if (_localFakeDead) return;
        if (cine != null && !IsPersonalInteraction(cine))
        {
            if (!IsRemoteKingCreationBlocked && !IsRemoteKingTransitionGuardArmed &&
                !IsModFakeDeathCine(cine) && !EndingSync.Started)
                UpdateScenePresentation(net, hero);
            return;
        }

        if (IsDoorInteraction(cine))
        {
            RefreshRoomContext(force: false);
            if (InteractionReplay.Current(hero.spr?._animManager) is { } action &&
                action.group?.ToString() == "walkOut")
                SendHeroAnim(InteractionReplay.Door, (int)Math.Round(action.speed * 100), action.reverse);
        }
        else if (IsRemoteKingCreationBlocked) return;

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
        if (IsRemoteKingCreationBlocked) return;
        ReceiveGhostCoords();
        ReceiveGhostWeapons();
        ReceiveGhostAttacks();
        UpdateGhostWeapons();
        UpdateGhostHeads();
    }

    // Story and boss scripts can suspend Hero.update for several seconds.
    // Read the retained poses only. Never drain combat queues, create actors,
    // move their collision boxes or release the script's control locks here.
    private void UpdateScenePresentation(NetNode net, dc.en.Hero hero)
    {
        var level = GetPositionLevelIdCached();
        if (_localLastDoorMarkerToken < 0 || level.Length == 0 || _localLastDoorMarkerLevelId != level) return;
        if (hero is { visible: true, cx: >= 0, cy: >= 0, spr: { visible: true } sprite } &&
            PlayableHead(hero._level) == null)
            net.TickSend(sprite.x, sprite.y, hero.dir, level, _localLastDoorMarkerToken, 0);

        if (!net.TryConsumeRemoteSnapshot(out var poses)) return;
        try
        {
            var now = Stopwatch.GetTimestamp();
            foreach (var pose in poses)
            {
                if (!TryGetClientIndex(net.id, pose.Id, out int slot) || clientIds[slot] != pose.Id ||
                    _remoteDowned.ContainsKey(pose.Id) || _pendingClientDisposeTicks.ContainsKey(slot) ||
                    clients[slot] is not { destroyed: false, Homunculus: null, spr: { _animManager.destroyed: false } } client ||
                    !SameRuntimeObject(client._level, hero._level)) continue;
                try
                {
                    // The normal rescue/door handlers run when control returns.
                    // Do not leave a running body here in the meantime.
                    if (pose.Downed || pose.Homunculus is { Attached: false } || pose.LevelId != level ||
                        !PortableCore.RoomVisibility.Matches(level, _localLastDoorMarkerToken, pose.RoomLevelId, pose.RoomId))
                    {
                        client.PresentScenePose(client.spr.x, client.spr.y, client.dir, true);
                        continue;
                    }
                    var (x, y) = _remoteMotion[slot].Sample(pose.X, pose.Y, pose.PositionSequence,
                        level, pose.RoomId, pose.RidingShaft > 0, now);
                    client.PresentScenePose(x, y, pose.Dir, pose.Anim == InteractionReplay.InTransit);
                    if (pose.HasAnim && !string.IsNullOrWhiteSpace(pose.Anim) && client.BodyPlayback.TryBegin(pose, now))
                        PlayGhostAnim(client, pose.Anim, pose.AnimQueue, pose.AnimG, visualOnly: true);
                    if (pose.HasHeadAnim && !string.IsNullOrWhiteSpace(pose.HeadAnim) && clientLastHeadAnims[slot] != pose.HeadAnim)
                    {
                        PlayGhostHeadAnim(client, pose.HeadAnim);
                        clientLastHeadAnims[slot] = pose.HeadAnim;
                    }
                    if (clientHeads[slot] is { } head)
                    {
                        // The actor's physics cell can still be a room away. Only
                        // the sprite has followed the teammate into the shot.
                        var window = dc.hxd.Window.Class.getInstance();
                        var margin = 48 * hero._level.scroller.scaleY;
                        var sx = client.get_globalSprX();
                        var sy = client.get_globalSprY();
                        var inShot = client.spr.visible && sx >= -margin && sy >= -margin &&
                            sx < window.get_width() + margin && sy < window.get_height() + margin;
                        if (!inShot && !clientHeadDirty[slot] && now < clientNextHeadFxTick[slot]) continue;
                        head.updateHeadFx(hero._level.game.ftime);
                        clientHeadDirty[slot] = false;
                        clientNextHeadFxTick[slot] = inShot ? 0 :
                            now + (long)(Stopwatch.Frequency * GhostHeadDormantUpdateSeconds);
                    }
                }
                catch (Exception ex) { LogVisualSyncFailureOnce("cinematic pose", ex); }
            }
        }
        finally { NetNode.ReleaseConsumedList(poses); }
    }
}
