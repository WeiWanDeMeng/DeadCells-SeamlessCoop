namespace SeamlessCoop.Mobs.MobsSynchronization
{
    /// <summary>
    /// Per-frame incoming network consume for mob sync. Keep this synchronous: async state machines and
    /// <c>Task.Yield()</c> in the frame path create avoidable scheduler churn and sync-over-async stalls.
    /// </summary>
    public partial class MobsSynchronization
    {
        private static void ConsumeGuestAttackReports(NetNode net)
        {
            if (!net.TryConsumeMobAttacks(out var reports)) return;
            try
            {
                if (!TryGetCurrentLevelIdentityToken(out int generation)) return;
                foreach (var report in reports)
                {
                    if (report.Generation != generation || !CoopParty.IsGuest(report.TargetUserId)) continue;
                    switch (report.SkillId)
                    {
                        case "queen": ApplyQueenReaction(report); break;
                        case "flailHit": ApplyFlailHit(report); break;
                        case NetNode.BloodReport: ConfirmDraculaGrip(report); break;
                        case NetNode.SoulReport: ConfirmStolenSoul(report); break;
                        case NetNode.GazeReport: ConfirmMedusaGaze(report); break;
                        case NetNode.FrenzyReport or NetNode.FrenzyMiss: ConfirmFrenzy(report); break;
                        case NetNode.HookReport or NetNode.HookMiss: ConfirmKeeperHook(report); break;
                        case "javelinStop": ApplyJavelinStop(report); break;
                    }
                }
            }
            finally { NetNode.ReleaseConsumedList(reports); }
        }

        private static void RunHostIncomingFrameConsume(NetNode net)
        {
            if (!IsIncomingMobIdentityReady())
                return;

            ConsumeIncomingShrines(net);
            ConsumeWorldSpawns(net);
            ConsumeHunts(net);
            ConsumeGoldPickups(net);
            ConsumeIncomingClientMobStates(net);
            ConsumeIncomingMobDraws(net);
            ConsumeGuestAttackReports(net);
            ConsumeIncomingMobDies(net);
            ConsumeIncomingMobHits(net);
        }

        private static void RunClientIncomingFrameConsume(NetNode net)
        {
            if (!IsIncomingMobIdentityReady())
                return;

            // Bind NetIds from the host spawn table before applying state/move/die packets.
            ConsumeIncomingShrines(net);
            ConsumeWorldSpawns(net);
            ConsumeIncomingMobRegistry(net);
            ConsumeHunts(net);
            ConsumeIncomingHostMobStates(net);
            ConsumeIncomingHostMobMoves(net);
            // The same read batch may finish a short-lived summon that also
            // has an attack waiting for its first registry entry.
            ConsumeIncomingMobDies(net);
            ConsumeIncomingHostMobAttacks(net);
            RetryPendingClientBossAttacks();
            ConsumeIncomingMobHits(net);
            FlushUnboundClientHits(net);

            // After all authoritative packets for this frame have been applied, complete any boss
            // death the packets alone could not finish (unresolved MOBDIE, stranded zero-life boss).
            ProcessClientBossDeathWatchdog();

            lock (Sync)
            {
                FlushClientDiagPerfLocked();
            }
        }
    }
}
