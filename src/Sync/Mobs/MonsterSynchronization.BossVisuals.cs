using System.Globalization;
using System.Runtime.CompilerServices;
using dc.en;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Control = NetNode.MobControl;
using IceClone = Hashlink.Virtuals.virtual_e_followHead_notActualClone_offX_offY_scaleBonus_;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly ConditionalWeakTable<Mob, BossControlVisuals> BossVisuals = new();

    private static void ReceiveBossVisuals(Mob mob, string payload)
    {
        // A full snapshot replaces all clocks, including effects shattered early.
        BossVisuals.TryGetValue(mob, out var visuals);
        visuals?.ClearTimes();
        long now = Environment.TickCount64;
        foreach (var range in payload.AsSpan().Split('.'))
        {
            var token = payload.AsSpan()[range];
            int split = token.IndexOf(':');
            if (split <= 0 || !int.TryParse(token[..split], NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
                Control.BossIcon(id) == null || !Control.TryReadTime(token, id, out var timer)) continue;
            visuals ??= BossVisuals.GetOrCreateValue(mob);
            // Authoritative removal still clears the art immediately. This is
            // just a fallback if snapshots stop. Hit stops slow the host's
            // game clock and the next renewal can be a few frames in flight.
            const int renewalGraceMs = 150;
            visuals.Set(id, now + (timer.Frames * 1000 + 59) / 60 + renewalGraceMs);
        }
        visuals?.Update(mob, true);
    }

    private sealed class BossControlVisuals
    {
        private sealed class Effect
        {
            internal long Until;
            internal dc.String? Icon;
        }

        private readonly Dictionary<int, Effect> _effects = new();
        internal void ClearTimes()
        {
            foreach (var state in _effects.Values) state.Until = 0;
        }

        internal void Set(int id, long until)
        {
            if (!_effects.TryGetValue(id, out var state)) _effects[id] = state = new();
            state.Until = until;
        }

        internal void Update(Mob mob, bool active)
        {
            if (mob.customStatuses == null || mob.icons == null || mob.spr == null ||
                mob._level?.fx == null || mob._level.sbUi == null) return;
            bool changed = false, pending = false;
            long now = Environment.TickCount64;
            foreach (var (id, state) in _effects)
            {
                bool timed = active && state.Until > now;
                pending |= timed;
                // The caster may already have native visuals. Let vanilla own them,
                // including its animation suspension, for as long as they exist.
                bool native = mob.hasAffect(id);
                bool show = timed && !native;
                if (show == (state.Icon != null)) continue;
                if (show)
                {
                    state.Icon = Control.BossIcon(id)!.AsHaxeString();
                    mob.customStatuses.push(state.Icon);
                }
                else
                {
                    mob.customStatuses.remove(state.Icon!);
                    state.Icon = null;
                }
                changed = true;
                if (id == 23 && !native) ShowIce(mob, show);
            }
            if (changed) mob.refreshIcons();
            if (!pending) BossVisuals.Remove(mob);
        }

        private static void ShowIce(Mob mob, bool show)
        {
            // Mirror only the art from Entity.onAffectChange. Calling the Mob or
            // boss callbacks here can trigger another attack, stagger or frost nova.
            if (show) mob.initIceClones();
            if (mob.iceClones is not { } clones) return;
            for (int i = 0; i < clones.length; i++)
            {
                var item = clones.getDyn(i);
                var clone = item as IceClone ?? (item as HaxeDynObj)?.ToVirtual<IceClone>();
                clone?.e?.set_visible(show);
            }
            const int frost = 8747717;
            if (show) mob._level.fx.freeze(mob, frost);
            else mob._level.fx.unfreeze(mob, frost);
        }
    }
}
