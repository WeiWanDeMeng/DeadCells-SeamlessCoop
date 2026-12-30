using System.Globalization;
using dc.en;
using dc.en.bu;
using dc.en.mob.boss;
using dc.tool.skill;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    [ThreadStatic] private static DookuBeast? _replayingShot;

    private static void InstallBeastProjectiles()
    {
        Hook_DookuBeast.createRock += (orig, boss, x, y, vx, power, big) =>
        {
            if (GetClientBossReplica(boss) != null && !WorldSync.SameRuntimeObject(_replayingShot, boss)) return;
            int first = boss._level.entities.length;
            orig(boss, x, y, vx, power, big);
            if (WorldSession is { IsHost: true } && NewBullet<DookuRock>(boss, first) is { } rock)
                SendBeastShot(boss, rock, !big.IsNull && big.Value ? BeastShot.Boulder : BeastShot.Rock, power);
        };
        Hook_DookuBeast.createFireBall += (orig, boss) =>
        {
            if (GetClientBossReplica(boss) != null && !WorldSync.SameRuntimeObject(_replayingShot, boss)) return;
            int first = boss._level.entities.length;
            orig(boss);
            if (WorldSession is { IsHost: true } && NewBullet<DookuBFireBall>(boss, first) is { } fire)
                SendBeastShot(boss, fire, BeastShot.Flame, fire.speed);
        };
    }

    private static T? NewBullet<T>(DookuBeast boss, int first) where T : Bullet
    {
        if (boss._level?.entities is not { } actors) return null;
        for (int i = actors.length - 1; i >= first; i--)
            if (actors.getDyn(i) is T { destroyed: false } bullet && WorldSync.SameRuntimeObject(bullet.parent, boss))
                return bullet;
        return null;
    }

    private static void SendBeastShot(DookuBeast boss, Bullet bullet, char kind, double value)
    {
        int pos = SkillCell((int)Math.Round(GetWorldX(bullet) * 8), (int)Math.Round(GetWorldY(bullet) * 8));
        if (pos > 0 && boss.life > 0 && !boss.destroyed && !OwnsOutro(boss))
            TrySendHostMobAttack(boss, new BeastShot(kind, bullet.dx, bullet.dy, value).Encode(), false, pos);
    }

    private static void ReplayMagmaBall(DookuBeast boss, OldMobSkill skill)
    {
        // This release builds the large orb and fog immediately. Its only
        // delayed work is a second, independently randomized rain of fire.
        var timeline = boss.delayer;
        var local = new dc.libs.Delayer(60);
        try
        {
            boss.delayer = local;
            skill.execute(null);
        }
        finally
        {
            boss.delayer = timeline;
            local.destroy();
        }
    }

    private static bool ReceiveBeastAttack(DookuBeast boss, NetNode.MobAttack cue)
    {
        if (cue.SkillId.StartsWith(BeastSwarm.Prefix, StringComparison.Ordinal))
        {
            ReleaseSwarm(boss, cue);
            return true;
        }
        bool floor = cue.SkillId is FloorWarning or FloorBreak or FloorReturn;
        if (!floor && !cue.SkillId.StartsWith(BeastShot.Prefix, StringComparison.Ordinal)) return false;
        if (boss.destroyed || boss.life <= 0 || !boss.ready || OwnsOutro(boss) ||
            !IsInHeroRoom(boss) || !DoesLevelMatchCurrentIdentityLocked(boss._level) ||
            boss._level?.map is not { } map || cue.Data is not (> 0)) return true;
        if (floor)
        {
            ReceiveFloor(boss, cue);
            return true;
        }
        if (!BeastShot.TryRead(cue.SkillId, out var shot) || boss._level.game.hasCinematic()) return true;
        double x = (cue.Data.Value >> 16) / 8d, y = (cue.Data.Value & 65535) / 8d;
        if (x >= map.wid * 24 || y >= map.hei * 24) return true;
        int first = boss._level.entities.length;
        var prior = _replayingShot;
        _replayingShot = boss;
        try
        {
            Bullet? bullet;
            if (shot.Kind is BeastShot.Rock or BeastShot.Boulder)
            {
                bool heavy = shot.Kind == BeastShot.Boulder;
                boss.createRock(x, y, shot.Vx, (int)shot.Value, ref heavy);
                bullet = NewBullet<DookuRock>(boss, first);
            }
            else if (shot.Kind == BeastShot.Flame)
            {
                if (boss.head is not { destroyed: false }) return true;
                boss.createFireBall();
                bullet = NewBullet<DookuBFireBall>(boss, first);
                bullet?.initOrigin(x, y);
            }
            else
            {
                if (boss.fireBallInf?.power is not { } strength) return true;
                int power = (int)(Convert.ToDouble(strength, CultureInfo.InvariantCulture) / 3);
                var attack = dc.tool.atk.AttackUtils.Class.createFromMob(boss, power, null);
                var fire = new DookuBFireBall(boss, attack, Math.Atan2(shot.Vy, shot.Vx), shot.Value, 10289152);
                fire.init();
                fire.initOrigin(x, y);
                fire.maxDist = 2040;
                bullet = fire;
            }
            if (bullet != null) (bullet.dx, bullet.dy) = (shot.Vx, shot.Vy);
        }
        finally { _replayingShot = prior; }
        return true;
    }
}
