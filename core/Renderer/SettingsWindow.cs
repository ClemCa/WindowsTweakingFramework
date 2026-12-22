using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WindowsTaskbarFramework.Rendering;

internal sealed class SettingsWindow(ScreenThread screen, Action<Exception> failed) : IDisposable
{
    private const float Header = 64, Tab = 42;
    internal Func<SettingsContrast?> ReadContrast { get; init; } = SettingsContrast.Read;
    private SettingsContrast? contrast;
    private readonly List<(SettingsRow Row, DrawChain Area)> visible = [];
    private NativeWindow.Procedure callback = null!;
    private nint window;
    internal nint Handle => window;
    private SettingsAutomation? automation;
    private readonly ConditionalWeakTable<object, Identity> identities = new();
    private sealed record Identity(int Value);
    private int serial, top;
    private int IdentityFor(object key) => identities.GetValue(key, _ => new(++serial)).Value;
    private BarRenderer renderer = null!;
    private DrawChain canvas = null!;
    private SettingsRow[] rows = [];
    private SettingsPage[] pages = [];
    private SettingsRow? hover, pressed;
    private readonly List<(SettingsRow Row, UiNode Button, PixelRect Bounds)> controls = [];
    private (SettingsRow Row, UiNode Button)? focus;
    private int selected, first, left;
    private float scroll, maximum;
    private bool disposed, pending, closeFocused;
    private int pageFocus;
    private SettingsLayout Layout => new(canvas.Bounds.Width, canvas.Bounds.Height);
    private PixelRect CloseBounds => Layout.Close;
    private float Sidebar => Math.Min(210, canvas.Bounds.Width * .34f);
    private int Capacity => Math.Max(1, (int)((canvas.Bounds.Height - Header) / Tab));

    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern short GetKeyState(int key);

    internal void Open(bool show = true)
    {
        try
        {
            callback = Message;
            window = NativeWindow.CreateWindowExW(0x00200080, "STATIC", "Settings", 0x80000000,
                screen.Display?.X ?? 0, screen.Display?.Y ?? 0, 1, 1, 0, 0, 0, 0);
            if (window == 0 || !NativeWindow.SetWindowSubclass(window, callback, 1, 0)) throw new Win32Exception();
            var (info, scale) = NativeWindow.Monitor(window);
            int width = SettingsLayout.WindowExtent(info.WorkRight - info.WorkLeft, 760, scale);
            int height = SettingsLayout.WindowExtent(info.WorkBottom - info.WorkTop, 500, scale);
            left = (info.WorkLeft + info.WorkRight - width) / 2;
            top = (info.WorkTop + info.WorkBottom - height) / 2;
            NativeWindow.Place(window, left, top, width, height, behind: true);
            canvas = new(screen.Monitor, width / scale, height / scale, scale);
            renderer = new(window, canvas);
            screen.Settings.Changed += Invalidate;
            contrast = ReadContrast();
            Draw();
            if (show)
            {
                NativeWindow.ShowWindow(window, 5);
                SetForegroundWindow(window);
            }
        }
        catch { Dispose(); throw; }
    }

    private void Queue(Action action) => screen.PostWindowAction(() =>
    {
        if (disposed) return;
        try { action(); }
        catch (Exception error) { Dispose(); failed(error); }
    });

    private void Invalidate()
    {
        if (pending || disposed) return;
        pending = true;
        Queue(Draw);
    }

    private void Select(int index)
    {
        if (pages.Length == 0) return;
        selected = Math.Clamp(index, 0, pages.Length - 1);
        closeFocused = false;
        pageFocus = 0;
        focus = null;
        scroll = 0;
        Cancel();
        Leave();
        Invalidate();
    }

    private void Scroll(float distance)
    {
        closeFocused = false;
        pageFocus = 0;
        focus = null;
        Cancel();
        Leave();
        scroll = Math.Clamp(scroll + distance, 0, maximum);
        Invalidate();
    }

    private void Draw()
    {
        pending = false;
        var id = pages.ElementAtOrDefault(selected)?.Key;
        rows = screen.Settings.Snapshot();
        pages = rows.Select(r => r.Page).DistinctBy(p => p.Key).ToArray();
        selected = Math.Max(0, Array.FindIndex(pages, p => p.Key == id));
        if (pages.ElementAtOrDefault(selected)?.Key != id) scroll = 0;
        first = Math.Clamp(first, Math.Max(0, selected - Capacity + 1), selected);
        var theme = contrast is { } colors
            ? new PaletteTheme(colors.Background, colors.Background, colors.Text, colors.Text, colors.Highlight)
            : PaletteTheme.Default;
        var text = contrast?.Text ?? Colors.White;
        var c = new DrawContext(canvas);
        float w = c.Width, h = c.Height, side = Sidebar;
        var layout = Layout;
        c.Rectangle(0, 0, w, h, theme.Background, contrast?.Text ?? theme.Muted with { A = 75 }, cornerRadius: 10);
        c.Text("×", CloseBounds, 22, text, alignment: Alignment.Center);
        if (closeFocused) c.Rectangle(CloseBounds, stroke: theme.Accent, thickness: 2, cornerRadius: 5);
        if (layout.Compact)
        {
            c.Text("‹", layout.Previous, 22, text, alignment: Alignment.Center);
            c.Text("›", layout.Next, 22, text, alignment: Alignment.Center);
            c.Text(pages.ElementAtOrDefault(selected)?.Title ?? "No settings available",
                layout.Title, 16, text, new(Weight: 600), alignment: Alignment.Center);
            if (pageFocus != 0) c.Rectangle(pageFocus < 0 ? layout.Previous : layout.Next,
                stroke: theme.Accent, thickness: 2, cornerRadius: 5);
        }
        else
        {
            c.Line(side, 16, side, h - 16, contrast?.Text ?? theme.Muted with { A = 50 });
            c.Text("Settings", new(20, 0, side - 24, Header), 18, text, new(Weight: 600));
            for (int i = first; i < Math.Min(pages.Length, first + Capacity); i++)
            {
                float y = Header + (i - first) * Tab;
                if (i == selected)
                {
                    c.Rectangle(10, y, side - 20, Tab - 4, theme.Selection, cornerRadius: 6);
                    c.Rectangle(10, y + 9, 3, 20, contrast?.HighlightText ?? theme.Accent, cornerRadius: 2);
                }
                c.Text(pages[i].Title, new(21, y, side - 35, Tab - 4), 14,
                    i == selected ? contrast?.HighlightText ?? text : text);
            }
            c.Text(pages.ElementAtOrDefault(selected)?.Title ?? "No settings available",
                new(side + 20, 0, w - side - 76, Header), 18, text, new(Weight: 600));
        }

        var body = canvas.Child(layout.Body);
        var current = pages.ElementAtOrDefault(selected)?.Key;
        var page = rows.Where(r => r.Page.Key == current).ToArray();
        if (hover != null && !page.Contains(hover)) Leave();
        if (pressed != null && !page.Contains(pressed)) Cancel();
        maximum = Math.Max(0, page.Sum(r => r.Height + 8) - 8 - body.Bounds.Height);
        scroll = Math.Clamp(scroll, 0, maximum);
        if (maximum > 0)
        {
            float track = body.Bounds.Height, thumb = Math.Min(track, Math.Max(20, track * track / (track + maximum)));
            c.Rectangle(Math.Max(0, w - 9), body.Bounds.Y + scroll / maximum * (track - thumb), Math.Min(4, w), thumb, theme.Muted, cornerRadius: 2);
        }
        List<DrawBatch> batches = [c.Finish()];
        visible.Clear();
        controls.Clear();
        float top = -scroll;
        foreach (var row in page)
        {
            var area = body.Child(new Rect(0, top, body.Bounds.Width, row.Height));
            top += row.Height + 8;
            if (area.Clip.Height <= 0) continue;
            var card = new DrawContext(area);
            card.Rectangle(card.Bounds, theme.Input, cornerRadius: 6);
            batches.Add(card.Finish());
            float padding = Math.Min(12, area.Bounds.Width / 4);
            var inner = area.Child(new Rect(padding, 0, Math.Max(0, area.Bounds.Width - 2 * padding), row.Height));
            row.Render(renderer, inner, batches, Invalidate, contrast);
            visible.Add((row, inner));
            if (row.Content is { } widget)
                foreach (var (button, bounds) in widget.FocusableButtons())
                    controls.Add((row, button, bounds));
        }
        int index = FocusIndex();
        if (index < 0) focus = null;
        else
        {
            var ring = new DrawContext(canvas);
            var bounds = controls[index].Bounds;
            ring.Rectangle(bounds.X - 1, bounds.Y - 1, bounds.Width + 2, bounds.Height + 2,
                stroke: contrast?.Highlight ?? theme.Accent, thickness: 2, cornerRadius: 5);
            batches.Add(ring.Finish());
        }
        renderer.Render(canvas, batches);
        if (automation != null) PublishAccessibility();
    }

    private void PublishAccessibility()
    {
        float scale = canvas.Scale;
        AutomationRect Bounds(PixelRect r) => new(left + r.X * scale, top + r.Y * scale,
            r.Width * scale, r.Height * scale);
        List<AutomationElement.Info> elements = [];
        if (Layout.Compact)
        {
            elements.Add(new(-2, "Previous settings page", Bounds(Layout.Previous), true, pageFocus < 0));
            elements.Add(new(-3, "Next settings page", Bounds(Layout.Next), true, pageFocus > 0));
            elements.Add(new(-4, pages.ElementAtOrDefault(selected)?.Title ?? "No settings available",
                Bounds(Layout.Title), false, false));
        }
        else
            for (int i = first; i < Math.Min(pages.Length, first + Capacity); i++)
                elements.Add(new(IdentityFor(pages[i]), pages[i].Title,
                    Bounds(new(10, Header + (i - first) * Tab, Sidebar - 20, Tab - 4)), true, i == selected && focus == null && !closeFocused));
        foreach (var (row, _) in visible)
            if (row.Content is { } widget)
                foreach (var (node, name, bounds) in widget.AccessibleElements())
                    elements.Add(new(IdentityFor(node), name, Bounds(bounds), node.Click != null, focus == (row, node)));
        elements.Add(new(-1, "Close", Bounds(CloseBounds), true, closeFocused));
        automation!.Update(elements);
    }

    private void Automate(int id, bool invoke)
    {
        if (id == -1)
        {
            if (invoke) Dispose();
            else { focus = null; pageFocus = 0; closeFocused = true; Invalidate(); }
            return;
        }
        if (id is -2 or -3)
        {
            if (invoke) Select(selected + (id == -2 ? -1 : 1));
            else { focus = null; closeFocused = false; pageFocus = id == -2 ? -1 : 1; Invalidate(); }
            return;
        }
        int page = Array.FindIndex(pages, p => IdentityFor(p) == id);
        if (page >= 0) { Select(page); return; }
        foreach (var control in controls)
        {
            if (IdentityFor(control.Button) != id) continue;
            closeFocused = false;
            pageFocus = 0;
            focus = (control.Row, control.Button);
            Invalidate();
            if (invoke) Activate();
            return;
        }
    }

    private int FocusIndex() => focus is { } target
        ? controls.FindIndex(c => c.Row == target.Row && c.Button == target.Button) : -1;

    internal void Navigate(bool reverse)
    {
        if (Layout.Compact)
        {
            int position = pageFocus < 0 ? 0 : pageFocus > 0 ? 1 : closeFocused ? 2 : 3 + FocusIndex();
            if (focus == null && pageFocus == 0 && !closeFocused) position = reverse ? 0 : -1;
            int count = 3 + controls.Count;
            position = (position + (reverse ? -1 : 1) + count) % count;
            pageFocus = position == 0 ? -1 : position == 1 ? 1 : 0;
            closeFocused = position == 2;
            focus = position >= 3 ? (controls[position - 3].Row, controls[position - 3].Button) : null;
            Invalidate();
            return;
        }
        int index = FocusIndex();
        if (closeFocused || index < 0) index = reverse ? controls.Count - 1 : 0;
        else index += reverse ? -1 : 1;
        closeFocused = index < 0 || index >= controls.Count;
        if (closeFocused) { focus = null; Invalidate(); return; }
        var control = controls[index];
        focus = (control.Row, control.Button);
        Invalidate();
    }

    internal void Activate()
    {
        if (closeFocused) { Dispose(); return; }
        if (pageFocus != 0) { int direction = pageFocus; Select(selected + direction); pageFocus = direction; return; }
        if (focus is { } target && FocusIndex() >= 0)
            target.Row.Invoke(() => target.Button.Click!());
    }

    private void Leave()
    {
        var old = hover;
        hover = null;
        old?.Invoke(() => old.Content?.PointerLeave());
    }

    private void Cancel()
    {
        var old = pressed;
        pressed = null;
        old?.Invoke(() => old.Content?.CancelPress());
    }

    internal void Pointer(uint message, float x, float y)
    {
        if (message == 0x201)
        {
            if (focus != null || closeFocused || pageFocus != 0) { focus = null; closeFocused = false; pageFocus = 0; Invalidate(); }
            if (CloseBounds.Contains(new(x, y))) { Dispose(); return; }
            if (Layout.Compact && Layout.Previous.Contains(new(x, y))) { Select(selected - 1); return; }
            if (Layout.Compact && Layout.Next.Contains(new(x, y))) { Select(selected + 1); return; }
            if (!Layout.Compact && x < Sidebar && y >= Header && y < Header + Capacity * Tab)
            {
                int index = first + (int)((y - Header) / Tab);
                if (index < pages.Length) Select(index);
                return;
            }
        }
        var (row, area) = visible.FirstOrDefault(v => v.Area.Clip.Contains(new(x, y)));
        if (row != hover) Leave();
        if (message == 0x202 && pressed != row) Cancel();
        if (row == null) return;
        hover = row;
        Point local = (x - area.Bounds.X, y - area.Bounds.Y);
        row.Invoke(() =>
        {
            if (row.Content is not { } widget) return;
            switch (message)
            {
                case 0x200: widget.PointerMove(local); break;
                case 0x201: pressed = row; widget.PointerDown(local); break;
                case 0x202: pressed = null; widget.PointerUp(local); break;
                case 0x205: widget.OpenContextMenu(local); break;
            }
        });
    }

    private nint Message(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data)
    {
        if (!disposed) switch (message)
        {
            case 0x3D when (int)l == -25 && canvas != null:
                if (automation == null)
                {
                    automation = new(window, new(left, top, canvas.Bounds.Width * canvas.Scale, canvas.Bounds.Height * canvas.Scale),
                        (id, invoke) => Queue(() => Automate(id, invoke)));
                    PublishAccessibility();
                }
                return automation.Connect(w, l);
            case 0x15 or 0x1A or 0x31A when canvas != null:
                Queue(() => { contrast = ReadContrast(); Invalidate(); });
                break;
            case 0x84: return 1;
            case 0xF: NativeWindow.ValidateRect(hwnd, 0); return 0;
            case 0x14: return 1;
            case 0x10 or 0x2E0:
            case 0x100 when w == 27: Queue(Dispose); return 0;
            case 0x100 when w == 9:
                bool reverse = GetKeyState(16) < 0;
                Queue(() => Navigate(reverse));
                return 0;
            case 0x100 when w is 13 or 32:
                if ((l & (1 << 30)) == 0) Queue(Activate);
                return 0;
            case 0x100 when w == 93 || w == 121 && GetKeyState(16) < 0:
                if ((l & (1 << 30)) == 0) Queue(() =>
                {
                    if (focus is { } target && FocusIndex() >= 0 && target.Button.Context is { } open)
                        target.Row.Invoke(open);
                });
                return 0;
            case 0x100 when w is 38 or 40: Queue(() => Select(selected + (w == 38 ? -1 : 1))); return 0;
            case 0x100 when w is 33 or 34:
                Queue(() => Scroll(Layout.Body.Height * (w == 33 ? -1 : 1)));
                return 0;
            case 0x20A:
                Queue(() =>
                {
                    int steps = -Math.Sign((short)(w >> 16));
                    if (!Layout.Compact && (short)l - left < Sidebar * canvas.Scale) Select(selected + steps);
                    else Scroll(steps * 48);
                });
                return 0;
            case 0x2A3: Queue(Leave); return 0;
            case 0x215: Queue(Cancel); return 0;
            case 0x200 or 0x201 or 0x202 or 0x205:
                if (message == 0x200) NativeWindow.TrackLeave(hwnd);
                if (message == 0x201) NativeWindow.SetCapture(hwnd);
                Queue(() => Pointer(message, (short)l / canvas.Scale, (short)(l >> 16) / canvas.Scale));
                if (message == 0x202 && NativeWindow.GetCapture() == hwnd) NativeWindow.ReleaseCapture();
                return 0;
        }
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        automation?.Disconnect();
        screen.Settings.Changed -= Invalidate;
        foreach (var row in rows) row.Unmount();
        rows = [];
        pages = [];
        visible.Clear();
        controls.Clear();
        focus = null;
        hover = pressed = null;
        renderer?.Dispose();
        if (window != 0) NativeWindow.DestroyWindow(window);
    }
}

// Geometry shared by rendering, hit testing and UI Automation.
internal readonly record struct SettingsLayout(float Width, float Height)
{
    internal bool Compact => Width < 480 || Height < 190;
    private float HeaderHeight => Compact ? Math.Min(48, Height / 2) : 64;
    private float ButtonWidth => Math.Min(48, Width / 3);
    internal PixelRect Close => Compact
        ? new(Width - ButtonWidth, 0, ButtonWidth, HeaderHeight)
        : new(Width - 52, 4, 48, 48);
    internal PixelRect Previous => new(0, 0, ButtonWidth, HeaderHeight);
    internal PixelRect Next => new(ButtonWidth, 0, ButtonWidth, HeaderHeight);
    internal PixelRect Title => new(2 * ButtonWidth, 0, Math.Max(0, Width - 3 * ButtonWidth), HeaderHeight);
    internal PixelRect Body
    {
        get
        {
            if (!Compact)
            {
                float side = Math.Min(210, Width * .34f);
                return new(side + 18, 64, Width - side - 36, Height - 80);
            }
            float margin = Math.Min(8, Width / 8);
            float bottom = Math.Min(8, (Height - HeaderHeight) / 4);
            return new(margin, HeaderHeight, Math.Max(0, Width - 2 * margin),
                Math.Max(0, Height - HeaderHeight - bottom));
        }
    }

    internal static int WindowExtent(int available, float desired, float scale)
    {
        // Retain a margin when possible, but never subtract it from a tiny work area.
        int usable = available > 32 ? available - 16 : available;
        return Math.Max(1, Math.Min((int)(desired * scale), usable));
    }
}
