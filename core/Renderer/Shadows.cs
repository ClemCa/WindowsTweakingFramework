using System.Numerics;
using Vortice.Direct2D1;
using WindowsTaskbarFramework.Core.Drawing;

namespace WindowsTaskbarFramework.Core.Renderer;

public sealed partial class BarRenderer
{
    private void DrawBatch(DrawChain bar, DrawBatch batch, ID2D1Image destination)
    {
        var clip = batch.Clip.Intersect(bar.Clip);
        if (clip.Width <= 0 || clip.Height <= 0) return;
        if (batch.Shadow is not { } shadow)
        {
            DrawCommands(bar, batch, clip);
            return;
        }

        if (!float.IsFinite(shadow.X) || !float.IsFinite(shadow.Y) ||
            !float.IsFinite(shadow.Blur) || shadow.Blur is < 0 or > 250)
            throw new ArgumentOutOfRangeException(nameof(batch), "Invalid shadow offset or blur.");

        // Record the actual alpha silhouette once, including nested clips and effects.
        using var list = context.CreateCommandList();
        context.Target = list;
        try
        {
            if (batch.Group is { } group)
                for (int i = 0; i < group.Count; i++) DrawBatch(bar, group[i], list);
            else DrawCommands(bar, batch, clip);
        }
        finally { context.Target = destination; }
        list.Close().CheckError();
        var color = shadow.Color;
        using var effect = new Vortice.Direct2D1.Effects.Shadow(context);
        effect.Color = new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);
        effect.BlurStandardDeviation = shadow.Blur;
        effect.SetInput(0, list, true);
        context.Transform = Matrix3x2.Identity;
        float x = clip.X - bar.Bounds.X, y = clip.Y - bar.Bounds.Y;
        context.PushAxisAlignedClip(new(x, y, x + clip.Width, y + clip.Height), AntialiasMode.Aliased);
        try
        {
            context.Transform = Matrix3x2.CreateTranslation(shadow.X, shadow.Y);
            context.DrawImage(effect);
            context.Transform = Matrix3x2.Identity;
            context.DrawImage(list);
        }
        finally { context.PopAxisAlignedClip(); }
    }

    private void DrawCommands(DrawChain bar, DrawBatch batch, PixelRect clip)
    {
        var bounds = batch.Bounds;
        context.Transform = Matrix3x2.CreateTranslation(bounds.X - bar.Bounds.X, bounds.Y - bar.Bounds.Y);
        float x = clip.X - bounds.X, y = clip.Y - bounds.Y;
        context.PushAxisAlignedClip(new(x, y, x + clip.Width, y + clip.Height), AntialiasMode.Aliased);
        try
        {
            for (int i = 0; i < batch.Commands.Count; i++) Draw(batch.Commands[i]);
        }
        finally { context.PopAxisAlignedClip(); }
    }
}
