using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Drawing.Components;
using WindowsTaskbarFramework.Core.Interface;

namespace WindowsTaskbarFramework.Core.Renderer;

// Modeless: the regular screen pump continues to service the bar and plugin lifetime.
internal sealed class PaletteWindow(ScreenThread screen, Widget owner, PaletteTheme theme,
    Func<string, IReadOnlyList<PaletteEntry>> search, PalettePreview? preview, Action closed, Action<Exception> failed) : IDisposable
{
    private const int Width = 680, Header = 88, Row = 44, Footer = 46;
    private static readonly Typeface Icons = new("Segoe Fluent Icons"), Bold = new(Weight: 600);
    private Color Accent => theme.Accent;
    private Color Quiet => theme.Muted;
    private static uint ColorRef(Color c) => (uint)(c.R | c.G << 8 | c.B << 16);
    private NativeWindow.Procedure callback = null!;
    private nint window, edit, font, brush;
    private BarRenderer? renderer;
    private DrawChain canvas = null!;
    private IReadOnlyList<PaletteEntry> results = [];
    private DrawBatch? drawing;
    private PaletteResult? result;
    private string? feedback;
    private int previewIndex = -1;
    private int Count => results.Count + (previewIndex < 0 ? 0 : 1);
    private bool PreviewSelected => selected == previewIndex;
    private PaletteEntry Entry(int index) => results[previewIndex >= 0 && index > previewIndex ? index - 1 : index];
    private DrawContext PreviewArea(int lines) =>
        new(canvas.Child(new Rect(12, Header, canvas.GetSize().Width - 24, Row * lines)));
    private int rows, selected, first, down = -1;
    private bool disposed;
    private bool dragging;
    private float lastX, lastY;
    private float scale;
    internal Widget Owner => owner;
    private int Px(float value) => (int)MathF.Round(value * scale);

    internal void Open(nint bar)
    {
        var (monitor, dpi) = NativeWindow.Monitor(bar);
        scale = dpi;
        int left = monitor.WorkLeft + Px(8), top = monitor.WorkTop + Px(8);
        int right = monitor.WorkRight - Px(8), bottom = monitor.WorkBottom - Px(8);
        rows = Math.Clamp((int)(((bottom - top) / scale - Header - Footer) / Row), 1, 8);
        int width = Math.Min(Px(Width), right - left), height = Px(Header + rows * Row + Footer);
        if (width < Px(240) || height > bottom - top) throw new InvalidOperationException("Insufficient popup space.");
        canvas = new(screen.Monitor, width / scale, height / scale, scale);
        callback = Message;
        // The native EDIT child needs a redirected backing surface for GDI text.
        window = NativeWindow.CreateWindowExW(0x88, "STATIC", "Quick actions", 0x82000000,
            Math.Clamp((monitor.Left + monitor.Right - width) / 2, left, right - width),
            Math.Clamp((monitor.Top + monitor.Bottom - height) / 2, top, bottom - height),
            width, height, bar, 0, 0, 0);
        if (window == 0 || !NativeWindow.SetWindowSubclass(window, callback, 1, 0)) throw new Win32Exception();
        edit = NativeWindow.CreateWindowExW(0, "EDIT", "", 0x50000080,
            Px(49), Px(23), width - Px(80), Px(24), window, 0, 0, 0);
        if (edit == 0 || !NativeWindow.SetWindowSubclass(edit, callback, 2, 0)) throw new Win32Exception();
        font = CreateFontW(-Px(16), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        brush = CreateSolidBrush(ColorRef(theme.Input));
        SendMessageW(edit, 0x30, font, 1);
        SendMessageW(edit, 0xC5, 256, 0);
        renderer = new(window, canvas, software: false, aboveChildren: false);
        if (preview != null) screen.Contributions.Changed += Refresh;
        Filter();
        NativeWindow.ShowWindow(window, 5);
        SetForegroundWindow(window);
        SetFocus(edit);
    }

    private void Refresh() => Queue(Filter);

    private void Filter() => Filter(null, false);

    private void Filter(string? message, bool keepPreview)
    {
        EndDrag();
        var text = new StringBuilder(257);
        GetWindowTextW(edit, text, text.Capacity);
        var query = text.ToString();
        drawing = null;
        previewIndex = -1;
        result = null;
        feedback = message;
        results = search(query);
        if (preview != null && !string.IsNullOrWhiteSpace(query))
        {
            var area = PreviewArea(results.Count == 0 ? rows : 1);
            result = preview(query.Trim(), area);
            if (result != null)
            {
                drawing = area.Finish();
                previewIndex = 0;
                while (previewIndex < results.Count && results[previewIndex].Confidence >= result.Confidence)
                    previewIndex++;
            }
        }
        selected = keepPreview && previewIndex >= 0 ? previewIndex : 0;
        first = Math.Clamp(keepPreview ? first : 0, selected - rows + 1, selected);
        down = -1;
        Draw();
    }

    private void Draw()
    {
        var c = new DrawContext(canvas);
        float w = c.Width, h = c.Height;
        c.Rectangle(.5f, .5f, w - 1, h - 1, theme.Background, Quiet with { A = 60 }, cornerRadius: 10);
        c.Rectangle(12, 12, w - 24, 44, theme.Input, Accent, cornerRadius: 6);
        c.Text("\uE721", new(25, 12, 22, 44), 16, Accent, Icons, Alignment.Left);
        c.Text(PreviewSelected ? result!.Heading : "Quick actions",
            new(22, 57, w - 44, 30), 12, Quiet, Bold, Alignment.Left);
        c.Line(1, h - 39, w - 1, h - 39, Quiet with { A = 42 });
        if (Count == 0)
            c.Text("No matches. Try another name.", new(12, Header, w - 24, Row * rows), 14, Quiet, alignment: Alignment.Center);
        for (int i = first; i < Math.Min(first + rows, Count); i++)
        {
            int y = Header + Row * (i - first);
            if (i == selected && results.Count != 0)
            {
                c.Rectangle(11, y + 1, w - 24, Row - 2, theme.Selection, cornerRadius: 6);
            }
            if (i == previewIndex) continue;
            var entry = Entry(i);
            c.Text(entry.Glyph, new(26, y, 24, Row), 17, i == selected ? Accent : Quiet, Icons, Alignment.Left);
            c.Text(entry.Label, new(58, y, w - 160, Row), 15, Colors.White, alignment: Alignment.Left);
            c.Text(entry.Category, new(w - 98, y, 70, Row), 13, Quiet, alignment: Alignment.Right);
        }
        if (Count > rows)
        {
            float track = rows * Row, thumb = Math.Max(24, track * rows / Count);
            c.Rectangle(w - 8, Header + (track - thumb) * first / (Count - rows),
                4, thumb, Quiet with { A = 160 }, cornerRadius: 2);
        }
        if (PreviewSelected && result?.Run != null)
            c.Text(feedback ?? $"Enter or click  ·  {result.ActionLabel}" +
                (w >= 580 && result.InputHint != null ? $"     ·     {result.InputHint}" : ""), new(22, h - 39, w - 135, 39),
                13, Accent, Bold, Alignment.Left);
        else
            c.Text(w < 440 ? "↑ ↓   Enter   Esc" : "↑ ↓  Navigate      ·      Enter to run      ·      Esc to close",
                new(22, h - 39, w - 115, 39), 13, Quiet, alignment: Alignment.Left);
        c.Text(PreviewSelected && Count == 1 ? "Esc to close" : $"{(Count == 0 ? 0 : selected + 1)} / {Count}",
            new(w - 110, h - 37, 90, 37), 12, Quiet, alignment: Alignment.Right);
        if (drawing != null && previewIndex >= first && previewIndex < first + rows)
        {
            // The processor records local coordinates once; scrolling only moves the batch.
            float y = Header + Row * (previewIndex - first);
            var bounds = drawing.Bounds with { Y = y };
            renderer!.Render(canvas, [c.Finish(), drawing with { Bounds = bounds, Clip = bounds }]);
        }
        else renderer!.Render(canvas, [c.Finish()]);
    }

    private void Move(int index)
    {
        if (Count == 0) return;
        selected = Math.Clamp(index, 0, Count - 1);
        first = Math.Clamp(first, selected - rows + 1, selected);
        Draw();
    }

    private void Run()
    {
        if (PreviewSelected)
        {
            if (result?.Run == null) return;
            var action = new PreviewAction(window, Image);
            if (result.Run(action)) Dispose();
            else if (!disposed) Filter(action.Feedback, true);
            return;
        }
        if (results.Count == 0) return;
        var entry = Entry(selected);
        Dispose();
        entry.Run();
    }

    private byte[] Image(Action<DrawContext>? draw)
    {
        var batch = drawing!;
        if (draw != null)
        {
            var area = PreviewArea(rows);
            draw(area);
            batch = area.Finish();
        }
        return renderer!.ImageData(canvas, batch, theme.Background);
    }

    private sealed class PreviewAction(nint hwnd, Func<Action<DrawContext>?, byte[]> image) : IPaletteAction
    {
        public string? Feedback { get; set; }
        public bool CopyText(string text) => Clipboard.Write(hwnd, 13, Encoding.Unicode.GetBytes(text + '\0'));
        public bool CopyImage(Action<DrawContext>? draw = null) => Clipboard.Write(hwnd, 8, image(draw));
    }

    // Keep callbacks and rendering out of the native window procedure.
    private void Queue(Action action) => screen.PostWindowAction(() =>
    {
        if (disposed) return;
        try { action(); }
        catch (Exception e) { Dispose(); failed(e); }
    });

    private bool OverPreview(float x, float y)
    {
        int line = previewIndex - first;
        float top = Header + line * Row;
        return drawing != null && line >= 0 && line < rows && x >= 12 && x < canvas.GetSize().Width - 12 &&
            y >= top && y < top + (results.Count == 0 ? rows : 1) * Row;
    }

    private void RedrawPreview(Action<DrawContext> update)
    {
        var target = result;
        Queue(() =>
        {
            if (!ReferenceEquals(target, result)) return;
            var area = PreviewArea(results.Count == 0 ? rows : 1);
            update(area);
            drawing = area.Finish();
            feedback = null;
            selected = previewIndex;
            Draw();
        });
    }

    private void EndDrag()
    {
        if (!dragging) return;
        dragging = false;
        if (NativeWindow.GetCapture() == window) NativeWindow.ReleaseCapture();
    }

    [DllImport("user32")] private static extern bool ScreenToClient(nint hwnd, ref System.Drawing.Point point);

    private nint Message(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data)
    {
        if (!disposed && id == 2)
        {
            // EM_SETCUEBANNER requires a version 6 common-controls manifest in the embedding host.
            if (message == 0xF && SendMessageW(edit, 0xE, 0, 0) == 0)
            {
                var result = NativeWindow.DefSubclassProc(hwnd, message, w, l);
                var dc = GetDC(edit);
                if (dc == 0) return result;
                var previous = SelectObject(dc, font);
                GetClientRect(edit, out var rect);
                rect.Left = Px(3);
                SetTextColor(dc, ColorRef(Quiet));
                SetBkMode(dc, 1);
                DrawTextW(dc, preview == null ? "Search actions, apps and windows" : "Search actions, calculate or plot a function", -1, ref rect, 0x8020);
                SelectObject(dc, previous);
                ReleaseDC(edit, dc);
                return result;
            }
            if (message == 0x100)
            {
                switch (w)
                {
                    case 27: Queue(Dispose); return 0;
                    case 13: Queue(Run); return 0;
                    case 38: Queue(() => Move(selected - 1)); return 0;
                    case 40: Queue(() => Move(selected + 1)); return 0;
                    case 33: Queue(() => Move(selected - rows)); return 0;
                    case 34: Queue(() => Move(selected + rows)); return 0;
                }
            }
            if (message == 0x102)
            {
                if (w == 1) { SendMessageW(edit, 0xB1, 0, -1); return 0; }
                if (w is 13 or 27) return 0;
            }
        }
        if (!disposed && id == 1)
        {
            switch (message)
            {
                case 0x84: return 1;
                case 0xF: NativeWindow.ValidateRect(hwnd, 0); return 0;
                case 0x14: return 1;
                case 0x10 or 0x1F or 0x2E0:
                case 6 when (w & 0xFFFF) == 0:
                    Queue(Dispose); return 0;
                case 0x133:
                    SetTextColor((nint)w, 0xFFFFFF);
                    SetBkColor((nint)w, ColorRef(theme.Input));
                    return brush;
                case 0x111 when l == edit && w >> 16 == 0x300: Queue(Filter); return 0;
                case 0x204 when result?.RightDrag != null:
                    lastX = (short)l / scale;
                    lastY = (short)(l >> 16) / scale;
                    if (OverPreview(lastX, lastY))
                    {
                        down = -1;
                        NativeWindow.SetCapture(window);
                        dragging = NativeWindow.GetCapture() == window;
                    }
                    return 0;
                case 0x215: dragging = false; return 0;
                case 0x200 or 0x205 when dragging:
                    float nextX = (short)l / scale, nextY = (short)(l >> 16) / scale;
                    float dx = nextX - lastX, dy = nextY - lastY;
                    (lastX, lastY) = (nextX, nextY);
                    if ((dx != 0 || dy != 0) && result?.RightDrag is { } drag)
                        RedrawPreview(area => drag(area, dx, dy));
                    if (message == 0x205) EndDrag();
                    return 0;
                case 0x201 or 0x202 when dragging: return 0;
                case 0x200 or 0x201 or 0x202:
                    int row = (int)MathF.Floor(((short)(l >> 16) / scale - Header) / Row);
                    float x = (short)l / scale;
                    Queue(() =>
                    {
                        int index = -1;
                        if (row >= 0 && row < rows && x >= 12 && x < canvas.GetSize().Width - 12)
                        {
                            if (drawing != null && results.Count == 0) index = 0;
                            else if (first + row < Count) index = first + row;
                        }
                        if (message == 0x201) { down = index; SetFocus(edit); }
                        if (index >= 0 && index != selected) Move(index);
                        if (message == 0x202)
                        {
                            if (index != -1 && down == index) Run();
                            down = -1;
                        }
                    });
                    return 0;
            }
        }
        if (!disposed && message == 0x20A)
        {
            var point = new System.Drawing.Point((short)l, (short)(l >> 16));
            float steps = (short)(w >> 16) / 120f;
            if (result?.Scroll is { } scroll && ScreenToClient(window, ref point) &&
                OverPreview(point.X / scale, point.Y / scale))
                RedrawPreview(area => scroll(area, steps));
            else if (!dragging) Queue(() => Move(selected + (steps < 0 ? 1 : -1)));
            return 0;
        }
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        EndDrag();
        screen.Contributions.Changed -= Refresh;
        renderer?.Dispose();
        if (window != 0) NativeWindow.DestroyWindow(window);
        if (font != 0) DeleteObject(font);
        if (brush != 0) DeleteObject(brush);
        closed();
    }

    [DllImport("user32")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern nint SendMessageW(nint hwnd, uint message, nint w, nint l);
    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, out Bounds r);
    [DllImport("user32")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DrawTextW(nint dc, string text, int length, ref Bounds rect, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int length);
    [DllImport("gdi32")] private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32")] private static extern uint SetBkColor(nint dc, uint color);
    [DllImport("gdi32")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateFontW(int height, int width, int angle, int orientation, int weight,
        uint italic, uint underline, uint strike, uint charset, uint precision, uint clip, uint quality, uint pitch, string face);
}
