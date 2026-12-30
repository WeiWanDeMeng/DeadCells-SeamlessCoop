using dc.en.mob.boss;
using dc.tool._Cooldown;
using ModCore.Utilities;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string KeeperSword = "@keeper:sword";
    private const int AimedSword = 1788870656;
    private const int RandomSword = 1790967808;

    private static void InstallSwordRain()
    {
        Hook_TimeKeeper.fixedUpdate += (orig, keeper) =>
        {
            // fixedUpdate rolls two independent timers after the radius
            // attack. Only inhibit the rolls, never the radius or movement.
            if (keeper is { bossLevel: 3, ready: true, destroyed: false, life: > 0 } &&
                WorldSession is { } net && keeper.cd?.fastCheck != null)
            {
                if (!net.IsHost)
                {
                    HoldSwordRoll(keeper, AimedSword, 60);
                    HoldSwordRoll(keeper, RandomSword, 60);
                }
                else if (keeper.nemesisTarget == null)
                {
                    // This branch reads the target cell without a null check.
                    HoldSwordRoll(keeper, AimedSword, 2);
                }
            }
            orig(keeper);
        };
        Hook_TimeKeeperSword.init += (orig, sword) =>
        {
            orig(sword);
            if (WorldSession is { IsHost: true, HasRemote: true } && !sword.destroyed &&
                sword.be is { destroyed: false, isBeaten: false, bossLevel: 3 } keeper)
                TrySendHostMobAttack(keeper, KeeperSword, false, SkillCell(sword.cx, sword.cy));
        };
    }

    private static void HoldSwordRoll(TimeKeeper keeper, int key, int frames)
    {
        var cd = keeper.cd;
        if (cd.fastCheck.exists(key)) return;
        var timer = new CdInst(key, frames);
        cd.fastCheck.set(key, timer);
        cd.cdList.push(timer);
    }

    private static void ReceiveKeeperSword(TimeKeeper keeper, NetNode.MobAttack cue)
    {
        if (!keeper.ready || keeper.bossLevel != 3 || keeper.isBeaten || keeper.life <= 0 ||
            !IsInHeroRoom(keeper) || !DoesLevelMatchCurrentIdentityLocked(keeper._level) ||
            !ReadSkillCell(keeper, cue.Data, out int x, out int y)) return;
        var sword = new TimeKeeperSword(keeper, keeper._level, x, y);
        sword.init();
        if (keeper.getOldSkillInfos("swordRain".AsHaxeString())?.sfxRelease is { } path)
            keeper._level.lAudio?.playEventOn(dc.hxd.Res.Class.load(path).toSound(), sword, null, null, null);
    }
}
