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
        bool vertical = parent.Node.Kind == Kind.Column;
        var children = vertical
            ? chain.Column(sizes, parent.Node.Spacing)
            : chain.Row(sizes, parent.Node.Spacing);
        if (children.Length == 0) return;
        var bounds = chain.Bounds;
        var last = children[^1].Bounds;
        var group = children.Length == 1 ? parent.Children[0].AlignWithin(parent) : parent.ContentAlignment;
        float shift = vertical
            ? Alignment.Offset(group.Vertical, bounds.Y + bounds.Height - last.Y - last.Height)
            : Alignment.Offset(group.Horizontal, bounds.X + bounds.Width - last.X - last.Width);
        for (int i = 0; i < children.Length; i++)
        {
            var child = parent.Children[i];
            var b = children[i].Bounds;
            var align = child.AlignWithin(parent);
            float dx = vertical ? Alignment.Offset(align.Horizontal, bounds.Width - b.Width) : shift;
            float dy = vertical ? shift : Alignment.Offset(align.Vertical, bounds.Height - b.Height);
            var slot = dx == 0 && dy == 0 ? children[i] :
                chain.Child(new(b.X - bounds.X + dx, b.Y - bounds.Y + dy, b.Width, b.Height));
            Arrange(child, slot, orientation, output);
        }
    }
}
