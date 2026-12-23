using System;
using System.Collections.Generic;
using System.Threading;
using dc.en;
using Serilog;

namespace SeamlessCoop.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private static int s_playerCombatStateRevision;
        private static int s_lastProcessedPlayerCombatStateRevision;
        private static string s_lastPlayerCombatStateReason = string.Empty;
        private static readonly List<Mob> s_playerCombatRepairMobsScratch = new();

        /// <summary>
        /// Called only when a player actually enters/leaves the downed state. It deliberately does
        /// not run for the periodic down-state heartbeat, so a long revive wait cannot repeatedly
        /// disturb legitimate elite/boss phases.
        /// </summary>
        internal static void NotifyPlayerCombatStateChanged(string reason)
        {
            // A single pass next frame drops invalid targets without unlocking scripted AI.
            lock (Sync)
            {
                s_lastPlayerCombatStateReason = reason ?? string.Empty;
                unchecked
                {
                    s_playerCombatStateRevision++;
                }
                clientCachedAttackTargetByMob.Clear();
                hostLastSentContactTargetUserIdByMob.Clear();
            }
        }

        private static void ResetPlayerCombatStateRepairLocked()
        {
            s_playerCombatRepairMobsScratch.Clear();
            s_lastProcessedPlayerCombatStateRevision = Volatile.Read(ref s_playerCombatStateRevision);
            s_lastPlayerCombatStateReason = string.Empty;
        }

        private static void RunHostPlayerCombatStateRepairIfPending()
        {
            if (!IsHost(LobbySession.NetRef))
                return;

            var revision = Volatile.Read(ref s_playerCombatStateRevision);
            if (revision == Volatile.Read(ref s_lastProcessedPlayerCombatStateRevision))
                return;

            string reason;
            lock (Sync)
            {
                revision = Volatile.Read(ref s_playerCombatStateRevision);
                if (revision == s_lastProcessedPlayerCombatStateRevision)
                    return;

                s_lastProcessedPlayerCombatStateRevision = revision;
                reason = s_lastPlayerCombatStateReason;
                s_playerCombatRepairMobsScratch.Clear();
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var mob = trackedMobs[i];
                    if (mob != null)
                        s_playerCombatRepairMobsScratch.Add(mob);
                }
            }

            var repaired = 0;
            for (var i = 0; i < s_playerCombatRepairMobsScratch.Count; i++)
            {
                if (TryRepairHostMobAfterPlayerCombatStateChange(s_playerCombatRepairMobsScratch[i]))
                    repaired++;
            }
            s_playerCombatRepairMobsScratch.Clear();

            if (repaired > 0)
            {
                Log.Information(
                    "[MobSync] repaired host mob targets after player state change reason={Reason} count={Count}",
                    reason,
                    repaired);
            }
        }

        private static bool TryRepairHostMobAfterPlayerCombatStateChange(Mob mob)
        {
            if (mob == null || mob is dc.en.mob.boss.TimeKeeper { isBeaten: true } ||
                !IsSyncMob(mob) || !IsMobHostileToPlayers(mob))
                return false;

            try
            {
                if (mob.destroyed || mob.life <= 0 || (mob.isOutOfGame && !mob.isOnScreen))
                    return false;
            }
            catch
            {
                return false;
            }

            var cleared = TryClearHostMobInvalidPlayerTargets(mob);
            // Use the same range and detection rules as ordinary targeting. A player
            // going down should not pull every nearby monster through walls.
            TryAssignHostAttackTarget(mob);
            return cleared;
        }
    }
}
