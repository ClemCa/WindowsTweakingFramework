namespace WindowsTweakingFramework.Rendering;

internal sealed partial class Widget
{
    private static readonly PixelSize IconSize = new(16, 16);

    private DrawBatch DrawIcon(State s, DrawChain chain)
    {
        var ctx = new DrawContext(chain);
        ctx.Icon(s.Read(s.Node.Content!), ctx.Bounds, contrast?.Text ?? s.Read(s.Node.Tint));
        return ctx.Finish();
    }
}
