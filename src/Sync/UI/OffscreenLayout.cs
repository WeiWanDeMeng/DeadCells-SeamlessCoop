namespace SeamlessCoop.MultiplayerModUI.Minimap;

// Work in HUD pixels. Only move the caption along its edge when two names
// compete for the same space. The arrow keeps the actual bearing to the player.
internal readonly record struct OffscreenLayout(double X, double Y, double ArrowX, double ArrowY, double Angle, MapBox Bounds)
{
    internal static bool Outside(double x, double feet, double tile, double width, double height) =>
        double.IsFinite(x) && double.IsFinite(feet) &&
        (x < -tile * .5 || x > width + tile * .5 || feet < 0 || feet > height + 2 * tile);

    internal static OffscreenLayout Place(double width, double height, double dx, double dy,
        double labelWidth, double labelHeight, double arrow, ReadOnlySpan<MapBox> placed)
    {
        double angle = Math.Atan2(dy, dx);
        double nx = dx / width, ny = dy / height;
        bool side = Math.Abs(nx) >= Math.Abs(ny);
        double gap = Math.Max(2, arrow * .18);
        double w = side ? labelWidth + arrow + gap : Math.Max(arrow, labelWidth);
        double h = side ? Math.Max(arrow, labelHeight) : labelHeight + arrow + gap;
        // Reserve the upper right life bars and both bottom HUD panels.
        double left = width * (side ? .025 : .06), right = width * (side ? .975 : .75) - w;
        double top = height * (side ? dx > 0 ? .27 : .12 : .038), bottom = height * (side ? .67 : .76) - h;
        double x = side ? dx > 0 ? right : left :
            Math.Clamp(width * (.5 + .46 * nx / Math.Abs(ny)) - w * .5, left, right);
        double y = !side ? dy > 0 ? bottom : top :
            Math.Clamp(height * (.5 + .46 * ny / Math.Abs(nx)) - h * .5, top, bottom);

        // With up to five arrows, every free interval starts at either the
        // requested position or one of the other labels' edges.
        var best = new MapBox(x, y, w, h);
        double cost = double.PositiveInfinity;
        for (int i = -1; i < placed.Length; i++)
        {
            for (int sign = -1; sign <= 1; sign += 2)
            {
                double px = x, py = y;
                if (i >= 0)
                {
                    var other = placed[i];
                    if (side) py = sign < 0 ? other.Y - h - gap : other.Y + other.H + gap;
                    else px = sign < 0 ? other.X - w - gap : other.X + other.W + gap;
                }
                if (px < left || px > right || py < top || py > bottom) continue;
                double distance = Math.Abs(px - x) + Math.Abs(py - y);
                if (distance >= cost) continue;
                bool clear = true;
                foreach (var other in placed)
                    if (px + w > other.X && px < other.X + other.W && py + h > other.Y && py < other.Y + other.H)
                    {
                        clear = false;
                        break;
                    }
                if (!clear) continue;
                best = new(px, py, w, h);
                cost = distance;
                if (cost == 0) break;
            }
            if (cost == 0) break;
        }

        // Spread-out long names can leave several gaps, none wide enough
        // for a fifth label. Keep its bearing and move it onto a free row.
        if (double.IsPositiveInfinity(cost))
            best = best.Place(w, h, (int)width, (int)height, placed);
        x = best.X;
        y = best.Y;
        double arrowX = side ? dx > 0 ? w - arrow * .5 : arrow * .5 : w * .5;
        double arrowY = !side ? dy > 0 ? h - arrow * .5 : arrow * .5 : h * .5;
        double textX = side ? dx > 0 ? 0 : arrow + gap : (w - labelWidth) * .5;
        double textY = !side ? dy > 0 ? 0 : arrow + gap : (h - labelHeight) * .5;
        return new(x + textX, y + textY, x + arrowX, y + arrowY, angle, best);
    }
}
