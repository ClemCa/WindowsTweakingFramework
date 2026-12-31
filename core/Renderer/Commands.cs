using System.Numerics;
using Vortice.Direct2D1;
using Vortice.DirectWrite;

namespace WindowsTweakingFramework.Rendering;

internal sealed partial class BarRenderer
{
    private readonly FrameCache<(string Text, float Size, Typeface Face), IDWriteTextLayout> layouts = new();
    internal void FinishMeasurement() => layouts.EndFrame();
    private readonly FrameCache<(Gradient, PixelRect), ID2D1Brush> gradients = new();

    private static Vortice.Mathematics.Color4 Rgba(Color c) => new(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);

    private ID2D1Brush Brush(Paint paint, PixelRect bounds)
    {
        if (paint.Gradient is not { } gradient)
        {
            brush.Color = Rgba(paint.Color);
            return brush;
        }
        var key = (gradient, bounds);
        if (gradients.Find(key) is { } cached) return cached;
        if (!float.IsFinite(gradient.Angle)) throw new ArgumentOutOfRangeException(nameof(paint));
        using var stops = context.CreateGradientStopCollection([
            new(0, Rgba(gradient.Start)), new(1, Rgba(gradient.End))]);
        var half = new Vector2(bounds.Width, bounds.Height) / 2;
        var center = new Vector2(bounds.X, bounds.Y) + half;
        if (gradient.IsRadial)
            return gradients.Add(key, context.CreateRadialGradientBrush(
                new(center, Vector2.Zero, Math.Max(.001f, half.X), Math.Max(.001f, half.Y)), stops));
        var (sin, cos) = MathF.SinCos(gradient.Angle * (MathF.PI / 180));
        var direction = new Vector2(cos, sin);
        var offset = direction * Math.Max(.001f, Vector2.Dot(Vector2.Abs(direction), half));
        return gradients.Add(key, context.CreateLinearGradientBrush(new(center - offset, center + offset), stops));
    }

    private IDWriteTextLayout Layout(string text, float fontSize, Typeface? font)
    {
        font ??= Typeface.Default;
        var key = (text, fontSize, font);
        if (layouts.Find(key) is { } cached) return cached;
        ArgumentException.ThrowIfNullOrWhiteSpace(font.Family);
        if (font.Weight is < 1 or > 999) throw new ArgumentOutOfRangeException(nameof(font));
        using var format = write.CreateTextFormat(font.Family, (FontWeight)font.Weight,
            font.Italic ? FontStyle.Italic : FontStyle.Normal, fontSize);
        format.WordWrapping = WordWrapping.NoWrap;
        return layouts.Add(key, write.CreateTextLayout(text, format, 1_000_000, 1_000_000));
    }

    /// <summary>Pass this method directly to Widget or Widget.ForIcon.</summary>
    public Size MeasureText(string text, float fontSize, Typeface? font = null)
    {
        VerifyAccess();
        if (fontSize == 0) return default;
        var metrics = Layout(text, fontSize, font).Metrics;
        return new(metrics.WidthIncludingTrailingWhitespace, metrics.Height);
    }

    internal string Ellipsize(string text, float width, float size, Typeface? face = null)
    {
        if (text.Length == 0 || MeasureText(text, size, face).Width.Value <= width) return text;
        var starts = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        int low = 0, high = starts.Length - 1;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (MeasureText(text[..starts[mid]] + "…", size, face).Width.Value <= width) low = mid;
            else high = mid - 1;
        }
        return text[..starts[low]].TrimEnd() + "…";
    }

    private void Draw(DrawCommand command)
    {
        switch (command)
        {
            case DrawRectangle r:
                var (x, y, w, h) = r.Rect;
                var box = new RoundedRectangle(new(x, y, w, h), r.CornerRadius, r.CornerRadius);
                if (r.Fill is { } fill) context.FillRoundedRectangle(box, Brush(fill, r.Rect));
                if (r.Stroke is { } stroke) context.DrawRoundedRectangle(box, Brush(stroke, r.Rect), r.Thickness);
                break;
            case DrawEllipse e:
                float rx = e.Rect.Width / 2, ry = e.Rect.Height / 2;
                var ellipse = new Ellipse(new Vector2(e.Rect.X + rx, e.Rect.Y + ry), rx, ry);
                if (e.Fill is { } inside) context.FillEllipse(ellipse, Brush(inside, e.Rect));
                if (e.Stroke is { } outline) context.DrawEllipse(ellipse, Brush(outline, e.Rect), e.Thickness);
                break;
            case StrokeLine l:
                var span = new PixelRect(Math.Min(l.Start.X, l.End.X), Math.Min(l.Start.Y, l.End.Y),
                    Math.Abs(l.End.X - l.Start.X), Math.Abs(l.End.Y - l.Start.Y));
                context.DrawLine(new(l.Start.X, l.Start.Y), new(l.End.X, l.End.Y), Brush(l.Color, span), l.Thickness);
                break;
            case DrawText t:
                if (t.FontSize <= 0 || t.Text.Length == 0) break;
                var b = t.Rect;
                var layout = Layout(t.Text, t.FontSize, t.Typeface);
                var metrics = layout.Metrics;
                var text = b.Align(new(metrics.WidthIncludingTrailingWhitespace, metrics.Height), t.Alignment);
                context.PushAxisAlignedClip(new(b.X, b.Y, b.X + b.Width, b.Y + b.Height), AntialiasMode.Aliased);
                try { context.DrawTextLayout(new(text.X, text.Y), layout, Brush(t.Color, text)); }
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
