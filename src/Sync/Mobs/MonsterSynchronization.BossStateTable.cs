using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using dc.en.mob;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // A native callback and the registry can hold different managed proxies
    // for the same boss. Keep the cast on the registered, live instance only.
    private sealed class BossStateTable<TBoss, TState> where TBoss : Boss where TState : class, new()
    {
        private readonly ConditionalWeakTable<TBoss, TState> _states = new();

        private static TBoss Key(TBoss boss)
        {
            if (boss.destroyed || WorldSession == null) return boss;
            lock (Sync)
                return TryGetMobSyncId(boss, out int id) && IdToMob.TryGetValue(id, out var actor) &&
                    actor is TBoss tracked && WorldSync.SameRuntimeObject(boss, tracked) ? tracked : boss;
        }

        internal TState GetOrCreateValue(TBoss boss) => _states.GetOrCreateValue(Key(boss));
        internal bool TryGetValue(TBoss boss, [NotNullWhen(true)] out TState? value) =>
            _states.TryGetValue(Key(boss), out value);
        internal bool Remove(TBoss boss) => _states.Remove(Key(boss));
    }
}
