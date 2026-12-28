using dc.en;
using dc.pr;
using ModCore.Utilities;
using Serilog;
using dc;
using HaxeProxy.Runtime;
using dc.shader;
using dc.hl.types;
using Hashlink.Virtuals;
using dc.libs.heaps.slib;
using SeamlessCoop.Ghost.GhostBase;
using SeamlessCoop.Core.Abstractions;
using SeamlessCoop.Core.Services;
using SeamlessCoop.Ghost.Rendering;

namespace SeamlessCoop
{
    public class GhostHero
    {
        internal static void PlaceRemoteFeet(Entity actor, double x, double y, bool riding)
        {
            // Preserve the lift's existing sub-pixel offset. On a floor use
            // the open tile with yr=1, including for an off-layer combat
            // proxy. A 0.2px gap fails vanilla AI's exact ground check.
            if (riding || y <= 0)
            {
                actor.setPosPixel(x, riding ? y - 0.2d : y);
                return;
            }
            var feet = Mobs.MobsSynchronization.MobFoot.FromPixels(x, y);
            actor.setPosCase(feet.Cx, feet.Cy, feet.Xr, feet.Yr);
        }

        /// <summary>
        /// Shared label renderer for all ghost entities. Labels are keyed by entity,
        /// so one instance serves every GhostHero.
        /// </summary>
        private static readonly IGhostRenderer _labelManager =
            new GhostLabelManager(new DisplayScaleProvider());

        private readonly Hero _me;
        private static ILogger? _log;

        public int PlayerId { get; }

        public GhostKing king = null!;
        public KingHead.Kinghead kinghead = null!;


        public GhostHero(
        int playerId,
        dc.pr.Game game,
        Hero me,
        ILogger logger,
        WorldSync entry)
        {
            PlayerId = playerId;
            _ = game;
            _ = entry;
            _me = me;
            _log = logger;
        }


        // Some native attacks iterate the opposing team's members instead
        // of inspecting aTarget. Only the AI authority should register remote
        // actors. A guest still needs its visual replicas for attack playback.
        internal static void SetCombatTarget(Entity actor, bool enabled)
        {
            if (actor.destroyed) return;
            // The downed-state refresh also runs while a living player is
            // below Dracula's platforms. Wait for the owner's return position.
            if (enabled && actor is GhostKing { InBeastFall: true }) return;
            if (LobbySession.NetRef is { IsHost: true })
                actor.set_targetable(enabled);
            else
                actor._targetable = enabled;
        }

        public GhostKing CreateGhostKing(Level level, string? label = null)
        {

            king = new GhostKing(level, (int)-1000, (int)-1000);
            king.init();
            king.set_level(level);
            king.set_team(level.teamHero);
            SetCombatTarget(king, true);
            king.hasWineGlass = false;
            king.lifeBarAbove = true;
            king.initLife(100, 100);
            king.hasRepelling = true;
            king.collisionMode = new CollisionMode.Normal();
            king.hasEntityTouchChecks = true;
            king.onActivate(_me, true);
            king.canBeActivated(_me);
            king.needsLongPress = true;
            king.hasEntityTouchChecks = true;


            bool sics = false;
            king.enableAllPhysics(Ref<bool>.From(ref sics));
            king.visible = true;
            if (!string.IsNullOrWhiteSpace(label))
                SetLabel(king, label);
            king.spr._animManager.play("idle".AsHaxeString(), null, null).loop(null);
            return king;
        }

        public void disposeKing(GhostKing k)
        {
            if (k == null)
                return;

            if (ReferenceEquals(king, k))
                king = null!;

            // Лейблы теперь управляются GhostLabelManager автоматически

            DisposeKingRuntime(k);
        }

        public static void DisposeKingRuntime(GhostKing k)
        {
            if (k == null)
                return;

            List<Exception>? failures = null;
            try
            {
                Level? level = null;
                try { level = k._level; } catch { }

                try
                {
                    if (k.spr != null)
                    {
                        ColorMap shader = (ColorMap)k.spr.getShader(ColorMap.Class);
                        // HSprite.onRemove needs lib to unregister itself. Clearing it
                        // here strands a dead sprite at the head of SpriteLib.children.
                        if (shader != null)
                            k.spr.removeShader(shader);
                    }
                }
                catch (Exception ex)
                {
                    failures ??= new List<Exception>();
                    failures.Add(ex);
                }

                try
                {
                    if (!k.destroyed)
                    {
                        k.set_targetable(false);
                        k.destroy();
                    }
                }
                catch (Exception ex)
                {
                    failures ??= new List<Exception>();
                    failures.Add(ex);
                }

                // Entity.dispose removes itself from entitiesGC and clears cd.
                // Complete the matching unregister here, even for a paused room.
                // Draining the whole level's GC would also dispose unrelated
                // attackers while their skill callbacks may still be running.
                try
                {
                    if (k.destroyed && k.cd != null) k.dispose();
                }
                finally
                {
                    if (level != null) RemoveKingFromLevelCollections(level, k);
                }
            }
            catch (Exception ex)
            {
                failures ??= new List<Exception>();
                failures.Add(ex);
            }

            if (failures != null && failures.Count > 0)
                _log?.Warning("[NetMod] GhostKing dispose reported {Count} step failure(s)", failures.Count);
        }

        private static void RemoveKingFromLevelCollections(Level level, GhostKing k)
        {
            level.entities?.remove(k);
            level.qTreeEntities?.remove(k);
            level.savedEntities?.remove(k);
            level.entitiesGC?.remove(k);

            ArrayBytes_Int? clids = null;
            try { clids = k.getEntityCLIDS(); } catch { }
            if (clids == null || level.entitiesByClass == null)
                return;

            for (var i = 0; i < clids.length; i++)
            {
                var entries = level.entitiesByClass.get(clids.getDyn(i)) as ArrayObj;
                entries?.remove(k);
            }
        }

        /// <summary>
        /// Strip any GhostKing instances from a level's entity collections so they cannot leak into
        /// MSave / Continue. Safe to call during level create and immediately before writeSave.
        /// </summary>
        public static int PurgeGhostKingsFromLevel(Level? level)
        {
            if (level == null)
                return 0;

            var ghosts = new HashSet<GhostKing>();
            CollectGhostKings(level.entities, ghosts);
            CollectGhostKings(level.qTreeEntities, ghosts);
            CollectGhostKings(level.savedEntities, ghosts);
            CollectGhostKings(level.entitiesGC, ghosts);

            foreach (var ghost in ghosts)
                DisposeKingRuntime(ghost);

            return ghosts.Count;
        }

        public static int PurgeGhostKingsFromCurrentGame()
        {
            try
            {
                Level? level = null;
                try { level = WorldSync.me?._level; } catch { }
                if (level == null)
                {
                    try { level = WorldSync.Instance?.game?.curLevel; } catch { }
                }

                return PurgeGhostKingsFromLevel(level);
            }
            catch
            {
                return 0;
            }
        }

        private static void CollectGhostKings(ArrayObj? entries, HashSet<GhostKing> ghosts)
        {
            if (entries == null)
                return;

            for (var i = 0; i < entries.length; i++)
            {
                if (entries.getDyn(i) is GhostKing ghost)
                    ghosts.Add(ghost);
            }
        }

        public void SetLabel(Entity entity, string? text)
        {
            // Делегируем новой системе рендеринга
            _labelManager.SetLabel(entity, text);
        }

        public void UpdateLabels()
        {
            // Делегируем новой системе рендеринга
            _labelManager.UpdateLabels();
        }

    }
}
