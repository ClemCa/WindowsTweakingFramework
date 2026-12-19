namespace WindowsTaskbarFramework.Core.Drawing.Components;

public sealed partial class Widget
{
    private void ArrangeBox(State s, DrawChain chain, Orientation orientation, List<DrawBatch> output)
    {
        s.Layout.W.Value = chain.Bounds.Width;
        s.Layout.H.Value = chain.Bounds.Height;
        s.Layout.Dpi.Value = chain.Scale;
        s.Layout.Axis.Value = orientation;
        s.Layout.Screen.Value = chain.Monitor;
        if (Measure(s.Read(s.Build), chain.GetSize()) is not { } child) return;
        s.Children.Add(child);
        Arrange(child, chain.Child(new(0, 0, child.Desired.Width, child.Desired.Height)),
            orientation, output);
    }
}
