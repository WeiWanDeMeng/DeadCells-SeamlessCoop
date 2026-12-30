using dc.en;
using dc.en.bu;
using dc.en.mob.boss;
using dc.tool.skill;
using HaxeProxy.Runtime;
using SeamlessCoop.PortableCore;
using Delay = dc.libs._Delayer.Task;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class DraculaVolley
    {
        internal int Sequence, Last = -1;
        internal readonly List<Delay> Rows = new();
    }

    private static readonly BossStateTable<Dooku, DraculaVolley> DraculaVolleys = new();
    [ThreadStatic] private static List<DookuBatBullet>? _batPair;
    [ThreadStatic] private static Dooku? _landingStep;

    private static void InstallDraculaVolley()
    {
        Hook_Dooku.pickNextAction += (orig, boss) =>
        {
            if (WorldSync.SameRuntimeObject(boss, _landingStep))
            {
                // resetAction runs inside shadowStep, after setPosCase. Send
                // that landing before the next wind-up can replace its area.
                if (WorldSession is { IsHost: false }) return;
                _landingStep = null;
                TrySendHostMobAttack(boss, OldSkillChargeCompletePacketPrefix + "shadowStep", false, null);
            }
            orig(boss);
        };
        Hook_DookuBatManager.createBat += (orig, manager, owner, attack, angle, speed, color, a, b, c) =>
        {
            var bat = orig(manager, owner, attack, angle, speed, color, a, b, c);
            if (owner is Dooku && bat != null && _batPair is { Count: < 2 } list) list.Add(bat);
            return bat;
        };
    }

    private static string? DraculaDelay(string id) => id switch
    {
        "shootGrid" => "shootBall",
        "magmaBall" => "shootMagmaBall",
        "batVolley" => "shootBat",
        _ => null
    };

    // The native timeline is sorted by fire time. The last task closes the
    // cape. A teleport, interruption or phase change can cancel any suffix.
    private static void CollectDraculaRows(DraculaVolley state, dc.libs.Delayer timeline, string name, int sequence)
    {
        state.Sequence = sequence;
        state.Last = -1;
        state.Rows.Clear();
        if (sequence <= 0 || timeline.delays is not { } tasks) return;
        for (int i = 0; i < tasks.length; i++)
            if (tasks.getDyn(i) is Delay { cb: not null } task && task.id?.ToString() == name)
                state.Rows.Add(task);
    }

    private static void TrackDraculaRows(Dooku boss, string name, int sequence)
    {
        var state = DraculaVolleys.GetOrCreateValue(boss);
        CollectDraculaRows(state, boss.delayer, name, sequence);
        for (int i = 0; i < state.Rows.Count; i++)
        {
            int index = i;
            var task = state.Rows[i];
            var fire = task.cb;
            task.cb = () =>
            {
                var pair = RunDraculaRow(fire, name == "shootBat");
                if (boss.destroyed || boss.life <= 0 || state.Sequence != sequence ||
                    WorldSession is not { IsHost: true } || OwnsOutro(boss)) return;
                var row = pair is { Count: 2 } ?
                    new DraculaRow(index, BatOrigin(pair[0]), BatOrigin(pair[1])) : new DraculaRow(index);
                TrySendHostMobAttack(boss, row.Encode(), false, sequence);
            };
        }
        // The host owns its scheduled callbacks. No second reference is needed.
        state.Rows.Clear();
    }

    private static int BatOrigin(DookuBatBullet bat) =>
        SkillCell((int)Math.Round(GetWorldX(bat) * 8), (int)Math.Round(GetWorldY(bat) * 8));

    private static List<DookuBatBullet>? RunDraculaRow(HlAction fire, bool bats)
    {
        if (!bats) { fire.Invoke(); return null; }
        var prior = _batPair;
        _batPair = new(2);
        try { fire.Invoke(); return _batPair; }
        finally { _batPair = prior; }
    }

    // Dooku.fixedUpdate cancels shootBall and shootMagmaBall when game.hero
    // is behind him. Only the host may cancel them. Keep vanilla callbacks
    // (damage, parries, sounds and end animation) off the client's own clock.
    private static void CaptureDraculaRows(Dooku boss, OldMobSkill skill, string name, int sequence)
    {
        var timeline = boss.delayer;
        var queued = new dc.libs.Delayer(60);
        try
        {
            boss.delayer = queued;
            skill.execute(null);
            CollectDraculaRows(DraculaVolleys.GetOrCreateValue(boss), queued, name, sequence);
        }
        finally
        {
            boss.delayer = timeline;
            queued.destroy();
        }
    }

    private static void ReceiveDraculaRow(Dooku boss, NetNode.MobAttack cue)
    {
        if (!DraculaVolleys.TryGetValue(boss, out var state) ||
            !DraculaRow.TryRead(cue.SkillId, cue.Data, state.Sequence, state.Last, state.Rows.Count, out var row) ||
            !IsInitializedArenaActor(boss) || !ValidSkillOrigin(boss, cue) ||
            !DoesLevelMatchCurrentIdentityLocked(boss._level) || state.Rows[row.Index].cb is not { } fire) return;
        state.Last = row.Index;
        var origin = (boss.cx, boss.cy, boss.xr, boss.yr, boss.dir, boss.lockedDir);
        try
        {
            (boss.cx, boss.cy, boss.xr, boss.yr) = MobFoot.FromPixels(cue.X, cue.Y);
            if (cue.Dir is -1 or 1) boss.lockedDir = boss.dir = cue.Dir;
            var bats = RunDraculaRow(fire, row.First > 0);
            if (bats is { Count: 2 })
            {
                PlaceBat(bats[0], row.First);
                PlaceBat(bats[1], row.Second);
            }
        }
        finally
        {
            if (!boss.destroyed) (boss.cx, boss.cy, boss.xr, boss.yr, boss.dir, boss.lockedDir) = origin;
            if (state.Last == state.Rows.Count - 1) state.Rows.Clear();
        }
    }

    private static void PlaceBat(DookuBatBullet bat, int packed)
    {
        double x = (packed >> 16) / 8d, y = (packed & 65535) / 8d;
        if (!bat.destroyed && bat._level?.map is { } map && x < map.wid * MobFoot.Cell && y < map.hei * MobFoot.Cell)
            bat.setPosPixel(x, y);
    }
}
