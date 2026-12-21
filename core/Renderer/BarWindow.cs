namespace WindowsTaskbarFramework.Rendering;

/// <summary>
/// One non-activating overlay on a screen thread. Coordinates passed to the constructor
/// are any physical desktop point inside the desired monitor. Widgets remain caller-owned.
/// </summary>
public sealed class BarWindow : IDisposable
{
    private readonly ScreenThread screen;
    private readonly NativeWindow.Procedure callback;
    private readonly List<(Widget Widget, Func<DrawChain, DrawChain?> Allocate)> items = [];
    private readonly List<(Widget Widget, PixelRect Bounds, PixelRect Clip)> hits = [];
    private Widget? hovered, pressed;
    private PaletteWindow? palette;
    private IStartMenu? presenter;
    private (int X, int Y)? pointer;
    private readonly List<DrawBatch> batches = [];
    private readonly Action draw;
    private BarRenderer? renderer;
    private DrawChain bar = null!;
    private Edge edge;
    private float thickness;
    private int order;
    private bool visible, shown, pending, reposition, autoHide, tracking;
    private bool? autoHideOverride;
    private bool moving, dirty;
    private NativeWindow.MonitorInfo? cachedReservation;
    private Timer? settle;
    private bool? concealed;
    private Edge slideEdge;
    private float slideFrom, slideSeconds;
    private long slideStart;
    private int slideVersion;
    private bool slidingOut;
    private DrawChain? painted;
    private DrawBatch? backgroundBatch;
    private Color paintedBackground;

    public nint Handle { get; private set; }
    public event Action<Exception>? Failed;
    public Exception? LastError { get; private set; }
    internal Action<DrawChain>? ArrangeItems { get; set; }
    internal Action<Widget, Exception>? ItemFailed { get; set; }
    internal Color Background { get; set; }

    public BarWindow(ScreenThread screen, Edge edge, float thickness, int order = 0, bool? autoHide = null)
        : this(screen, (screen.Display ?? throw new InvalidOperationException("Requires a WindowsHost display.")).X,
            screen.Display.Y, edge, thickness, order, autoHide) { }

    public BarWindow(ScreenThread screen, int x, int y, Edge edge, float thickness, int order = 0,
        bool? autoHide = null)
    {
        this.screen = screen;
        this.order = order;
        if (!screen.CheckAccess()) throw new InvalidOperationException("Create windows on the screen thread.");
        autoHideOverride = autoHide;
        this.autoHide = autoHide ?? ExplorerTaskbar.AutoHide;
        callback = OnMessage;
        draw = Draw;
        Handle = NativeWindow.Create(x, y, callback);
        try
        {
            Resize(edge, thickness);
            Position();
            screen.Windows.Add(this);
            screen.MonitorRolesChanged += Invalidate;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Verify()
    {
        ObjectDisposedException.ThrowIf(Handle == 0, this);
        if (!screen.CheckAccess()) throw new InvalidOperationException("Use the owning screen thread.");
    }

    /// <summary>Null follows Windows; true overlays applications and false reserves space.</summary>
    public bool? AutoHide
    {
        get => autoHideOverride;
        set
        {
            Verify();
            autoHideOverride = value;
            RefreshAutoHide();
        }
    }

    public bool EffectiveAutoHide => autoHide;

    private void RefreshAutoHide()
    {
        var next = autoHideOverride ?? ExplorerTaskbar.AutoHide;
        if (next == autoHide) return;
        autoHide = next;
        if (visible) Reflow(edge);
    }

    /// <summary>Fixed bars first, then auto-hiding bars. Creation order breaks ties within each group.</summary>
    public int Order
    {
        get => order;
        set
        {
            Verify();
            if (order == value) return;
            order = value;
            if (visible) Reflow(edge);
        }
    }

    public void Resize(Edge edge, float thickness)
    {
        Verify();
        if (!Enum.IsDefined(edge)) throw new ArgumentOutOfRangeException(nameof(edge));
        if (!float.IsFinite(thickness) || thickness <= 0) throw new ArgumentOutOfRangeException(nameof(thickness));
        var previous = this.edge;
        if (previous != edge) tracking = false;
        (this.edge, this.thickness) = (edge, thickness);
        if (!visible) return;
        if (previous != edge) Reflow(previous);
        Reflow(edge);
    }

    private void Reflow(Edge side)
    {
        bool hasFixed = false, hoveredStack = false;
        foreach (var window in screen.Windows)
        {
            if (!window.visible || window.edge != side) continue;
            if (!window.autoHide) hasFixed = true;
            hoveredStack |= window.tracking || window.pressed != null || window.palette != null;
            window.SchedulePosition();
        }
        if (!hoveredStack) screen.PinnedDepth.Remove(side);
        if (!hasFixed && screen.Reservations.Remove(side, out var reservation)) reservation.Dispose();
    }

    private (int Offset, int Size, int Total) Stack(float scale, bool overlay)
    {
        float logical = 0;
        int total = 0, offset = 0, size = 0;
        foreach (var window in screen.Windows.Where(w => w.visible && w.edge == edge && w.autoHide == overlay)
                     .OrderBy(w => w.order))
        {
            logical += window.thickness;
            int end = Math.Max(total + 1, checked((int)MathF.Round(logical * scale)));
            if (window == this) (offset, size) = (total, end - total);
            total = end;
        }
        return (offset, size, total);
    }

    private bool explorerRevealed;
    private int placedDepth;
    private bool Collapsed => autoHide && !explorerRevealed && !screen.PinnedDepth.ContainsKey(edge);

    private void Position(bool motion = false)
    {
        reposition = false;
        var (info, scale) = NativeWindow.Monitor(Handle);
        if (screen.Display is { } display && (info.Left != display.X || info.Top != display.Y))
        {
            NativeWindow.Place(Handle, display.X, display.Y, 1, 1, screen.IsFullscreen);
            (info, scale) = NativeWindow.Monitor(Handle);
        }
        var root = Engine.Instance.SetScreen(screen.Monitor.Id, (info.Right - info.Left) / scale,
            (info.Bottom - info.Top) / scale, scale);
        var fixedStack = Stack(scale, false);
        int depth = visible ? (screen.Explorer ??= new(screen)).Depth(info, edge) : 0;
        // Explorer can leave a narrow activation strip visible while hidden.
        explorerRevealed = depth > MathF.Ceiling(2 * scale);
        // Explorer owns its hover policy. Keep our hit targets in place if it
        // retreats, but still make room if it opens farther under our stack.
        if (screen.PinnedDepth.TryGetValue(edge, out int pinned))
            depth = screen.PinnedDepth[edge] = Math.Max(depth, pinned);
        else if (Collapsed && slideEdge == edge && (concealed == false || slidingOut))
            depth = Math.Max(depth, placedDepth);
        placedDepth = depth;
        if (visible && fixedStack.Total > 0)
        {
            if (!screen.Reservations.TryGetValue(edge, out var reservation))
            {
                var side = edge;
                var owner = screen;
                reservation = new(side, info, () => owner.PostWindowAction(() =>
                {
                    foreach (var window in owner.Windows)
                        if (window.visible && window.edge == side) window.SchedulePosition();
                }));
                screen.Reservations.Add(side, reservation);
            }
            var reserved = motion && cachedReservation is { } cached ? cached : reservation.Arrange(info, fixedStack.Total);
            cachedReservation = reserved;
            FollowExplorer(ref reserved, depth);
            if (!autoHide) info = reserved;
            else
            {
                // The work-area broadcast can arrive after this frame.
                switch (edge)
                {
                    case Edge.Left: info.WorkLeft = reserved.WorkRight; break;
                    case Edge.Top: info.WorkTop = reserved.WorkBottom; break;
                    case Edge.Right: info.WorkRight = reserved.WorkLeft; break;
                    case Edge.Bottom: info.WorkBottom = reserved.WorkTop; break;
                }
            }
        }
        else
        {
            cachedReservation = null;
            FollowExplorer(ref info, depth);
        }
        var area = root.Child(new Rect((info.WorkLeft - info.Left) / scale, (info.WorkTop - info.Top) / scale,
            (info.WorkRight - info.WorkLeft) / scale, (info.WorkBottom - info.WorkTop) / scale));
        var stack = autoHide ? Stack(scale, true) : fixedStack;
        var next = Engine.CreateBarChain(area, edge, !visible ? thickness : stack.Size / scale, stack.Offset / scale);
        if (bar == null || bar.Scale != scale || bar.GetSize() != next.GetSize()) ReleaseSurface();
        bar = next;
        if (visible && renderer != null) UpdateSlide();
        var b = Collapsed && !slidingOut ? Engine.CreateBarChain(area, edge, 1 / scale, 0).Bounds : next.Bounds;
        NativeWindow.Place(Handle, info.Left + (int)MathF.Round(b.X * scale), info.Top + (int)MathF.Round(b.Y * scale),
            (int)MathF.Round(b.Width * scale), (int)MathF.Round(b.Height * scale), screen.IsFullscreen);
    }

    private void UpdateSlide()
    {
        bool hide = Collapsed;
        if (concealed == hide && slideEdge == edge) return;
        int version = ++slideVersion;
        float target = hide ? 1 : 0;
        float from = target;
        if (concealed.HasValue && slideEdge == edge && autoHide)
        {
            float previous = concealed.Value ? 1 : 0;
            float remaining = slideSeconds <= 0 ? 0 : Math.Max(0,
                1 - (float)System.Diagnostics.Stopwatch.GetElapsedTime(slideStart).TotalSeconds / slideSeconds);
            from = previous + (slideFrom - previous) * remaining * remaining;
        }
        slideFrom = from;
        slideSeconds = MathF.Abs(target - from) * (hide ? .13f : .115f);
        slideStart = System.Diagnostics.Stopwatch.GetTimestamp();
        slideEdge = edge;
        renderer!.Slide(edge, from, target, slideSeconds);
        concealed = hide;
        slidingOut = hide && slideSeconds > 0;
        if (hide)
        {
            pointer = null;
            ClearInput();
            if (slidingOut) _ = FinishSlideAsync(version, (int)(slideSeconds * 1000) + 20);
        }
    }

    private async Task FinishSlideAsync(int version, int milliseconds)
    {
        await Task.Delay(milliseconds).ConfigureAwait(false);
        screen.PostWindowAction(() =>
        {
            if (version != slideVersion) return;
            slidingOut = false;
            ScheduleMovement();
        });
    }

    // Move the entire stack inward without changing its shell reservation or counting
    // space already excluded by the Windows work area a second time.
    private void FollowExplorer(ref NativeWindow.MonitorInfo m, int depth)
    {
        if (depth <= 0) return;
        int dx = edge switch
        {
            Edge.Left => Math.Max(0, m.Left + depth - m.WorkLeft),
            Edge.Right => Math.Min(0, m.Right - depth - m.WorkRight),
            _ => 0
        };
        int dy = edge switch
        {
            Edge.Top => Math.Max(0, m.Top + depth - m.WorkTop),
            Edge.Bottom => Math.Min(0, m.Bottom - depth - m.WorkBottom),
            _ => 0
        };
        m.WorkLeft += dx;
        m.WorkRight += dx;
        m.WorkTop += dy;
        m.WorkBottom += dy;
    }

    /// <summary>Stable measurement callback across surface recreation.</summary>
    public Size MeasureText(string text, float size, Typeface? font = null)
    {
        Verify();
        return (renderer ??= new(Handle, bar)).MeasureText(text, size, font);
    }

    /// <summary>Allocate an item relative to the bar each frame. Return null to hide it.</summary>
    public void Add(Widget widget, Func<DrawChain, DrawChain?> allocate)
    {
        Verify();
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(allocate);
        if (items.Any(item => item.Widget == widget)) throw new InvalidOperationException("Widget already attached.");
        items.Add((widget, allocate));
        widget.Invalidated += Invalidate;
        Invalidate();
    }

    public void Remove(Widget widget)
    {
        Verify();
        if (items.RemoveAll(item => item.Widget == widget) == 0) return;
        if (palette?.Owner == widget) palette.Dispose();
        hits.RemoveAll(item => item.Widget == widget);
        widget.Invalidated -= Invalidate;
        if (hovered == widget) hovered = null;
        if (pressed == widget) pressed = null;
        widget.ResetPointer();
        Invalidate();
    }

    /// <summary>Ask Windows to open its own Start menu. Windows chooses its placement.</summary>
    public void ShowNativeStartMenu()
    {
        Verify();
        if (shown) NativeWindow.DefWindowProcW(Handle, 0x0112, 0xF130, 0); // WM_SYSCOMMAND, SC_TASKLIST
    }

    /// <summary>Open a launcher at the inner edge of the bar, aligned to the last rendered item.</summary>
    public void ShowStartMenu(Widget button, string id = IStartMenu.DefaultId, bool nativeFallback = false)
    {
        Verify();
        if (!shown || !hits.Any(h => h.Widget == button)) return;
        if (palette?.Owner == button && presenter?.Id == id)
        {
            palette.Dispose();
            return;
        }
        if (screen.TryOpenMenu(id, this, button)) return;
        var entries = screen.GetStartMenuEntries(id);
        if (entries.Count == 0 && nativeFallback)
        {
            ShowNativeStartMenu();
            return;
        }
        ShowMenu(button, entries);
    }

    public void ShowPalette(Widget button, Func<string, IReadOnlyList<PaletteEntry>> search, PaletteTheme? theme = null,
        PalettePreview? preview = null, QuerySession? queries = null) => ShowPalette(button, search, theme, preview, null, queries);

    internal void ClosePalette(IStartMenu menu)
    {
        if (presenter == menu) palette?.Dispose();
    }

    internal void ShowPalette(Widget button, Func<string, IReadOnlyList<PaletteEntry>> search, PaletteTheme? theme,
        PalettePreview? preview, IStartMenu? menu, QuerySession? queries)
    {
        Verify();
        if (!shown || !hits.Any(h => h.Widget == button)) return;
        if (palette != null)
        {
            bool toggle = palette.Owner == button && presenter == menu;
            palette.Dispose();
            if (toggle) return;
        }
        var popup = new PaletteWindow(screen, button, theme ?? PaletteTheme.Default, search, preview, queries, () =>
        {
            palette = null;
            presenter = null;
            if (visible) Leave();
        }, error =>
        {
            if (menu != null && screen.ReportFailure != null) screen.ReportFailure(menu.Owner.Id, error);
            else ItemFailed?.Invoke(button, error);
        });
        presenter = menu;
        palette = popup;
        try
        {
            Reveal(true);
            popup.Open(Handle);
        }
        catch { popup.Dispose(); throw; }
    }

    public void ShowMenu(Widget button, string id) => ShowStartMenu(button, id);

    public void ShowMenu(Widget button, IReadOnlyList<LauncherEntry> entries)
    {
        Verify();
        var index = hits.FindIndex(hit => hit.Widget == button);
        if (index < 0 || !shown) return;
        var bounds = hits[index].Bounds;
        var origin = (painted ?? bar).Bounds;
        int x = (int)MathF.Round((bounds.X - origin.X) * bar.Scale);
        int y = (int)MathF.Round((bounds.Y - origin.Y) * bar.Scale);
        if (hovered == button && pointer is { } p) (x, y) = p;
        screen.OpenMenu(Handle, () => NativeMenu.Open(Handle, edge, x, y, entries));
    }

    public void Show()
    {
        Verify();
        if (visible) { Invalidate(); return; }
        visible = true;
        Reflow(edge);
    }

    public void Hide()
    {
        Verify();
        visible = shown = false;
        tracking = false;
        NativeWindow.ShowWindow(Handle, 0);
        ReleaseSurface();
        Reflow(edge);
    }

    private void ReleaseSurface()
    {
        palette?.Dispose();
        settle?.Dispose();
        settle = null;
        slideVersion++;
        slidingOut = false;
        concealed = null;
        painted = null;
        backgroundBatch = null;
        pointer = null;
        ClearInput();
        hits.Clear();
        renderer?.Dispose();
        renderer = null;
    }

    public void Invalidate()
    {
        Verify();
        dirty = true;
        if (Collapsed && !reposition) return;
        QueueDraw();
    }

    private void QueueDraw()
    {
        if (!visible || pending) return;
        pending = true;
        screen.PostWindowAction(draw);
    }

    private void Draw()
    {
        pending = false;
        if (Handle == 0 || !visible) return;
        try
        {
            try
            {
                bool motion = moving && !reposition;
                moving = false;
                if (reposition) RefreshAutoHide();
                if (reposition || motion) Position(motion);
                if (painted == null || (!Collapsed && dirty)) Present();
                else if (motion && !Collapsed && painted.Bounds != bar.Bounds)
                {
                    // Refresh screen-relative coordinates once Explorer has settled.
                    settle ??= new(_ => screen.PostWindowAction(() =>
                    {
                        if (visible && painted?.Bounds != bar.Bounds) Invalidate();
                    }));
                    settle.Change(60, Timeout.Infinite);
                }
            }
            catch (Exception e) when ((uint)e.HResult is 0x8899000C or 0x887A0005 or 0x887A0006 or 0x887A0007)
            {
                // D2DERR_RECREATE_TARGET or DXGI device removed, hung or reset. Retry once.
                ReleaseSurface();
                Position();
                Present();
            }
            LastError = null;
            if (!shown)
            {
                NativeWindow.ShowWindow(Handle, 4); // SW_SHOWNOACTIVATE
                // The first present already covered the update region created by ShowWindow.
                NativeWindow.ValidateRect(Handle, 0);
                shown = true;
            }
        }
        catch (Exception error)
        {
            LastError = error;
            Failed?.Invoke(error);
        }
        finally { batches.Clear(); }
    }

    private void Present()
    {
        dirty = false;
        renderer ??= new(Handle, bar);
        UpdateSlide();
        hits.Clear();
        batches.Clear();
        ArrangeItems?.Invoke(bar);
        if (Background.A != 0)
        {
            if (backgroundBatch == null || paintedBackground != Background || painted != bar)
            {
                var canvas = new DrawContext(bar);
                canvas.Fill(Background);
                backgroundBatch = canvas.Finish();
                paintedBackground = Background;
            }
            batches.Add(backgroundBatch);
        }
        var orientation = edge is Edge.Top or Edge.Bottom ? Orientation.Horizontal : Orientation.Vertical;
        foreach (var (widget, allocate) in items)
        {
            if (allocate(bar) is not { } item) continue;
            if (item.Monitor != screen.Monitor) throw new InvalidOperationException("Widget belongs to another screen.");
            try { batches.AddRange(widget.Record(item, orientation)); }
            catch (Exception error) when (ItemFailed != null)
            {
                ItemFailed(widget, error);
                continue;
            }
            hits.Add((widget, item.Bounds, item.Clip));
        }
        renderer.Render(bar, batches);
        if (palette != null && !hits.Any(hit => hit.Widget == palette.Owner)) palette.Dispose();
        painted = bar;
        if (pressed != null && !hits.Any(hit => hit.Widget == pressed)) CancelPress();
        if (pointer is { } p) RoutePointer(p.X, p.Y, 0x0200);
    }

    internal void SchedulePosition()
    {
        reposition = true;
        Invalidate();
    }

    internal void ScheduleMovement()
    {
        moving = true;
        QueueDraw();
    }

    private void Reveal(bool reveal)
    {
        if (!(reveal ? screen.PinnedDepth.TryAdd(edge, placedDepth) : screen.PinnedDepth.Remove(edge))) return;
        foreach (var window in screen.Windows)
            if (window.visible && window.edge == edge) window.ScheduleMovement();
    }

    private void Leave()
    {
        var hwnd = NativeWindow.UnderPointer();
        foreach (var window in screen.Windows)
            if (window.visible && window.edge == edge && (window.Handle == hwnd || window.palette != null)) return;
        Reveal(false);
    }

    private nint OnMessage(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data)
    {
        switch (message)
        {
            case 0x000F: // WM_PAINT
                NativeWindow.ValidateRect(hwnd, 0);
                // DirectComposition retains the last frame across moves and exposure.
                if (painted == null) Invalidate();
                return 0;
            case 0x0014: return 1; // WM_ERASEBKGND
            case 0x0010: // WM_CLOSE
                screen.PostWindowAction(Dispose);
                return 0;
            case 0x001A: // WM_SETTINGCHANGE also affects Explorer beside a fixed bar
            case var created when created != 0 && created == AppBar.TaskbarCreated:
            case 0x007E: // WM_DISPLAYCHANGE
            case 0x02E0: // WM_DPICHANGED
                screen.Explorer?.Rediscover();
                SchedulePosition();
                return 0;
            // STATIC defaults to HTTRANSPARENT, so real pointer input would pass through
            // even though directly posted mouse messages worked in tests.
            case 0x0084 when visible: return 1; // WM_NCHITTEST: HTCLIENT
            // Keep the palette focused until the bar finishes handling the click.
            case 0x0021 when palette != null && (l >> 16) == 0x0201: return 3; // MA_NOACTIVATE
            case 0x0200 when visible: // WM_MOUSEMOVE
                if (!tracking) tracking = NativeWindow.TrackLeave(hwnd);
                if (tracking) Reveal(true);
                QueuePointer(l, message);
                return 0;
            case 0x02A3: // WM_MOUSELEAVE
                tracking = false;
                screen.PostWindowAction(PointerLeft);
                return 0;
            case 0x0201 when visible: // WM_LBUTTONDOWN
                NativeWindow.SetCapture(hwnd);
                QueuePointer(l, message);
                return 0;
            case 0x0202: // WM_LBUTTONUP
                var previousPalette = palette;
                QueuePointer(l, message);
                if (previousPalette != null) screen.PostWindowAction(previousPalette.Dispose);
                if (NativeWindow.GetCapture() == hwnd) NativeWindow.ReleaseCapture();
                return 0;
            case 0x0205 when visible: // WM_RBUTTONUP
                QueuePointer(l, message);
                return 0;
            case 0x0215: // WM_CAPTURECHANGED
            case 0x001F: // WM_CANCELMODE
                screen.PostWindowAction(CancelPress);
                break;
        }
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }

    private void QueuePointer(nint point, uint message) =>
        screen.PostWindowAction(() => RoutePointer((short)point, (short)(point >> 16), message));

    private void CancelPress()
    {
        var old = pressed;
        pressed = null;
        Dispatch(old, static (w, _) => w.CancelPress());
    }

    private void Dispatch(Widget? widget, Action<Widget, Point> action, Point point = default)
    {
        if (widget == null) return;
        try { action(widget, point); }
        catch (Exception e) when (ItemFailed != null) { ItemFailed(widget, e); }
    }

    private void ClearInput()
    {
        if (Handle != 0 && NativeWindow.GetCapture() == Handle) NativeWindow.ReleaseCapture();
        CancelPress();
        var old = hovered;
        hovered = null;
        Dispatch(old, static (w, _) => w.PointerLeave());
    }

    private void PointerLeft()
    {
        pointer = null;
        var old = hovered;
        hovered = null;
        Dispatch(old, static (w, _) => w.PointerLeave());
        if (pressed == null) Leave();
    }

    private void RoutePointer(int x, int y, uint message)
    {
        if (Handle == 0 || !visible || Collapsed) return;
        pointer = (x, y);
        var origin = (painted ?? bar).Bounds;
        var point = new PixelPoint(origin.X + x / bar.Scale, origin.Y + y / bar.Scale);
        Widget? next = null;
        Point local = default;
        for (int i = hits.Count - 1; i >= 0; i--)
        {
            var (widget, bounds, clip) = hits[i];
            if (!clip.Contains(point)) continue;
            next = widget;
            local = new(point.X - bounds.X, point.Y - bounds.Y);
            break;
        }
        var old = hovered;
        hovered = next;
        if (old != next) Dispatch(old, static (w, _) => w.PointerLeave());
        if (message == 0x0205)
        {
            Dispatch(next, static (w, p) => w.OpenContextMenu(p), local);
        }
        else if (message == 0x0201)
        {
            CancelPress();
            pressed = next;
            Dispatch(next, static (w, p) => w.PointerDown(p), local);
        }
        else if (message == 0x0202 && pressed != null && pressed == next)
        {
            pressed = null;
            Dispatch(next, static (w, p) => w.PointerUp(p), local);
        }
        else
        {
            Dispatch(next, static (w, p) => w.PointerMove(p), local);
            if (message == 0x0202)
            {
                CancelPress();
                if (next == null) Leave();
            }
        }
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        Verify();
        var wasVisible = visible;
        visible = false;
        screen.MonitorRolesChanged -= Invalidate;
        foreach (var item in items) item.Widget.Invalidated -= Invalidate;
        items.Clear();
        ReleaseSurface();
        NativeWindow.DestroyWindow(Handle);
        Handle = 0;
        screen.Windows.Remove(this);
        if (screen.Windows.Count == 0)
        {
            screen.Explorer?.Dispose();
            screen.Explorer = null;
        }
        if (wasVisible) Reflow(edge);
    }
}
