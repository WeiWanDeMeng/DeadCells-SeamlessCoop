using dc;


namespace SeamlessCoop
{
    public partial class WorldSync
    {
        /// <summary>Assigned id for the listen-server host (<see cref="NetNode"/>).</summary>
        internal const int MultiplayerHostAssignedId = 1;

        internal static bool IsLocalPlayerDowned()
        {
            return Instance != null && Instance._localFakeDead;
        }

        internal static bool ShouldAnchorLocalDownedCorpse()
        {
            return Instance != null && Instance._localFakeDead;
        }

        /// <summary>
        /// True when the session host is fake-dead (on host) or their down state was received (on client).
        /// </summary>
        internal static bool IsSessionHostDowned(NetNode? net)
        {
            if (net == null || !net.IsAlive)
                return false;
            if (net.IsHost)
                return IsLocalPlayerDowned();
            return IsRemotePlayerDowned(MultiplayerHostAssignedId);
        }

        internal static void PreparePartyForExit(Entity door, NetNode net)
        {
            var sync = Instance;
            if (sync == null || me == null) return;
            SharedProgress.Checkpoint(me._level?.game?.user);
            // Dispose all corpse cinematics while their level and sprites are still live.
            // Only run on a host commit, never on approach / ready / a sub-room change.
            bool carry = sync._localFakeDead;
            if (!carry && sync._remoteDowned.Count == 0) return;
            if (carry) sync.LeaveBankChallenge(me);
            sync.ResetFakeDeathState(unlockLocalHero: carry, sendNetworkUpState: false);
            if (!carry) return;
            if (me._level is { } from && door._level is { } destination && !SameRuntimeObject(from, destination) &&
                SameRuntimeObject(from.game, destination.game) &&
                (from.map.id.ToString() == destination.map.id.ToString() ||
                 ChallengeRift.OtherSide(from, destination.map.id.ToString()) != null))
            {
                // Run the normal layer teardown before entering the exit. Do
                // not save an intermediate position or start an extra animation.
                bool save = false, animate = false;
                from.game.activateSubLevel(destination.map, null, ref save, ref animate);
                me = destination.game.hero;
            }
            me.cancelVelocities();
            me.setPosCase(door.cx, door.cy, null, null);
            RestoreReviveHealth(me);
            sync.SendLocalDownedState(net, isDowned: false, force: true);
            sync.Logger.Information("[ExitSync] carried downed player {Id} hp={Life}/{Max}", net.id, me.life, me.maxLife);
            MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(Tr.Of("队友已通过出口，你已复活", "The party moved on and you were revived", "Команда прошла дальше, вы воскрешены"), 3, 1);
        }

        internal static bool IsRemotePlayerDowned(int userId)
        {
            var instance = Instance;
            if (instance == null || userId <= 0)
                return false;

            if (!instance._remoteDowned.TryGetValue(userId, out var state) || state == null)
                return false;

            var localLevelId = instance.GetCurrentLevelId();
            if (!string.IsNullOrEmpty(localLevelId) &&
                !string.IsNullOrEmpty(state.LevelId) &&
                !string.Equals(localLevelId, state.LevelId, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        internal static bool HasAnyPlayerDownedForCombat()
        {
            var instance = Instance;
            if (instance == null)
                return false;

            if (instance._localFakeDead)
                return true;

            if (instance._remoteDowned.Count == 0)
                return false;

            var localLevelId = instance.GetCurrentLevelId();
            foreach (var state in instance._remoteDowned.Values)
            {
                if (state == null)
                    continue;
                if (string.IsNullOrEmpty(localLevelId) ||
                    string.IsNullOrEmpty(state.LevelId) ||
                    string.Equals(localLevelId, state.LevelId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsEntityDownedForCombat(Entity? entity)
        {
            if (entity == null)
                return false;

            var localHero = me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && SameRuntimeObject(entity, localHero))
                return IsLocalPlayerDowned();

            var net = _net;
            var localId = net?.id ?? 0;
            for (int i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                if (client == null || !SameRuntimeObject(entity, client))
                    continue;

                var remoteId = clientIds[i];
                if (remoteId <= 0)
                    return false;
                if (localId > 0 && remoteId == localId)
                    return IsLocalPlayerDowned();
                return IsRemotePlayerDowned(remoteId);
            }

            return false;
        }
    }
}
