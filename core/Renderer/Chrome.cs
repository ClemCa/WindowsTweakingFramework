namespace WindowsTweakingFramework.Rendering;

internal static class Chrome
{
    internal static readonly Color Navy = new(16, 25, 43), Panel = new(24, 38, 59), Tile = new(33, 51, 74), Border = new(58, 77, 103),
        Divider = new(45, 59, 81), Cyan = new(104, 211, 245), Muted = new(171, 187, 208),
        Selected = new(26, 65, 87), Pressed = new(32, 77, 100), Foreground = new(239, 247, 255);
    internal static readonly Typeface Icons = new("Segoe Fluent Icons"), Semibold = new(Weight: 600);

    internal static void Mark(DrawContext c, float x, float y, float size)
    {
        float s = size / 32;
        c.Rectangle(x, y, size, size, new Gradient(new(86, 236, 215), new(65, 154, 255), 90), cornerRadius: 8 * s);
        Color ink = new(13, 32, 55);
        foreach (var (a, b) in new[] { (12, 10), (20, 22) })
        {
            c.Rectangle(x + 5 * s, y + (b - 2) * s, 22 * s, 4 * s, ink, cornerRadius: 2 * s);
            c.Rectangle(x + (a - 5) * s, y + (b - 5) * s, 10 * s, 10 * s, ink, cornerRadius: 5 * s);
            c.Rectangle(x + (a - 2) * s, y + (b - 2) * s, 4 * s, 4 * s, Colors.White, cornerRadius: 2 * s);
        }
    }
}
