namespace WindowsTweakingFramework.Rendering;

internal sealed partial class Widget
{
    private PixelSize MeasureText(State s)
    {
        s.Content = s.Read(s.Node.Content!);
        s.Font = UI.Distance(s.Read(s.Node.FontHeight));
        s.Face = s.Read(s.Node.Face);
        var measured = measureText(s.Content, s.Font, s.Face);
        if (s.Node.TextSample is { } sample)
        {
            var reserved = measureText(sample, s.Font, s.Face);
            if (measured.Width.Value > reserved.Width.Value)
                s.Font *= reserved.Width.Value / measured.Width.Value;
            measured = reserved;
        }
        if (measured.Width.Unit != SizeUnit.Pixels || measured.Height.Unit != SizeUnit.Pixels)
            throw new InvalidOperationException("Text measurements must be in logical pixels.");
        return new(measured.Width.Resolve(0), measured.Height.Resolve(0));
    }

    private DrawBatch DrawText(State s, DrawChain chain)
    {
        var ctx = new DrawContext(chain);
        ctx.Text(s.Content, s.Font, contrast is { } colors ? colors.Text : s.Ink, s.Face, s.ContentAlignment);
        return ctx.Finish();
    }
}
