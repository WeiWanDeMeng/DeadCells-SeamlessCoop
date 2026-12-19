using dc.en;
using dc.pr;
using ModCore.Utilities;

namespace SeamlessCoop.Ghost;

// A normal cooldown can disappear during its own dispatch. Give vanilla a
// full update to finish before recovering a lost return-to-ground event.
internal enum FallReturn { Wait, Forget, Resume }

internal struct FallReturnCheck
{
    private bool _missing;

    internal FallReturn Observe(bool sameLivingFall, bool scheduled, bool inCinematic)
    {
        if (!sameLivingFall) return FallReturn.Forget;
        if (scheduled || inCinematic)
        {
            _missing = false;
            return FallReturn.Wait;
        }
        if (_missing) return FallReturn.Resume;
        _missing = true;
        return FallReturn.Wait;
    }
}

internal static class FatalFallRecovery
{
    // Native Entity.onFatalFallStart, Hero.onFatalFallDamage and
    // Hero.onCooldownEnd keys. Observe only, never insert or edit CdInsts.
    private const int Falling = 264241152;
    private const int ControlLock = 255852544;
    private const int DamagePending = 266338304;
    private const int ReturnPending = -1753219072;
    private const int Dying = 767557632;
    private const int DeathRespawn = 769654784;

    private sealed class Watch(Hero hero, Level level, NetNode session)
    {
        internal readonly WeakReference<Hero> Player = new(hero);
        internal readonly WeakReference<Level> Room = new(level);
        internal readonly WeakReference<NetNode> Session = new(session);
        internal FallReturnCheck Check;
    }

    private static Watch? _watch;

    internal static bool HasPendingReturn(Hero hero) =>
        hero.cd?.fastCheck is { } timers && (timers.exists(DamagePending) || timers.exists(ReturnPending));

    private static bool StillFalling(Hero hero) =>
        !hero.destroyed && hero.life > 0 && !WorldSync.IsLocalPlayerDowned() &&
        hero.cd?.fastCheck is { } timers && timers.exists(Falling) && timers.exists(ControlLock) &&
        !timers.exists(Dying) && !timers.exists(DeathRespawn);

    internal static void AfterDamage(Hero hero)
    {
        if (LobbySession.NetRef is not { IsAlive: true } session ||
            !WorldSync.SameRuntimeObject(hero, WorldSync.me)) return;
        _watch = StillFalling(hero) && hero._level is { } level ? new(hero, level, session) : null;
    }

    internal static void Tick(Hero hero)
    {
        if (_watch is not { } watch) return;
        var sameFall = watch.Session.TryGetTarget(out var session) && ReferenceEquals(session, LobbySession.NetRef) &&
            watch.Player.TryGetTarget(out var player) && WorldSync.SameRuntimeObject(player, hero) &&
            watch.Room.TryGetTarget(out var room) && WorldSync.SameRuntimeObject(room, hero._level) &&
            StillFalling(hero) && hero.lastStablePt != null;
        var scheduled = sameFall && HasPendingReturn(hero);
        var action = watch.Check.Observe(sameFall, scheduled, sameFall && hero._level.game?.hasCinematic() != false);
        if (action == FallReturn.Wait) return;
        _watch = null;
        if (action == FallReturn.Resume)
        {
            // This event removes the fall lock, uses vanilla's safe-point
            // search, reattaches the camera and plays the recovery animation.
            // The fall damage itself was already applied exactly once.
            hero.onCooldownEnd("fatalFallRepop".AsHaxeString(), 0);
        }
    }
}
