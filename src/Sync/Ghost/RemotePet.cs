using dc;
using dc.en;
using dc.en.mob;
using dc.en.pet;
using dc.libs.heaps.slib;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.Core.Services;
using SeamlessCoop.PortableCore;

namespace SeamlessCoop.Ghost.GhostBase;

// Display-tree children only. Creating native Pet/PetMob instances would
// register extra AI, damage sources, targets and callbacks on the local hero.
internal sealed class RemotePet
{
    private readonly dc.h2d.Object _root = new(null);
    private readonly PetKind _kind;
    private readonly HSprite Body;
    private HSprite[] Parts = [];
    private RemoteMotion _motion;
    private long _sequence;

    internal static List<PetPose>? Capture(Hero owner)
    {
        List<PetPose>? result = null;
        var level = owner._level;
        // Pollo Power hides the hero and animates a separate entity. Send
        // its pose first so the datagram always has room for the player.
        Read(WorldSync.EntityBucket(level, dc.pow.PolloPower.Class.__eclids), false);
        // These are the same two class buckets that Hero.clearPets iterates.
        Read(WorldSync.EntityBucket(level, PetMob.Class.__eclids), false);
        Read(WorldSync.EntityBucket(level, Pet.Class.__eclids), false);
        Read(owner.sideKicks, true);
        // Eggs outlive the transformation. Their concrete class isn't
        // indexed, so use the common grenade bucket and the explicit owner.
        Read(WorldSync.EntityBucket(level, Grenade.Class.__eclids), false);
        return result;

        void Read(dc.hl.types.ArrayObj? bucket, bool sideKick)
        {
            if (bucket == null) return;
            for (int i = 0; i < bucket.length && result?.Count != NetNode.PetLimit; ++i)
            {
                if (bucket.getDyn(i) is not Entity { destroyed: false, life: > 0, visible: true,
                        spr: { destroyed: false, visible: true, parent: not null } sprite } pet ||
                    !WorldSync.SameRuntimeObject(level, pet._level)) continue;
                if (!sideKick && !WorldSync.SameRuntimeObject(owner, pet switch
                    {
                        dc.pow.PolloPower power => power.pHero,
                        dc.en.gr.ChickenGrenade egg => egg.parentHero,
                        _ => pet.parent
                    })) continue;
                PetKind? kind = pet switch
                {
                    dc.pow.PolloPower => PetKind.Pollo,
                    dc.en.gr.ChickenGrenade => PetKind.PolloEgg,
                    S_LilStaphy => PetKind.Leghugger,
                    S_ProtectorMushroom => PetKind.Mushroom,
                    S_Cat cat => cat.item?.hasAffix("MaineCoon".AsHaxeString()) == true ? PetKind.BigCat : PetKind.Cat,
                    Owl => PetKind.Owl,
                    FlyingSword => PetKind.Sword,
                    Chicken => PetKind.Chicken,
                    SpeedRunner => PetKind.Runner,
                    S_HeroWorm when sideKick => PetKind.HeroWorm,
                    S_HeroChicken when sideKick => PetKind.HeroChicken,
                    _ => null
                };
                if (kind == null || result?.Exists(p => p.Id == pet.__uid) == true) continue;
                var pose = PetPose.Capture(pet.__uid, kind.Value, sprite.groupName?.ToString(), sprite.frame,
                    sprite.x, sprite.y, sprite.scaleX, sprite.scaleY, sprite.rotation, sprite.alpha);
                if (pose == null) continue;
                if (pet is S_LilStaphy { paws: { } paws })
                    for (int j = 0; j < paws.length; ++j)
                    {
                        if (paws.getDyn(j) is not AnimatedPaw { paw.chainSegments: { } parts }) continue;
                        for (int k = 0; k < parts.length; ++k)
                            if (parts.getDyn(k) is dc.tool.ChainSegment { sprite: { visible: true } part })
                                pose.AddPart(part.groupName?.ToString(), part.frame,
                                    part.x - pose.X, part.y - pose.Y, part.scaleX, part.rotation);
                    }
                (result ??= []).Add(pose);
            }
        }
    }

    private static SpriteLib Library(PetKind kind) => kind switch
    {
        PetKind.Leghugger => Assets.Class.lib.get("atlas/staphy.atlas".AsHaxeString()),
        PetKind.Mushroom => Assets.Class.lib.get("atlas/Hardypet.atlas".AsHaxeString()),
        PetKind.Cat => Assets.Class.lib.get("atlas/Cat.atlas".AsHaxeString()),
        PetKind.BigCat => Assets.Class.lib.get("atlas/CatBig.atlas".AsHaxeString()),
        PetKind.Sword => Assets.Class.lib.get("atlas/FlyingSword.atlas".AsHaxeString()),
        _ => Assets.Class.gameElements
    };

    private static bool Valid(SpriteLib lib, dc.String name, int frame) =>
        lib.groups?.get(name) is LibGroup { frames: { } frames } &&
        frame < frames.length && frames.getDyn(frame) != null;

    private static HSprite Sprite(SpriteLib lib, dc.String name, int frame, double x, double y)
    {
        var sprite = new HSprite(lib, name, Ref<int>.From(ref frame), null);
        var pivot = sprite.pivot;
        pivot.centerFactorX = x;
        pivot.centerFactorY = y;
        pivot.usingFactor = true;
        pivot.isUndefined = false;
        return sprite;
    }

    private RemotePet(Level level, PetPose pose, SpriteLib lib, dc.String name, string nickname)
    {
        _kind = pose.Kind;
        Body = Sprite(lib, name, pose.Frame, 0.5, _kind switch
        {
            PetKind.HeroWorm or PetKind.HeroChicken => 0.9,
            PetKind.Pollo or PetKind.PolloEgg => 1,
            _ => 0.5
        });
        _root.addChild(Body);
        if (_kind == PetKind.Pollo)
        {
            var color = dc.ui.Text.Class.COLORS.get("ST".AsHaxeString());
            var label = Assets.Class.makeText(nickname.AsHaxeString(), color, null, _root);
            label.customScale = new DisplayScaleProvider().GetNicknameScale();
            label.onResize();
            label.x = -0.5 * label.textWidth * label.scaleX;
            label.y = -49;
        }
        level.scroller.addChildAt(_root, _kind == PetKind.Pollo ? Const.Class.DP_ROOM_FRONT_HERO : Const.Class.DP_ROOM_MAIN);
    }

    internal static void Update(GhostKing owner, NetNode.RemoteSnapshot remote, bool hidden, long now, string nickname)
    {
        if (hidden || remote.Pets == null || owner.destroyed)
        {
            owner.ClearPets();
            return;
        }
        var current = owner.Pets ??= [];
        bool transformed = false;
        foreach (var pose in remote.Pets)
        {
            if (current.TryGetValue(pose.Id, out var pet) &&
                (pet._kind != pose.Kind || pet.Body.destroyed || pet.Body.lib.isDestroyed()))
            {
                pet.Remove();
                current.Remove(pose.Id);
                pet = null;
            }
            if (pet == null)
            {
                var lib = Library(pose.Kind);
                var name = pose.Group.AsHaxeString();
                if (lib == null || lib.isDestroyed() || !Valid(lib, name, pose.Frame)) continue;
                current.Add(pose.Id, pet = new RemotePet(owner._level, pose, lib, name, nickname));
            }
            pet.Draw(pose, remote, now);
            if (pet._kind == PetKind.Pollo && pet._sequence == remote.PetSequence) transformed = true;
        }
        foreach (var (id, pet) in current)
        {
            if (pet._sequence == remote.PetSequence) continue;
            pet.Remove();
            current.Remove(id);
        }
        owner.SetPolloForm(transformed);
    }

    private static bool SetFrame(HSprite sprite, string group, int frame)
    {
        if (sprite.groupName?.ToString() == group)
        {
            if (sprite.frame == frame) return true;
            if (sprite.group?.frames is not { } frames || frame >= frames.length || frames.getDyn(frame) == null)
                return false;
            sprite.setFrame(frame);
        }
        else
        {
            var name = group.AsHaxeString();
            if (!Valid(sprite.lib, name, frame)) return false;
            bool stop = false;
            sprite.set(null!, name, ref frame, ref stop);
        }
        return true;
    }

    private void Draw(PetPose pose, NetNode.RemoteSnapshot remote, long now)
    {
        var (x, y) = _motion.Sample(pose.X, pose.Y, remote.PetSequence, remote.LevelId, remote.RoomId, false, now);
        _root.x = x;
        _root.y = y;
        _root.posChanged = true;
        if (_sequence == remote.PetSequence) return;
        if (!SetFrame(Body, pose.Group, pose.Frame)) return;
        _sequence = remote.PetSequence;
        _root.alpha = pose.Alpha * 0.8;
        Body.scaleX = pose.ScaleX;
        Body.scaleY = pose.ScaleY;
        Body.rotation = pose.Rotation;
        Body.posChanged = true;
        if (pose.PartCount == 0 && Parts.Length == 0) return;
        if (Parts.Length < pose.PartCount) Array.Resize(ref Parts, pose.PartCount);
        for (int i = 0; i < Parts.Length; ++i)
        {
            if (i >= pose.PartCount) { Parts[i]?.set_visible(false); continue; }
            var p = pose.Part(i);
            if (Parts[i] == null)
            {
                var name = p.Group.AsHaxeString();
                if (!Valid(Body.lib, name, p.Frame)) continue;
                Parts[i] = Sprite(Body.lib, name, p.Frame, 0, 0.5);
                _root.addChildAt(Parts[i], 0);
            }
            var sprite = Parts[i];
            if (!SetFrame(sprite, p.Group, p.Frame)) { sprite.set_visible(false); continue; }
            if (!sprite.visible) sprite.set_visible(true);
            sprite.x = p.X;
            sprite.y = p.Y;
            sprite.scaleX = p.Scale;
            sprite.scaleY = p.Scale;
            sprite.rotation = p.Rotation;
            sprite.posChanged = true;
        }
    }

    internal void Remove() => _root.parent?.removeChild(_root);
}
