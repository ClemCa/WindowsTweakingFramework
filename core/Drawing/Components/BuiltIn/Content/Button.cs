namespace WindowsTaskbarFramework.Core.Drawing.Components;

public sealed partial class Widget
{
    // Both the background and the hit target include the button's padding.
    private void DrawButton(State s, DrawChain chain, List<DrawBatch> output)
    {
        if (chain.Bounds.Width == 0 || chain.Bounds.Height == 0) return;
        buttons.Add((chain.Clip, s.Node.Click!));
        var ctx = new DrawContext(chain);
        ctx.Rectangle(ctx.Bounds, fill: s.Read(s.Node.Tint), cornerRadius: 4);
        output.Add(ctx.Finish());
    }
}
