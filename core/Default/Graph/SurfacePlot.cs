using System.Numerics;
using WindowsTaskbarFramework.Core.Default.Shared;
using WindowsTaskbarFramework.Core.Drawing;

namespace WindowsTaskbarFramework.Core.Default.Graph;

internal static class SurfacePlot
{
    internal static void Draw(DrawContext area, Formula evaluate, float yaw, float pitch, float zoom)
    {
        bool compact = area.Height < 120;
        int n = compact ? 16 : 64;
        var heights = new double[n + 1, n + 1];
        double extent = -1;
        for (int i = 0; i <= n; i++)
        for (int j = 0; j <= n; j++)
        {
            double z = evaluate(20d * i / n - 10, 20d * j / n - 10);
            heights[i, j] = z;
            if (double.IsFinite(z)) extent = Math.Max(extent, Math.Abs(z));
        }
        if (extent < 0)
        {
            area.Text("No real values on this grid", 16, Colors.White, alignment: Alignment.Center);
            return;
        }
        if (extent == 0) extent = 1;
        float cx = area.Width / 2, cy = area.Height / 2;
        var (sin, cos) = MathF.SinCos(yaw);
        var (tilt, upright) = MathF.SinCos(pitch);
        float radius = Math.Min(cx * .83f, cy * 1.65f) * zoom;
        // Fit the projected bounding box at 1× even when looking down on a diagonal.
        float height = cy * zoom * Math.Min(1, .9f / (.69f * MathF.Abs(tilt) *
            (MathF.Abs(sin) + MathF.Abs(cos)) + .53f * upright));
        Vector2 Project(float x, float y, float z) =>
            new(cx + radius * .707107f * (cos * x - sin * y),
                cy - height * (.69f * tilt * (sin * x + cos * y) + .53f * upright * z));

        Color muted = new(173, 184, 195);
        if (!compact)
        {
            void Axis(Vector2 end, string label)
            {
                area.Line(2 * cx - end.X, 2 * cy - end.Y, end.X, end.Y, muted with { A = 110 });
                area.Text(label, new(end.X - 45, end.Y - 19, 90, 18), 12, muted, alignment: Alignment.Center);
            }
            Axis(Project(2, 0, 0), "x");
            Axis(Project(0, 2, 0), "y");
            Axis(Project(0, 0, 1.8f), "z");
            area.Text($"x, y: −10 … 10     z: ±{extent:G4}", new(8, area.Height - 23, area.Width - 16, 22),
                12, muted, alignment: Alignment.Left);
        }

        area.Pixels(canvas =>
        {
            var vertices = new Vector3[n + 1, n + 1];
            for (int i = 0; i <= n; i++)
            for (int j = 0; j <= n; j++)
            {
                float z = (float)(heights[i, j] / extent);
                vertices[i, j] = new(Project(2f * i / n - 1, 2f * j / n - 1, z) * area.Scale, z);
            }
            // Reverse traversal as each axis turns toward the camera, painting far cells first.
            for (int u = 0; u < n; u++)
            for (int v = 0; v < n; v++)
            {
                int i = sin >= 0 ? n - 1 - u : u;
                int j = cos >= 0 ? n - 1 - v : v;
                var a = vertices[i, j];
                var b = vertices[i + 1, j + 1];
                Triangle(canvas, a, vertices[i + 1, j], b, i, j, false);
                Triangle(canvas, a, vertices[i, j + 1], b, i, j, true);
            }
        });
    }

    // Interpolate height and grid coordinates in screen space, including the grid on curved surfaces.
    private static void Triangle(PixelCanvas canvas, Vector3 a, Vector3 b, Vector3 c, int i, int j, bool flip)
    {
        var u = b - a;
        var v = c - a;
        float det = u.X * v.Y - u.Y * v.X;
        if (!float.IsFinite(det) || Math.Abs(det) < .001f || Math.Abs(u.Z) > 1 || Math.Abs(v.Z) > 1) return;
        int left = Math.Max(0, (int)Math.Min(a.X, Math.Min(b.X, c.X)));
        int right = Math.Min(canvas.Width - 1, (int)Math.Max(a.X, Math.Max(b.X, c.X)));
        int top = Math.Max(0, (int)Math.Min(a.Y, Math.Min(b.Y, c.Y)));
        int bottom = Math.Min(canvas.Height - 1, (int)Math.Max(a.Y, Math.Max(b.Y, c.Y)));
        for (int y = top; y <= bottom; y++)
        for (int x = left; x <= right; x++)
        {
            float dx = x + .5f - a.X, dy = y + .5f - a.Y;
            float s = (dx * v.Y - dy * v.X) / det;
            float t = (dy * u.X - dx * u.Y) / det;
            if (s < -.0001f || t < -.0001f || s + t > 1.0001f) continue;
            float z = (1 + a.Z + s * u.Z + t * v.Z) / 2;
            float gx = i + t + (flip ? 0 : s), gy = j + t + (flip ? s : 0);
            bool grid = Math.Abs(gx - 4 * MathF.Round(gx / 4)) < .07f ||
                        Math.Abs(gy - 4 * MathF.Round(gy / 4)) < .07f;
            canvas[x, y] = grid ? new Color(157, 224, 251) :
                new Color((byte)(76 - 42 * z), (byte)(65 + 150 * z), (byte)(166 + 68 * z));
        }
    }
}
