using dc.en;
using dc.tool;
using dc.tool.hero;
using dc.tool.weap;
using SeamlessCoop.Ghost.GhostBase;
using SeamlessCoop.Tools;
using ModCore.Utilities;
using System.Collections.Generic;

namespace SeamlessCoop.Ghost
{
    public class KingWeaponsManager : HeroWeaponsManager
    {
        private readonly GhostKing king;
        private Inventory inventory = null!;
        private Weapon weapon = null!;
        private InventItem weaponItem = null!;
        private int pendingAttacks;
        private int pendingInterrupts;
        private NetNode.RemoteAttack? _strike;
        private string _activeKindId = string.Empty;
        private bool _meleeSwingActive;
        private bool _lowerBowOnRelease;
        private readonly HashSet<string> _quarantinedKinds = new(StringComparer.OrdinalIgnoreCase);

        // Per-frame verdict memoization. GetWeaponKindId allocates (Param0.ToString()) and
        // RequiresVisualOnlyRemoteReplay runs five chained Replace allocations through
        // CompactWeaponId — for every remote player, every frame, to re-decide something that can
        // only change when the equipped InventItem instance changes.
        private InventItem? _verdictItemRef;
        private string _verdictKindId = string.Empty;
        private bool _verdictVisualOnly;

        private bool TryGetCachedWeaponVerdict(InventItem item, out string kindId, out bool visualOnly)
        {
            if(ReferenceEquals(_verdictItemRef, item))
            {
                kindId = _verdictKindId;
                visualOnly = _verdictVisualOnly;
                return true;
            }

            kindId = GetWeaponKindId(item) ?? string.Empty;
            visualOnly = KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId);
            _verdictItemRef = item;
            _verdictKindId = kindId;
            _verdictVisualOnly = visualOnly;
            return false;
        }
        private readonly HashSet<string> _visualOnlyNoticeKinds = new(StringComparer.OrdinalIgnoreCase);

        public KingWeaponsManager(Hero hero, GhostKing king) : base(hero)
        {
            this.king = king;
        }

        public override void init()
        {
            var inv = king.inventory;
            if(inv != null)
                inventory = inv;
        }

        /// <summary>
        /// Runs remote weapon visuals defensively. A remote weapon is never important enough to let a
        /// Hashlink/weapon-specific failure terminate the co-op run: known-dangerous kinds are visual-only,
        /// and any unexpected runtime failure quarantines that kind for this ghost until it is recreated.
        /// Real enemy HP/death remains authoritative through MobSync.
        /// </summary>
        public void update()
        {
            try
            {
                UpdateCore();
            }
            catch(Exception ex)
            {
                QuarantineCurrentWeapon("update", ex);
            }
        }

        private void UpdateCore()
        {
            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            if(hero == null || _strike is not { } strike) return;
            var inv = king.inventory;
            if(inventory == null && inv != null)
                inventory = inv;

            var item = inventory?.getEquippedWeaponOn(strike.Slot);
            if(item == null || item.kind?.Index == InventItemKind.Indexes.Meta)
            {
                StopReplayingWeapon();
                return;
            }

            TryGetCachedWeaponVerdict(item, out var kindId, out var visualOnly);
            if(!string.Equals(kindId, strike.Kind, StringComparison.Ordinal) ||
               (strike.PermanentId > 0 && item.permanentId != strike.PermanentId))
            {
                // An equipment update may precede the next ready frame of a combo.
                StopReplayingWeapon();
                return;
            }
            if(visualOnly)
            {
                EnterVisualOnlyMode(item, kindId, "known-unsafe");
                return;
            }

            if(kindId.Length > 0 && _quarantinedKinds.Contains(kindId))
            {
                EnterVisualOnlyMode(item, kindId, "runtime-quarantine");
                return;
            }

            if(pendingAttacks > 0 && !WorldSync.SameRuntimeObject(inventory, hero.inventory))
                ApplyShotVisuals(item, strike.Shot);

            if(NeedsWeaponRebuild(item))
            {
                var rebuildStart = RuntimeHitchWatch.Start();
                DisposeCurrentWeaponSafely();

                weaponItem = item;
                _activeKindId = kindId;
                _meleeSwingActive = false;

                // Do not construct an idle detached weapon merely because the remote player equipped it.
                // A runtime is needed only when an actual remote attack arrives. Flint's sender never
                // requests that duplicated execution, so its powered-feedback runtime is never created.
                if(pendingAttacks <= 0)
                {
                    pendingInterrupts = 0;
                    return;
                }

                // Create only the raw vanilla runtime first. Flint/powered-feedback weapons must be
                // recognized before binding the detached ghost or patching/advancing any skill.
                var candidate = KingWeaponSupport.CreateWeaponCandidate(hero, item, king);
                weapon = candidate;
                if(KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId, candidate, out var unsafeReason))
                {
                    if(kindId.Length > 0)
                        _quarantinedKinds.Add(kindId);

                    // Do not call dispose on this raw unsafe candidate: a Flint dispose/interrupt path
                    // can itself enter stopPoweredFeedback. It was never bound or advanced and is left
                    // for the Hashlink runtime to reclaim.
                    EnterVisualOnlyMode(item, kindId, unsafeReason, disposeCurrent: false);
                    return;
                }

                KingWeaponSupport.ActivateRemoteWeapon(candidate, king);
                pendingInterrupts = 0;
                if(perfEnabled)
                    LogKingWeaponsStepIfSlow(
                        "KingWeaponsManager.Rebuild",
                        rebuildStart,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"pendingSlot={strike.Slot} permanentId={item.permanentId} kind={kindId} weapon={weapon?.GetType().Name ?? "null"}"));
            }

            if(weapon != null)
                AdvanceRemoteWeapon(weapon, hitchStart, perfEnabled);
        }

        private void AdvanceRemoteWeapon(Weapon activeWeapon, long hitchStart, bool perfEnabled)
        {
            // Subclasses can write to owner before/after base.fixedUpdate.
            // Include cooldown callbacks and the entire override
            // in the same borrowed Hero frame. Inner hooks reuse this frame.
            KingWeaponSupport.WithKingContext(activeWeapon, () => Advance(activeWeapon, hitchStart, perfEnabled));
        }

        // The detached inventory starts with bare weapon replicas. Native shots
        // read their trajectory from this item, including delayed bow releases.
        // Never call addAffix: it also adjusts ammo and paired equipment.
        private static void ApplyShotVisuals(InventItem item, NetNode.ShotVisual shot)
        {
            var affixes = item.affixes;
            if(affixes.length == 0 && shot == NetNode.ShotVisual.None) return;
            for(int i = affixes.length - 1; i >= 0; --i)
            {
                var entry = affixes.getDyn(i);
                var flag = entry?.ToString() switch
                {
                    "Pierce" => NetNode.ShotVisual.Pierce,
                    "SuperPierce" => NetNode.ShotVisual.SuperPierce,
                    "DoubleBullets" => NetNode.ShotVisual.DoubleStars,
                    _ => NetNode.ShotVisual.None
                };
                if(flag == NetNode.ShotVisual.None) continue;
                if((shot & flag) == 0) affixes.remove(entry);
                shot &= ~flag;
            }
            if((shot & NetNode.ShotVisual.Pierce) != 0) affixes.push("Pierce".AsHaxeString());
            if((shot & NetNode.ShotVisual.SuperPierce) != 0) affixes.push("SuperPierce".AsHaxeString());
            if((shot & NetNode.ShotVisual.DoubleStars) != 0) affixes.push("DoubleBullets".AsHaxeString());
        }

        private void Advance(Weapon activeWeapon, long hitchStart, bool perfEnabled)
        {
            var game = dc.pr.Game.Class.ME;
            if(game != null)
            {
                KingWeaponSupport.TickOwnerTimers(king, game.tmod);
                activeWeapon.cd.update(game.tmod);
            }

            if(pendingAttacks > 0 && activeWeapon.isReady())
            {
                KingWeaponSupport.SyncSource(activeWeapon);
                activeWeapon.prepare(getWeaponAttackSpeed(activeWeapon));
                pendingAttacks--;
                _meleeSwingActive = true;
            }

            if(pendingAttacks > 1)
                pendingAttacks = 1;

            if(!activeWeapon.destroyed)
            {
                if(activeWeapon is BaseBow)
                {
                    // Keep ranged recoveries (mini-arrows/boomerangs) bound to KingSkin context
                    // without re-triggering full bow fixed logic each tick.
                    activeWeapon.postUpdate();
                }
                else
                {
                    activeWeapon.fixedUpdate();
                    activeWeapon.postUpdate();
                }
            }

            if(pendingInterrupts > 0)
            {
                pendingInterrupts = 0;
                if(!activeWeapon.destroyed && activeWeapon.isCharging())
                {
                    try { activeWeapon.interrupt(); } catch { }
                    try { activeWeapon.fixedUpdate(); } catch { }
                    try { activeWeapon.postUpdate(); } catch { }
                }

                FinishRemoteSwing(interrupted: true);
            }
            else if(_meleeSwingActive &&
                     !activeWeapon.destroyed &&
                     !activeWeapon.isCharging() &&
                     (_lowerBowOnRelease || activeWeapon.isReady()))
            {
                FinishRemoteSwing(interrupted: false);
            }

            var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
            if(hitchMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    WorldSync.Instance?.Logger,
                    "KingWeaponsManager.Update",
                    hitchMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"pendingAttacks={pendingAttacks} pendingInterrupts={pendingInterrupts} weapon={activeWeapon.GetType().Name}"));
            }
        }

        internal void QueueWeaponAction(NetNode.RemoteAttack action)
        {
            bool same = _strike is { } current && current.MatchesItem(action.Slot, action.Kind, action.PermanentId);
            if(action.Action == RemoteAttackAction.Interrupt)
            {
                if(!same) return;
                pendingAttacks = 0;
                pendingInterrupts = 1;
                return;
            }

            // Only the same equipped item can continue a pending combo.
            if(!same || pendingInterrupts > 0)
                StopReplayingWeapon();
            _lowerBowOnRelease = false;
            _strike = action;
            if(pendingAttacks < 3)
                pendingAttacks++;
        }

        // Bow.postUpdate replays the draw if idle replaces it before the
        // local charge timer expires. Keep the pending return to idle until
        // release, without interrupting the native shoot overlay.
        internal bool DeferBowIdle()
        {
            if(!_meleeSwingActive || pendingInterrupts > 0 || pendingAttacks > 0 ||
               weapon is not BaseBow { destroyed: false } bow || !bow.isCharging())
                return false;
            _lowerBowOnRelease = true;
            return true;
        }

        // Retire the previous controller before a synchronized shield pose.
        // Its delayed return to idle must not overwrite the parry or hold.
        internal void StopReplayingWeapon()
        {
            DisposeCurrentWeaponSafely();
            weaponItem = null!;
            _activeKindId = string.Empty;
            pendingAttacks = 0;
            pendingInterrupts = 0;
            _strike = null;
            _meleeSwingActive = false;
            _lowerBowOnRelease = false;
        }

        internal void DisposeManagedWeapon()
        {
            StopReplayingWeapon();
            _quarantinedKinds.Clear();
            _visualOnlyNoticeKinds.Clear();
        }

        private void EnterVisualOnlyMode(InventItem item, string kindId, string reason, bool disposeCurrent = true)
        {
            if(disposeCurrent)
            {
                DisposeCurrentWeaponSafely();
            }
            else
            {
                var unsafeCandidate = weapon;
                weapon = null!;
                try
                {
                    if(unsafeCandidate != null)
                        KingWeaponSupport.Unbind(unsafeCandidate);
                }
                catch
                {
                }
            }

            weaponItem = item;
            _activeKindId = kindId;
            _strike = null;
            pendingAttacks = 0;
            pendingInterrupts = 0;
            _meleeSwingActive = false;

            var logKey = string.IsNullOrWhiteSpace(kindId) ? "<unknown>" : kindId;
            if(_visualOnlyNoticeKinds.Add(logKey))
            {
                WorldSync.Instance?.Logger.Information(
                    "[NetMod][RemoteWeaponGuard] visual-only remote replay kind={Kind} reason={Reason}; MobSync still carries authoritative damage",
                    logKey,
                    reason);
            }
        }

        private void QuarantineCurrentWeapon(string step, Exception ex)
        {
            var kindId = !string.IsNullOrWhiteSpace(_activeKindId)
                ? _activeKindId
                : GetWeaponKindId(weaponItem) ?? "<unknown>";

            if(!string.Equals(kindId, "<unknown>", StringComparison.Ordinal))
                _quarantinedKinds.Add(kindId);

            DisposeCurrentWeaponSafely();
            pendingAttacks = 0;
            pendingInterrupts = 0;
            _strike = null;
            _meleeSwingActive = false;

            var logger = WorldSync.Instance?.Logger;
            if(logger != null)
            {
                logger.Warning(
                    ex,
                    "[NetMod][RemoteWeaponGuard] quarantined unsafe remote weapon kind={Kind} step={Step}; continuing with visual-only replay",
                    kindId,
                    step);
            }
        }

        private void DisposeCurrentWeaponSafely()
        {
            var current = weapon;
            weapon = null!;
            if(current == null)
                return;

            try { KingWeaponSupport.RetireRemoteWeapon(current); } catch { }
        }

        private bool NeedsWeaponRebuild(InventItem item)
        {
            if(item == null)
                return false;
            if(weapon == null || weapon.destroyed || weaponItem == null)
                return true;
            if(ReferenceEquals(weaponItem, item))
                return false;

            var oldPermanentId = weaponItem.permanentId;
            var newPermanentId = item.permanentId;
            if(oldPermanentId != 0 && newPermanentId != 0 && oldPermanentId != newPermanentId)
                return true;

            var oldKind = GetWeaponKindId(weaponItem);
            var newKind = GetWeaponKindId(item);
            if(!string.Equals(oldKind, newKind, StringComparison.Ordinal))
                return true;

            if(weaponItem.posID != item.posID)
                return true;

            return false;
        }

        private static string? GetWeaponKindId(InventItem? item)
        {
            if(item?.kind is InventItemKind.Weapon w)
                return w.Param0?.ToString();
            return null;
        }

        private void FinishRemoteSwing(bool interrupted)
        {
            // The weapon can be ready for a combo before the swing finishes.
            // Never replace a newer movement or interaction with a delayed idle.
            _meleeSwingActive = false;
            bool lowerBow = _lowerBowOnRelease;
            _lowerBowOnRelease = false;
            var manager = king.spr?._animManager;
            if (InteractionReplay.Current(manager) is not { } pose ||
                pose.group?.ToString() is not { } group || !WorldSync.IsAttackAnim(group)) return;
            if (!interrupted && !lowerBow && pose.frames is { length: > 0 } frames && pose.animCursor < frames.length - 1)
            {
                _meleeSwingActive = true;
                return;
            }
            manager?.play("idle".AsHaxeString(), null, null)?.loop(null);
        }

        private static void LogKingWeaponsStepIfSlow(string key, long stepStart, string? details)
        {
            var stepMs = RuntimeHitchWatch.GetElapsedMilliseconds(stepStart);
            if(stepMs < RuntimeHitchWatch.GhostRuntimeStepSlowThresholdMs)
                return;

            RuntimeHitchWatch.LogSlow(WorldSync.Instance?.Logger, key, stepMs, details);
        }

    }
}
