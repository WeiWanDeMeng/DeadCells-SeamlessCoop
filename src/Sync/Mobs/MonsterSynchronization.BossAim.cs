using System.Runtime.CompilerServices;
using HaxeProxy.Runtime;
using dc.en;
using dc.tool.skill;
using dc.libs.heaps;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using dc.en.mob.boss.giant;
using SeamlessCoop.PortableCore;
using SeamlessCoop.Mobs.Bosses;

namespace SeamlessCoop.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // The two hands each shuffle their own RandDeck. A client replay can
    // bypass HandBase.startAction, the only place that normally pops a grid.
    // Match by content, never by its position in the deck.
    private static bool IsGiantVolley(string skill) => skill is "shootGrid"
        or OldSkillPreparePacketPrefix + "shootGrid"
        or OldSkillChargeCompletePacketPrefix + "shootGrid"
        or OldSkillExecutePacketPrefix + "shootGrid";

    private static int VolleyPatternId(ShootGridPattern? grid)
    {
        if (grid == null || grid.grid == null || grid.wid is <= 0 or > 64 || grid.hei is <= 0 or > 32)
            return 0;
        int width = grid.wid, height = grid.hei;
        int hash = (height << 8) | width;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                hash = unchecked(hash * 31 + (grid.get(x, y) ? 1 : 0));
        hash &= int.MaxValue;
        return hash == 0 ? 1 : hash;
    }

    private static bool SelectGiantVolley(HandBase hand, int? id)
    {
        if (id is not > 0 || hand.giant is not { destroyed: false } ||
            hand.shootGridPatterns is not { a: { } choices } deck) return false;
        if (VolleyPatternId(hand.shootGrid) == id) return true;
        for (int i = 0; i < deck.size; i++)
        {
            if (choices.getDyn(i) is not ShootGridPattern grid || VolleyPatternId(grid) != id) continue;
            hand.shootGrid = grid;
            return true;
        }
        return false;
    }

    // The local timer can finish before the release message. A single
    // synchronous call is allowed to run both the payload AND its hit area.
    [ThreadStatic] private static OldSkill? _bossRelease;

    private static bool UsesHostRelease(Mob mob, string id)
    {
        if (mob is TimeKeeper && id == "levelUpRadius") return false;
        if (mob is Pitcher && id == "throwHardy") return true;
        if (mob is Fugitive && id == "charge") return true;
        // The AI can enqueue cc4 before finishing cc3, then turn or move
        // before it actually starts charging. Only the prepare cue has
        // the final origin, facing and target strip for these attacks.
        if (IsGroundStrike(mob, id) || mob is Spiker && id == "spikes" ||
            mob is U28_VacuumCleaner && id == "groundSpikes") return true;
        if (IsLinkedWeapon(mob, id)) return true;
        // A local charge completion followed by the host release would
        // restart the rotation, its hit timer and the movement lock.
        if (mob is Spinner or CastleKnight && id == "spin") return true;
        if (mob is Shocker && id == "shock") return true;
        if (mob is SpikedSatyr && id == "roll") return true;
        if (IsElectricSkill(id)) return true;
        // Beast lasers are already fully cued at telegraph time.
        if (mob is DookuBeast && IsBeastLaser(id)) return false;
        return mob is HandBase or AmazonBase or BeholderTtcl or Medusa ||
               BossSyncHelpers.IsBossMob(mob);
    }

    private static bool WaitForHostRelease(Mob mob, string id, OldMobSkill skill)
    {
        if (UsesHostRelease(mob, id)) return true;
        // Ordinary wind-ups also send @oldcc. Their local timer can finish
        // just before that packet, or after the host interrupted the charge.
        // Preserve vanilla queueing and wind-up. Only gate the damaging release.
        // Personal encounters and movement skills have no matching host cue.
        return skill.chargeMaxF > 0 && mob is not Imp && !BossSyncHelpers.IsBossMob(mob) &&
               !(mob is Pitcher && id == "grabHardy") &&
               !IsHostMovement(mob, id) && IsSyncMob(mob);
    }

    private static Hand? GiantChargeHand(HandBase hand) =>
        hand.giant is { destroyed: false } giant ? (hand.right ? giant.rightHand : giant.leftHand) : null;

    private static void ReplayHostRelease(Mob mob, string id, OldMobSkill skill, int? data, int direction, int sequence = 0)
    {
        if (mob.destroyed || mob.life <= 0 || skill.destroyed || !WorldSync.SameRuntimeObject(skill.owner, mob))
            return;
        if (mob is Dooku d && id is "shootGrid" or "magmaBall" && direction is 1 or -1)
            d.lockedDir = direction;
        if (mob is GardenerBoss && id == "hoe" && direction is 1 or -1)
            mob.dir = direction;
        if (mob is Death death && id is "bigScytheAtkDown" or "bigScytheAtkUp" or "scytheThrow")
        {
            if (direction is -1 or 1) death.dir = direction;
            if (id == "scytheThrow") SoulFights.GetOrCreateValue(death).ThrowDestination = data ?? 0;
        }
        if (mob is DookuBeast beast && id is "platformStomp" or "platformStompFromBg" &&
            beast.targetStpPf is not { destroyed: false, enabled: true }) return;
        if (mob is HandBase hand)
        {
            if (hand.giant is not { destroyed: false } || (id == "shootGrid" && hand.shootGrid == null))
                return;
            if (id == "chargeSuper")
            {
                // Both hands contribute to the same three shoulder slots per side.
                if (data is not (>= 1 and <= 3) || GiantChargeHand(hand) is not { } main) return;
                main.superCharges = data.Value - 1;
            }
        }

        // OldSkill.update invokes this callback BEFORE execute. Do not run it
        // again if the local charge completed first or this is an instant skill.
        bool deferred = mob is Pitcher && id == "throwHardy" || IsJavelinSkill(mob, id) ||
                        mob is AnchorGuy && id == "anchorThrow" ||
                        mob is KingsHand && id == "shieldCharge" ||
                        DefersChargeImpact(mob, id, skill);
        if (!deferred && skill.chargeF > 0)
        {
            skill.chargeF = 0;
            TryInvokeOldSkillChargeComplete(skill);
        }
        if (mob.destroyed || skill.destroyed || mob._level == null) return;
        var previous = _bossRelease;
        _bossRelease = skill;
        try
        {
            if (deferred)
            {
                // These callbacks arm a hit area or create/consume an entity.
                // Run once even if the local timer elapsed first.
                skill.chargeF = 0;
                if (mob is JavelinSnake thrower && id == "javelinThrow")
                    AlignJavelinRelease(thrower, direction);
                TryInvokeOldSkillChargeComplete(skill);
                if (mob is JavelinSnake arrival && id == "teleport")
                    AlignJavelinRelease(arrival, direction, skill);
            }
            if (mob.life > 0 && !mob.onDieDone && CanUseAttack(skill, skill.owner, mob))
            {
                if (mob is Medusa medusa && id == "gorgonLook")
                    Gazes.GetOrCreateValue(medusa).Sequence = sequence;
                // The one-shot release permission is consumed before the native
                // area iterator runs. Keep its reply id through the contacts.
                if (mob is Queen cutter && id == QueenCutSkill && !ChooseCutTarget(cutter)) return;
                if (mob is Queen && IsQueenBlade(id))
                {
                    var prior = _queenStrike;
                    _queenStrike = (skill, sequence);
                    try { skill.execute(null); }
                    finally { _queenStrike = prior; }
                }
                else if (mob is Medusa snake && id is "frenzy" or "frenzyFollowUp")
                    ReplayFrenzy(snake, skill, sequence);
                else if (mob is Dooku vampire && DraculaDelay(id) is { } delay)
                    CaptureDraculaRows(vampire, skill, delay, sequence);
                else if (mob is DookuBeast dragon && id == "phaseAttack")
                    ReplayMagmaBall(dragon, skill);
                else if (mob is DookuBeast swarm && id == "batVolley")
                    CaptureSwarm(swarm, skill, sequence);
                else if (mob is KingsHand king && IsThroneCast(id) && data is > 0)
                {
                    int start = king._level.entities.length;
                    skill.execute(null);
                    SyncThroneCast(king, id, start, sequence, data);
                }
                else skill.execute(null);
                if (mob is Dooku { destroyed: false, grabbedHero: { } held } dracula && id == "grab" &&
                    WorldSync.SameRuntimeObject(held, WorldSync.me))
                {
                    BloodGrips.GetOrCreateValue(dracula).LocalDeadline = Environment.TickCount64 + 6000;
                    ReportBossVictim(dracula, NetNode.BloodReport, sequence);
                    if (dracula.forcedNextAttack?.Index == DookuAction.Indexes.SoulEater)
                        dracula.forcedNextAttack = null;
                }
                if (mob is Queen queen && id == "grabHero" && HasQueenVictim(queen) &&
                    WorldSync.SameRuntimeObject(queen.grabbedHero, WorldSync.me) &&
                    queen.throwHeroSkill is { chargeF: > 0 } && WorldSession is { IsHost: false } net)
                    SendQueenReaction(net, queen, NetNode.QueenReaction.Grabbed, sequence);
                if (mob is AmazonSurvival { destroyed: false, ccTouched: true } sister && id == "cc" && sequence > 0)
                    ReportFlailHit(sister, sequence);
            }
        }
        finally { _bossRelease = previous; }
    }

    private static void InstallBossAimHooks()
    {
        InstallSwordRain();
        InstallDraculaVolley();
        InstallBeastFloors();
        InstallBeastProjectiles();
        dc.Hook_Fx.berserkEndSmokeBomb += (orig, fx, x, y, radius, color) =>
        {
            // The landing puff is emitted inside execute, before the normal
            // post-release position correction. Leave the takeoff cloud alone.
            if (_smokeLanding is { } landing)
            {
                x = landing.X;
                y = landing.Y;
            }
            orig(fx, x, y, radius, color);
        };
        Hook_TimeKeeper.behaviourAi += RunTimeKeeperAi;
        Hook_Mob.hasSkillCharging += CheckTimeKeeperMovement;
        Hook_OldMobSkill.prepare += PrepareScriptedSkill;
        Hook_OldSkill.interrupt += InterruptOldSkill;
        Hook_HandBase.updateStomp += AimGiantStomp;
        Hook_Beholder.dashTo += KeepEyeFiringDistance;
        Hook_Medusa.tryStopFrenzyAttack += CheckMedusaFrenzy;
        Hook_Medusa.fixedUpdate += FinishFrenzyDecision;
        Hook_AmazonTactic.getShootingTarget += (orig, archer) =>
        {
            var point = orig(archer);
            // A lamp, a chase marker or another scripted shot must keep its own point.
            if (point != null && archer.curTargetIsHero && IsArenaAttacker(archer) &&
                archer.curTargetEntity is Hero && RemoteAim(archer) is { } target)
            {
                archer.curTargetEntity = target;
                point.cx = target.cx;
                point.cy = target.cy - 1;
            }
            return point!;
        };
        InstallDeathSickles();
        Hook_DookuBeast.createFirePillar += (orig, beast) =>
        {
            // A phase transition can cancel local kindleFire callbacks. Leave
            // timing to the host and play each confirmed pillar exactly once.
            if (LobbySession.NetRef is not { IsAlive: true, HasRemote: true } net)
            {
                orig(beast);
                return;
            }
            if (!net.IsHost)
            {
                if (PillarReplay is { } point && WorldSync.SameRuntimeObject(point.Owner, beast))
                    orig(beast);
                return;
            }
            var target = ScriptTarget(beast) ?? beast._level?.game?.hero;
            if (target == null) return;
            int x = target.cx, y = target.cy;
            var prior = PillarReplay;
            PillarReplay = (beast, x, y);
            try { orig(beast); }
            finally { PillarReplay = prior; }
            if (x is >= 0 and < 1024 && y is >= 0 and < 1024)
                TrySendHostMobAttack(beast, PillarEvent, false,
                    (beast.firePillarCount & 2047) << 20 | y << 10 | x);
        };
        Hook_FirePillar.init += (orig, pillar) =>
        {
            // Leave preplaced hazards alone.
            if (PillarReplay is { } point && WorldSync.SameRuntimeObject(point.Owner, pillar.dooku))
                AimPillar(point.Owner, pillar, point.X, point.Y);
            orig(pillar);
        };
        InstallDraculaGrip();
        InstallDraculaBackdrop();
        InstallKeeperHook();
        InstallDeathChains();
        Hook_Death.hoverHero += AimDeathHover;
        Hook_Death.chooseNextAction += AimDeathMove;
        Hook_DookuBeast.canPickANewAction += CheckBeastCounter;
        Hook_DookuBeast.startAction += (orig, beast, action, forced) =>
        {
            var started = orig(beast, action, forced);
            if (started && action.Index == DookuBeastAction.Indexes.OnHeroHeadLaser &&
                ScriptTarget(beast) is KingSkin target)
            {
                beast.headlaserTargetX = target.cx * PixelsPerCase;
                beast.headlaserTargetY = target.cy * PixelsPerCase;
            }
            if (started && LobbySession.NetRef is { IsHost: true, HasRemote: true })
                SendBeastLaser(beast, action);
            return started;
        };
    }

    // behaviourAi already tried the proximity counter against game.hero.
    // During falling rocks it then declines a regular move. Offer the same
    // counter to the other live players, at most once per decision.
    private static bool CheckBeastCounter(Hook_DookuBeast.orig_canPickANewAction orig, DookuBeast beast)
    {
        if (orig(beast)) return true;
        const int fallingRocks = 1635778560, laserCooldown = 195035136;
        if (WorldSession is not { IsHost: true } || !beast.ready || beast.destroyed ||
            beast.life <= 0 || beast.curAction is not DookuBeastAction.Idle || beast.forcedNextAttack != null ||
            beast.nextAnticipatedAttack is DookuBeastAction.PhaseAttack ||
            beast.bossLevel <= 1 && beast.currentBossCells != 5 ||
            beast.cd?.fastCheck is not { } timers || !timers.exists(fallingRocks) || timers.exists(laserCooldown) ||
            WorldSync.IsLocalBossIntroCineActive() || OwnsOutro(beast)) return false;

        for (int seat = 2; seat <= CoopParty.Capacity; seat++)
        {
            var player = ResolveHostPlayerCombatEntity(seat);
            if (player == null || !IsPreservablePlayerCombatTargetForMob(beast, player) ||
                Math.Abs(beast.cx - player.cx) >= 6) continue;
            beast.forcedNextAttack = new DookuBeastAction.TargetedHeadLaser();
            beast.pickNextAction();
            break;
        }
        return false;
    }

    private const string PillarEvent = "@dookuPillar";
    [ThreadStatic] private static (DookuBeast Owner, int X, int Y)? PillarReplay;

    private static void AimPillar(DookuBeast beast, FirePillar pillar, int x, int y)
    {
        if (pillar is not FirePillarHorizontal)
        {
            bool above = false, below = true;
            double offset = 0;
            pillar.dookuPf = beast.getPfOnXPos(x, Ref<bool>.From(ref above),
                Ref<bool>.From(ref below), Ref<double>.From(ref offset));
        }
        pillar.cx = x;
        pillar.cy = y;
    }

    private static void ReplayBeastPillar(DookuBeast beast, int? packed)
    {
        if (packed is not int data || data <= 0 || !beast.ready || beast.life <= 0 ||
            !IsInHeroRoom(beast) || WorldSync.IsLocalBossIntroCineActive()) return;
        int x = data & 1023, y = (data >> 10) & 1023;
        if (x >= beast._level.map.wid || y >= beast._level.map.hei) return;

        // The native counter selects horizontal pillars in Boss Rush. Keep the
        // counter aligned even if the replica joined part-way through a volley.
        var prior = PillarReplay;
        PillarReplay = (beast, x, y);
        try
        {
            beast.firePillarCount = (data >> 20) - 1;
            beast.createFirePillar();
        }
        finally { PillarReplay = prior; }
    }

    private static bool IsBeastLaser(string id) =>
        id is "headLaser" or "onHeroHeadLaser" or "targetHeadLaser";

    // These OldMobSkills are prepared directly by startAction, bypassing
    // prepareOnOwnerTarget. By the time execute fires the sweep has advanced.
    private static void SendBeastLaser(DookuBeast beast, DookuBeastAction action)
    {
        var skill = action.Index switch
        {
            DookuBeastAction.Indexes.HeadLaser => "headLaser",
            DookuBeastAction.Indexes.OnHeroHeadLaser => "onHeroHeadLaser",
            DookuBeastAction.Indexes.TargetedHeadLaser when beast.targetHLPf != null => "targetHeadLaser",
            _ => null
        };
        if (skill == null) return;

        int x = (int)beast.headlaserTargetX, y = (int)beast.headlaserTargetY;
        int step = skill == "headLaser" ? beast.targetIndex : 0;
        if (x is <= 0 or > 0x3fff || y is <= 0 or > 0x3fff || (uint)step > 3) return;
        // Two 14-bit pixel coordinates and the step within a four-point sweep.
        TrySendHostMobAttack(beast, OldSkillPreparePacketPrefix + skill, false,
            x | (y << 14) | (step << 28));
    }

    private static void PrepareBeastLaser(DookuBeast beast, string skillId, OldSkill skill, int? aim)
    {
        if (aim is not int data || data <= 0 || !beast.ready || beast.life <= 0 ||
            !IsInHeroRoom(beast) || WorldSync.IsLocalBossIntroCineActive()) return;

        int x = data & 0x3fff, y = (data >> 14) & 0x3fff, step = data >> 28;
        if (x == 0 || y == 0 || step > 3) return;
        if (skillId == "headLaser")
        {
            // The deck order differs between peers. Select the local pattern
            // that hits this point, preserving vanilla platform references.
            if (beast.laserTl?.a?.array is not dc.hl.types.ArrayObj deck) return;
            dc.hl.types.ArrayObj? pattern = null;
            for (int i = 0; i < deck.length; i++)
            {
                if (deck.getDyn(i) is dc.hl.types.ArrayObj path && step < path.length &&
                    path.getDyn(step) is Hashlink.Virtuals.virtual_pf_pos_ point && point.pos * PixelsPerCase == x)
                {
                    pattern = path;
                    break;
                }
            }
            if (pattern == null) return;
            beast.actualTl = pattern;
            beast.targetIndex = step;
            beast.queueCount = 0; // Each follow-up comes from the host's next startAction.
        }
        else if (skillId == "targetHeadLaser")
        {
            var platform = beast.getPfOnXPos((int)(x / PixelsPerCase) - 1,
                Ref<bool>.Null, Ref<bool>.Null, Ref<double>.Null);
            if (platform == null || platform.get_rightX() * PixelsPerCase != x) return;
            beast.targetHLPf = platform;
        }

        beast.laserS = 0;
        beast.headlaserTargetX = x;
        beast.headlaserTargetY = y;
        skill.prepare(null);
    }

    // These attacks create independent entities without calling prepareOnOwnerTarget.
    // Reuse the generation-checked, typed mob channel, bypassing the skill queue.
    private const string FocusEvent = "@focus";
    private sealed class ScriptFocus
    {
        public int Seat;
        public double RefreshAt;
    }
    private static readonly ConditionalWeakTable<Mob, ScriptFocus> ScriptTargets = new();

    private static void SendScriptFocus(Mob mob, dc.Entity target, int seat, double now)
    {
        if (mob is not (Death or DookuBeast)) return;
        var state = ScriptTargets.GetOrCreateValue(mob);
        if (state.Seat == seat && now < state.RefreshAt) return;
        state.Seat = seat;
        state.RefreshAt = now + 1;
        TrySendHostMobAttack(mob, FocusEvent, false, null, target);
    }

    private static dc.Entity? ScriptTarget(Boss boss)
    {
        if (LobbySession.NetRef is not { HasRemote: true } net || WorldSync.IsMainLevelTransitionActive ||
            !boss.ready || boss.destroyed || boss.life <= 0 || !ScriptTargets.TryGetValue(boss, out var focus))
            return null;
        if (!net.IsHost)
            return TryResolveClientDirectPlayerCombatTarget(boss, focus.Seat, out var remote) ? remote : null;
        var target = ResolveHostPlayerCombatEntity(focus.Seat);
        return target != null && IsPreservablePlayerCombatTargetForMob(boss, target) ? target : null;
    }

    private static void PrepareBossAim(Mob mob)
    {
        // The sisters' native combo code can select the single-player Hero
        // again between consecutive shots, after the normal AI update.
        if (mob is AmazonBase && mob.aTarget is Hero or KingSkin &&
            HostThreats.TryGetValue(HostCombatActor(mob), out var threat) &&
            ResolveHostPlayerCombatEntity(threat.Current) is { } chosen &&
            IsPreservablePlayerCombatTargetForMob(mob, chosen))
            ApplyPartyTarget(mob, chosen, true);

        if (mob is Death { isChokingHero: false } death &&
            death.currentAction?.Index is DeathAction.Indexes.BigScytheAttack
                or DeathAction.Indexes.SoulShot or DeathAction.Indexes.SoulBlast or DeathAction.Indexes.SoulUltimate &&
            RemoteAim(death) is { } focus)
            death.dir = GetWorldX(focus) < GetWorldX(death) ? -1 : 1;
    }

    private static bool PrepareScriptedSkill(Hook_OldMobSkill.orig_prepare orig, OldMobSkill skill, int? data)
    {
        if (!CanUseAttack(skill, skill.owner)) return false;
        if (LobbySession.NetRef is not { HasRemote: true } net) return orig(skill, data);
        if (skill.owner is Mob owner && skill.id?.ToString() is { Length: > 0 } action)
        {
            // Only the host selects a mushroom by contact. A replica that
            // independently grabbed a different partner would leave it hidden.
            if (!net.IsHost && owner is Pitcher && action == "grabHardy") return false;
            if (IsHostMovement(owner, action) && IsSyncMob(owner))
            {
                if (!net.IsHost || !CanPrepareMovement(owner, action)) return false;
            }
            if (net.IsHost && owner is AnchorGuy && action == "anchorThrow" && !RefreshWeaponTarget(owner))
                return false;
            if (!net.IsHost && UsesHostRelease(owner, action) && !IsClientNetworkAttackReplayAllowed(owner))
                return false;
            if (owner is DookuBeast bats && action == "batVolley")
                return PrepareSwarm(orig, skill, bats, data, net);
            if (UsesDirectPrepare(owner, action) || owner is Pitcher && action == "throwHardy" ||
                SendsDirectCue(owner, action))
            {
                if (owner is DookuBeast beast)
                {
                    if (action == "screenFlight") return PrepareFlight(orig, beast, skill, data, net);
                    // The return from the background samples game.hero.cx.
                    // Choose before the telegraph and retain the same platform
                    // through impact, even if the boss changes focus.
                    if (net.IsHost && action == "platformStompFromBg" &&
                        (RemoteAim(beast) ?? (beast.aTarget == null ? ScriptTarget(beast) as KingSkin : null)) is { } victim)
                        beast.targetStpPf = beast.getPfOnXPos(victim.cx, Ref<bool>.Null, Ref<bool>.Null, Ref<double>.Null);
                    if (beast.targetStpPf is not { destroyed: false, enabled: true }) return false;
                }
                var prepared = orig(skill, data);
                if (prepared && net.IsHost && owner is AmazonSurvival sister && action == "wreckingBallThrow" &&
                    RemoteAim(sister) is { } aim)
                    SetFlailAim(sister, FlailAim(sister, aim), sister.dir, true);
                if (prepared && net.IsHost)
                    TrySendHostMobAttack(owner, OldSkillPreparePacketPrefix + action, false, null);
                return prepared;
            }
        }
        if (skill.owner is Queen queen && queen.nemesisTarget is KingSkin remote &&
            WorldSync.SameRuntimeObject(skill, queen.tauntAtk))
        {
            // The optional skin-specific line in taunt expects a Hero.
            // Use the normal line without changing the actual attack target.
            queen.nemesisTarget = null;
            try { return orig(skill, data); }
            finally { if (!queen.destroyed && queen.nemesisTarget == null) queen.nemesisTarget = remote; }
        }
        if (skill.owner is AmazonTactic archer && skill.id?.ToString() == "shoot" &&
            (!net.IsHost || archer.curTargetIsHero || archer.curTarget == null))
        {
            // The client replays skills without running the AI which normally
            // initializes both fields. A missing point skips creation of all
            // three reticles and makes the vanilla interrupt callback unsafe.
            if (archer.aTarget is not { } target || !IsPreservablePlayerCombatTargetForMob(archer, target))
                return false;
            archer.curTarget = new dc.tool.CPoint(target.cx, target.cy - 1);
            archer.curTargetEntity = target;
            archer.curTargetIsHero = true;
        }
        return orig(skill, data);
    }

    private static void InterruptOldSkill(Hook_OldSkill.orig_interrupt orig, OldSkill skill)
    {
        if (skill.destroyed || (skill.owner is Mob owner && !CanUseAttack(skill, owner)))
        {
            skill.resetCharge();
            return;
        }
        if (_servantUpdate.AfterAi && skill.owner is AmazonBase sister &&
            WorldSync.SameRuntimeObject(sister.teleJump, skill) && SkipServantRecall(sister)) return;
        if (LobbySession.NetRef is not { HasRemote: true } ||
            skill.owner is not AmazonTactic archer || skill.id?.ToString() != "shoot" ||
            (archer.amazonTargetFxBig != null && archer.amazonTargetFxMedium != null &&
             archer.amazonTargetFxLittle != null))
        {
            orig(skill);
            return;
        }

        // An interrupted or partially initialized replay may own only some
        // particles. Still run the native cooldown, reset and animation logic.
        var callback = skill.dynOnInterrupt;
        skill.dynOnInterrupt = _ =>
        {
            archer.isChargingTargetedShoot = false;
            ReleaseReticle(archer.amazonTargetedShootArrowFx);
            ReleaseReticle(archer.amazonTargetFxBig);
            ReleaseReticle(archer.amazonTargetFxMedium);
            ReleaseReticle(archer.amazonTargetFxLittle);
            var stars = archer.shootStarsFx;
            if (stars != null)
                for (int i = 0; i < stars.length; i++)
                    ReleaseReticle(stars.getDyn(i) as HParticle);
            archer.amazonTargetedShootArrowFx = null;
            archer.shootStarsFx = null;
        };
        try { orig(skill); }
        finally { skill.dynOnInterrupt = callback; }
    }

    private static void ReleaseReticle(HParticle? particle)
    {
        if (particle == null) return;
        particle.kill();
        particle.resetAnimCursor();
    }

    private static void CheckMedusaFrenzy(Hook_Medusa.orig_tryStopFrenzyAttack orig, Medusa boss)
    {
        // An observer's empty hitbox cannot end the party's combo.
        if (WorldSession is { IsHost: false } && IsSyncMob(boss)) return;
        if (WorldSession is not { IsHost: true } || boss._level?.game?.hero is not { } local)
        {
            orig(boss);
            return;
        }

        dc.Entity target = RemoteAim(boss) ?? (dc.Entity)local;
        int side = GetWorldX(target) < GetWorldX(boss) ? -1 : 1;
        if (Frenzies.TryGetValue(boss, out var strike))
        {
            if (strike.Hit)
            {
                boss.queueAttack(boss.frenzyFollowUpAtk, false, null);
                return;
            }
            if (side == boss.frenzyDirToHero && strike.Awaiting(Environment.TickCount64))
            {
                // Non-final misses already lead into the next swing. Only the
                // last miss would stop the animation and start recovery.
                if (boss.frenzyMissed + 1 >= boss.frenzyMissedMax)
                {
                    strike.Deferred = true;
                    return;
                }
                strike.ProvisionalMiss = boss.frenzyMissed + 1;
            }
        }
        // Vanilla tests whether the victim crossed sides since the last lunge.
        // Translate that one comparison into its local coordinate reference.
        int before = boss.frenzyDirToHero;
        int localSide = GetWorldX(local) < GetWorldX(boss) ? -1 : 1;
        boss.frenzyDirToHero = before == side ? localSide : -localSide;
        try { orig(boss); }
        finally { if (!boss.destroyed) boss.frenzyDirToHero = before; }
        if (!boss.destroyed && side == before && boss.frenzyMissed >= boss.frenzyMissedMax)
            TrySendHostMobAttack(boss, ContactChange, false, (int)ContactSignal.StopFrenzy);
    }

    private const int KeeperCircleTimer = 1759510528;
    private const string KeeperSmoke = OldSkillExecutePacketPrefix + "smokeBomb";
    [ThreadStatic] private static (double X, double Y)? _smokeLanding;

    // Smoke rolls both a new cell and a delay. Keep the native sword effects
    // and cooldown, including the native cancellation on level-up and death.
    private static void ReplayKeeperSmoke(TimeKeeper keeper, NetNode.MobAttack cue, ClientMobAttackIntent intent)
    {
        if (!keeper.ready || keeper.isBeaten || KeeperChangingPhase(keeper) || !ValidSkillOrigin(keeper, cue) ||
            cue.Data is not int value || (value >> 20) != keeper.bossLevel ||
            (value & 0xfffff) is <= 0 or > 600000 || keeper._level?.fx == null ||
            (IsMobCulledLocally(keeper) && !IsInitializedArenaActor(keeper))) return;

        var prior = _smokeLanding;
        _smokeLanding = (cue.X, cue.Y - keeper.hei * .5);
        try { WithClientNetworkAttackReplayContext(keeper, () => TryReplayPlainCharge(keeper, intent)); }
        finally { _smokeLanding = prior; }
        if (keeper.destroyed || keeper.isBeaten ||
            keeper.cd?.fastCheck?.get(KeeperCircleTimer) is not dc.tool._Cooldown.CdInst { frames: > 0 } timer) return;
        var foot = MobFoot.FromPixels(cue.X, cue.Y);
        keeper.setPosCase(foot.Cx, foot.Cy, foot.Xr, foot.Yr);
        timer.frames = (value & 0xfffff) / 1000d;
    }

    // TimeKeeper.startShuriken rolls the volley size once. Each release
    // immediately prepares the next shot with a shorter timer. Only the
    // first prepare is a new command, even if the next packet is delayed.
    [ThreadStatic] private static OldSkill? _shurikenChain;

    private static void ReplayShuriken(TimeKeeper keeper, ClientMobAttackIntent intent)
    {
        if (intent.Data is not (>= 1 and <= 7) || keeper.shurikenShootAttk is not { destroyed: false } skill ||
            !keeper.ready || keeper.life <= 0) return;
        RegisterClientNetworkAttackExecuted(keeper);
        TrySetClientMobAttackTarget(keeper, intent.TargetUserId, intent.AttackDir, forceRetarget: true);
        if (!HasShurikenTarget(keeper)) return;
        keeper.curShurikenAttk = intent.Data.Value;
        var previous = _bossRelease;
        _bossRelease = skill;
        try { skill.execute(null); }
        finally { _bossRelease = previous; }
    }

    private static bool HasShurikenTarget(TimeKeeper keeper)
    {
        if (keeper.destroyed || keeper.life <= 0 || keeper._level == null) return false;
        if (keeper.nemesisTarget is { } focus && IsPreservablePlayerCombatTargetForMob(keeper, focus)) return true;
        if (keeper.aTarget is not { } target || !IsPreservablePlayerCombatTargetForMob(keeper, target)) return false;
        keeper.nemesisTarget = target;
        return true;
    }

    [ThreadStatic] private static TimeKeeper? _timeKeeperMovement;

    private static void RunTimeKeeperAi(Hook_TimeKeeper.orig_behaviourAi orig, TimeKeeper boss)
    {
        // The first confirmed pull or the last miss closes this window.
        if (KeeperPulls.TryGetValue(boss, out var pull) && pull.Returned && pull.Pending.Any &&
            pull.Sequence > 0 && Environment.TickCount64 < pull.Deadline &&
            WorldSession is { IsHost: true }) return;
        if (boss.nemesisTarget is not KingSkin || boss.isInDanger || boss.isDashing)
        {
            orig(boss);
            return;
        }
        var previous = _timeKeeperMovement;
        _timeKeeperMovement = boss;
        try { orig(boss); }
        finally { _timeKeeperMovement = previous; }
    }

    private static bool CheckTimeKeeperMovement(Hook_Mob.orig_hasSkillCharging orig, Mob mob)
    {
        var charging = orig(mob);
        var boss = _timeKeeperMovement;
        if (boss == null || !WorldSync.SameRuntimeObject(mob, boss)) return charging;
        // v35's first query gates movement. The native path immediately casts
        // nemesisTarget to Hero to check climbing, aborting AI for KingSkin.
        // Consume only that gate. The second query and all skill selection stay native.
        _timeKeeperMovement = null;
        if (charging || boss.nemesisTarget is not KingSkin) return charging;
        const int movementLock = 1774190592;
        if (boss.cd?.fastCheck?.exists(movementLock) == true || boss.move == null ||
            boss.aTarget is not { destroyed: false, life: > 0 } target) return true;
        var x = GetWorldX(target) - GetWorldX(boss);
        var y = GetWorldY(target) - target.hei / 2 - GetWorldY(boss) + boss.hei / 2;
        if (x * x + y * y > 9 * PixelsPerCase * PixelsPerCase)
            boss.move.@goto(target.cx, boss.cy);
        else
        {
            boss.move.stop();
            boss.lookAtDelayed(target);
        }
        return true;
    }

    // Use the selected Entity only for positional math. Never replace Game.hero,
    // or pass the remote KingSkin into an operation that requires a Hero.
    private static KingSkin? RemoteAim(Mob mob)
    {
        if (LobbySession.NetRef is not { IsHost: true, HasRemote: true } ||
            WorldSync.IsMainLevelTransitionActive || mob.destroyed || mob.life <= 0 ||
            mob is Boss { ready: false } || mob.aTarget is not KingSkin target ||
            WorldSync.IsLocalBossIntroCineActive() || !IsPreservablePlayerCombatTargetForMob(mob, target))
            return null;
        return target;
    }

    private static void AimGiantStomp(Hook_HandBase.orig_updateStomp orig, HandBase hand)
    {
        // Only the initial tracking arc reads Game.hero. The slam and recovery
        // are unconditional native movement, including the separate double slam.
        const int trackCooldown = 1088421888;
        var giant = hand.giant;
        if (giant is not { ready: true, destroyed: false } ||
            hand.cd?.fastCheck?.exists(trackCooldown) != true || RemoteAim(hand) is not { } target)
        {
            orig(hand);
            return;
        }
        var dx = hand.dx;
        var dy = hand.dy;
        orig(hand);
        if (hand.destroyed || hand.cd?.fastCheck?.exists(trackCooldown) != true) return;
        var left = (giant.combatZoneCXMin + 2) * PixelsPerCase;
        var right = (giant.combatZoneCXMax - 2) * PixelsPerCase;
        if (left >= right) return;
        var x = Math.Clamp(GetWorldX(target), left, right) - GetWorldX(hand);
        var y = (giant.combatZoneCYMax - 6) * PixelsPerCase - GetWorldY(hand);
        (hand.dx, hand.dy) = BossAim.Redirect(dx, dy, hand.dx, hand.dy, x, y, PixelsPerCase);
    }

    private static void AimDeathHover(Hook_Death.orig_hoverHero orig, Death death)
    {
        var dx = death.dx;
        var dy = death.dy;
        orig(death);
        if (death.isChokingHero || RemoteAim(death) is not { } target ||
            death._level?.game is not { hero: { } hero } game) return;
        // Keep the native orbital oscillation and acceleration around the new center.
        double time = game.framesToSec(game.ftime);
        var x = GetWorldX(target) + (hero.get_headX() - GetWorldX(hero)) +
                Math.Cos(2 * time) * 5 * PixelsPerCase - GetWorldX(death);
        var y = GetWorldY(target) + (hero.get_headY() - GetWorldY(hero)) -
                2 * PixelsPerCase - (GetWorldY(death) - death.hei / 2);
        (death.dx, death.dy) = BossAim.Redirect(dx, dy, death.dx, death.dy, x, y, 0);
        death.dir = GetWorldX(target) < GetWorldX(death) ? -1 : 1;
    }

    private static void AimDeathMove(Hook_Death.orig_chooseNextAction orig, Death death)
    {
        var previous = death.moveDest;
        orig(death);
        if (death.moveDest is not { } dest || WorldSync.SameRuntimeObject(previous, dest) ||
            death.isChokingHero || RemoteAim(death) is not { } target ||
            death._level?.game?.hero is not { } hero || death.arenaLeft == null || death.arenaRight == null)
            return;
        // The two melee approaches stop at a fixed distance from their victim.
        // Wall-to-wall attacks retain the side selected by the native script.
        if (death.nextAction.Index is not (DeathAction.Indexes.BigScytheAttack or DeathAction.Indexes.SoulBlast)) return;
        double gap = Math.Abs(dest.x - GetWorldX(hero)) / PixelsPerCase;
        if (Math.Abs(gap - 3) > 0.001 && Math.Abs(gap - 1) > 0.001) return;
        dest.x = BossAim.Approach(GetWorldX(death), GetWorldX(target), gap * PixelsPerCase,
            death.arenaLeft.cx * PixelsPerCase, (death.arenaRight.cx + 1) * PixelsPerCase);
        dest.y += GetWorldY(target) - GetWorldY(hero);
    }
}
