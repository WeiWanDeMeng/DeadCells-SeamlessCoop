using dc.level.disp;
using Hashlink.Virtuals;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static long s_nextBackdropSweep;
    private static long s_nextArenaFrameReport;

    private static void InstallDraculaBackdrop()
    {
        Hook_DookuArena.destroyAllParallaxes += (orig, arena) =>
        {
            if (arena.phase != 1 || WorldSession == null)
            {
                orig(arena);
                return;
            }
            int before = arena.allParallaxes.length;
            var retired = new HashSet<IntPtr>();
            for (int i = 0; i < before; ++i)
                if (arena.allParallaxes.getDyn(i) is virtual_inf_p_pg_ { p: { } layer })
                    retired.Add(layer.HashlinkPointer);
            orig(arena);

            // The phase change removes from the list it is walking, skipping
            // every other old layer. Let native code finish its own detach
            // callbacks before it adds any of the new sky or platforms.
            while (arena.allParallaxes.length > 0 && arena.allParallaxes.length < before)
            {
                before = arena.allParallaxes.length;
                orig(arena);
            }
            var rotating = arena.parallaxToRotate;
            for (int i = rotating.length - 1; i >= 0; --i)
                if (rotating.getDyn(i) is virtual_p_speed_<double?> { p.parent: null })
                    rotating.splice(i, 1);
            if (arena.allParallaxes.length == 0) ForgetDetachedLayers(arena, retired);
        };

        Hook_DookuArena.postUpdate += (orig, arena) =>
        {
            orig(arena);
            var now = Environment.TickCount64;
            if (now < s_nextBackdropSweep) return;
            s_nextBackdropSweep = now + 1000;
            if (WorldSession == null) return;
            TrimExpiredScenery(arena);
            // Network dispatch delay alone cannot distinguish slow frames from
            // a busy receive queue. Sample the engine only in this encounter.
            if (now >= s_nextArenaFrameReport && dc.Boot.Class.ME?.engine is { realFps: > 0 and < 24 } engine)
            {
                s_nextArenaFrameReport = now + 10000;
                Serilog.Log.Warning("[Dracula] slow frames phase={Phase} fps={Fps:F1} size={Width}x{Height} " +
                    "draws={Draws} layers={Layers} falling={Falling} processMiB={Memory}",
                    arena.phase, engine.realFps, engine.width, engine.height, engine.drawCalls,
                    arena.allParallaxes?.length, arena.fallingObject?.length, Environment.WorkingSet >> 20);
            }
        };
    }

    private static void TrimExpiredScenery(DookuArena arena)
    {
        // postUpdate retires falling clouds and towers from the scene and
        // fallingObject, but allParallaxes retains them for the whole fight.
        // Only forget detached decorations from this arena's falling presets.
        if (arena.phase != 1 || arena.allParallaxes is not { length: >= 256 } all ||
            arena.fallingObject is not { } falling ||
            arena.fallingObjectParallax is not { length: > 0 } types) return;

        var kinds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < types.length; ++i)
            if (types.getDyn(i) is virtual_dissolve_kind_randDepth_ { kind: { } name })
                kinds.Add(name.ToString());
        var active = new HashSet<IntPtr>();
        for (int i = 0; i < falling.length; ++i)
            if (falling.getDyn(i) is virtual_data_inf_p_speed_ { p: { } item })
                active.Add(item.HashlinkPointer);

        // Remove runs in reverse so live entries keep their original order.
        var retired = new HashSet<IntPtr>();
        int end = all.length;
        for (int i = end - 1; i >= -1; --i)
        {
            if (i >= 0 && all.getDyn(i) is virtual_inf_p_pg_ { p: { parent: null } layer, pg: null } entry &&
                !active.Contains(layer.HashlinkPointer) && entry.inf?.name is { } name && kinds.Contains(name.ToString()))
            {
                retired.Add(layer.HashlinkPointer);
                continue;
            }
            if (end > i + 1) all.splice(i + 1, end - i - 1);
            end = i;
        }
        ForgetDetachedLayers(arena, retired);
    }

    // LevelDisp also retains the same objects until the map is disposed.
    // Only unlink layers retired by this arena, never another detached node
    // (some are waiting for their first frame or a subsequent phase).
    private static void ForgetDetachedLayers(DookuArena arena, HashSet<IntPtr> retired)
    {
        if (retired.Count == 0 || arena.parallaxes is not { } layers) return;
        int end = layers.length;
        for (int i = end - 1; i >= -1; --i)
        {
            if (i >= 0 && layers.getDyn(i) is dc.h2d.Object { parent: null } layer &&
                retired.Contains(layer.HashlinkPointer)) continue;
            if (end > i + 1) layers.splice(i + 1, end - i - 1);
            end = i;
        }
    }
}
