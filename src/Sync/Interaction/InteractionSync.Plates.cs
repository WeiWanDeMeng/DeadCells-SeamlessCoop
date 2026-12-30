using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.button;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using SeamlessCoop.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace SeamlessCoop.Interaction;

public partial class InteractionSync
{
    private void Hook_PressurePlate_trigger(Hook_PressurePlate.orig_trigger orig, PressurePlate self, Entity by)
    {
        if (self is PulleyAttachPoint && (_applyingRemotePressurePlateEvents || by is Ghost.GhostBase.GhostKing)) return;
        if (self is TriggerTrapPressurePlate && by is Ghost.GhostBase.GhostKing) return;
        // An invisible spectator can briefly spawn on a plate when switching
        // layers. Still replay the living teammate's actual press.
        if (!_applyingRemotePressurePlateEvents && WorldSync.IsLocalPlayerDowned() &&
            WorldSync.SameRuntimeObject(by, WorldSync.me)) return;
        // The native callback toggles the door, even for a spent one-shot.
        if (!self.multiUse && !self.active && LobbySession.NetRef is { IsAlive: true }) return;
        orig(self, by);
        if (self is not PulleyAttachPoint) TrySendPressurePlateEvent(self);
    }

    /// <summary>
    /// Detects Button/ATSwitch activation without relying on generated Hook_Button or Hook_ATSwitch
    /// classes, which are absent from some GameProxy versions. Only rising activation edges are
    /// transmitted, so initial already-open fixtures and steady one-shot buttons do not spam events.
    /// </summary>
    private void PollLocalButtonActivations(Level? level)
    {
        if (level == null || _applyingRemotePressurePlateEvents)
            return;

        var cache = GetInteractionCache(level);
        PollLocalButtonCandidates(cache.Buttons);
        PollLocalButtonCandidates(cache.TriggerButtons);
    }

    private void PollLocalButtonCandidates(IReadOnlyList<Button> buttons)
    {
        for (var i = 0; i < buttons.Count; i++)
        {
            var button = buttons[i];
            if (button == null)
                continue;

            // Inline try/catch instead of SafeRead(lambda): the lambda captured `button`, so every
            // poll of every button allocated a closure + delegate per frame.
            bool isActivated;
            try
            {
                isActivated = button.isActivated();
            }
            catch
            {
                isActivated = false;
            }

            if (!_buttonActivationState.TryGetValue(button, out var wasActivated))
            {
                // Establish a baseline. A button that was already active when the level became ready
                // must not be replayed as a fresh local press.
                _buttonActivationState[button] = isActivated;
                continue;
            }

            _buttonActivationState[button] = isActivated;
            if (!wasActivated && isActivated)
                TrySendActivatorEvent(button);
        }
    }

    private void RememberOtherRoom(Level here, InterPressurePlateEvent ev)
    {
        if (string.IsNullOrEmpty(ev.LevelId) ||
            (!ev.LevelId.EndsWith("@plate", StringComparison.Ordinal) &&
             !ev.LevelId.EndsWith("@button", StringComparison.Ordinal))) return;
        var other = FindFixtureLayer(here, ev.LevelId[..ev.LevelId.LastIndexOf('@')]);
        if (other == null || !ValidCell(other, ev.X, ev.Y)) return;
        if (ev.LevelId.EndsWith("@plate", StringComparison.Ordinal) &&
            FixtureAt<PressurePlate>(other, (int)ev.X, (int)ev.Y) is TriggerTrapPressurePlate swing)
        {
            SettleSwing(swing);
            return;
        }

        // The temple switch attaches its instant statues in updateState.
        // Bind them before HP and death records are consumed, even when the
        // local player is inside a side room with its own lighting manager.
        if (other is { isSubLevel: false, atManager: not null, lDisp: dc.level.disp.AncientTemple } &&
            ev.LevelId.EndsWith("@button", StringComparison.Ordinal) &&
            FixtureAt<ATSwitch>(other, (int)ev.X, (int)ev.Y) is { } button)
        {
            if (!button.isActivated() && WorldSync.me is { } hero)
            {
                button.setActivated();
                button.onActivationSuccess(hero);
                _buttonActivationState[button] = button.isActivated();
            }
            Mobs.MobsSynchronization.MobsSynchronization.InheritTempleSwitch(here);
            return;
        }
        var pending = _waitingFixtures.GetOrCreateValue(other).Plates;
        if (pending.Count < 256) pending[(ev.LevelId, ev.X, ev.Y)] = ev;
    }

    private long _lastPlateBroadcast;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<PressurePlate, object> _pressedHere = new();

    private void BroadcastSpentPlates(NetNode net)
    {
        var now = System.Environment.TickCount64;
        if (now - _lastPlateBroadcast < DoorStateHeartbeatMs || !IsNetReadyForSend(net) ||
            WorldSync.me?._level is not { } level) return;
        _lastPlateBroadcast = now;
        foreach (var plate in GetInteractionCache(level).PressurePlates)
        {
            if (plate is TriggerTrapPressurePlate { destroyed: false, active: false } swing)
            {
                // A late observer inherits the resting beam, never a second strike.
                if (swing.linkedTrap is { destroyed: false, end: true } &&
                    (net.IsHost || LayerDevices(level).Pressed.Contains(swing))) SendDevice(swing, DeviceKind.Spent);
                continue;
            }
            if (plate.destroyed || plate.multiUse || plate.active || plate.lastTriggerer == null) continue;
            // A guest can be in this room before the host.
            if (net.IsHost || _pressedHere.TryGetValue(plate, out _)) TrySendActivatorEvent(plate);
        }
    }

    private void TrySendPressurePlateEvent(PressurePlate plate)
    {
        if (_applyingRemotePressurePlateEvents) return;
        if (plate is TriggerTrapPressurePlate swing) LayerDevices(plate._level).Pressed.Add(swing);
        else if (!plate.multiUse) _pressedHere.GetOrCreateValue(plate);
        TrySendActivatorEvent(plate);
    }

    private void TrySendActivatorEvent(Entity self)
    {
        var net = LobbySession.NetRef;
        if (_applyingRemotePressurePlateEvents || !IsNetReadyForSend(net)) return;
        // Address the exact cell even when its sprite has never been on screen.
        var room = FixtureRoom(self._level);
        if (room.Length == 0) return;
        net!.SendInterPressurePlate(net.id, self.cx, self.cy, ++_nextPressurePlateSequence,
            room + (self switch
            {
                PressurePlate { multiUse: true } => "@pulse",
                PressurePlate => "@plate",
                _ => "@button"
            }));
    }

    private void ApplyRemotePressurePlateEvents(List<InterPressurePlateEvent> events)
    {
        var level = WorldSync.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        var localHeroTyped = WorldSync.me;
        var localHero = localHeroTyped as Entity;
        var localId = LobbySession.NetRef?.id ?? 0;
        if (localHero == null || localHeroTyped == null)
            return;

        var room = FixtureRoom(level);
        if (room.Length == 0) return;
        var cache = GetInteractionCache(level);
        _applyingRemotePressurePlateEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (ev.UserId > 0 && ev.UserId == localId)
                    continue;
                if (ev.LevelId != room + "@plate" && ev.LevelId != room + "@pulse" &&
                    ev.LevelId != room + "@button")
                {
                    RememberOtherRoom(level, ev);
                    continue;
                }
                bool Matches(Entity e) => !e.destroyed && e.cx == ev.X && e.cy == ev.Y;
                var plate = ev.LevelId == room + "@button" ? null : cache.PressurePlates.FirstOrDefault(Matches);
                if (plate != null && plate.multiUse != (ev.LevelId == room + "@pulse")) continue;
                var button = ev.LevelId == room + "@button" ?
                    cache.Buttons.FirstOrDefault(Matches) ?? cache.TriggerButtons.FirstOrDefault(Matches) : null;
                if (plate is { multiUse: false, active: false }) continue;
                Entity? activator = plate ?? (Entity?)button;
                if (activator == null)
                    continue;

                // A button that is already activated here has nothing to do. Buttons are one-shot, so
                // this both keeps the replay idempotent and stops a late/duplicated packet from
                // re-running the activation FX on an already-open door.
                if (button != null && SafeRead(() => button.isActivated(), false))
                    continue;

                if (ev.Sequence > 0 && ev.UserId > 0)
                {
                    var key = (activator, ev.UserId);
                    if (_pressurePlateLastAppliedSequence.TryGetValue(key, out var lastSequence) &&
                        ev.Sequence <= lastSequence)
                    {
                        continue;
                    }
                    _pressurePlateLastAppliedSequence[key] = ev.Sequence;
                }

                try
                {
                    if (plate != null)
                    {
                        // Reject near-simultaneous duplicate pulses. Consumed
                        // one-shot plates were already filtered by active.
                        var nowTicks = System.Environment.TickCount64;
                        if (_lastRemotePlateTriggerTickMs.TryGetValue(plate, out var lastTrigger) &&
                            nowTicks - lastTrigger < RemotePlateRetriggerGuardMs)
                        {
                            continue;
                        }

                        _lastRemotePlateTriggerTickMs[plate] = nowTicks;
                        plate.trigger(localHero);
                    }
                    else
                    {
                        // Vanilla latches the button before invoking the success callback.
                        button!.setActivated();
                        button.onActivationSuccess(localHeroTyped);
                        _buttonActivationState[button] = SafeRead(() => button.isActivated(), true);
                    }
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply activator event failed x={X} y={Y}", ev.X, ev.Y);
                }
            }
        }
        finally
        {
            _applyingRemotePressurePlateEvents = false;
        }
    }

}
