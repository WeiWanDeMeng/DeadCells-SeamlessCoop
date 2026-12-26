using dc.cine;
using dc.cine.kf;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.tool;
using ModCore.Utilities;
using SeamlessCoop.Mobs.MobsSynchronization;

namespace SeamlessCoop;

internal static partial class EndingSync
{
    private const int GiantCell = 1;
    internal static int? ReplayBranch;
    private static bool _playingInteraction;
    private static int _votedExit;
    internal static bool ExitStarted { get; private set; }
    private static readonly HashSet<string> Played = new();
    private sealed record Cue(string Level, int Generation, int Index, string Kind, int Branch, long Until);
    private static readonly List<Cue> Pending = new();

    private static void ResetStory()
    {
        _votedExit = 0;
        ExitStarted = false;
        ReplayBranch = null;
        Pending.Clear();
        Played.Clear();
    }

    // Only the Giant's world event needs a shared branch. The Collector's
    // King movie itself unlocks KingDefault and writes the local save.
    internal static int CaptureBranch(dc.GameCinematic scene) => scene is GiantDeath4 ? GiantCell : 0;

    internal static void BeginFinale() => Started = true;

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

        Hook_Throne.onActivate += (orig, throne, hero, longPress) =>
        {
            if (StartInteraction("throne")) orig(throne, hero, longPress);
        };
        Hook_Throne.onActivateHomunculus += (orig, throne, head) =>
        {
            if (StartInteraction("possess")) orig(throne, head);
        };
        // Both interactives check for a blocked passage inside onActivateHomunculus.
        // Only a successful interaction reaches this fire-and-forget constructor.
        Hook__HomunculusFountainExit.__constructor__ += (orig, cine) =>
        {
            if (ApproveExit(RunVotes.Sewer)) orig(cine);
        };
        Hook__LighthousePipeExit.__constructor__ += (orig, cine) =>
        {
            if (ApproveExit(RunVotes.Pipe)) orig(cine);
        };
    }

    private static bool ApproveExit(int kind)
    {
        if (Live is not { } net) return true;
        if (ExitStarted || WorldSync.PartyDefeatActive) return false;
        if (_votedExit == 0)
        {
            if (net.IsHost && !net.HasRemote) return true;
            RunVotes.Vote(net, kind);
            _votedExit = kind;
            return false;
        }
        if (_votedExit != kind) return false;
        if (!RunVotes.Passed(kind))
        {
            RunVotes.ShowExitProgress(kind, RunVotes.Progress(kind), voted: true, pass: false);
            return false;
        }
        Started = ExitStarted = true;
        WorldSync.HideTeammatesForExit();
        return true;
    }

    private static void TickExit()
    {
        if (_votedExit == 0 || ExitStarted || !RunVotes.Passed(_votedExit) ||
            WorldSync.IsMainLevelTransitionActive) return;
        var game = Game.Class.ME;
        if (game?.curLevel is not { } level || game.hero == null ||
            game.curCine is { destroyed: false }) return;

        // The original constructors read index zero in BOTH native class lists.
        // A vote can outlive a normal detachable head if the player recalls it.
        var exitIds = _votedExit == RunVotes.Sewer ? HomonFountain.Class.__eclids : TopLighthouseGetAway.Class.__eclids;
        if (WorldSync.EntityBucket(level, exitIds) is not { length: > 0 } exits ||
            exits.getDyn(0) is not dc.Entity { destroyed: false } exit ||
            WorldSync.EntityBucket(level, Homunculus.Class.__eclids) is not { } heads) return;
        if (heads.length > 0)
        {
            if (heads.getDyn(0) is not Homunculus { destroyed: false }) return;
        }
        else
        {
            // Local film prop only. Never takes over the controller.
            new Homunculus(level, exit.cx, exit.cy, true, false, null!).init();
            return;
        }
        if (_votedExit == RunVotes.Sewer) _ = new HomunculusFountainExit();
        else _ = new LighthousePipeExit();
    }

    private static bool StartInteraction(string kind)
    {
        if (_playingInteraction || Live is not { HasRemote: true } net) return true;
        if (!net.IsHost)
        {
            MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(Tr.Of("由房主带领队伍进入结局。", "The host leads the party into the ending.", "В концовку команду ведет хост."), 4, 1);
            return false;
        }
        var game = Game.Class.ME;
        if (game?.curLevel?.map?.id == null || !Played.Add(kind)) return false;
        if (kind != "possess") Started = true;
        net.SendStory(game.curLevel.map.id.ToString(), 0, 0, kind, 0);
        return true;
    }

    // On the following run the ordinary ending can send the whole world
    // back to the Clock Room. Vanilla checks the local King unlock twice.
    // Replay only the host's actual trip, without borrowing that unlock.
    internal static bool HandleClockTrigger(string? id, HiddenTrigger marker, Hero hero,
        Hook_HiddenTrigger.orig_trigger native)
    {
        if (id is not ("checkGlitchNeeded" or "roomBerserk") ||
            Live is not { HasRemote: true } net || hero._level?.game is not { } game ||
            game.isTraining() || game.isBossRush()) return false;
        if (id == "roomBerserk")
        {
            if (net.IsHost || !Played.Contains("clock") || hero._level.map.id.ToString() != "TopClockTower")
                return false;
            if (!marker.used && !game.hasCinematic() && Played.Add("clockRoom"))
            {
                _ = new EnterTimeKeeperRoomFirst(hero);
                marker.used = true;
            }
            return true;
        }
        if (!net.IsHost) { marker.used = true; return true; }
        native(marker, hero);
        if (game.curCine is GotoClockTower && Played.Add("clock"))
            net.SendStory(hero._level.map.id.ToString(), 0, 0, "clock", 0);
        return true;
    }

    internal static void ReceiveStory(NetNode net, string level, int generation, int index, string kind, int branch)
    {
        if (net.IsHost || (generation == 0 && kind is not ("throne" or "possess" or "clock")) ||
            Pending.Count >= 32 || Pending.Exists(c => c.Generation == generation &&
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
            // Keep same-level throne choices until the local dialogue ends.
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
        if (kind == "clock")
        {
            WorldSync.AllowVictoryControls(null, net);
            Played.Add(kind);
            _ = new GotoClockTower(game.hero);
            return true;
        }
        var level = game.curLevel;
        Throne? throne = null;
        Homunculus? head = null;
        for (int i = 0; i < level.entities.length; i++)
        {
            if (level.entities.getDyn(i) is not dc.Entity { destroyed: false } entity) continue;
            if (entity is Throne t) throne = t;
            if (entity is Homunculus hom) head = hom;
        }
        if (throne == null) return false;
        WorldSync.AllowVictoryControls(null, net);
        _playingInteraction = true;
        try
        {
            if (kind != "possess") Started = true;
            Played.Add(kind);
            if (kind == "throne") throne.onActivate(game.hero, false);
            else
            {
                if (head == null)
                {
                    head = new Homunculus(level, throne.cx, throne.cy, true, false, null!);
                    head.init();
                }
                throne.onActivateHomunculus(head);
            }
            WorldSync.Instance?.Logger.Information("[Ending] received host choice {Choice}", kind);
        }
        finally { _playingInteraction = false; }
        return true;
    }
}
