using Placement = WindowsTaskbarFramework.Core.Drawing.DrawChain.Placement;

namespace WindowsTaskbarFramework.Core.Drawing.Components;

public sealed partial class Widget
{
    private sealed record GridLayout(SizeValue[] Columns, SizeValue[] Rows, Placement[] Cells);

    private void ArrangeGrid(State s, DrawChain chain, Orientation orientation, List<DrawBatch> output)
    {
        var grid = s.Grid!;
        var cells = chain.Grid(grid.Columns, grid.Rows, s.Node.Spacing, grid.Cells);
        for (int i = 0; i < cells.Length; i++)
        {
            var child = s.Children[i];
            var cell = cells[i];
            var (width, height) = cell.GetSize();
            float w = Resolve(child.Width, width, child.Desired.Width);
            float h = Resolve(child.Height, height, child.Desired.Height);
            if (w != width || h != height)
                cell = cell.Child(new PixelRect(0, 0, width, height).Align(new(w, h), child.AlignWithin(s)));
            Arrange(child, cell, orientation, output);
        }
    }

    private PixelSize MeasureGrid(State state, PixelSize available)
    {
        var grid = state.Node;
        var items = new List<UiNode>();
        foreach (var item in grid.Children)
        {
            if (Measure(item, available) is not { } child) continue;
            state.Children.Add(child);
            // Preserve placement on Show even when it returns its child directly.
            items.Add(item.Position != null || item.SpanX != 1 || item.SpanY != 1 ? item : child.Node);
        }

        var cells = Place(items, grid.Columns.Length, grid.Rows.Length);
        var columns = MeasureTracks(state, cells, available.Width, false, out float width);
        var rows = MeasureTracks(state, cells, available.Height, true, out float height);
        state.Grid = new(columns, rows, cells);
        return new(width, height);
    }

    private static float MeasureIntrinsicTracks(State state, bool vertical)
    {
        MeasureTracks(state, state.Grid!.Cells, null, vertical, out float extent);
        return extent;
    }

    private static SizeValue[] MeasureTracks(State state, Placement[] cells, float? available,
        bool vertical, out float extent)
    {
        var grid = state.Node;
        var tracks = vertical ? grid.Rows : grid.Columns;
        // Relative tracks contribute their content, not their current share, to an Auto request.
        bool Flexible(int i) => tracks[i] == UI.Auto ||
            (available == null && tracks[i].ToSize(0).Unit != SizeUnit.Pixels);
        var sizes = new SizeValue[tracks.Length];
        for (int i = 0; i < sizes.Length; i++)
            sizes[i] = Flexible(i) ? (SizeValue)0 : tracks[i].ToSize(0);

        int Span(int i) => vertical ? cells[i].Rows : cells[i].Columns;
        // Measure single cells first. A spanning child shares any deficit across Auto tracks.
        foreach (int i in Enumerable.Range(0, cells.Length).OrderBy(Span))
        {
            int start = vertical ? cells[i].Row : cells[i].Column;
            int count = Span(i);
            var child = state.Children[i];
            float desired = available == null ? child.Intrinsic(vertical)
                : vertical ? child.Desired.Height : child.Desired.Width;
            float deficit = desired - grid.Spacing * (count - 1);
            int autos = 0;
            for (int j = start; j < start + count; j++)
            {
                if (Flexible(j)) autos++;
                deficit -= sizes[j].Resolve(available ?? 0);
            }
            if (autos == 0 || deficit <= 0) continue;
            for (int j = start; j < start + count; j++)
                if (Flexible(j)) sizes[j] = sizes[j].Value + deficit / autos;
        }

        // Relative tracks need a definite parent extent, or percentages would resolve twice.
        extent = available is float space && sizes.Any(s => s.Unit != SizeUnit.Pixels)
            ? space
            : sizes.Sum(s => s.Value) + grid.Spacing * (sizes.Length - 1);
        return sizes;
    }

    private static Placement[] Place(List<UiNode> items, int columns, int rows)
    {
        var occupied = new bool[rows, columns];
        var result = new Placement[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Position is not { } p) continue;
            if (!Reserve(i, p.Column, p.Row))
                throw new InvalidOperationException($"Grid child {i} overlaps another child or exceeds the grid.");
        }

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Position != null) continue;
            bool placed = false;
            for (int row = 0; row < rows && !placed; row++)
                for (int col = 0; col < columns && !placed; col++)
                    placed = Reserve(i, col, row);
            if (!placed) throw new InvalidOperationException($"No free grid area fits child {i}.");
        }
        return result;

        bool Reserve(int index, int col, int row)
        {
            var item = items[index];
            if (col > columns - item.SpanX || row > rows - item.SpanY) return false;
            for (int y = row; y < row + item.SpanY; y++)
                for (int x = col; x < col + item.SpanX; x++)
                    if (occupied[y, x]) return false;

            for (int y = row; y < row + item.SpanY; y++)
                for (int x = col; x < col + item.SpanX; x++)
                    occupied[y, x] = true;
            result[index] = new(col, row, item.SpanX, item.SpanY);
            return true;
        }
    }
}
