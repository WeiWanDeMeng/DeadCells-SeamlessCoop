using dc;
using dc.en;
using dc.libs.heaps.slib;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Core.Services;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop.Ghost.GhostBase;

// Display objects only. A second native Homunculus would acquire the local
// controller, compete for focus and be picked up by the exit cinematic.
internal sealed class RemoteHomunculus
{
    private readonly dc.h2d.Object _root = new(null);
    private readonly HSprite[] _sprites = new HSprite[HomunculusPose.Eye + 1];
    private readonly dc.ui.Text? _label;
    private static readonly DisplayScaleProvider Scale = new();
    private RemoteMotion _motion;
    private long _sequence;
    internal bool Attached { get; }

    internal static HomunculusPose Capture(Homunculus head, double x, double y)
    {
        var origin = head.spr;
        var result = new HomunculusPose(head.attachedToHero, origin.x - x, origin.y - y);
        void Copy(int i, HSprite? part)
        {
            if (part is { visible: true })
                result.SetPart(i, part.x - origin.x, part.y - origin.y, part.scaleX, part.scaleY);
        }
        var back = head.backParts;
        var front = head.parts;
        for (int i = 0; i < HomunculusPose.LayerSize; ++i)
        {
            if (i < back.length) Copy(i, back.getDyn(i) as HSprite);
            if (i < front.length) Copy(i + HomunculusPose.LayerSize, front.getDyn(i) as HSprite);
        }
        Copy(HomunculusPose.Eye, head.eye);
        return result;
    }

    internal RemoteHomunculus(Level level, bool attached, string name)
    {
        Attached = attached;
        // Same two layers and pivot as the native playable head.
        for (int i = 0; i < _sprites.Length; ++i)
        {
            bool eye = i == HomunculusPose.Eye;
            int frame = eye ? 0 : i % HomunculusPose.LayerSize % 5;
            var s = new HSprite(eye ? Assets.Class.fx : Assets.Class.gameElements,
                (eye ? "fxSmallStar" : "bodyPart").AsHaxeString(), Ref<int>.From(ref frame), null);
            s.pivot.centerFactorX = 0.5;
            s.pivot.centerFactorY = eye ? 0.5 : 0.9;
            s.pivot.usingFactor = true;
            s.pivot.isUndefined = false;
            if (eye) s.rotation = 1.57;
            int tint = eye ? 0xffbf00 : i < HomunculusPose.LayerSize || i % 3 == 0 ? 0x4f2e02 : 0x72bb4f;
            s.color.x = (tint >> 16) / 255d;
            s.color.y = ((tint >> 8) & 255) / 255d;
            s.color.z = (tint & 255) / 255d;
            _root.addChild(s);
            _sprites[i] = s;
        }
        if (!attached)
        {
            var color = dc.ui.Text.Class.COLORS.get("ST".AsHaxeString());
            _label = Assets.Class.makeText(name.AsHaxeString(), color, null, _root);
            _label.alpha = 0.8;
            _label.y = -49;
        }
        level.scroller.addChildAt(_root, Const.Class.DP_ROOM_FRONT_HERO);
    }

    internal void Draw(NetNode.RemoteSnapshot remote, double x, double y, long now)
    {
        var pose = remote.Homunculus!;
        if (Attached)
            (x, y) = _motion.Sample(remote.X + pose.OffsetX, remote.Y + pose.OffsetY,
                remote.PositionSequence, remote.LevelId, remote.RoomId, false, now);
        _root.x = x;
        _root.y = y;
        _root.posChanged = true;
        if (_sequence == remote.PositionSequence) return;
        _sequence = remote.PositionSequence;
        for (int i = 0; i < _sprites.Length; ++i)
        {
            var part = pose.Part(i);
            var sprite = _sprites[i];
            sprite.set_visible(part.ScaleX != 0 && part.ScaleY != 0);
            sprite.x = part.X;
            sprite.y = part.Y;
            sprite.scaleX = part.ScaleX;
            sprite.scaleY = part.ScaleY;
            sprite.posChanged = true;
        }
        if (_label != null)
        {
            var scale = Scale.GetNicknameScale();
            if (_label.customScale != scale)
            {
                _label.customScale = scale;
                _label.onResize();
            }
            _label.x = -0.5 * _label.textWidth * _label.scaleX;
        }
    }

    internal void Remove() => _root.parent?.removeChild(_root);
}
