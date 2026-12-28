using System.Text.Json;
using System.Reflection;
using SeamlessCoop.PortableCore;
using Steamworks;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

[CollectionDefinition("Rejoin transport", DisableParallelization = true)]
public sealed class ReturnTransportCollection { }

[Collection("Rejoin transport")]
public sealed class RunResumeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("coop-resume-").FullName;
    private readonly RunStamp _stamp = new(Guid.NewGuid(), 7, 2, 12345);
    private readonly Guid _world = Guid.NewGuid();
    private string FileName => Path.Combine(_folder, "user_1.resume");

    private RunCopy Make(long time, bool host = false)
    {
        var point = Guid.NewGuid();
        var launch = new RunLaunchDescriptor(_stamp.Session, 7, 3, BuildInfo.NetworkProtocolVersion,
            12345, "normal", "PrisonStart", 42.5, 2, 2, false, 0, 1, 0, 0, 0, "", "", 0, "PrisonStart");
        RunMember guest = new(202, 1, 2, point);
        RunMember[] party = host ? [new(101, 1, 1, point), guest, new(303, 5, 3, point)] : [guest];
        var image = new RunImage(_stamp, point, 101, host ? 101UL : 202UL, 1, "PrisonStart", 42,
            launch, party, false, 2, false, time) { Incarnation = _world, MobBindings = [28, 100, 8, 130, 18] };
        return new(image, new byte[300]);
    }

    private ResumeNotice Request(Guid point, bool rejoin = false) =>
        new(ResumeOp.Check, _stamp, Guid.NewGuid()) { Point = point, Slot = 1, Host = 101, Rejoin = rejoin, Incarnation = _world };

    [Fact]
    public void RejoiningAfterTheHandRevivesOnlyThoseWhoMissedTheVictory()
    {
        var guest = Make(100).Image with { Level = "Throne", Downed = true, Encounter = "roomKingsHand" };
        var go = new ResumeNotice(ResumeOp.Go, _stamp, Guid.NewGuid())
            { Level = "Throne", Map = 42, Encounter = "!roomKingsHandAsKing" };
        Assert.True(guest.MissedThroneVictory(go));
        Assert.False(guest.ArrivesDowned(go with { Kind = ResumeOp.Check }));
        Assert.False(guest.ArrivesDowned(go));
        Assert.True(guest.ArrivesDowned(go with { Encounter = "roomKingsHand" }));
        Assert.True((guest with { Encounter = "!roomKingsHand" }).ArrivesDowned(go));
        Assert.True(guest.MissedThroneVictory(go with { Encounter = "!roomKingsHand" }));
        Assert.False(guest.MissedThroneVictory(go with { Encounter = "roomKingsHand" }));
        Assert.False(guest.MissedThroneVictory(go with { Map = 23 }));
        Assert.False((guest with { Encounter = "!roomKingsHand" }).MissedThroneVictory(go));
        var later = new RunCharacter(42, 0, 24, 48, true, 1, 100, 0, 0, 0, 0, 0, 0, 1, 32, [1], [])
            { ThroneCleared = true };
        Assert.False((guest with { Character = later }).MissedThroneVictory(go));
    }

    [Fact]
    public void OnlyTheConfirmedVictoryForThatArenaCanLiftItsBossLock()
    {
        (string level, string victory)[] pairs =
        [
            ("Bridge", "!roomBehemoth"), ("TopClockTower", "!roomBerserk"),
            ("BeholderPit", "!roomBeholder"), ("DeathArena", "!roomDeath"),
            ("Giant", "!roomGiant"), ("SwampHeart", "!roomMamaTick"),
            ("GardenerStage", "!roomGardenerBoss")
        ];
        foreach (var (level, victory) in pairs)
        {
            Assert.True(EncounterRules.ClearedBossDoors(level, victory));
            Assert.False(EncounterRules.ClearedBossDoors(level, victory[1..]));
            Assert.False(EncounterRules.ClearedBossDoors("BossRushZone", victory));
            Assert.False(EncounterRules.ClearedBossDoors("Castle", victory));
            Assert.False(EncounterRules.ClearedBossDoors("Throne", victory));
            foreach (var other in pairs.Where(t => t.level != level))
                Assert.False(EncounterRules.ClearedBossDoors(level, other.victory));
        }
    }

    [Fact]
    public void OnlyThroneReconciliationCanRestoreASummonWave()
    {
        var note = new ResumeNotice(ResumeOp.CatchUp, _stamp, Guid.NewGuid())
            { Level = "Throne", Map = 42, HandWave = 0 };
        Assert.True(note.Allowed(false));
        Assert.True((note with { HandWave = 1 }).Allowed(false));
        Assert.False((note with { HandWave = 2 }).Allowed(false));
        Assert.False((note with { HandWave = -1 }).Allowed(false));
        Assert.False((note with { Level = "Giant" }).Allowed(false));
        Assert.False((note with { Kind = ResumeOp.Loaded }).Allowed(true));
        Assert.False((note with { Kind = ResumeOp.Go }).Allowed(false));
    }

    [Fact]
    public void OnlyTheGiantHostCanResumeTheRemainingEyeWindow()
    {
        var window = new GiantWindow(false, 52, 2.125, true);
        var host = Make(1, true).Image with { Level = "Giant", Giant = window };
        Assert.True(host.ValidFor(101, 1));
        Assert.Equal(window, JsonSerializer.Deserialize<RunImage>(JsonSerializer.Serialize(host))!.Giant);
        Assert.False((host with { Level = "Throne" }).ValidFor(101, 1));
        Assert.False((Make(1).Image with { Level = "Giant", Giant = window }).ValidFor(202, 1));
        Assert.False((window with { Remaining = 4.01 }).Valid);
        Assert.False((window with { Remaining = 0 }).Valid);
        Assert.False((window with { X = 1 }).Valid);
    }

    [Fact]
    public void APortalCarriesADownedMemberButChangingRoomsDoesNot()
    {
        var native = Make(1).Image with { Downed = true, Body = new(78, 500, 700) };
        Assert.True(native.SameSide(native.Map, 0));
        Assert.False(native.SameSide(native.Map, 108));
        var spectator = native with { Body = new(0, 500, 700, true) };
        Assert.True(spectator.SameSide(native.Map, 108));
        Assert.False(spectator.SameSide(native.Map, 0));
        Assert.False(spectator.SameSide(11, 108));
        var moved = spectator with
        {
            Body = null,
            Character = new(native.Map, 0, 1, 1, true, 1, 100, 0, 0, 0, 0, 0, 0, 0, 32, [1], [])
        };
        Assert.True(moved.SameSide(native.Map, 0));
        Assert.False(moved.SameSide(native.Map, 108));
        var before = native with { ExitSequence = 4 };
        Assert.False(before.SameSide(native.Map, 0, 6));
        Assert.True((before with { Downed = false }).SameSide(native.Map, 0, 6));
        // A player who fell after coming back must still require a rescue.
        var recent = moved with { ExitSequence = 4, Character = moved.Character! with { ExitSequence = 6 } };
        Assert.True(recent.SameSide(native.Map, 0, 6));
        Assert.False(recent.SameSide(native.Map, 0, 8));
    }

    [Fact]
    public void RichterDefeatReturnsWithoutASecondVoteAndOnlyCarriesEarlierBodies()
    {
        var old = Make(1).Image with { Level = "DookuCastleHard", Downed = true, ExitSequence = 7 };
        Assert.True(old.SameSide(old.Map, 0, 8));
        Assert.False(old.SameSide(old.Map, 0, 8, 8));
        Assert.True((old with { ExitSequence = 8 }).SameSide(old.Map, 0, 8, 8));
        Assert.True((old with { Downed = false }).SameSide(old.Map, 0, 8, 8));
        var host = Make(2, true).Image with { Level = old.Level, RichterReturn = 8, ExitSequence = 8 };
        Assert.True(host.ValidFor(101, 1));
        Assert.False((host with { ExitSequence = 7 }).ValidFor(101, 1));
        Assert.False((host with { Level = "PrisonStart" }).ValidFor(101, 1));
        var check = Request(old.Point) with { Level = old.Level, ExitSequence = 8, RichterReturn = 8 };
        Assert.True(check.Allowed(false));
        Assert.True((check with { Kind = ResumeOp.Go }).Allowed(false));
        Assert.False((check with { RichterReturn = 9 }).Allowed(false));
        Assert.False((check with { Level = "RichterCastle" }).Allowed(false));
        Assert.False((check with { Kind = ResumeOp.Ready }).Allowed(true));
    }

    [Fact]
    public void TheChallengeIsNeverAMainDestinationOrASeparateParty()
    {
        var image = Make(1).Image;
        Assert.True((image with { Rift = 90 }).ValidFor(image.Owner, image.Slot));
        Assert.False((image with { Level = "Challenge" }).ValidFor(image.Owner, image.Slot));
        Assert.False((image with { Rift = image.Map }).ValidFor(image.Owner, image.Slot));
        var go = new ResumeNotice(ResumeOp.Go, image.Stamp, Guid.NewGuid())
            { Level = image.Level, Map = image.Map, Rift = 90 };
        Assert.True(go.Allowed(false));
        Assert.False((go with { Kind = ResumeOp.Loaded }).Allowed(true));
        Assert.False((go with { Rift = go.Map }).Allowed(false));
        Assert.False(NativeCheckpoint.OnFloor(0, image.Map, 0));
        Assert.False(NativeCheckpoint.OnFloor(91, image.Map, 90));
        Assert.True(NativeCheckpoint.OnFloor(90, image.Map, 90));
        Assert.True(NativeCheckpoint.OnFloor(image.Map, image.Map, 90));
    }

    [Fact]
    public void GuestCanResolveBothSidesOfAnInterruptedCommit()
    {
        var old = Make(100);
        var pending = Make(200);
        RunFiles.Write(FileName, old);
        RunFiles.Write(FileName + RunFiles.Pending, pending);
        // An acknowledgement is neither a commitment nor permission to
        // silently switch to the newest local file.
        Assert.Equal(old.Image.Point, RunFiles.ForReturn(FileName, 202, 1, Request(old.Image.Point))!.Image.Point);
        Assert.Equal(pending.Image.Point, RunFiles.ForReturn(FileName, 202, 1, Request(pending.Image.Point))!.Image.Point);
        Assert.False(RunFiles.Promote(FileName, 202, 1, _stamp, Guid.NewGuid()));
        Assert.Equal(old.Image.Point, RunFiles.Read(FileName, 202, 1)!.Image.Point);
        Assert.True(RunFiles.Promote(FileName, 202, 1, _stamp, pending.Image.Point));
        Assert.True(RunFiles.Promote(FileName, 202, 1, _stamp, pending.Image.Point));
        Assert.Equal(pending.Image.Point, RunFiles.Read(FileName, 202, 1)!.Image.Point);
        Assert.False(File.Exists(FileName + RunFiles.Pending));
    }

    [Fact]
    public async Task PersonalSaveReportsWriteFailureAndThenPersistsOnlyTheLatestBalance()
    {
        var hero = new RunCharacter(42, 0, 24, 48, false, 80, 100, 0, 0, 1234, 0, 0, 0, 1, 32, [1], []);
        var entry = new RecentHero(202, 101, 1, _stamp, _world, 120, hero);
        var destination = FileName + RunFiles.Recent;
        Directory.CreateDirectory(destination);
        Assert.False(await RunFiles.WriteRecent(FileName, entry));
        Directory.Delete(destination);
        var newer = entry with { Character = hero with { Money = 1111 }, SavedAt = 130 };
        Assert.True(await RunFiles.WriteRecent(FileName, newer));
        Assert.Equal(1111, RunFiles.ReadRecent(FileName)!.Character.Money);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void AnOccupiedSaveCannotResurrectAFinishedRunOrRetireAnotherTeam()
    {
        var ended = Make(120);
        var next = Make(240);
        next = next with { Image = next.Image with { Stamp = _stamp with { Attempt = 3, Seed = 789 } } };
        RunFiles.Write(FileName, ended);
        RunFiles.Write(FileName + RunFiles.Live, ended);
        RunFiles.Write(FileName + RunFiles.Pending, next);
        RunFiles.RecordExchange(FileName, ended);
        using (File.Open(FileName, FileMode.Open, FileAccess.Read, FileShare.None))
            RunFiles.Retire(FileName, 202, 1, _stamp);
        Assert.Null(RunFiles.Read(FileName, 202, 1));
        Assert.Null(RunFiles.Match(FileName, 202, 1, _stamp, ended.Image.Point));
        Assert.False(File.Exists(FileName + RunFiles.Live));
        Assert.Equal(next.Image.Point, RunFiles.Read(FileName + RunFiles.Pending, 202, 1)!.Image.Point);
        Assert.True(RunFiles.Promote(FileName, 202, 1, next.Image.Stamp, next.Image.Point));
        Assert.Equal(next.Image.Point, RunFiles.Read(FileName, 202, 1)!.Image.Point);
        RunFiles.Retire(FileName, 202, 1, _stamp);
        Assert.Empty(Directory.GetFiles(_folder, "*.ended"));
    }

    [Theory]
    [InlineData(false, ".resume")]
    [InlineData(true, ".dat")]
    [InlineData(true, ".resume.recent")]
    [InlineData(false, ".progress.bak")]
    public void FailedSlotChangesKeepTheEntireRun(bool delete, string locked)
    {
        var live = Path.ChangeExtension(FileName, ".dat");
        var old = Make(100);
        RunFiles.Write(FileName, old);
        RunFiles.RecordExchange(FileName, Make(110));
        foreach (var ext in new[] { ".dat", ".progress", ".progress.bak", ".outfit.json", ".coop.json",
                     ".resume.recent", ".resume.loading", ".resume.solo", ".resume.castle", ".resume.next" })
            File.WriteAllBytes(Path.ChangeExtension(live, ext), Guid.NewGuid().ToByteArray());
        var originals = Directory.GetFiles(_folder).ToDictionary(f => f, File.ReadAllBytes);
        string lockedFile = Path.ChangeExtension(live, locked);
        // Platforms allowing rename of an open file use a read-only file.
        if (OperatingSystem.IsWindows())
        {
            using var lease = File.Open(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.ThrowsAny<IOException>(() => RunFiles.ChangeSlot(live, delete ? null : [2, 3, 4], true));
        }
        else
        {
            File.SetAttributes(lockedFile, FileAttributes.ReadOnly);
            try
            {
                Assert.ThrowsAny<IOException>(() => RunFiles.ChangeSlot(live, delete ? null : [2, 3, 4], true));
            }
            finally { File.SetAttributes(lockedFile, FileAttributes.Normal); }
        }
        Assert.Equal(originals.Count, Directory.GetFiles(_folder).Length);
        Assert.Empty(Directory.GetDirectories(_folder));
        foreach (var pair in originals) Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
        Assert.Equal(old.Image.Point, RunFiles.Read(FileName, 202, 1)!.Image.Point);
        RunFiles.ChangeSlot(live, delete ? null : [2, 3, 4], true);
        Assert.Empty(Directory.GetDirectories(_folder));
        Assert.Equal(delete ? live + ".empty" : live, Assert.Single(Directory.GetFiles(_folder)));
        if (!delete) Assert.Equal(new byte[] { 2, 3, 4 }, File.ReadAllBytes(live));
    }

    [Fact]
    public void InterruptedImportRollsBackUntilTheAtomicReplacementThenOnlyCleansUp()
    {
        var live = Path.ChangeExtension(FileName, ".dat");
        string directory = live + ".coop-change";
        string staged = Path.Combine(directory, Path.GetFileName(FileName));
        string pending = Path.Combine(directory, "replacement.pending");
        var before = Make(100);
        RunFiles.Write(FileName, before);
        File.WriteAllBytes(live, [1, 2]);
        File.WriteAllBytes(Path.ChangeExtension(live, ".progress"), [3, 4]);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(pending, [5, 6]);
        File.Move(FileName, staged);
        RunFiles.RecoverSlotChanges(_folder);
        Assert.Equal(before.Image.Point, RunFiles.Read(FileName, 202, 1)!.Image.Point);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(live));
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(pending, [5, 6]);
        File.Move(FileName, staged);
        File.Move(pending, live, true);
        RunFiles.RecoverSlotChanges(_folder);
        Assert.False(Directory.Exists(directory));
        Assert.False(File.Exists(FileName));
        Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(live));
        RunFiles.ChangeSlot(live, [7], clearProgress: false);
        Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(Path.ChangeExtension(live, ".progress")));
    }

    [Fact]
    public void AnEarlyRestartOnlyRetiresTheCurrentAttemptEvenWithAnotherTeamInTheSameSlot()
    {
        var first = Make(100);
        var newer = _stamp with { Attempt = 3, Seed = 54321 };
        var pending = Make(210);
        pending = pending with { Image = pending.Image with { Stamp = newer } };
        RunFiles.Write(FileName, first);
        RunFiles.Write(FileName + RunFiles.Pending, pending);
        RunFiles.Write(FileName + RunFiles.Live, pending);
        RunFiles.RecordExchange(FileName, pending);
        RunFiles.WriteRecent(FileName, new(202, 101, 1, newer, _world, 220,
            new(42, 0, 24, 48, false, 98, 100, 10, 0, 230, 2, 2, 0, 1, 11, [1, 2, 3], [])));
        RunFiles.Retire(FileName, 303, 1, newer);
        RunFiles.Retire(FileName, 202, 4, newer);
        Assert.NotNull(RunFiles.Match(FileName, 202, 1, newer, pending.Image.Point));
        Assert.NotNull(RunFiles.ReadRecent(FileName));
        RunFiles.Retire(FileName, 202, 1, newer);
        Assert.Null(RunFiles.Match(FileName, 202, 1, newer, pending.Image.Point));
        Assert.Null(RunFiles.ReadRecent(FileName));
        Assert.Equal(first.Image.Point, RunFiles.Read(FileName, 202, 1)!.Image.Point);
        RunFiles.Retire(FileName, 202, 1, _stamp);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void ADisconnectTailCannotChangeAnotherSessionOrRecreateAMissingReceipt()
    {
        var old = Make(100);
        var later = Make(200);
        RunFiles.Write(FileName, old);
        RunFiles.Write(FileName + RunFiles.Live, later);
        var request = Request(old.Image.Point, true);
        Assert.Equal(later.Image.Point, RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Point);
        Assert.Equal(old.Image.Point, RunFiles.ForReturn(FileName, 202, 1, request with { Rejoin = false })!.Image.Point);
        Assert.Equal(old.Image.Point, RunFiles.ForReturn(FileName, 202, 1, request with { Incarnation = Guid.NewGuid() })!.Image.Point);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, request with { Point = Guid.NewGuid() }));
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, request with { Stamp = _stamp with { Attempt = 1 } }));
        Assert.Null(RunFiles.ForReturn(FileName, 203, 1, request));
        Assert.Null(RunFiles.ForReturn(FileName, 202, 2, request));
    }

    [Fact]
    public void RichterReturnDoesNotReplaceTheAgreedCastleOrEquipTheMainHero()
    {
        var original = Make(100);
        var gate = original with { Image = original.Image with { Level = "DookuCastleHard", Downed = true, ExitSequence = 7 } };
        var carried = gate with { Image = gate.Image with { Downed = false, ExitSequence = 8, SavedAt = 110 } };
        RunFiles.Write(FileName, gate);
        RunFiles.Write(FileName + RunFiles.Castle, carried);
        var visit = Request(gate.Image.Point, true) with { Level = "RichterCastle", Map = 8923, ExitSequence = 8 };
        var player = new RunCharacter(visit.Map, 2, 72, 48, true, 1, 100, 0, 0, 20, 0, 0, 0, 0, 13, [1], [])
            { Hearts = 7, ExitSequence = 8 };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, player));
        var returning = RunFiles.ForReturn(FileName, 202, 1, visit)!.Image;
        Assert.False(returning.IsDown);
        Assert.Null(returning.Character);
        var go = visit with { Kind = ResumeOp.Go };
        var temp = RunFiles.VisitingHero(FileName, returning, go)!;
        Assert.True(temp.IsDown);
        Assert.Equal(7, temp.Character!.Hearts);
        Assert.False(temp.ValidFor(202, 1));
        Assert.Null(RunFiles.VisitingHero(FileName, returning, go with { Map = 8912 }));
        Assert.Null(RunFiles.VisitingHero(FileName, returning, go with { Level = "DookuCastleHard" }));
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, visit with { ExitSequence = 9 }));
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, visit with { Incarnation = Guid.NewGuid() }));
        Assert.True(RunFiles.ForReturn(FileName, 202, 1, Request(gate.Image.Point))!.Image.IsDown);
        RunFiles.Retire(FileName, 202, 1, _stamp);
        Assert.False(File.Exists(FileName + RunFiles.Castle));
    }

    [Fact]
    public void CastleGuardRosterIsLocalToTheHostAndOnlySealsTravelToGuests()
    {
        var saved = Make(20, true);
        CastleGuardSite[] guards = [new(100, 109, 59), new(130, 113, 59)];
        var image = saved.Image with { Level = "Castle", CastleGuards = guards };
        RunFiles.Write(FileName, saved with { Image = image });
        Assert.Equal(guards, RunFiles.Read(FileName, 101, 1)!.Image.CastleGuards);
        Assert.False((image with { Level = "Throne" }).ValidFor(101, 1));
        Assert.False((image with { CastleGuards = [guards[0], guards[0]] }).ValidFor(101, 1));
        Assert.False((Make(20).Image with { Level = "Castle", CastleGuards = guards }).ValidFor(202, 1));
        var notice = Request(image.Point, true) with
        {
            Kind = ResumeOp.CatchUp, Map = 42, Level = image.Level,
            Castle = [new(8, 102, 59, false), new(32, 85, 35, true)]
        };
        Assert.True(notice.Allowed(false));
        Assert.False(notice.Allowed(true));
        Assert.False((notice with { Kind = ResumeOp.Ready }).Allowed(true));
        Assert.False((notice with { Level = "Bank" }).Allowed(false));
        Assert.False((notice with { Castle = [new(8, 102, 59, false), new(8, 102, 59, true)] }).Allowed(false));
    }

    [Fact]
    public void DraculaCanChangeFormWhileAGuestIsLoadingButOnlyInTheSameArena()
    {
        var phase = new ResumeNotice(ResumeOp.Go, _stamp, _world)
        {
            Level = "DookuArena", Map = 31, Encounter = WorldSync.BeastEncounter
        };
        var read = JsonSerializer.Deserialize<ResumeNotice>(JsonSerializer.Serialize(phase))!;
        Assert.True(read.Allowed(false));
        Assert.True((read with { Kind = ResumeOp.CatchUp }).Allowed(false));
        Assert.False((read with { Kind = ResumeOp.Loaded }).Allowed(true));
        Assert.False((read with { Kind = ResumeOp.Prepare }).Allowed(false));
        Assert.False((read with { Level = "DookuCastleHard" }).Allowed(false));
        Assert.False((read with { Map = 0 }).Allowed(false));
        Assert.False((read with { Rift = 71 }).Allowed(false));
    }

    [Fact]
    public void OnlyTheHostCanConfirmTheCurrentCollectorWaveAfterLoading()
    {
        var wave = new CollectorArena(2, 1, 2, 2, 1, true, 0);
        var reply = Request(Guid.NewGuid(), true) with
            { Kind = ResumeOp.CatchUp, Level = "Observatory", Map = 42, Collector = wave };
        Assert.True(reply.Allowed(false));
        Assert.False(reply.Allowed(true));
        Assert.Equal(wave, JsonSerializer.Deserialize<ResumeNotice>(JsonSerializer.Serialize(reply))!.Collector);
        Assert.False((reply with { Level = "Tower" }).Allowed(false));
        Assert.False((reply with { Kind = ResumeOp.Go }).Allowed(false));
        Assert.False((reply with { Collector = wave with { Second = 0 } }).Allowed(false));
        Assert.False((reply with { Collector = wave with { Phase = 3 } }).Allowed(false));
        Assert.False((reply with { Collector = wave with { Walls = 3 } }).Allowed(false));
        var fire = new CollectorArena(3, 2, 2, 2, 2, false, 3);
        Assert.True((reply with { Collector = fire }).Allowed(false));
        Assert.False((reply with { Collector = fire with { Walls = 4 } }).Allowed(false));
        Assert.False((reply with { Collector = fire with { Third = 1 } }).Allowed(false));
        Assert.False((reply with { Collector = fire with { Dropped = true } }).Allowed(false));
        var final = new CollectorArena(4, 6, 3, 3, 3, false, 0, true);
        Assert.True((reply with { Collector = final }).Allowed(false));
        Assert.False((reply with { Collector = final with { Drinks = 3 } }).Allowed(false));
    }

    [Fact]
    public void DrinkingTheElixirBelongsToOneGuestAndOnlyTheLiveAttempt()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis with { Image = basis.Image with { Level = "Observatory" } });
        var check = Request(basis.Image.Point, true) with { Level = "Observatory" };
        var hero = new RunCharacter(42, 0, 91, 44, false, 70, 100, 0, 0, 0, 0, 0, 0, 0, 42, [1], [])
            { UsedElixir = true };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 135, hero));
        Assert.True(RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!.UsedElixir);
        Assert.Null(RunFiles.ForReturn(FileName, 303, 1, check));
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, check with { Incarnation = Guid.NewGuid() })!.Image.Character);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, check with { Rejoin = false })!.Image.Character);
    }

    [Fact]
    public async Task LegendaryAltarClaimSurvivesARejoinWithoutAnOriginalAltarUid()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis);
        var check = Request(basis.Image.Point, true);
        var hero = new RunCharacter(42, 3, 24, 48, false, 100, 100, 0, 0, 200, 0, 0, 0, 1, 12, [1], [])
            { LegendaryAltarClaimed = true };
        Assert.True(await RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 135, hero)));
        var rejoined = RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        Assert.True(rejoined.LegendaryAltarClaimed);
        Assert.Empty(rejoined.Consumed);
        Assert.Null(RunFiles.ForReturn(FileName, 303, 1, check));
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, check with { Incarnation = Guid.NewGuid() })!.Image.Character);
    }

    [Fact]
    public void PickingUpALocalKeyReplacesTheFloorCopyInTheSameJournalEntry()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis);
        var request = Request(basis.Image.Point, true);
        var key = new LooseGear(105, 907, 3, 114, 59, new(new("CastleKey", 1, 0, null, [], []), true), BagItem: true);
        var player = new RunCharacter(42, 3, 24, 48, false, 100, 100, 0, 0, 0, 0, 0, 0, 0, 908, [1], [105])
            { Loose = [key] };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, player));
        var floor = Assert.Single(RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character!.Loose);
        Assert.True(floor.BagItem);
        Assert.Equal(907, floor.Permanent);
        Assert.Equal("CastleKey", floor.Gear.Main.Kind);
        Assert.False((player with { Loose = [key with { Treasure = true }] }).Valid);
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 140,
            player with { Inventory = [2], Remaining = [], Loose = [] }));
        var picked = RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character!;
        Assert.Empty(picked.Loose);
        Assert.Empty(picked.Remaining);
        Assert.Equal((byte)2, Assert.Single(picked.Inventory));
    }

    [Fact]
    public void MalaiseCanIncreaseAndBeCuredSinceTheSameLiveAnchor()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis);
        var player = new RunCharacter(42, 0, 24, 48, false, 80, 100, 0, 0, 2, 0, 0, 0, 1, 32, [1], [])
            { Malaise = 297.25 };
        var request = Request(basis.Image.Point, true);
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, player));
        Assert.Equal(297.25, RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character!.Malaise);
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 140, player with { Malaise = 0 }));
        Assert.Equal(0d, RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character!.Malaise);
        Assert.False((player with { Malaise = double.NaN }).Valid);
        Assert.False((player with { Malaise = double.PositiveInfinity }).Valid);
        Assert.False((player with { Malaise = -1 }).Valid);
    }

    [Fact]
    public void QueenRescueIsSpentOnlyForTheReturningHeroInThisLiveWorld()
    {
        var basis = Make(100);
        basis = basis with { Image = basis.Image with { Level = "QueenArena" } };
        RunFiles.Write(FileName, basis);
        var player = new RunCharacter(42, 0, 24, 48, false, 100, 100, 66, 0, 0, 0, 0, 0, 0, 32, [1], [])
            { QueenRescueSpent = true };
        var request = Request(basis.Image.Point, true) with { Level = "QueenArena" };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, player));
        var live = RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character!;
        Assert.True(live.QueenRescueSpent);
        Assert.Equal(66, live.Cells);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, request with { Rejoin = false })!.Image.Character);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, request with { Incarnation = Guid.NewGuid() })!.Image.Character);
    }

    [Fact]
    public async Task PrivateChestAndUnclaimedScrollAreRestoredTogether()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis);
        var check = Request(basis.Image.Point, true);
        var scroll = new LooseGear(87, 6, 0, 45, 31, new(new("AnyUp", 3, 0, null, [], []), true));
        var player = new RunCharacter(42, 0, 24, 48, false, 100, 100, 0, 0, 0, 0, 0, 7, 1, 8, [1], [87])
            { CursePeak = 10, Consumed = [31], Loose = [scroll] };
        Assert.True(await RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, player)));
        var restored = RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        Assert.Equal(31, Assert.Single(restored.Consumed));
        Assert.Equal(7, restored.Curse);
        Assert.True(LooseGear.IsScroll(Assert.Single(restored.Loose).Gear.Main.Kind));
        Assert.False(LooseGear.IsScroll("BrutalityUp"));
        Assert.False(LooseGear.IsScroll("OwlUp"));
        Assert.False(LooseGear.IsScroll("QuarterUp"));
    }

    [Fact]
    public async Task RejoinRestoresRemainingCurseAndPeakFromTheSamePersonalRecord()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis);
        var check = Request(basis.Image.Point, true);
        var hero = new RunCharacter(42, 0, 24, 48, false, 16, 100, 0, 0, 0, 0, 0, 3, 1, 32, [1], [])
            { CursePeak = 10 };
        Assert.True(await RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, hero)));
        var partial = RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        Assert.Equal(3, partial.Curse);
        Assert.Equal(10, partial.CursePeak);

        var cleared = hero with { Curse = 0, CursePeak = 0 };
        Assert.True(await RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 140, cleared)));
        var restored = RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        Assert.Equal(0, restored.Curse);
        Assert.Equal(0, restored.CursePeak);
        Assert.False((hero with { Curse = -1 }).Valid);
        Assert.False((hero with { CursePeak = -1 }).Valid);
    }

    [Fact]
    public void BankBalanceAndRemainingUsesTravelWithPersonalGoldAndCurse()
    {
        var basis = Make(100);
        basis = basis with { Image = basis.Image with { Level = "Bank" } };
        RunFiles.Write(FileName, basis);
        var check = Request(basis.Image.Point, true);
        var loan = new BankLoan(19, 2000, 2000, 8, false, false);
        var player = new RunCharacter(42, 0, 24, 48, false, 80, 100, 0, 0, 2235, 0, 0, 3, 1, 32, [1], [])
            { Loan = loan };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, player));
        var partial = RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        Assert.Equal(loan, partial.Loan);
        Assert.Equal(2235, partial.Money);
        Assert.False((loan with { Locked = true }).Valid);
        Assert.False((loan with { Broken = true }).Valid);
        Assert.False((loan with { Debt = -1 }).Valid);
        var broken = loan with { Remaining = 0, Locked = true, Broken = true };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 140,
            player with { Loan = broken, Curse = 13 }));
        var after = RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        Assert.Equal(broken, after.Loan);
        Assert.Equal(13, after.Curse);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, check with { Rejoin = false })!.Image.Character);
    }

    [Fact]
    public void RerollCategoryPriceAndSoldStockFollowOnlyThePayingGuest()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis);
        var check = Request(basis.Image.Point, true);
        var roll = new GearRoll("FastGrenade", 4, 0, null, ["RunSpeedOnKill"], []);
        var left = new ShopWare(30, 11, 271, 183, 14, 3100, roll);
        var right = left with { Uid = 31, X = 274, Item = 15, Price = 3450 };
        var refresh = new ShopRefresh(9, 3, true, "Survival", null, 30);
        var market = new Market([21, 22], [refresh], [left, right]) { Sellers = [11] };
        var hero = new RunCharacter(42, 0, 24, 48, false, 80, 100, 3, 0, 12450, 0, 0, 0, 1, 32, [1], [])
            { Shops = market, Consumed = [40, 41] };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, hero));
        var after = RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        Assert.Equal(12450, after.Money);
        Assert.Equal(hero.Consumed, after.Consumed);
        Assert.Equal(refresh, Assert.Single(after.Shops!.Refreshes));
        Assert.Equal([3100, 3450], after.Shops.Wares.Select(w => w.Price).ToArray());
        Assert.Equal("RunSpeedOnKill", after.Shops.Wares[0].Roll.Affixes[0]);
        Assert.False((market with { Refreshes = [refresh with { Uses = -1 }] }).Valid);
        Assert.False((market with { Wares = [left, left] }).Valid);
        Assert.False((market with { Wares = [right with { Price = -1 }] }).Valid);
        Assert.True((market with { Wares = [] }).Valid);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, check with { Rejoin = false })!.Image.Character);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, check with { Incarnation = Guid.NewGuid() })!.Image.Character);
        Assert.Null(RunFiles.ForReturn(FileName, 303, 1, check));
    }

    [Fact]
    public void PaidMimicTransitionsFromSwallowToFightToOnePrivateFoodDrop()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis);
        var check = Request(basis.Image.Point, true);
        var food = new GearRoll("LargeMeat", 7, 0, null, [], []);
        var swallow = new MimicSale(11, 12, 2, 136, 469, 0, 0, false, food, null);
        var fight = swallow with { Life = 3799, MaxLife = 4299, Shot = true };
        var market = new Market([], [], []) { Sellers = [11], Mimics = [swallow] };
        var hero = new RunCharacter(42, 0, 24, 48, false, 80, 100, 3, 0, 15450, 0, 0, 0, 1, 32, [1], [])
            { Shops = market };
        RunCharacter Return(long at, RunCharacter current)
        {
            RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, at, current));
            return RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        }
        Assert.Equal(0, Assert.Single(Return(120, hero).Shops!.Mimics).MaxLife);
        var live = Return(130, hero with { Shops = market with { Mimics = [fight] } });
        Assert.Equal(3799, Assert.Single(live.Shops!.Mimics).Life);
        Assert.False((market with { Sellers = [] }).Valid);
        Assert.False((market with { Mimics = [fight, fight] }).Valid);
        Assert.False((fight with { Count = 3 }).Valid);
        Assert.False((fight with { Life = 0 }).Valid);
        var drop = new LooseGear(91, 12, 0, 136, 469, new(food, true, Healing: true));
        var won = Return(140, hero with { Shops = new Market([], [], []) { Sellers = [] },
            Remaining = [91], Loose = [drop] });
        Assert.Empty(won.Shops!.Mimics);
        Assert.True(Assert.Single(won.Loose).Gear.Healing);
        Assert.Equal(15450, won.Money);
        Assert.False((won with { Remaining = [] }).Valid);
        Assert.False((won with { Loose = [drop with { BagItem = true }] }).Valid);
        Assert.Empty(Return(150, won with { Remaining = [], Loose = [] }).Loose);
    }

    [Fact]
    public void PersonalChallengeOutcomesAndClaimedRewardsSurviveACrashTogether()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis);
        var check = Request(basis.Image.Point, true);
        var player = new RunCharacter(42, 1, 24, 48, false, 80, 100, 20, 0, 0, 35, 35, 0, 1, 32, [1], [])
        {
            Gates = [new(54, false), new(61, true)],
            Consumed = [73, 74, 75],
            Payouts = [new(72, 0), new(38, 8)]
        };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, player));
        var restored = RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        Assert.Equal(20, restored.Cells);
        Assert.Equal(player.Gates, restored.Gates);
        Assert.Equal(player.Consumed, restored.Consumed);
        Assert.Equal(player.Payouts, restored.Payouts);
        Assert.False((player with { Payouts = [new(72, -1)] }).Valid);
        Assert.False((player with { Payouts = [new(72, 0), new(72, 8)] }).Valid);
        Assert.False((player with { Gates = [new(0, true)] }).Valid);
        Assert.False((player with { Gates = [new(54, false), new(54, true)] }).Valid);
    }

    [Fact]
    public void TimedDoorClockComesOnlyFromTheHostAtLoadAndReconciliation()
    {
        var image = Make(100, true).Image with { ElapsedSeconds = 126.3 };
        Assert.True(image.ValidFor(101, 1));
        Assert.False((image with { ElapsedSeconds = double.NaN }).ValidFor(101, 1));
        Assert.False((Make(100).Image with { ElapsedSeconds = 1 }).ValidFor(202, 1));
        var go = new ResumeNotice(ResumeOp.Go, _stamp, Guid.NewGuid()) { ElapsedSeconds = 120, Map = 42 };
        Assert.True(go.Allowed(false));
        Assert.True((go with { Kind = ResumeOp.CatchUp, ElapsedSeconds = 123.45 }).Allowed(false));
        Assert.False((go with { Kind = ResumeOp.Loaded }).Allowed(true));
        Assert.False((go with { Kind = ResumeOp.Cancel }).Allowed(false));
        Assert.False((go with { ElapsedSeconds = -1 }).Allowed(false));
        Assert.False((go with { ElapsedSeconds = double.NaN }).Allowed(false));
    }

    [Fact]
    public void MutationResetPriceAndGoldShareTheSameLiveRevision()
    {
        var basis = Make(100);
        RunFiles.Write(FileName, basis);
        var check = Request(basis.Image.Point, true);
        var player = new RunCharacter(42, 0, 24, 48, false, 80, 100, 0, 0, 49000, 0, 0, 0, 1, 32, [1], [])
            { PerkResets = 1 };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, player));
        var after = RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!;
        Assert.Equal(1, after.PerkResets);
        Assert.Equal(49000, after.Money);
        Assert.False((player with { PerkResets = -1 }).Valid);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, check with { Incarnation = Guid.NewGuid() })!.Image.Character);
    }

    [Fact]
    public void BankTrialAndDoorBelongToTheLatestLocalCharacter()
    {
        var trial = new BankTrial(27, true, 1, 38, true, true, 67);
        var basis = Make(100);
        basis = basis with { Image = basis.Image with { Level = "Bank" } };
        RunFiles.Write(FileName, basis);
        var player = new RunCharacter(42, 0, 24, 48, true, 1, 100, 0, 0, 0, 0, 0, 0, 0, 32, [1], [])
            { Trial = trial, ExitSequence = 5 };
        var check = Request(basis.Image.Point, true);
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 120, player));
        Assert.Equal(trial, RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!.Trial);
        var finished = trial with { Active = false, Closed = false, Locked = false, Retries = 2 };
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 130, player with { Trial = finished }));
        Assert.Equal(finished, RunFiles.ForReturn(FileName, 202, 1, check)!.Image.Character!.Trial);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, check with { Rejoin = false })!.Image.Character);
    }

    [Fact]
    public void InventoryJournalIsBoundToTheLiveWorldAndOnlyAppliesAfterTheLastReceipt()
    {
        var old = Make(100);
        var receipt = Make(250);
        RunFiles.Write(FileName, old);
        RunFiles.RecordExchange(FileName, receipt);
        var first = Request(old.Image.Point, true);
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 200,
            new(42, 0, 24, 48, true, 1, 100, 19, 7, 450, 17, 20, 2, 1, 11, [1, 2, 3], [])));
        var current = RunFiles.ForReturn(FileName, 202, 1, first)!.Image;
        Assert.True(current.IsDown);
        Assert.False(current.Downed);
        Assert.Equal(7, current.CellsSpent);
        Assert.Equal(450, current.Character!.Money);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, first with { Rejoin = false })!.Image.Character);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, first with { Incarnation = Guid.NewGuid() })!.Image.Character);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, Request(receipt.Image.Point, true))!.Image.Character);
        RunFiles.ForgetRecent(FileName);
        Assert.Null(RunFiles.ReadRecent(FileName));
    }

    [Fact]
    public void WalletAndUncollectedPrizesStayTogetherAcrossASecondReturn()
    {
        var original = Make(100);
        GroundPrize first = new(41, 0, 146, 81, .5, 1, PrizeKind.Gem, 6);
        var second = first with { Uid = 42 };
        var cell = first with { Kind = PrizeKind.Cell, Amount = 4, Uid = 43 };
        var p = new RunCharacter(42, 0, 24, 48, false, 100, 100, 0, 0, 20, 2, 2, 0, 1, 5, [1], [])
            { Prizes = [first, second, cell] };
        Assert.True(p.Valid);
        Assert.False((p with { Prizes = [first, first] }).Valid);
        Assert.False((p with { Prizes = [cell with { Amount = -1 }] }).Valid);
        RunFiles.Write(FileName, original with { Image = original.Image with { Character = p } });
        var request = Request(original.Image.Point, true);
        var before = RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character!;
        Assert.Equal(p.Prizes, before.Prizes);
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 200,
            p with { Money = 26, Cells = 4, Prizes = [second] }));
        var after = RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character!;
        Assert.Equal(26, after.Money);
        Assert.Equal(4, after.Cells);
        Assert.Equal(second, Assert.Single(after.Prizes!));
        Assert.Equal(3, RunFiles.Read(FileName, 202, 1)!.Image.Character!.Prizes!.Length);
        RunFiles.ForgetRecent(FileName);
    }

    [Fact]
    public void PaidDeferredKillIsOnlyPrunedOnALiveReturn()
    {
        var copy = Make(100);
        DeferredDeath death = new(144, 51, 0, true, 27, 31, false);
        RunFiles.Write(FileName, copy with { Image = copy.Image with { Deferred = [death] } });
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 200,
            new(42, 0, 27, 31, false, 100, 100, 3, 0, 41, 1, 1, 0, 1, 15, [1], [])));

        var live = RunFiles.ForReturn(FileName, 202, 1, Request(copy.Image.Point, true))!.Image;
        Assert.Equal(41, live.Character!.Money);
        Assert.Equal(1, live.Character.Kills);
        Assert.Empty(live.WaitingDeaths);
        Assert.Equal(death, Assert.Single(live.Deferred));
        var group = RunFiles.ForReturn(FileName, 202, 1, Request(copy.Image.Point))!.Image;
        Assert.Null(group.Character);
        Assert.Equal(death, Assert.Single(group.WaitingDeaths));
    }

    [Fact]
    public void RevivedHeroKeepsTheLatestHealthAndClearsTheSpectatorAnchor()
    {
        var old = Make(100);
        var frozen = old with { Image = old.Image with { Downed = true, Body = new(37, 216, 204) } };
        RunFiles.Write(FileName, frozen);
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 200,
            new(42, 37, 96, 144, false, 31, 100, 9, 13, 500, 4, 5, 0, 0, 21, [1], [])));
        var restored = RunFiles.ForReturn(FileName, 202, 1, Request(old.Image.Point, true))!.Image;
        Assert.True(restored.Downed);
        Assert.False(restored.IsDown);
        Assert.Null(restored.Body);
        Assert.Equal(31, restored.Character!.Life);
        var rollback = RunFiles.ForReturn(FileName, 202, 1, Request(old.Image.Point))!.Image;
        Assert.True(rollback.IsDown);
        Assert.Equal(new RunPosition(37, 216, 204), rollback.Body);
        RunFiles.ForgetRecent(FileName);
    }

    [Fact]
    public void OfflineTailIsOnlyAcceptedWhenTheCommittedTeamNamesItsWorld()
    {
        var basis = Make(100);
        var team = Make(200, true).Image;
        RunFiles.Write(FileName, basis);
        var request = Request(basis.Image.Point) with { Incarnation = Guid.NewGuid() };
        var hero = new RecentHero(202, 101, 1, _stamp, _world, 250,
            new(42, 0, 24, 48, false, 54, 100, 33, 49, 2560, 14, 20, 2, 1, 11, [1, 2, 3], []));
        RunFiles.WriteRecent(FileName, hero);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character);
        var party = RunResume.IncludeExchanges(team.Party, new Dictionary<int, Guid>(),
            [3], team.Point, new HashSet<int> { 2, 3 }, _world);
        Assert.Equal(Guid.Empty, party.Single(m => m.Seat == 3).OfflineWorld);
        Assert.Equal(_world, party.Single(m => m.Seat == 2).OfflineWorld);
        Assert.Equal(team.Point, party.Single(m => m.Seat == 2).OfflinePoint);
        var authorized = request with { OfflineWorld = _world, OfflinePoint = team.Point };
        Assert.Equal(33, RunFiles.ForReturn(FileName, 202, 1, authorized)!.Image.Character!.Cells);
        // The next session changed the guest's wallet but the host crashed
        // before saving. Retrying the original commit must select 33 again.
        RunFiles.WriteRecent(FileName, hero with { SavedAt = 500, Incarnation = authorized.Incarnation,
            Character = hero.Character with { Cells = 88 } });
        Assert.Equal(33, RunFiles.ForReturn(FileName, 202, 1, authorized)!.Image.Character!.Cells);
        Assert.Equal(88, RunFiles.ForReturn(FileName, 202, 1, authorized with { Rejoin = true })!.Image.Character!.Cells);
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character);
    }

    [Fact]
    public void RejoiningWithinTheSameHostProcessCannotRewriteAnOlderOfflineCommit()
    {
        var original = Make(100);
        RunFiles.Write(FileName, original);
        var first = Request(original.Image.Point, true) with { OfflineWorld = _world, OfflinePoint = Guid.NewGuid() };
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, first)!.Image.Character);
        var loot = new RecentHero(202, 101, 1, _stamp, _world, 300,
            new(42, 0, 24, 24, false, 48, 100, 20, 18, 500, 4, 11, 0, 2, 12, [1], []));
        RunFiles.WriteRecent(FileName, loot);
        Assert.Equal(500, RunFiles.ForReturn(FileName, 202, 1, first)!.Image.Character!.Money);
        var restart = first with { Incarnation = Guid.NewGuid(), Rejoin = false };
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, restart)!.Image.Character);
        var second = restart with { OfflinePoint = Guid.NewGuid() };
        Assert.Equal(500, RunFiles.ForReturn(FileName, 202, 1, second)!.Image.Character!.Money);
        RunFiles.ForgetRecent(FileName);
    }

    [Fact]
    public void ReceiptsSurviveANewerTradeAndAnOfflineTeamSaveUntilPromoted()
    {
        var initial = Make(100);
        RunFiles.Write(FileName, initial);
        var first = Make(200);
        var second = Make(300);
        RunFiles.RecordExchange(FileName, first);
        RunFiles.RecordExchange(FileName, second);
        var host = Make(400, true).Image;
        var roster = RunResume.IncludeExchanges(host.Party, new Dictionary<int, Guid>
        {
            [2] = first.Image.Point, [3] = second.Image.Point
        }, [3], host.Point);
        Assert.Equal(host.Point, roster.Single(m => m.Seat == 3).Point);
        var selected = roster.Single(m => m.Seat == 2).Point;
        Assert.Equal(first.Image.Point, selected);
        Assert.True(RunFiles.Promote(FileName, 202, 1, _stamp, selected));
        Assert.NotNull(RunFiles.Match(FileName, 202, 1, _stamp, second.Image.Point));
        Assert.True(RunFiles.Promote(FileName, 202, 1, _stamp, second.Image.Point));
        Assert.Empty(Directory.GetFiles(_folder, "*.swap"));
        Assert.Equal(second.Image.Point, RunFiles.Read(FileName, 202, 1)!.Image.Point);
    }

    [Fact]
    public void CorruptTruncatedOrIncompatibleSidecarsDoNotOverwriteTheCommittedSlot()
    {
        var original = Make(100);
        RunFiles.Write(FileName, original);
        var path = FileName + RunFiles.Pending;
        var bytes = File.ReadAllBytes(FileName);
        foreach (int index in new[] { 0, 8, 40, 60, bytes.Length - 1 })
        {
            bytes[index] ^= 1;
            File.WriteAllBytes(path, bytes);
            Assert.Null(RunFiles.Read(path, 202, 1));
            bytes[index] ^= 1;
        }
        File.WriteAllBytes(path, bytes[..^12]);
        Assert.Null(RunFiles.Read(path, 202, 1));
        var image = original.Image;
        foreach (var invalid in new[] {
            image with { MobBindings = [1, 2] },
            image with { Party = [image.Party[0], image.Party[0]] },
            image with { Launch = image.Launch with { ProtocolVersion = 1 } },
            image with { Point = Guid.Empty } })
            Assert.Throws<InvalidDataException>(() => RunFiles.Write(FileName, original with { Image = invalid }));
        Assert.Equal(bytes, File.ReadAllBytes(FileName));
    }

    [Fact]
    public void UnwritableLoadMarkerAndCancelledNegotiationPreserveSavedRun()
    {
        var copy = Make(100);
        var id = copy.Image.Point;
        RunFiles.Write(FileName, copy);
        var original = File.ReadAllBytes(FileName);
        var marker = FileName + ".loading";
        Directory.CreateDirectory(marker);
        var error = Record.Exception(() => RunFiles.MarkLoading(FileName, id));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal(original, File.ReadAllBytes(FileName));
        Directory.Delete(marker);
        RunFiles.MarkLoading(FileName, id);
        RunFiles.CancelLoading(FileName, Guid.NewGuid());
        Assert.True(RunFiles.BlockedLoad(FileName, id, true));
        RunFiles.CancelLoading(FileName, id);
        Assert.False(RunFiles.BlockedLoad(FileName, id, true));
        Assert.Equal(original, File.ReadAllBytes(FileName));
    }

    [Fact]
    public void InterruptedLoadAllowsManualRetryButANativeRejectionIsQuarantined()
    {
        var old = Make(200);
        var point = old.Image.Point;
        RunFiles.Write(FileName, old);
        RunFiles.MarkLoading(FileName, point);
        Assert.True(RunFiles.BlockedLoad(FileName, point, true));
        Assert.False(RunFiles.BlockedLoad(FileName, point, false));
        File.WriteAllText(FileName + ".loading", "failed:" + point.ToString("N"), System.Text.Encoding.UTF8);
        RunFiles.CancelLoading(FileName, point);
        Assert.True(RunFiles.BlockedLoad(FileName, point, false));
        Assert.False(RunFiles.BlockedLoad(FileName, Guid.NewGuid(), false));
        Assert.Equal(point, RunFiles.Read(FileName, 202, 1)!.Image.Point);
    }

    [Fact]
    public void SteamAccountSlotAndAttemptAllHaveToMatch()
    {
        var host = Make(100, true).Image;
        var admission = new RunAdmission(_stamp, host.Party);
        RunGreeting returning = new(202, 1, _stamp, true, Guid.NewGuid());
        var line = "HELLO|1|build|" + returning.Encode() + "\n";
        Assert.True(RunGreeting.Read(line, 202, out var parsed));
        Assert.Equal(returning, parsed);
        Assert.Equal(2, admission.Seat(parsed));
        Assert.Equal(0, admission.Seat(parsed with { Direct = false }));
        Assert.False(RunGreeting.Read(line, 303, out _));
        Assert.False(RunGreeting.Read(line + "extra", 202, out _));
        Assert.False(RunGreeting.Read("HELLO|1|build|" + (returning with { Stamp = default }).Encode(), 202, out _));
        Assert.Equal(0, admission.Seat(parsed with { Slot = 5 }));
        Assert.Equal(0, admission.Seat(parsed with { Account = 101 }));
        Assert.Equal(0, admission.Seat(parsed with { Stamp = _stamp with { Attempt = 3 } }));
        Assert.Equal(0, admission.Seat(parsed with { Stamp = _stamp with { Seed = 77 } }));
        Assert.Equal(0, admission.Seat(parsed with { Stamp = _stamp with { Session = Guid.NewGuid() } }));
    }

    [Fact]
    public void ReturningFromAnEarlierFloorIncludesOnlyThisGenerationAndItsSublevels()
    {
        var saved = Make(100, true);
        using var host = new NetNode(Serilog.Log.Logger, NetRole.Host, default);
        void Map(string id, int seed)
        {
            host.SendLevelSeed($"@map:2:0:{id}", seed);
            host.SendLevelSeed(id, seed + 1);
            host.SendLevelGraph(id, $"graph-{id}-{seed}");
        }
        // Force eviction, including a repeated name, before the current map.
        Map("Challenge", 1);
        for (int i = 0; i < 14; i++) Map($"Previous{i}", 10 + i);
        Map("Challenge", 30);
        Map("PrisonStart", 40);
        Assert.Equal("PrisonStart", Assert.Single(host.AddMapCache(saved.Image).LevelGraphs.Keys));
        Map("Challenge", 50);
        var image = host.AddMapCache(saved.Image);
        Assert.Equal(4, image.LevelSeeds.Length);
        Assert.Equal(2, image.LevelGraphs.Count);
        Assert.Equal("graph-Challenge-50", image.LevelGraphs["Challenge"]);
        Assert.Equal("graph-PrisonStart-40", image.LevelGraphs["PrisonStart"]);
        Assert.DoesNotContain(image.LevelSeeds, x => x.Contains("Previous"));
        RunFiles.Write(FileName, saved with { Image = image });
        using var next = new NetNode(Serilog.Log.Logger, NetRole.Host, default);
        next.RestoreMapCache(RunFiles.Read(FileName, 101, 1)!.Image);
        var reloaded = next.AddMapCache(saved.Image);
        Assert.Equal(image.LevelSeeds, reloaded.LevelSeeds);
        Assert.Equal(image.LevelGraphs, reloaded.LevelGraphs);
        Assert.True(next.SendMapToReturning(2, "PrisonStart", 2));
        Assert.False(next.SendMapToReturning(2, "PrisonStart", 1));
        next.SendLevelSeed("@map:2:0:Bridge", 100);
        next.SendLevelSeed("Bridge", 101);
        next.SendLevelGraph("Bridge", "graph-Bridge-100");
        var bridge = next.AddMapCache(saved.Image with { Level = "Bridge" });
        Assert.Equal("Bridge", Assert.Single(bridge.LevelGraphs.Keys));
        Assert.Equal(2, bridge.LevelSeeds.Length);
        Assert.True(long.Parse(bridge.LevelSeeds[0].Split('|')[1]) > long.Parse(image.LevelSeeds[^1].Split('|')[1]));
    }

    [Fact]
    public void SteamCanReplaceAnUnexpiredConnectionWithoutReplayingItsGoodbyeOrAddingAVote()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var host = new NetNode(Serilog.Log.Logger, NetRole.Host, default);
        var register = typeof(NetNode).GetMethod("TryGetOrRegisterSteamClient", flags)!;
        var complete = typeof(NetNode).GetMethod("CompleteHostHandshake", flags)!;
        object? Connect(RunGreeting hello, ulong from = 202)
        {
            var fields = new object?[] { new CSteamID(from),
                $"HELLO|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.NetworkBuild}|{hello.Encode()}\n", null };
            return (bool)register.Invoke(host, fields)! ? fields[2] : null;
        }
        var previous = LobbySession.NetRef;
        try
        {
            LobbySession.NetRef = host;
            var first = new RunGreeting(202, 1, _stamp, false, Guid.NewGuid());
            var connected = Connect(first);
            Assert.NotNull(connected);
            complete.Invoke(host, [2]);
            Assert.Equal(3, host.RunSeats());
            Assert.Equal(1, NetNode.ConnectedClientCount);
            host.SetAdmission(new(_stamp, Make(100, true).Image.Party));
            var next = first with { Connection = Guid.NewGuid(), Direct = true };
            Assert.Null(Connect(next, 303));
            Assert.Null(Connect(next with { Slot = 9 }));
            Assert.Null(Connect(next with { Stamp = _stamp with { Attempt = 1 } }));
            Assert.Same(connected, Connect(first));
            var reconnected = Connect(next);
            Assert.NotNull(reconnected);
            Assert.NotSame(connected, reconnected);
            Assert.Same(reconnected, Connect(next));
            Assert.Null(Connect(first));
            Assert.True(host.HandleLine("BYE|" + first.Connection.ToString("N"), 2, out _));
            Assert.Equal(0, NetNode.ConnectedClientCount);
            Assert.Equal(1, host.RunSeats());
            var seats = new HashSet<int>();
            host.CopyConnectedClientIdsTo(seats);
            Assert.Empty(seats);
            Assert.Equal(next, host.GuestList()[2]);
            host.FinishReturn(2);
            host.CopyConnectedClientIdsTo(seats);
            Assert.Equal(2, Assert.Single(seats));
            Assert.Equal(3, host.RunSeats());
            Assert.Equal(1, NetNode.ConnectedClientCount);
            Assert.False(host.HandleLine("BYE|" + next.Connection.ToString("N"), 2, out _));
        }
        finally { LobbySession.NetRef = previous; }
    }

    [Fact]
    public void ReversedLobbySeatsAndAbsentFriendsRetainTheirItemsAndOriginalTicketIds()
    {
        var original = Make(100, true).Image;
        var item = new DropEvent(_stamp.Session, 7, 42, Guid.NewGuid(), DropOp.Offer, 2,
            Gear: new(new("StunMace", 7, 0, null, ["Legendary", "DeathRoot"], []), true),
            Attempt: 2, Room: 83);
        var prior = original with { Ground = [item.Pack()] };
        var party = RunResume.Remap(prior, new Dictionary<int, RunGreeting>
        {
            [2] = new(303, 5, _stamp, false, Guid.NewGuid())
        });
        Assert.Equal(3, party.Single(m => m.Account == 202).Seat);
        Assert.Equal(2, party.Single(m => m.Account == 303).Seat);
        var moved = DropEvent.Parse(Assert.Single(RunResume.RemapDrops(prior, party)))!;
        Assert.Equal((item with { Seat = 3 }).Pack(), moved.Pack());
    }

    [Fact]
    public void ASecondReturnToACaughtUpFloorNeedsThatFloorsLocalEntityGraph()
    {
        var old = Make(10);
        var current = Make(20);
        current = current with { Image = current.Image with { Map = 88, Level = "PrisonCourtyard" } };
        var request = Request(old.Image.Point, true);
        RunFiles.Write(FileName, old);
        RunFiles.WriteRecent(FileName, new(202, 101, 1, _stamp, _world, 30,
            new(88, 0, 214, 60, false, 31, 100, 1, 2, 500, 1, 1, 0, 0, 17, [1], [])
            {
                Consumed = [55],
                Loose = [new(103, 16, 0, 10, 3, new(new("MediumGem", 1, 0, null, [], []), true), true)]
            }));
        // Applying the new inventory without its matching chest would let
        // the guest keep the shield and also collect it again on arrival.
        Assert.Null(RunFiles.ForReturn(FileName, 202, 1, request)!.Image.Character);
        RunFiles.Write(FileName + RunFiles.Live, current);
        var result = RunFiles.ForReturn(FileName, 202, 1, request)!.Image;
        Assert.Equal(88, result.Map);
        Assert.Equal(55, Assert.Single(result.Character!.Consumed));
        Assert.True(Assert.Single(result.Character.Loose).Treasure);
        Assert.Equal(42, RunFiles.ForReturn(FileName, 202, 1, request with { Rejoin = false })!.Image.Map);
        RunFiles.ForgetRecent(FileName);
    }

    [Fact]
    public void SoloInvestmentsAffectOnlyTheMatchingHostWallet()
    {
        var saved = Make(100, true);
        var host = saved.Image with { RunOrdinal = 12, CellsSpent = 190 };
        RunFiles.Write(FileName, saved with { Image = host });
        RunFiles.RememberSolo(FileName, new(_stamp.Seed, 12, 187, 195));
        RunFiles.RememberSolo(FileName, new(_stamp.Seed, 12, 195, 196));
        // A new solo attempt deliberately uses exactly the old custom seed.
        RunFiles.RememberSolo(FileName, new(_stamp.Seed, 13, 196, 205));
        RunFiles.RememberSolo(FileName, new(_stamp.Seed, 13, 196, 205));
        RunFiles.RememberSolo(FileName, new(44210, 14, 210, 215));
        var solo = RunFiles.ReadSolo(FileName);
        Assert.Equal(3, solo.Length);
        // 6 invested on the matching host copy, 5 more in the co-op game.
        Assert.Equal(38, host.AvailableCells(49, 215, solo));
        Assert.Equal(38, host.AvailableCells(49, 215, solo));
        Assert.Equal(44, (host with { Owner = 202 }).AvailableCells(49, 215, solo));
        Assert.Equal(49, (host with { CellsSpent = 215 }).AvailableCells(49, 215, solo));
        Assert.Equal(46, host.AvailableCells(49, 193, solo));
        File.WriteAllBytes(FileName + RunFiles.Solo, [1, 2, 3]);
        Assert.Empty(RunFiles.ReadSolo(FileName));
        Assert.Equal(host.Point, RunFiles.Read(FileName, 101, 1)!.Image.Point);
    }

    [Fact]
    public void PermanentInvestmentsConsumeTheSavedCellsOnlyOnce()
    {
        var original = Make(100).Image with { CellsSpent = 900 };
        Assert.Equal(3, original.AvailableCells(52, 949));
        Assert.Equal(3, original.AvailableCells(52, 949));
        Assert.Equal(0, original.AvailableCells(52, 1000));
        Assert.Equal(52, original.AvailableCells(52, 899));
        var newer = original with { CellsSpent = 949 };
        Assert.Equal(3, newer.AvailableCells(3, 949));
    }

    [Fact]
    public void GuestsCannotOrderACommitOrSupplySerializedGameData()
    {
        var request = Request(Guid.NewGuid());
        foreach (var op in new[] { ResumeOp.Commit, ResumeOp.Prepare, ResumeOp.DiscardStage, ResumeOp.Closed, ResumeOp.Go, ResumeOp.CatchUp })
        {
            var message = request with { Kind = op };
            Assert.False(message.Allowed(true));
            Assert.True(message.Allowed(false));
        }
        var wire = JsonSerializer.Serialize(request);
        Assert.DoesNotContain("Inventory", wire);
        Assert.DoesNotContain("Native", wire);
        Assert.DoesNotContain("Character", wire);
    }

    public void Dispose()
    {
        RunFiles.ForgetRecent(FileName);
        Directory.Delete(_folder, recursive: true);
    }
}
