using dc.libs.heaps.slib;
using dc.ui;
using dc.ui.hud;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using Node = dc.h2d.Object;

namespace SeamlessCoop.MultiplayerModUI.Minimap;

// Use the door pointer's artwork, without registering a quest Pointer. Those
// have their own reach callbacks, sound effects and tracking of nearby loot.
internal sealed class TeammateDirections
{
    private sealed class Marker
    {
        internal readonly Node Container;
        private readonly HSprite _arrow;
        private readonly dc.ui.Text _label;
        private string? _name;
        private int _width, _height;
        private double _labelWidth, _labelHeight, _size;

        internal Marker(Node layer, int id)
        {
            Container = new Node(layer) { alpha = .78 };
            int color = CoopParty.Color(id);
            _arrow = new HSprite(dc.Assets.Class.gameElements, "uiPointer".AsHaxeString(), Ref<int>.Null, Container);
            _arrow.pivot.centerFactorX = _arrow.pivot.centerFactorY = .5;
            _arrow.pivot.usingFactor = true;
            _arrow.pivot.isUndefined = false;
            _arrow.color.x = (color >> 16) / 255d;
            _arrow.color.y = ((color >> 8) & 255) / 255d;
            _arrow.color.z = (color & 255) / 255d;
            _label = dc.Assets.Class.makeText("".AsHaxeString(), color, false, Container);
            _label.textColor = color;
        }

        internal MapBox Show(int width, int height, double dx, double dy, string name, ReadOnlySpan<MapBox> occupied)
        {
            if (_name != name || _width != width || _height != height)
            {
                _name = name;
                _width = width;
                _height = height;
                _label.set_text(MultiplayerUI.FitDisplayName(name).AsHaxeString());
                _label.customScale = 1;
                _label.onResize();
                double limit = Math.Min(height * .032, width * .025);
                _label.customScale = Math.Min(limit / Math.Max(1, _label.textHeight * _label.scaleY),
                    width * .108 / Math.Max(1, _label.textWidth * _label.scaleX));
                _label.onResize();
                _labelWidth = _label.textWidth * _label.scaleX;
                _labelHeight = _label.textHeight * _label.scaleY;
                _size = limit * .63;
                _arrow.scaleX = _arrow.scaleY = _size / 20;
            }
            var pos = OffscreenLayout.Place(width, height, dx, dy, _labelWidth, _labelHeight, _size, occupied);
            _arrow.x = Math.Round(pos.ArrowX);
            _arrow.y = Math.Round(pos.ArrowY);
            _arrow.rotation = pos.Angle;
            _label.x = Math.Round(pos.X);
            _label.y = Math.Round(pos.Y);
            _arrow.posChanged = _label.posChanged = true;
            if (!Container.visible) Container.set_visible(true);
            return pos.Bounds;
        }
    }

    private readonly Marker?[] _markers = new Marker?[CoopParty.Capacity];
    private Node? _layer;

    internal void Reset()
    {
        _layer?.remove();
        _layer = null;
        Array.Clear(_markers);
    }

    internal void Hide()
    {
        if (_layer is { visible: true }) _layer.set_visible(false);
    }

    internal void Update(MiniMap map, int local)
    {
        var hud = HUD.Class.ME;
        if (map.isFullscreen || hud?.root is not { visible: true } root ||
            !WorldSync.SameRuntimeObject(hud.minimap, map) ||
            map.level?.game is not { destroyed: false, curCine: null } ||
            WorldSync.IsMainLevelTransitionActive || EndingSync.HideTeammates)
        {
            Hide();
            return;
        }
        var focus = WorldSync.IsLocalPlayerDowned() ? WorldSync.SpectatedTeammate() : WorldSync.me;
        var window = dc.hxd.Window.Class.getInstance();
        int width = window.get_width(), height = window.get_height();
        if (focus?.spr == null || width < 64 || height < 64) { Hide(); return; }
        if (_layer != null && !WorldSync.SameRuntimeObject(_layer.parent, root)) Reset();

        double tile = map.level.scroller.scaleY * 24;
        double ox = focus.get_globalSprX(), oy = focus.get_globalSprY();
        // During a camera pan both heroes can briefly be off the same edge.
        // In that case use the viewport as the origin, even if they overlap.
        if (!double.IsFinite(ox) || ox <= 0 || ox >= width ||
            !double.IsFinite(oy) || oy <= 0 || oy >= height)
            (ox, oy) = (width * .5, height * .5);
        Span<MapBox> placed = stackalloc MapBox[CoopParty.Capacity - 1];
        int count = 0;
        for (int i = 0; i < _markers.Length; i++)
        {
            int seat = i + 1;
            if (CoopParty.TryGetRemoteSlot(local, seat, out var slot) && WorldSync.clientIds[slot] == seat &&
                WorldSync.clients[slot] is { destroyed: false, visible: true, spr: not null } ally &&
                WorldSync.SameRuntimeObject(ally._level, map.level) && !WorldSync.SameRuntimeObject(ally, focus) &&
                !WorldSync.IsRemotePlayerDowned(seat))
            {
                double x = ally.get_globalSprX(), y = ally.get_globalSprY();
                if (OffscreenLayout.Outside(x, y, tile, width, height))
                {
                    _layer ??= new Node(root);
                    var marker = _markers[i] ??= new Marker(_layer, seat);
                    var bounds = marker.Show(width, height, x - ox, y - oy, WorldSync.GetClientLabel(slot), placed[..count]);
                    placed[count++] = bounds;
                    continue;
                }
            }
            if (_markers[i]?.Container is { visible: true } old) old.set_visible(false);
        }
        if (_layer != null && _layer.visible != (count > 0)) _layer.set_visible(count > 0);
    }
}
