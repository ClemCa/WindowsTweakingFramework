using System.ComponentModel;
using System.Globalization;
using static WindowsTweakingFramework.Rendering.NativeWindow;
using static WindowsTweakingFramework.Rendering.Chrome;

namespace WindowsTweakingFramework.Rendering;

// Modeless, like the palette, with mouse capture for dismissal even over non-activating windows.
internal sealed class AppMenuWindow(MonitorContext monitorContext, Action<Action> post, Widget? owner, AppMenu menu,
    Action<AppMenuWindow> closed, Action<Exception> failed, bool launcher = false, bool branded = false) : IDisposable
{
    private const int Width = 316, Pad = 14, TitleY = 12, TitleHeight = 38,
        DetailHeight = 21, RowHeight = 34, BottomPad = 8;
    internal static AppMenu Launcher(IReadOnlyList<MenuEntry> entries, string title = "Windows Tweaking Framework") =>
        new(title, "", null, "", "", null, entries);

    private readonly MenuEntry[] actions = menu.Actions.ToArray();
    private readonly string? description = string.IsNullOrWhiteSpace(menu.Description) ? null :
        string.Join(' ', menu.Description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    private readonly (string Label, string Value)[] details = launcher ? [] : string.IsNullOrWhiteSpace(menu.Installed)
        ? [("Last launched", menu.LastLaunch), ("Launch count", menu.Launches)]
        : [("Last launched", menu.LastLaunch), ("Launch count", menu.Launches), ("Installed", menu.Installed)];
    private int DetailsY => description == null ? 61 : 79;
    private bool ShowHeader => !launcher || branded;
    private int ActionsY => ShowHeader ? DetailsY + details.Length * DetailHeight + 10 : BottomPad;

    private NativeWindow.Procedure callback = null!;
    private nint window, previousWindow;
    private BarRenderer? renderer;
    private DrawChain canvas = null!;
    private DrawBatch header = null!;
    private SettingsContrast? contrast;
    private SettingsAutomation? automation;
    private AutomationRect bounds;
    private float scale;
    private int rows, first, selected = -1, down = -1;
    private bool disposed;

    internal Widget? Owner => owner;
    private int Px(float value) => (int)MathF.Round(value * scale);

    internal void Open(nint bar, Edge edge, int x, int y, bool keyboard, nint display = 0, float displayScale = 1)
    {
        MonitorInfo monitor;
        if (display == 0) (monitor, scale) = NativeWindow.Monitor(bar);
        else
        {
            if (!TryGetMonitorInfo(display, out monitor)) throw new Win32Exception();
            scale = displayScale;
        }
        WindowRect barBounds = default;
        if (owner != null && !GetWindowRect(bar, out barBounds)) throw new Win32Exception();
        int gap = Px(7);
        int left = monitor.WorkLeft + gap, top = monitor.WorkTop + gap;
        int right = monitor.WorkRight - gap, bottom = monitor.WorkBottom - gap;
        rows = Math.Min(actions.Length, (int)(((bottom - top) / scale - ActionsY - BottomPad) / RowHeight));
        int width = Math.Min(Px(Width), right - left);
        int height = Px(ActionsY + rows * RowHeight + BottomPad);
        if (width < Px(184) || rows < Math.Min(1, actions.Length) || height > bottom - top)
            throw new InvalidOperationException("Insufficient app menu space.");
        var anchor = owner == null ? (X: x - width, Y: y, Alignment: 0u) :
            NativeMenu.Anchor(edge, barBounds.Left, barBounds.Top, barBounds.Right, barBounds.Bottom, x, y);
        x = Math.Clamp(anchor.X + (edge == Edge.Left ? gap : edge == Edge.Right ? -width - gap : 0), left, right - width);
        y = Math.Clamp(anchor.Y + (edge == Edge.Top ? gap : edge == Edge.Bottom ? -height - gap : 0), top, bottom - height);

        canvas = new(monitorContext, width / scale, height / scale, scale);
        callback = Message;
        // WS_EX_NOREDIRECTIONBITMAP | TOOLWINDOW | TOPMOST, WS_POPUP.
        window = NativeWindow.CreateWindowExW(0x00200088, "STATIC", menu.Name, 0x80000000,
            x, y, width, height, bar, 0, 0, 0);
        if (window == 0 || !NativeWindow.SetWindowSubclass(window, callback, 1, 0)) throw new Win32Exception();
        renderer = new(window, canvas);
        bounds = new(x, y, width, height);
        automation = new(window, bounds, (id, invoke) => Queue(() =>
        {
            if (id < 0 || id >= actions.Length) return;
            if (invoke) Run(id);
            else Move(id);
        }), menu.Name);
        if (keyboard && rows > 0) selected = 0;
        RefreshTheme();
        previousWindow = GetForegroundWindow();
        NativeWindow.ShowWindow(window, 5);
        SetForegroundWindow(window);
        if (GetForegroundWindow() != window) { Dispose(); return; }
        SetFocus(window);
        NativeWindow.SetCapture(window);
        if (NativeWindow.GetCapture() != window) Dispose();
    }

    private void RefreshTheme()
    {
        contrast = SettingsContrast.Read();
        var c = new DrawContext(canvas);
        float width = c.Width;
        var text = contrast?.Text ?? Foreground;
        var muted = contrast?.Text ?? Muted;
        var line = contrast?.Text ?? Divider;
        c.Rectangle(.5f, .5f, width - 1, c.Height - 1, contrast?.Background ?? Navy,
            contrast?.Text ?? Border, cornerRadius: 12);
        if (branded)
        {
            Mark(c, Pad + 3, TitleY + 5, 28);
            Label(c, menu.Name, Pad + 43, TitleY, width - 2 * Pad - 43, TitleHeight, 14, text, Semibold);
        }
        else if (!launcher)
        {
            c.Rectangle(Pad, TitleY, TitleHeight, TitleHeight, contrast?.Background ?? Tile,
                contrast?.Text ?? Border, cornerRadius: 8);
            if (string.IsNullOrWhiteSpace(menu.Icon))
                c.Text("\uE71D", new(Pad, TitleY, TitleHeight, TitleHeight), 20, contrast?.Text ?? Cyan, Icons, Alignment.Center);
            else
                c.Icon(menu.Icon, new(Pad + 6, TitleY + 6, 26, 26), Colors.White);
            Label(c, menu.Name, Pad + TitleHeight + 11, TitleY, width - (Pad * 2 + TitleHeight + 11),
                TitleHeight, 16, text, Semibold);
        }
        if (description != null) Label(c, description, Pad, 51, width - 2 * Pad, 20, 12, muted);
        if (!launcher) c.Line(Pad, DetailsY - 5, width - Pad, DetailsY - 5, line);
        for (int i = 0; i < details.Length; i++)
        {
            var (label, value) = details[i];
            int y = DetailsY + i * DetailHeight;
            Label(c, label, Pad, y, 92, DetailHeight, 12, muted);
            Label(c, value, Pad + 94, y, width - 2 * Pad - 94, DetailHeight, 12, text, alignment: Alignment.Right);
        }
        if (ShowHeader && rows > 0) c.Line(Pad, ActionsY - 5, width - Pad, ActionsY - 5, line);
        header = c.Finish();
        Draw();
    }

    private void Label(DrawContext c, string text, float x, float y, float width, float height, float size,
        Color color, Typeface? face = null, Alignment? alignment = null)
    {
        if (renderer!.MeasureText(text, size, face).Width.Value > width)
        {
            var starts = StringInfo.ParseCombiningCharacters(text);
            int low = 0, high = starts.Length - 1;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                if (renderer.MeasureText(text[..starts[mid]] + "…", size, face).Width.Value <= width) low = mid;
                else high = mid - 1;
            }
            text = text[..starts[low]].TrimEnd() + "…";
        }
        c.Text(text, new(x, y, width, height), size, color, face, alignment ?? Alignment.Left);
    }

    private void Draw()
    {
        var c = new DrawContext(canvas);
        float width = c.Width;
        for (int row = 0; row < rows; row++)
        {
            int index = first + row, y = ActionsY + row * RowHeight;
            bool active = index == selected;
            if (active)
                c.Rectangle(7, y + 1, width - 14, RowHeight - 2,
                    contrast?.Highlight ?? (index == down ? Pressed : Selected), cornerRadius: 6);
            Color text = active ? contrast?.HighlightText ?? Foreground : contrast?.Text ?? Foreground;
            Color icon = active ? contrast?.HighlightText ?? Cyan : contrast?.Text ?? Cyan;
            c.Text(actions[index].Glyph, new(Pad + 3, y, 22, RowHeight), 16, icon, Icons, Alignment.Left);
            Label(c, actions[index].Label, Pad + 34, y, width - 2 * Pad - 50, RowHeight, 14, text);
            if (launcher) c.Text("\uE76C", new(width - 34, y, 18, RowHeight), 10,
                active ? text : contrast?.Text ?? Muted, Icons, Alignment.Center);
        }
        if (actions.Length > rows)
        {
            float track = rows * RowHeight, thumb = Math.Max(12, track * rows / actions.Length);
            c.Rectangle(width - 5, ActionsY + (track - thumb) * first / (actions.Length - rows),
                2, thumb, contrast?.Text ?? Border, cornerRadius: 1);
        }
        renderer!.Render(canvas, [header, c.Finish()]);
        PublishAccessibility();
    }

    private void PublishAccessibility()
    {
        AutomationRect Bounds(int y, int height) => new(bounds.X + Px(7), bounds.Y + Px(y),
            bounds.Width - Px(14), Px(height));
        List<AutomationElement.Info> elements = [];
        if (description != null) elements.Add(new(-1, description, Bounds(51, 20), false, false));
        for (int i = 0; i < details.Length; i++)
            elements.Add(new(-2 - i, $"{details[i].Label}: {details[i].Value}",
                Bounds(DetailsY + i * DetailHeight, DetailHeight), false, false));
        for (int row = 0; row < rows; row++)
        {
            int index = first + row;
            elements.Add(new(index, actions[index].Label, Bounds(ActionsY + row * RowHeight, RowHeight),
                true, index == selected));
        }
        automation!.Update(elements);
    }

    private void Move(int index)
    {
        if (index == selected || actions.Length == 0) return;
        selected = index;
        if (index >= 0)
            first = Math.Clamp(first, Math.Max(0, index - rows + 1), Math.Min(index, actions.Length - rows));
        Draw();
    }

    private void Key(nuint key, bool reverse)
    {
        if (key == 27) { Dispose(); return; }
        if (actions.Length == 0) return;
        switch (key)
        {
            case 13 or 32: Run(selected); break;
            case 35: Move(actions.Length - 1); break;
            case 36: Move(0); break;
            case 38 or 9 when key == 38 || reverse:
                Move(selected <= 0 ? actions.Length - 1 : selected - 1); break;
            case 40 or 9: Move((selected + 1) % actions.Length); break;
        }
    }

    private void Mouse(uint message, float x, float y)
    {
        bool outside = x < 0 || y < 0 || x >= canvas.Bounds.Width || y >= canvas.Bounds.Height;
        int row = (int)MathF.Floor((y - ActionsY) / RowHeight);
        int hit = !outside && x >= 7 && x < canvas.Bounds.Width - 7 && row >= 0 && row < rows ? first + row : -1;
        switch (message)
        {
            case 0x0200: Move(hit); break;
            case 0x0201 or 0x0204 or 0x0207 or 0x020B when outside: Dispose(); break;
            case 0x0201:
                down = hit;
                if (selected == hit) Draw();
                else Move(hit);
                break;
            case 0x0202:
                int pressed = down;
                down = -1;
                if (hit >= 0 && hit == pressed) Run(hit);
                else if (selected == hit) Draw();
                else Move(hit);
                break;
        }
    }

    private void Run(int index)
    {
        if (index < 0) return;
        Dispose();
        actions[index].Run();
    }

    private void Queue(Action action) => post(() =>
    {
        if (disposed) return;
        try { action(); }
        catch (Exception e) { Dispose(); failed(e); }
    });

    private nint Message(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data)
    {
        if (!disposed)
            switch (message)
            {
                case 0x003D when l == -25: return automation?.Connect(w, l) ?? 0; // WM_GETOBJECT
                case 0x0084: return 1; // HTCLIENT
                case 0x000F: NativeWindow.ValidateRect(hwnd, 0); return 0;
                case 0x0014: return 1;
                case 0x0006 when (w & 0xFFFF) == 0: // WM_ACTIVATE: inactive
                case 0x0010 or 0x001F or 0x02E0 or 0x0215: // Close, cancel mode, DPI or capture change.
                    Queue(Dispose); return 0;
                case 0x0015 or 0x001A or 0x031A: Queue(RefreshTheme); return 0;
                case 0x0100 when w is 9 or 13 or 27 or 32 or 35 or 36 or 38 or 40:
                    bool reverse = GetKeyState(16) < 0;
                    Queue(() => Key(w, reverse)); return 0;
                case 0x0102 when w is 9 or 13 or 27 or 32: return 0;
                case 0x0200 or 0x0201 or 0x0202 or 0x0204 or 0x0207 or 0x020B:
                    Queue(() => Mouse(message, (short)l / scale, (short)(l >> 16) / scale)); return 0;
                case 0x020A when actions.Length > rows:
                    int delta = (short)(w >> 16);
                    Queue(() =>
                    {
                        first = Math.Clamp(first - Math.Sign(delta), 0, actions.Length - rows);
                        selected = down = -1;
                        Draw();
                    });
                    return 0;
            }
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (window != 0 && NativeWindow.GetCapture() == window) NativeWindow.ReleaseCapture();
        bool restore = window != 0 && window == GetForegroundWindow() && previousWindow != 0;
        automation?.Disconnect();
        renderer?.Dispose();
        if (window != 0) NativeWindow.DestroyWindow(window);
        if (restore) SetForegroundWindow(previousWindow);
        closed(this);
    }
}
