using dc.h2d;
using dc.ui;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace SeamlessCoop;

// All elements live on the corpse's LightTip. The game positions and scales
// it, supplies the current input glyph and localizes the long-press prefix.
internal sealed class RescuePrompt
{
    private readonly LightTip _tip;
    private readonly Graphics _plate;
    private (int X, int Y, int Width, int Height, int Unit, int Fill) _last;
    internal bool Available { get; }

    internal bool AttachedTo(dc.Entity entity) =>
        WorldSync.SameRuntimeObject(entity.lightTip, _tip) && !_tip.destroyed;

    internal RescuePrompt(LightTip tip, bool available)
    {
        _tip = tip;
        Available = available;
        if (available)
        {
            tip.addActivate(Tr.Of("救援", "Revive", "Спасти").AsHaxeString(), true, null);
            if (tip.controlLabels?.length > 0 && tip.controlLabels.getDyn(0) is ControlLabel label)
            {
                label.tfLabel.customScale = 0.8;
                label.tfLabel.onResize();
            }
            var cost = tip.addText(Tr.Of("消耗 1 口血瓶", "Costs 1 flask charge", "Тратит 1 глоток фляги").AsHaxeString(), 0xFFDB84);
            cost.customScale = 0.7;
            cost.onResize();
            tip.f.verticalSpacing = -tip.pixel(1);
        }
        else
        {
            var empty = tip.addText(Tr.Of("血瓶已空", "Flask is empty", "Фляга пуста").AsHaxeString(), 0xFF8474);
            empty.customScale = 0.85;
            empty.onResize();
        }

        _plate = new Graphics(tip.root);
        tip.root.under(_plate);
        tip.f.reflow();
        tip.show();
    }

    // The engine may reuse a LightTip after removing its text. It does not
    // clear custom children of the root when the next hint takes over.
    internal void Detach() => _plate.remove();

    internal void Draw(double progress)
    {
        var flow = _tip.f;
        int u = Math.Max(1, _tip.pixel(1));
        int w = (int)Math.Ceiling(flow.calculatedWidth) + 10 * u;
        int h = (int)Math.Ceiling(flow.calculatedHeight) + (Available ? 11 : 6) * u;
        int x = flow.x == 0 ? -w / 2 : (int)Math.Round(flow.x) - 5 * u;
        int y = (int)Math.Round(flow.y) - 3 * u;
        int track = w - 10 * u;
        if (track <= 0) return;
        int fill = (int)Math.Round(track * Math.Clamp(progress, 0, 1));
        if (_last == (x, y, w, h, u, fill)) return;
        _last = (x, y, w, h, u, fill);
        _plate.x = x;
        _plate.y = y;
        _plate.clear();

        // Stepped corners and a thin oxblood rim like the game's item tips.
        Panel(0, u, w, h, 0x100E1C, 0.84);
        Panel(0, 0, w, h, 0x732F36, 1);
        Panel(u, u, w - 2 * u, h - 2 * u, 0x192433, 1);
        Rect(3 * u, u, w - 6 * u, u, 0x384050);
        if (!Available) return;

        int ty = h - 5 * u;
        Rect(4 * u, ty - u, track + 2 * u, 4 * u, 0x080D17);
        Rect(5 * u, ty, track, 2 * u, 0x3A3945);
        if (fill == 0) return;
        Rect(5 * u, ty, fill, 2 * u, 0x02965B);
        Rect(5 * u, ty, fill, u, 0x1EE77C);
        Rect(5 * u + fill - Math.Min(fill, u), ty, Math.Min(fill, u), 2 * u, 0xD1FFAF);

        void Panel(int left, int top, int width, int height, int color, double alpha)
        {
            Rect(left + 2 * u, top, width - 4 * u, height, color, alpha);
            Rect(left + u, top + u, width - 2 * u, height - 2 * u, color, alpha);
            Rect(left, top + 2 * u, width, height - 4 * u, color, alpha);
        }
    }

    private void Rect(int x, int y, int width, int height, int color, double alpha = 1)
    {
        _plate.beginFill(Ref<int>.From(ref color), Ref<double>.From(ref alpha));
        _plate.drawRect(x, y, width, height);
        _plate.endFill();
    }
}
