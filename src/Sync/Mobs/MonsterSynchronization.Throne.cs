using dc.en.gr;
using dc.en.inter;
using dc.en.mob.boss;
using dc.tool.atk;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string ThroneBanner = "@throne:banner:";
    // Shared damage reports already address a breakable by owner, room,
    // generation and id. Reserve a separate id range for the Hand's flags.
    private const int BannerId = 1 << 30;
    private const int BannerFuse = 132120576;
    private sealed class Banner(int id, KingsHandBomb entity)
    {
        internal readonly int Id = id;
        internal readonly KingsHandBomb Entity = entity;
        internal readonly Dictionary<int, int> LastHit = new();
        internal int Life = entity.life;
        internal long WaitUntil;
    }

    private static readonly BossStateTable<KingsHand, List<Banner>> Banners = new();

    private static bool IsThroneCast(string id) => id is "castMegaBomb" or "grenade";

    // Only the entities created synchronously by this particular release.
    // The previous pair of grenades may still be in the air.
    private static int SyncThroneCast(KingsHand boss, string id, int start, int sequence, int? pattern)
    {
        if (boss.destroyed || boss._level?.entities is not { } list || start < 0 || start >= list.length)
            return 0;
        if (id == "grenade")
        {
            if (start + 1 >= list.length || list.getDyn(start) is not BossGrenade first ||
                list.getDyn(start + 1) is not BossGrenade second) return 0;
            if (pattern.HasValue)
            {
                if (ThroneVolley.TryDecode(pattern, out var shot) && shot.X < boss._level.map.wid &&
                    shot.Y < boss._level.map.hei && shot.SideX >= 0 && shot.SideX < boss._level.map.wid)
                {
                    // Native throwUsingFakePhysics only sets target, speed and
                    // curve on the existing grenade. Preserve trigger and fuse.
                    first.throwUsingFakePhysics(shot.X, shot.Y);
                    second.throwUsingFakePhysics(shot.SideX, shot.SideY);
                }
                return 0;
            }
            if (first.target is not { } a || second.target is not { } b) return 0;
            return new ThroneVolley((int)(a.x / MobFoot.Cell), (int)(a.y / MobFoot.Cell),
                b.x / MobFoot.Cell - .5, (int)(b.y / MobFoot.Cell)).Encode();
        }

        if (sequence is <= 0 or > 0x7ffffff || boss.playZone is not { } zone || list.length - start > 5) return 0;
        var flags = Banners.GetOrCreateValue(boss);
        flags.RemoveAll(f => f.Entity.destroyed);
        int packed = 0;
        for (int i = start; i < list.length; i++)
        {
            if (list.getDyn(i) is not KingsHandBomb { destroyed: false } flag) continue;
            int index = i - start;
            if (pattern is int cells)
            {
                int offset = ((cells >> (6 * index)) & 63) - 1;
                if (offset < 0 || offset >= zone.wid) continue;
                flag.setPosCase(zone.left + offset, flag.cy, .5, flag.yr);
            }
            else
            {
                int offset = flag.cx - zone.left;
                if (offset is < 0 or >= 63) continue;
                packed |= (offset + 1) << (6 * index);
            }
            flags.Add(new Banner(BannerId | (sequence << 3) | index, flag));
        }
        return packed;
    }

    private static Banner? FindBanner(KingsHand owner, KingsHandBomb flag)
    {
        if (!Banners.TryGetValue(owner, out var flags)) return null;
        foreach (var link in flags)
            if (WorldSync.SameRuntimeObject(link.Entity, flag)) return link;
        return null;
    }

    private static void SendBanner(KingsHand owner, Banner flag, int state)
    {
        if (owner is { destroyed: false, ready: true, life: > 0 } && !OwnsOutro(owner))
            TrySendHostMobAttack(owner, ThroneBanner + flag.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                false, state);
    }

    private static void InstallThroneBanners()
    {
        Hook_KingsHandBomb.fixedUpdate += (orig, flag) =>
        {
            if (WorldSession is { } net && flag._level?.boss is KingsHand { destroyed: false, life: > 0 } boss &&
                FindBanner(boss, flag) is { } link)
            {
                if (net.IsHost && flag.life > 0 && link.Life != flag.life)
                {
                    link.Life = flag.life;
                    SendBanner(boss, link, flag.life + 2);
                }
                else if (!net.IsHost &&
                    flag.cd?.fastCheck?.get(BannerFuse) is dc.tool._Cooldown.CdInst { frames: < 4 } fuse)
                {
                    // A guest's timer may end just before a teammate's last
                    // hit arrives. Defer briefly to the host's actual outcome.
                    long now = Environment.TickCount64;
                    if (link.WaitUntil == 0) link.WaitUntil = now + 1200;
                    if (now < link.WaitUntil) fuse.frames = 4;
                }
            }
            orig(flag);
        };
        Hook_KingsHandBomb.onDie += (orig, flag) =>
        {
            if (WorldSession is { IsHost: true } && flag._level?.boss is KingsHand boss &&
                FindBanner(boss, flag) is { } link)
                // Native fixedUpdate invokes onTrigger and then kill only
                // when the fuse has expired. A lethal hit instead removes HP.
                SendBanner(boss, link, flag.life > 0 && flag.cd?.fastCheck?.exists(BannerFuse) == false ? 2 : 1);
            orig(flag);
        };
    }

    private static bool ReportBannerHit(KingsHandBomb flag, AttackData attack)
    {
        if (WorldSession is not { IsHost: false } net || flag._level?.boss is not KingsHand boss ||
            FindBanner(boss, flag) is not { } link) return false;
        if (flag.destroyed || flag.life <= 0 || attack == null || !IsDamageFromLocalPlayer(attack) ||
            !IsInHeroRoom(boss) || !TryGetCurrentLevelIdentityToken(out int generation) ||
            !TryGetMobSyncId(boss, out int owner) || IsSyncQuiescedForTransition()) return true;
        double damage = attack.finalDmg;
        int room = MobRoom(flag._level);
        if (room < 0 || damage <= 0 || !double.IsFinite(damage)) return true;
        net.SendPylonHit(new(net.id, generation, room, owner, link.Id, ++NextPylonHit, damage));
        flag.onDamage(attack);
        return true;
    }

    private static void ApplyBannerHit(PylonHit hit, int generation)
    {
        KingsHand? boss;
        lock (Sync) boss = ResolveTrackedMobBySyncIdLocked(hit.Owner) as KingsHand;
        if (boss is not { ready: true, destroyed: false, life: > 0 } || OwnsOutro(boss) ||
            !Banners.TryGetValue(boss, out var flags) || WorldSync.me is not { destroyed: false } hero) return;
        foreach (var link in flags)
        {
            var flag = link.Entity;
            if (flag.destroyed || flag.life <= 0 ||
                !hit.Targets(generation, MobRoom(flag._level), hit.Owner, link.Id) ||
                hit.Sequence <= link.LastHit.GetValueOrDefault(hit.Sender)) continue;
            link.LastHit[hit.Sender] = hit.Sequence;
            AttackUtils.Class.createFromHeroAndHit(hero, Math.Clamp(hit.Damage, 1d, Math.Max(1, flag.maxLife) * 8d), null, flag);
            return;
        }
    }

    private static void ReceiveBanner(KingsHand boss, NetNode.MobAttack cue)
    {
        if (!Banners.TryGetValue(boss, out var flags) || cue.Data is not int state || state < 1 ||
            !int.TryParse(cue.SkillId.AsSpan(ThroneBanner.Length), out int id)) return;
        foreach (var link in flags)
        {
            var flag = link.Entity;
            if (link.Id != id || flag.destroyed || flag.life <= 0) continue;
            if (state > 2) flag.life = Math.Min(flag.life, state - 2);
            else
            {
                if (state == 2) flag.onTrigger?.Invoke();
                if (!flag.destroyed) flag.kill();
            }
            return;
        }
    }
}
