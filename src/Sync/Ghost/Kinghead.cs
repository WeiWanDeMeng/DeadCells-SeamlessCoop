using System;
using dc.en;
using dc.haxe.ds;
using dc.hl.types;
using dc.libs.heaps.slib;
using dc.pr;
using dc.tool;
using dc.tool._AnimationTrack;
using SeamlessCoop.Ghost.GhostBase;
using HaxeProxy.Runtime;
using ModCore.Storage;
using ModCore.Utilities;
using SeamlessCoop.Core.Constants;

namespace SeamlessCoop.KingHead
{
    public class Kinghead : HeroHead, IHxbitSerializable<object>
    {
        private Hero? me;
        private GhostKing? king;
        private dc.h2d.Object? headContainer;
        private ArrayBytes_Int? headSkeleton;
        private FPoint? kingLastHeadPos;
        private bool usesCustomRemoteHead;
        private string _cachedHeadSkeletonGroup = string.Empty;
        private double _lastForcedPosX = double.NaN;
        private double _lastForcedPosY = double.NaN;
        private double _lastBodyX, _lastBodyY, _lastBodyFrame = double.NaN;
        private const double ForcedPositionEpsilon = 0.05;

        public Kinghead()
        {
        }

        public Kinghead(Hero _me, GhostKing _kingSkin, Level level)
        {
            me = _me;
            king = _kingSkin;
            TryBindHeroField(_me);
        }

        private void TryBindHeroField(Hero? heroRef)
        {
            if (heroRef == null)
                return;

            try
            {
                this.hero = heroRef;
            }
            catch
            {
            }
        }

        object IHxbitSerializable<object>.GetData()
        {
            NativeCheckpoint.SawAvatar();
            return new();
        }

        void IHxbitSerializable<object>.SetData(object data)
        {
        }

        internal void InitializeRemote(Level parent, dc.h2d.Object attachRoot, Ref<bool> fromUI, string? headId)
        {
            headContainer = attachRoot;
            me ??= WorldSync.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            TryBindHeroField(me);

            // A null id requests the native fallback without reading any cosmetic data.
            var info = HeadSkinData.Find(headId);
            if (info == null && headId != null && headId != GameConstants.DefaultHeadSkin)
                info = HeadSkinData.Find(GameConstants.DefaultHeadSkin);

            usesCustomRemoteHead = info != null;
            this.customHead = false;
            this.forcedCustomHead = info!;
            this._customHeadInfoCache = info!;
            // The native initializer already creates the particle batches on this
            // parent using Assets.fx. The costume sprite uses a different atlas.
            InitBaseHead(parent, attachRoot, fromUI);
            TintBaseHeadEye(info == null || info.item?.ToString() == GameConstants.DefaultHeadSkin);
            this.heroHasHead = true;
            this.alwaysShowHead = true;
            this.alwaysShowEye = true;
        }

        internal void ReleaseRemote()
        {
            try { dispose(); } catch { }
            try { headContainer?.parent?.removeChild(headContainer); } catch { }
            headContainer = null;
        }

        private void InitBaseHead(Level parent, dc.h2d.Object attachParent, Ref<bool> fromUI1)
        {
            if (usesCustomRemoteHead)
            {
                base.init(parent, attachParent, fromUI1);
                return;
            }

            dc.User? user = null;
            dc.String? savedHeadSkin = null;
            bool restoreHeadSkin = false;
            try
            {
                user = dc.Main.Class.ME?.user;
                if (user != null)
                {
                    savedHeadSkin = user.heroHeadSkin;
                    restoreHeadSkin = true;
                    user.heroHeadSkin = null!;
                }

                base.init(parent, attachParent, fromUI1);
            }
            finally
            {
                if (restoreHeadSkin && user != null)
                {
                    try { user.heroHeadSkin = savedHeadSkin; } catch { }
                }
            }
        }

        private void TintBaseHeadEye(bool isBaseFlameDefault)
        {
            if (!isBaseFlameDefault)
                return;
            try
            {
                var eyeSpr = this.eye;
                if (eyeSpr == null)
                    return;

                // Mirrors the lobby default head: the base homunculus eye star
                // (fxSmallStar, Add blend) is tinted warm-orange 0xFFBF00 when usable.
                var color = eyeSpr.color;
                color.x = 1.0;
                color.y = 191.0 / 255.0;
                color.z = 0.0;
            }
            catch
            {
            }
        }

        public override void updateHeadFx(double c1)
        {
            var ghost = king;
            var local = me;
            var sprite = ghost?.spr;
            if (ghost == null || local?.spr == null || sprite == null || headContainer == null)
                return;

            // Hide the shared parent only. HeroHead does not re-enable hidden
            // particle batches on its own when a portal or revive ends.
            var show = !ghost.destroyed && ghost.visible && sprite.visible;
            if (headContainer.visible != show)
                headContainer.set_visible(show);
            if (!show)
            {
                _lastBodyFrame = double.NaN;
                return;
            }

            if (TryGetHeadSkeletonPosition(sprite, out var x, out var y))
                TrySetForcedPos(x, y);
            else if (forcedPos == null)
                return;

            // HeroHead.init binds Game.ME.hero, even for an attached head. Its
            // native update reads animation flags and opacity from that sprite.
            // Supply only the render context and restore it before leaving here.
            var savedSprite = local.spr;
            var savedAlpha = local.sprAlpha;
            var savedVisible = local.visible;
            var savedPosition = local.lastHeadPos;
            try
            {
                local.spr = sprite;
                local.sprAlpha = 1;
                local.visible = true;
                local.lastHeadPos = kingLastHeadPos ??= new FPoint(0, 0);
                UpdateBodyMotion(local, sprite, c1);
                postUpdate();
                // Both batches already inherit the remote sprite's alpha.
                // Ignore the viewer's invisibility status from HeroHead.postUpdate.
                headNormalSb.alpha = 1;
                headAddSb.alpha = 1;
                if (usesCustomRemoteHead)
                    customHeadFx();
            }
            finally
            {
                kingLastHeadPos = local.lastHeadPos;
                local.lastHeadPos = savedPosition;
                local.visible = savedVisible;
                local.sprAlpha = savedAlpha;
                local.spr = savedSprite;
            }
        }

        private void UpdateBodyMotion(Hero viewer, HSprite body, double frame)
        {
            // HeroHead uses dx + bdx and dy + bdy to lean the eye and flame.
            // Replicas are placed from snapshots, so use the displayed motion
            // (24 pixels per cell, two ftime units per physics step).
            double elapsed = frame - _lastBodyFrame;
            double x = body.x, y = body.y;
            double vx = 0, vy = 0;
            if (elapsed is > 0 and <= 12 &&
                Math.Abs(x - _lastBodyX) < 96 && Math.Abs(y - _lastBodyY) < 96)
            {
                vx = (x - _lastBodyX) / (12 * elapsed);
                vy = (y - _lastBodyY) / (12 * elapsed);
            }
            (_lastBodyX, _lastBodyY, _lastBodyFrame) = (x, y, frame);
            var saved = (viewer.dx, viewer.dy, viewer.bdx, viewer.bdy);
            try
            {
                (viewer.dx, viewer.dy, viewer.bdx, viewer.bdy) = (vx, vy, 0, 0);
                base.updateHeadFx(frame);
            }
            finally
            {
                (viewer.dx, viewer.dy, viewer.bdx, viewer.bdy) = saved;
            }
        }

        private bool TryGetHeadSkeletonPosition(HSprite? sprite, out double headX, out double headY)
        {
            headX = 0;
            headY = 0;

            if (sprite == null)
            {
                return false;
            }

            var groupName = sprite.groupName?.ToString() ?? string.Empty;
            if (headSkeleton == null || !string.Equals(_cachedHeadSkeletonGroup, groupName, StringComparison.Ordinal))
            {
                headSkeleton = ResolveHeadSkeleton(sprite);
                _cachedHeadSkeletonGroup = groupName;
            }
            if (headSkeleton == null)
            {
                return false;
            }

            var frameData = sprite.frameData;
            var pivot = sprite.pivot;
            if (frameData == null || pivot == null)
            {
                return false;
            }

            // The parent is always the remote body sprite, which supplies
            // translation and horizontal mirroring, even during a local cinematic.
            int frame = sprite.frame;
            headX = AnimationTrack_Impl_.Class.x(headSkeleton, frame) - frameData.realWid * pivot.centerFactorX;
            headY = AnimationTrack_Impl_.Class.y(headSkeleton, frame) - frameData.realHei * pivot.centerFactorY;
            return true;
        }

        private ArrayBytes_Int? ResolveHeadSkeleton(HSprite sprite)
        {
            var tracks = king?.animationTracks;
            var groupName = sprite.groupName;
            if (tracks == null || groupName == null)
            {
                return null;
            }

            var groupTracks = tracks.get(groupName) as StringMap;
            if (groupTracks == null)
            {
                return null;
            }

            return groupTracks.get("headBone".AsHaxeString()) as ArrayBytes_Int;
        }

        private void TrySetForcedPos(double x, double y)
        {
            if (global::System.Math.Abs(_lastForcedPosX - x) <= ForcedPositionEpsilon &&
                global::System.Math.Abs(_lastForcedPosY - y) <= ForcedPositionEpsilon)
            {
                return;
            }

            this.setForcedPos(x, y);
            _lastForcedPosX = x;
            _lastForcedPosY = y;
        }

    }



}
