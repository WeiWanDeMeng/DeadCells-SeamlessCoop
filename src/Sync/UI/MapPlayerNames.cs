using dc.h2d;
using dc.ui.hud;
using ModCore.Utilities;
using SeamlessCoop.MultiplayerModUI.lifeUI;
using Node = dc.h2d.Object;

namespace SeamlessCoop.MultiplayerModUI.Minimap;

// Both the local map and the teleport picker draw inside this mask. Use its
// coordinates so panning follows the flames but zooming never scales the font.
internal sealed class MapPlayerNames(Node mask)
{
    private readonly Node _layer = new(mask);
    private readonly Tag?[] _tags = new Tag?[CoopParty.Capacity];

    private sealed class Tag(Node layer, int id, string name)
    {
        public readonly dc.ui.Text Text = dc.Assets.Class.makeText(name.AsHaxeString(), CoopParty.Color(id), false, layer);
        public string Name = name;
        public double Size;
    }

    internal void Hide()
    {
        if (_layer.visible) _layer.set_visible(false);
    }

    internal void Update(MiniMap map, int local, MMTracker?[] teammates)
    {
        var width = map.mask.width;
        var height = map.mask.height;
        if (width <= 0 || height <= 0) { Hide(); return; }
        if (!_layer.visible) _layer.set_visible(true);
        double size = Math.Clamp(Math.Round(height * 0.03), 16, 46);
        Span<MapBox> boxes = stackalloc MapBox[CoopParty.Capacity * 2];
        boxes.Clear();
        var count = CoopParty.Capacity;
        var canvas = map.map;
        for (int i = 0; i < CoopParty.Capacity; i++)
        {
            var tracker = i + 1 == local ? map.heroTracker : teammates[i];
            if (tracker?.e is not { destroyed: false } || tracker.icons is not { length: > 0 } icons ||
                icons.getDyn(0) is not BatchElement { visible: true, t: { } tile } flame) continue;

            var w = tile.width * flame.scaleX * canvas.scaleX;
            var h = tile.height * flame.scaleY * canvas.scaleY;
            var x = canvas.x + (flame.x + tile.dx * flame.scaleX) * canvas.scaleX;
            var y = canvas.y + (flame.y + tile.dy * flame.scaleY) * canvas.scaleY;
            if (x < width && y < height && x + w > 0 && y + h > 0)
                boxes[i] = new MapBox(x, y, w, h);
        }

        for (int i = 0; i < CoopParty.Capacity; i++)
        {
            var anchor = boxes[i];
            if (anchor.W <= 0)
            {
                _tags[i]?.Text.set_visible(false);
                continue;
            }
            var id = i + 1;
            var name = CoopParty.TryGetRemoteSlot(local, id, out var slot)
                ? WorldSync.GetClientLabel(slot) : LobbySession.Username;
            var tag = _tags[i] ??= new Tag(_layer, id, MultiplayerUI.FitDisplayName(name));
            var text = tag.Text;
            if (tag.Name != name || tag.Size != size)
            {
                if (tag.Name != name) text.set_text(MultiplayerUI.FitDisplayName(name).AsHaxeString());
                tag.Name = name;
                tag.Size = size;
                text.textColor = CoopParty.Color(id);
                text.customScale = 1;
                text.onResize();
                text.customScale = Math.Min(size / Math.Max(1, text.textHeight * text.scaleY),
                    Math.Min(6 * size, width - 4) / Math.Max(1, text.textWidth * text.scaleX));
                text.onResize();
                text.posChanged = true;
            }
            var box = anchor.Place(text.textWidth * text.scaleX, text.textHeight * text.scaleY,
                width, height, boxes[..count]);
            boxes[count++] = box;
            if (text.x != box.X || text.y != box.Y)
            {
                text.x = box.X;
                text.y = box.Y;
                // Direct writes bypass Heaps' inlined transform invalidation.
                text.posChanged = true;
            }
            if (!text.visible) text.set_visible(true);
        }
    }
}

internal readonly record struct MapBox(double X, double Y, double W, double H)
{
    // Resolve the cluster in seat order on every peer. At the top edge use
    // the free space just below the flames instead of clipping the names.
    internal MapBox Place(double w, double h, int width, int height, ReadOnlySpan<MapBox> occupied)
    {
        var x = Math.Clamp(Math.Round(X + (W - w) / 2), 2, Math.Max(2, width - w - 2));
        for (var dir = -1; dir <= 1; dir += 2)
        {
            var y = dir < 0 ? Math.Floor(Y - h - 2) : Math.Ceiling(Y + H + 2);
            while (y >= 1 && y + h < height)
            {
                var next = y;
                foreach (var other in occupied)
                {
                    if (other.W <= 0 || x + w + 3 <= other.X || x >= other.X + other.W + 3 ||
                        y + h + 2 <= other.Y || y >= other.Y + other.H + 2) continue;
                    next = dir < 0 ? Math.Floor(other.Y - h - 2) : Math.Ceiling(other.Y + other.H + 2);
                    break;
                }
                if (next == y) return new(x, y, w, h);
                y = next;
            }
        }
        return new(x, Math.Clamp(Y - h - 2, 1, Math.Max(1, height - h - 1)), w, h);
    }
}
