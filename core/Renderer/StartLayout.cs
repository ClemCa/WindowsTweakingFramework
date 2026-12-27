using static WindowsTweakingFramework.Rendering.NativeWindow;

namespace WindowsTweakingFramework.Rendering;

// Keep maximal free rectangles. They may overlap one another; each placement
// is subtracted from all of them before the next contribution is considered.
internal sealed class StartLayout(WindowRect work, WindowRect start, int gap)
{
    private List<WindowRect> free = [work];

    internal void Exclude(WindowRect obstacle)
    {
        int left = obstacle.Left - gap, right = obstacle.Right + gap;
        int top = obstacle.Top - gap, bottom = obstacle.Bottom + gap;
        List<WindowRect> next = [];
        foreach (var r in free)
        {
            if (right <= r.Left || left >= r.Right || bottom <= r.Top || top >= r.Bottom)
            {
                next.Add(r);
                continue;
            }
            if (left > r.Left) next.Add(r with { Right = left });
            if (right < r.Right) next.Add(r with { Left = right });
            if (top > r.Top) next.Add(r with { Bottom = top });
            if (bottom < r.Bottom) next.Add(r with { Top = bottom });
        }
        free = next.Distinct().Where(r => !next.Any(other => other != r &&
            other.Left <= r.Left && other.Top <= r.Top && other.Right >= r.Right && other.Bottom >= r.Bottom)).ToList();
    }

    internal WindowRect? Place(StartAnchor anchor, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        int x = anchor switch
        {
            StartAnchor.Left => start.Left - gap - width,
            StartAnchor.Right => start.Right + gap,
            StartAnchor.Above or StartAnchor.Below => start.Left + (start.Right - start.Left - width) / 2,
            StartAnchor.ScreenTopLeft or StartAnchor.ScreenLeft or StartAnchor.ScreenBottomLeft => work.Left,
            StartAnchor.ScreenTopRight or StartAnchor.ScreenRight or StartAnchor.ScreenBottomRight => work.Right - width,
            _ => work.Left + (work.Right - work.Left - width) / 2
        };
        int y = anchor switch
        {
            StartAnchor.Above => start.Top - gap - height,
            StartAnchor.Below => start.Bottom + gap,
            StartAnchor.Left or StartAnchor.Right => start.Top + (start.Bottom - start.Top - height) / 2,
            StartAnchor.ScreenTopLeft or StartAnchor.ScreenTop or StartAnchor.ScreenTopRight => work.Top,
            StartAnchor.ScreenBottomLeft or StartAnchor.ScreenBottom or StartAnchor.ScreenBottomRight => work.Bottom - height,
            _ => work.Top + (work.Bottom - work.Top - height) / 2
        };
        WindowRect? best = null;
        long bestArea = 0, distance = long.MaxValue;
        foreach (var r in free)
        {
            int w = Math.Min(width, r.Right - r.Left), h = Math.Min(height, r.Bottom - r.Top);
            if (w <= 0 || h <= 0) continue;
            int left = Math.Clamp(x, r.Left, r.Right - w), top = Math.Clamp(y, r.Top, r.Bottom - h);
            long dx = left - x, dy = top - y;
            long area = (long)w * h, d = dx * dx + dy * dy;
            if (area < bestArea || area == bestArea && d >= distance) continue;
            bestArea = area;
            distance = d;
            best = new(left, top, left + w, top + h);
        }
        if (best is { } placed) Exclude(placed);
        return best;
    }
}
