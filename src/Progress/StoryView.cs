using dc.cine;
using dc.cine.coll;
using dc.cine.queen;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.tool;
using ModCore.Utilities;

namespace SeamlessCoop;

// Only the synchronous selection of a scene sees the host's pre-run history.
// Death rewards, profile sampling and gameplay retain the local player's data.
internal static class StoryView
{
    private static readonly string[] Flags =
    [
        "kingKilled", "kickedBackByBerserk", "collectorKilled", "collectorMet",
        "metHotK", "queenMetKing", "queenMetNormal", "hasSeenDookuCine",
        "giantKilled", "killedDookuBeast", "metGardener"
    ];
    private const int King = 1 << 11, Ritual = 1 << 12;
    internal const int All = (Ritual << 1) - 1;
    internal static bool Projecting { get; private set; }
    private static int _scene;

    internal static int Capture(dc.User user)
    {
        int flags = 0;
        var counters = user.story.counters;
        for (int i = 0; i < Flags.Length; i++)
        {
            var key = Flags[i].AsHaxeString();
            if (counters.exists(key) && counters.get(key)?.ToString() == "1") flags |= 1 << i;
        }
        if ((user.story.getNpcProgress(new dc.NpcId.TickPriest()) ?? 0) > 0) flags |= Ritual;
        return flags;
    }

    internal static int WithHero(int flags, Hero hero) => hero.hasSkin("king".AsHaxeString(), null)
        ? flags | King : flags & ~King;

    internal static bool AsKing(Hero hero) => hero.hasSkin("king".AsHaxeString(), null);

    internal static bool TickRitual(int local) => SharedProgress.HostSceneFlags is { } flags
        ? (flags & Ritual) != 0 : local > 0;

    internal static void Install()
    {
        Hook_Throne.kingIsDead += (orig, throne) =>
            SharedProgress.HostSceneFlags is { } bits && !EndingSync.Started
                ? (bits & 1) != 0 : orig(throne);
        Hook_Throne.initGfx += (orig, throne) => ForScene(() => orig(throne));
        Hook__EnterRoomQueenBoss.__constructor__ += (orig, cine) => ForScene(() => orig(cine));
        Hook__QueenDefeated.__constructor__ += (orig, cine, queen, cb) => ForScene(() => orig(cine, queen, cb));
        Hook__MeetCollectorEnd.__constructor__ += (orig, cine, cb) =>
            ForScene(() => orig(cine, cb), Game.Class.ME?.hero);
        Hook__EnterDookuBossRoom.__constructor__ += (orig, cine, hero) => ForScene(() => orig(cine, hero));
        Hook_StoryManager.getNpcProgress += (orig, story, id) =>
            Projecting && id is dc.NpcId.TickPriest ? ((_scene & Ritual) != 0 ? 1 : 0) : orig(story, id);
        Hook_Hero.hasSkin += (orig, hero, model, item) =>
            Projecting && model?.ToString() == "king" && item == null ? (_scene & King) != 0 :
                orig(hero, model!, item!);
    }

    internal static void ForScene(Action native, Hero? personalActor = null)
    {
        if (Projecting || SharedProgress.HostSceneFlags is not { } flags ||
            Game.Class.ME?.user?.story?.counters is not { } counters)
        {
            native();
            return;
        }
        // A shared history can select the first meeting while its dialogue
        // still addresses the body standing in front of the Collector.
        _scene = personalActor == null ? flags : WithHero(flags, personalActor);
        Projecting = true;
        var restore = new List<(dc.String Key, object? Value, bool Existed)>();
        try
        {
            for (int i = 0; i < Flags.Length; i++)
            {
                var key = Flags[i].AsHaxeString();
                bool exists = counters.exists(key);
                object? value = exists ? counters.get(key) : null;
                bool expected = (flags & (1 << i)) != 0;
                if (expected == (value?.ToString() == "1")) continue;
                restore.Add((key, value, exists));
                if (expected) counters.set(key, 1);
                else counters.remove(key);
            }
            native();
        }
        finally
        {
            try
            {
                foreach (var (key, value, existed) in restore)
                    if (existed) counters.set(key, value!);
                    else counters.remove(key);
            }
            finally { Projecting = false; }
        }
    }
}
