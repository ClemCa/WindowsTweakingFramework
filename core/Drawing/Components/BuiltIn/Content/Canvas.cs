namespace WindowsTaskbarFramework.Core.Drawing.Components;

public sealed partial class Widget
{
    private sealed partial class State
    {
        internal DrawBatch DrawCanvas(DrawChain chain)
        {
            Chain.Value = chain;
            return Read(Paint);
        }

        private DrawBatch Paint()
        {
            var ctx = new DrawContext(Chain.Value!);
            Node.Paint!(ctx);
            return ctx.Finish();
        }
    }
}
