using dc.cine;
using dc.cine.kf;
using dc.cine.coll;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.tool;
using ModCore.Utilities;
using SeamlessCoop.Mobs.MobsSynchronization;

namespace SeamlessCoop;

internal static partial class EndingSync
{
    private const int GiantCell = 1, King = 2, Observatory = 4;
    internal static int? ReplayBranch;
    private static bool FollowCollector => (_world & Observatory) != 0 && Live is { IsHost: false };
    private static bool KingEnding => (_world & King) != 0;
    private static int _world;
    private static bool _playingInteraction;
    private static readonly HashSet<string> Played = new();
    private sealed record Cue(string Level, int Generation, int Index, string Kind, int Branch, long Until);
    private static readonly List<Cue> Pending = new();

    private static void ResetStory()
    {
        _world = 0;
        ReplayBranch = null;
        Pending.Clear();
        Played.Clear();
    }

    internal static int CaptureBranch(Game game, dc.GameCinematic scene)
    {
        int flags = scene is GiantDeath4 ? GiantCell : 0;
        if (scene is EndCollectorPreSmash) flags |= Observatory;
        if (game.hero?.hasSkin("king".AsHaxeString(), null) == true) flags |= King;
        return flags;
    }

    internal static void BeginFinale(int branch)
    {
        Started = true;
        _world = branch;
    }

    private static void InstallStory()
    {
        InstallGiantRewards();
        // Scope the presentation override to the native decision. Neither
        // BossRune5 nor the host's skin is added to the guest's inventory.
        Hook_ItemMetaManager.hasPermanentItem += (orig, meta, key) =>
            ReplayBranch is { } flags && key?.ToString() == "BossRune5"
                ? (flags & GiantCell) == 0 : orig(meta, key!);
        Hook_Inventory.hasAspect += (orig, inventory) =>
            ReplayBranch is { } flags && (flags & GiantCell) != 0 ? false : orig(inventory);

        // These two constructors are terminal, fire-and-forget choices in the
        // collector's callback. Switch only the movie, not the costume check
        // that awards KingWhite or any other equipment/achievement conditions.
        Hook__SmashCinem.__constructor__ += (orig, cine, king, end) =>
            orig(cine, FollowCollector ? KingEnding : king, end);
        Hook__EndCollectorPostSmash.__constructor__ += (orig, cine) =>
        {
            if (FollowCollector && KingEnding) _ = new EndCollectorPostSmashKS();
            else orig(cine);
        };
        Hook__EndCollectorPostSmashKS.__constructor__ += (orig, cine) =>
        {
            if (FollowCollector && !KingEnding) _ = new EndCollectorPostSmash();
            else orig(cine);
        };
        Hook_Throne.onActivate += (orig, throne, hero, longPress) =>
        {
            if (StartInteraction("throne")) orig(throne, hero, longPress);
        };
        Hook_Throne.onActivateHomunculus += (orig, throne, head) =>
        {
            if (StartInteraction("possess")) orig(throne, head);
        };
        Hook__HomunculusFountainExit.__constructor__ += (orig, cine) =>
        {
            if (StartInteraction("fountain")) orig(cine);
        };
        Hook__LighthousePipeExit.__constructor__ += (orig, cine) =>
        {
            if (StartInteraction("pipe")) orig(cine);
        };
    }

    private static bool StartInteraction(string kind)
    {
        if (_playingInteraction || Live is not { HasRemote: true } net) return true;
        if (!net.IsHost)
        {
            MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage("由房主带领队伍进入结局。", 4, 1);
            return false;
        }
        var game = Game.Class.ME;
        if (game?.curLevel?.map?.id == null || !Played.Add(kind)) return false;
        if (kind != "possess") Started = true;
        net.SendStory(game.curLevel.map.id.ToString(), 0, 0, kind, 0);
        return true;
    }

    internal static void ReceiveStory(NetNode net, string level, int generation, int index, string kind, int branch)
    {
        if (net.IsHost || Pending.Count >= 32 || Pending.Exists(c => c.Generation == generation &&
            c.Index == index && c.Kind == kind && c.Level == level)) return;
        Pending.Add(new Cue(level, generation, index, kind, branch, Environment.TickCount64 + 120000));
        TickStory(net);
    }

    private static void TickStory(NetNode net)
    {
        if (net.IsHost || Pending.Count == 0 || WorldSync.IsMainLevelTransitionActive) return;
        var game = Game.Class.ME;
        if (game?.curLevel?.map?.id == null || game.hero == null) return;
        for (int i = 0; i < Pending.Count;)
        {
            var cue = Pending[i];
            bool sameLevel = cue.Level == game.curLevel.map.id.ToString();
            // A teammate can take as long as they want with the dialogue
            // after the credits. Keep the exit cue until their own scene ends.
            if ((!sameLevel || cue.Generation != 0) && Environment.TickCount64 > cue.Until)
            {
                Pending.RemoveAt(i);
                continue;
            }
            if (!sameLevel) { i++; continue; }
            if (cue.Generation != 0
                ? MobsSynchronization.ReplayOutro(net, cue.Generation, cue.Index, cue.Kind, cue.Branch)
                : PlayInteraction(game, net, cue.Kind))
                Pending.RemoveAt(i);
            else i++;
        }
    }

    private static bool PlayInteraction(Game game, NetNode net, string kind)
    {
        if (Played.Contains(kind)) return true;
        if (game.curCine is { destroyed: false } && !WorldSync.IsLocalPlayerDowned()) return false;
        var level = game.curLevel;
        Throne? throne = null;
        Homunculus? head = null;
        dc.Entity? target = null;
        for (int i = 0; i < level.entities.length; i++)
        {
            if (level.entities.getDyn(i) is not dc.Entity { destroyed: false } entity) continue;
            if (entity is Throne t && kind is "possess" or "throne") target = throne = t;
            if (entity is HomonFountain && kind == "fountain") target = entity;
            if (entity is TopLighthouseGetAway && kind == "pipe") target = entity;
            if (entity is Homunculus hom) head = hom;
        }
        if (target == null) return false;
        WorldSync.AllowVictoryControls(null, net);
        _playingInteraction = true;
        try
        {
            if (kind != "possess") Started = true;
            Played.Add(kind);
            if (kind == "throne") throne!.onActivate(game.hero, false);
            else
            {
                if (head == null)
                {
                    head = new Homunculus(level, target.cx, target.cy, true, false, null!);
                    head.init();
                }
                if (kind == "possess") throne!.onActivateHomunculus(head);
                else if (kind == "fountain") _ = new HomunculusFountainExit();
                else if (kind == "pipe") _ = new LighthousePipeExit();
            }
            WorldSync.Instance?.Logger.Information("[Ending] received host choice {Choice}", kind);
        }
        finally { _playingInteraction = false; }
        return true;
    }
}
