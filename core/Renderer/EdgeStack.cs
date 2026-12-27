namespace WindowsTweakingFramework.Rendering;

internal struct EdgeStack(float scale)
{
    private float logical;
    private int total, offset, size;
    internal readonly (int Offset, int Size, int Total) Bounds => (offset, size, total);

    internal void Add(float thickness, bool selected)
    {
        logical += thickness;
        int end = Math.Max(total + 1, checked((int)MathF.Round(logical * scale)));
        if (selected) (offset, size) = (total, end - total);
        total = end;
    }
}
