using System;
using dc;
using dc.en;
using dc.en.mob;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Several native AI routines filter usable floor tiles against the local camera.
    // The orb's smoke bomb even converts an empty result to cell zero. Keep the
    // platform, raycast and jump tests intact, changing only the sampling window
    // during the synchronous decision. No camera update runs inside this scope.
    private readonly struct CombatView : IDisposable
    {
        private readonly Viewport? _view;
        private readonly double _x, _y;

        public CombatView(Mob mob, Entity? focus = null)
        {
            if (LobbySession.NetRef is not { IsAlive: true, HasRemote: true } ||
                mob.destroyed || mob._level?.viewport is not { wid: > 0, hei: > 0 } view ||
                (focus != null && !WorldSync.SameRuntimeObject(focus._level, mob._level)))
                return;
            var mx = GetWorldX(mob);
            var my = GetWorldY(mob) - mob.hei * 0.5;
            if (focus == null && System.Math.Abs(mx - view.x) + 50 < view.wid * 0.5 &&
                System.Math.Abs(my - view.y) + 50 < view.hei * 0.5)
                return;

            _x = view.x;
            _y = view.y;
            _view = view;
            view.x = focus == null ? mx : GetWorldX(focus);
            view.y = focus == null ? my : GetWorldY(focus) - focus.hei * 0.5;
        }

        public void Dispose()
        {
            if (_view == null) return;
            _view.x = _x;
            _view.y = _y;
        }
    }

    private static void InstallCombatViewHooks()
    {
        Hook_Blowgunner.getJumpingSpot += (orig, mob) =>
        {
            using var view = new CombatView(mob);
            return orig(mob);
        };
        Hook_S_LilStaphy.getJumpingSpot += (orig, mob) =>
        {
            using var view = new CombatView(mob);
            return orig(mob);
        };
        Hook_S_ProtectorMushroom.getJumpingSpot += (orig, mob) =>
        {
            using var view = new CombatView(mob);
            return orig(mob);
        };

        // For detection/charging, measure visibility from the actual remote player.
        // Never let a player on a different floor cause a detection.
        Hook_Librarian.inDetectArea += (orig, mob, target) =>
        {
            using var view = target is KingSkin ? new CombatView(mob, target) : default;
            return orig(mob, target);
        };
        Hook_Rampager.behaviourAi += (orig, mob) =>
        {
            using var view = mob.aTarget is KingSkin target ? new CombatView(mob, target) : default;
            orig(mob);
        };
        Hook_U28_Steal.behaviourAi += (orig, mob) =>
        {
            using var view = mob.aTarget is KingSkin target ? new CombatView(mob, target) : default;
            orig(mob);
        };
    }
}
