namespace WindowsTaskbarFramework.Core.Drawing.Components;

public sealed partial class Widget
{
    private State? BuildBox(State s, PixelSize available)
    {
        s.Layout.W.Value = available.Width;
        s.Layout.H.Value = available.Height;
        s.Layout.Dpi.Value = itemChain!.Scale;
        s.Layout.Axis.Value = currentOrientation;
        s.Layout.Screen.Value = itemChain.Monitor;
        if (Measure(s.Read(s.Build), available) is not { } child) return null;
        s.Children.Add(child);
        return child;
    }

    private PixelSize MeasureBox(State s, PixelSize available)
    {
        if (BuildBox(s, available) is not { } child) return default;
        return new(s.Width == UI.Auto ? child.Intrinsic(false) : available.Width,
            s.Height == UI.Auto ? child.Intrinsic(true) : available.Height);
    }

    private void ArrangeBox(State s, DrawChain chain, Orientation orientation, List<DrawBatch> output)
    {
        if (s.Width != UI.Auto && s.Height != UI.Auto) BuildBox(s, chain.GetSize());
        if (s.Children.Count == 0) return;
        s.Layout.W.Value = chain.Bounds.Width;
        s.Layout.H.Value = chain.Bounds.Height;
        var child = s.Children[0];
        var size = new Size(Resolve(child.Width, chain.Bounds.Width, child.Desired.Width),
            Resolve(child.Height, chain.Bounds.Height, child.Desired.Height));
        Arrange(child, chain.Child(new PixelRect(0, 0, chain.Bounds.Width, chain.Bounds.Height)
            .Align(size, child.AlignWithin(s))), orientation, output);
    }
}
