namespace WindowsTaskbarFramework.Core.Drawing.Components;

public sealed partial class Widget
{
    // Rows and columns share the same layout pass. Single-child wrappers use a row.
    private PixelSize MeasureStack(State s, UiNode[] children, PixelSize inner)
    {
        bool vertical = s.Node.Kind == Kind.Column;
        float main = 0, cross = 0;
        foreach (var item in children)
        {
            if (Measure(item, inner) is not { } child) continue;
            if (s.Children.Count > 0) main += s.Node.Spacing;
            s.Children.Add(child);
            main += vertical ? child.Desired.Height : child.Desired.Width;
            cross = Math.Max(cross, vertical ? child.Desired.Width : child.Desired.Height);
        }
        return vertical ? new(cross, main) : new(main, cross);
    }

    private void ArrangeStack(State parent, DrawChain chain, Orientation orientation,
        List<DrawBatch> output)
    {
        var sizes = new Size[parent.Children.Count];
        for (int i = 0; i < sizes.Length; i++)
        {
            var c = parent.Children[i];
            sizes[i] = new(c.Width.ToSize(c.Desired.Width), c.Height.ToSize(c.Desired.Height));
        }
        var children = parent.Node.Kind == Kind.Column
            ? chain.Column(sizes, parent.Node.Spacing)
            : chain.Row(sizes, parent.Node.Spacing);
        for (int i = 0; i < children.Length; i++)
            Arrange(parent.Children[i], children[i], orientation, output);
    }
}
