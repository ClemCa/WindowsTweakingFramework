namespace WindowsTweakingFramework.Rendering;

internal sealed partial class Widget
{
    private static readonly PixelSize ProgressBarSize = new(80, 4);

    private DrawBatch DrawProgressBar(State s, DrawChain chain)
    {
        var ctx = new DrawContext(chain);
        float fraction = Math.Clamp(s.Read(s.Node.Progress!), 0, 1);
        ctx.Rectangle(0, 0, ctx.Width * fraction, ctx.Height, fill: contrast is { } colors ? colors.Text : s.Ink);
        return ctx.Finish();
    }
}
