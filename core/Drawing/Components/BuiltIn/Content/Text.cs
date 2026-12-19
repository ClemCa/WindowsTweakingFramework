namespace WindowsTaskbarFramework.Core.Drawing.Components;

public sealed partial class Widget
{
    private PixelSize MeasureText(State s)
    {
        s.Content = s.Read(s.Node.Content!);
        s.Font = UI.Distance(s.Read(s.Node.Font));
        var measured = measureText(s.Content, s.Font);
        if (measured.Width.Unit != SizeUnit.Pixels || measured.Height.Unit != SizeUnit.Pixels)
            throw new InvalidOperationException("Text measurements must be in logical pixels.");
        return new(measured.Width.Resolve(0), measured.Height.Resolve(0));
    }

    private static DrawBatch DrawText(State s, DrawChain chain)
    {
        var ctx = new DrawContext(chain);
        ctx.Text(s.Content, ctx.Bounds, s.Font, s.Read(s.Node.Tint));
        return ctx.Finish();
    }
}
