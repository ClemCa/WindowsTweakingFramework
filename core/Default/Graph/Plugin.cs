using WindowsTaskbarFramework.Core.Default.Shared;
using WindowsTaskbarFramework.Core.Default.Taskbar;
using WindowsTaskbarFramework.Core.Drawing;

namespace WindowsTaskbarFramework.Core.Default.Graph;

[Plugin("core.graph", Name = "Graph")]
public sealed class GraphPlugin : Plugin
{
    public override void Initialize()
    {
        Formula? expression = null;
        bool surface = false;
        string? current = null;
        float yaw = MathF.PI / 4, pitch = .4f, zoom = 1;
        double? verticalRange = null;
        void Orbit(float dx, float dy)
        {
            yaw = MathF.IEEERemainder(yaw + dx * .01f, MathF.Tau);
            pitch = Math.Clamp(pitch + dy * .01f, -1.5f, 1.5f);
        }
        void Zoom(float steps) => zoom = Math.Clamp(zoom * MathF.Pow(1.2f, steps), .125f, 16);
        void Draw(DrawContext area)
        {
            if (surface) SurfacePlot.Draw(area, expression!, yaw, pitch, zoom);
            else Plot(area, x => expression!(x, x), zoom, ref verticalRange);
        }
        Contribute(TaskbarPlugin.QueryProcessors, new QueryProcessor("Graph   ·   radians", query =>
        {
            if (current != query)
            {
                current = query;
                yaw = MathF.PI / 4;
                pitch = .4f;
                zoom = 1;
                verticalRange = null;
                expression = MathExpression.Parse(query, graph: true, out surface);
            }
            return expression == null ? 0 : query.Length == 1 ? .2 : .95;
        }, (_, area) => Draw(area), (_, action) =>
        {
            action.Feedback = action.CopyImage(Draw) ? "Copied!" : "Couldn’t copy. Try again.";
            return false;
        }, "Copy graph", Input: () => new(surface ? Orbit : null, Zoom,
            surface ? "Scroll to zoom     ·     Right-drag to orbit" : "Scroll to zoom")));
    }

    private static void Plot(DrawContext area, Func<double, double> evaluate, float zoom, ref double? verticalRange)
    {
        bool compact = area.Height < 120;
        int steps = (int)area.Width;
        var samples = new double[steps + 1];
        double range = 10d / zoom;
        for (int i = 0; i <= steps; i++) samples[i] = evaluate(range * (2d * i / steps - 1));
        if (!samples.Any(double.IsFinite))
        {
            area.Text($"No real values on [−{range:G3}, {range:G3}]", 16, Colors.White, alignment: Alignment.Center);
            return;
        }

        // Keep poles from compressing the rest of the curve into the horizontal axis.
        if (verticalRange == null)
        {
            var magnitudes = samples.Where(double.IsFinite).Select(Math.Abs).Order().ToArray();
            double initial = magnitudes[(magnitudes.Length - 1) * 95 / 100];
            verticalRange = Math.Clamp(initial == 0 ? 1 : initial, 1e-300, 1e300) * 1.15 * zoom;
        }
        double extent = verticalRange.Value / zoom;
        float cx = area.Width / 2, cy = area.Height / 2;
        Color muted = new(173, 184, 195), grid = muted with { A = 36 }, accent = new(98, 205, 255);
        if (!compact) Grid(area, range, extent, cx, cy, muted, grid);
        else area.Line(0, cy, area.Width, cy, grid);
        for (int i = 1; i <= steps; i++)
        {
            double a = samples[i - 1] / extent, b = samples[i] / extent;
            if (!double.IsFinite(a) || !double.IsFinite(b) || Math.Abs(a - b) > 2 ||
                (Math.Abs(a) > 1 && Math.Abs(b) > 1)) continue;
            area.Line(i - 1, cy * (1 - (float)a), i, cy * (1 - (float)b), accent, 2);
        }
    }

    private static void Grid(DrawContext area, double range, double extent, float cx, float cy, Color muted, Color grid)
    {
        for (int i = -4; i <= 4; i++)
        {
            float x = cx + i * cx / 5;
            area.Line(x, 0, x, area.Height, i == 0 ? muted : grid);
        }
        for (int i = -2; i <= 2; i++)
        {
            float y = cy + i * cy / 3;
            area.Line(0, y, area.Width, y, i == 0 ? muted : grid);
        }
        area.Text($"−{range:G3}", new(4, cy, 64, 20), 12, muted, alignment: Alignment.Left);
        area.Text($"{range:G3}", new(area.Width - 68, cy, 64, 20), 12, muted, alignment: Alignment.Right);
        area.Text($"{extent * 2 / 3:G3}", new(cx + 6, cy / 3 - 20, cx - 8, 20), 12, muted);
        area.Text($"{-extent * 2 / 3:G3}", new(cx + 6, 5 * cy / 3, cx - 8, 20), 12, muted);
    }
}
