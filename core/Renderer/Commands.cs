using System.Numerics;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using WindowsTaskbarFramework.Core.Drawing;

namespace WindowsTaskbarFramework.Core.Renderer;

public sealed partial class BarRenderer
{
    private readonly FrameCache<(string Text, float Size), IDWriteTextLayout> layouts = new();

    private ID2D1SolidColorBrush Brush(Color color)
    {
        brush.Color = new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);
        return brush;
    }

    private IDWriteTextLayout Layout(string text, float fontSize)
    {
        var key = (text, fontSize);
        if (layouts.Find(key) is { } cached) return cached;
        using var format = write.CreateTextFormat("Segoe UI", fontSize);
        format.WordWrapping = WordWrapping.NoWrap;
        return layouts.Add(key, write.CreateTextLayout(text, format, 1_000_000, 1_000_000));
    }

    /// <summary>Pass this method directly to Widget or Widget.ForIcon.</summary>
    public Size MeasureText(string text, float fontSize)
    {
        VerifyAccess();
        if (fontSize == 0) return default;
        var metrics = Layout(text, fontSize).Metrics;
        return new(metrics.WidthIncludingTrailingWhitespace, metrics.Height);
    }

    private void Draw(DrawCommand command)
    {
        switch (command)
        {
            case DrawRectangle r:
                var (x, y, w, h) = r.Rect;
                var box = new RoundedRectangle(new(x, y, w, h), r.CornerRadius, r.CornerRadius);
                if (r.Fill is { } fill) context.FillRoundedRectangle(box, Brush(fill));
                if (r.Stroke is { } stroke) context.DrawRoundedRectangle(box, Brush(stroke), r.Thickness);
                break;
            case DrawEllipse e:
                float rx = e.Rect.Width / 2, ry = e.Rect.Height / 2;
                var ellipse = new Ellipse(new Vector2(e.Rect.X + rx, e.Rect.Y + ry), rx, ry);
                if (e.Fill is { } inside) context.FillEllipse(ellipse, Brush(inside));
                if (e.Stroke is { } outline) context.DrawEllipse(ellipse, Brush(outline), e.Thickness);
                break;
            case StrokeLine l:
                context.DrawLine(new(l.Start.X, l.Start.Y), new(l.End.X, l.End.Y), Brush(l.Color), l.Thickness);
                break;
            case DrawText t:
                if (t.FontSize <= 0 || t.Text.Length == 0) break;
                var b = t.Rect;
                context.PushAxisAlignedClip(new(b.X, b.Y, b.X + b.Width, b.Y + b.Height), AntialiasMode.Aliased);
                try { context.DrawTextLayout(new(b.X, b.Y), Layout(t.Text, t.FontSize), Brush(t.Color)); }
                finally { context.PopAxisAlignedClip(); }
                break;
            case DrawIcon icon:
                DrawImage(icon, icon.Rect);
                break;
            case DrawPixels pixels:
                DrawImage(pixels, pixels.Rect);
                break;
            default:
                throw new NotSupportedException(command.GetType().Name);
        }
    }
}
