namespace WindowsTweakingFramework.Rendering;

internal sealed partial class Widget
{
    private sealed partial class State
    {
        internal Binding? ButtonInk;
        internal bool InkDirty;
        internal Paint ReadButtonInk() => Node.Ramp is { } get ? (Paint)get() : Node.Tint();
    }

    // Both the background and the hit target include the button's padding.
    private void DrawButton(State s, DrawChain chain, List<DrawBatch> output)
    {
        if (chain.Bounds.Width == 0 || chain.Bounds.Height == 0) return;
        if (retained != null) buttons.Add((s, chain, output, output.Count));
        output.Add(ButtonBackground(s, chain));
    }

    private DrawBatch ButtonBackground(State s, DrawChain chain)
    {
        s.ButtonInk ??= new Binding(() =>
        {
            s.InkDirty = true;
            InvalidatePaint();
        });
        var ctx = new DrawContext(chain);
        if (contrast is { } colors)
            ctx.Rectangle(ctx.Bounds, colors.Background, colors.Text, cornerRadius: 4);
        else ctx.Rectangle(ctx.Bounds, fill: s.ButtonInk.Read(s.ReadButtonInk), cornerRadius: 4);
        s.InkDirty = false;
        return ctx.Finish();
    }
}
