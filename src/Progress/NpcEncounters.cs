using dc.en.inter.npc;
using dc.level.lore;
using dc.pr;
using dc.tool;

namespace SeamlessCoop;

// The host sends the NPC list with the room. In these rooms the presence of
// the actor uniquely identifies the encounter, even when saves disagree.
internal readonly record struct NpcMeeting(bool Alucard, int Initial)
{
    internal static NpcMeeting? InRoom(bool alucard, string? level) => (alucard, level) switch
    {
        (true, "PurpleGarden") => new(true, 0),
        (true, "DeathArena") => new(true, 1),
        (false, "PrisonStart") => new(false, 0),
        (false, "DookuCastle" or "DookuCastleHard") => new(false, 1),
        (false, "DookuArena") => new(false, 2),
        _ => null
    };

    internal int Completed => Initial + 1;
    internal int SavedAfterCompletion(int saved) => Math.Max(saved, Completed);
}

internal static class NpcEncounters
{
    private static bool InParty => LobbySession.NetRef is { IsAlive: true, HasRemote: true };

    private readonly record struct View(StoryManager Story, NpcMeeting Meeting, bool Completing)
    {
        internal int Stage => Completing ? Meeting.Completed : Meeting.Initial;
        internal bool Matches(StoryManager story, dc.NpcId id) =>
            id?.Index == (Meeting.Alucard ? dc.NpcId.Indexes.AlucardNpc : dc.NpcId.Indexes.RichterNpc) &&
            WorldSync.SameRuntimeObject(Story, story);
    }

    [ThreadStatic] private static View? _view;

    // Only the native constructor/init or completion callback sees this
    // stage. Do not lower the save or expose a borrowed stage to the journal.
    private readonly ref struct Scene
    {
        private readonly View? _previous;

        internal Scene(Level? level, bool alucard, bool completing = false)
        {
            _previous = _view;
            _view = InParty && level?.game?.user?.story is { } story &&
                    NpcMeeting.InRoom(alucard, level.map?.id?.ToString()) is { } meeting
                ? new View(story, meeting, completing)
                : null;
        }

        public void Dispose() => _view = _previous;
    }

    internal static void Install()
    {
        Hook_StoryManager.getNpcProgress += (orig, story, id) =>
            _view is { } view && view.Matches(story, id) ? view.Stage : orig(story, id);

        Hook_StoryManager.incNpcProgress += (orig, story, id) =>
        {
            if (_view is not { Completing: true } view || !view.Matches(story, id))
            {
                orig(story, id);
                return;
            }
            // Someone else may already have finished and shared this stage.
            // The original increment would then skip the next encounter.
            _view = null;
            try
            {
                int saved = story.getNpcProgress(id) ?? 0;
                int next = view.Meeting.SavedAfterCompletion(saved);
                if (next != saved) story.setNpcProgress(id, next);
            }
            finally { _view = view; }
        };

        // Alucard reads the stage twice. The constructor disables the lift,
        // then init creates the sleeping NPC and coffin above the floor.
        Hook__AlucardNpc.__constructor__ += (orig, npc, level, room) =>
        {
            using var scene = new Scene(level, true);
            orig(npc, level, room);
        };
        Hook_AlucardNpc.init += (orig, npc) =>
        {
            using var scene = new Scene(npc._level, true);
            orig(npc);
        };
        Hook_AlucardIntroRoom.onCreateExaminable += (orig, lore, id, interaction) =>
        {
            if (!InParty || lore.level?.map?.id?.ToString() != "PurpleGarden" ||
                id?.ToString() != "alucoffin")
                return orig(lore, id, interaction);
            // The very same room can also be generated for just the shield.
            // Only the encounter has an actor for wakeAlucard to lower by 3 cells.
            if (lore.r?.npcs is not { } actors) return false;
            for (int i = 0; i < actors.length; i++)
                if (actors.getDyn(i) is dc.NpcId npc && npc.Index == dc.NpcId.Indexes.AlucardNpc)
                    return true;
            return false;
        };
        Hook_AlucardNpc.onEndCine += (orig, npc, popup) =>
        {
            using var scene = new Scene(npc._level, true, completing: true);
            orig(npc, popup);
        };

        // Richter selects his greeting by progress alone, including the
        // rescue script that requires the cage sprite in Dracula's castle.
        Hook__RichterNpc.__constructor__ += (orig, npc, level, room) =>
        {
            using var scene = new Scene(level, false);
            orig(npc, level, room);
        };
        Hook_RichterNpc.onEndCine += (orig, npc) =>
        {
            using var scene = new Scene(npc._level, false, completing: true);
            orig(npc);
        };
    }
}
