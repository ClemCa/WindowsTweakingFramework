using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using WindowsTweakingFramework.Windows;
using static WindowsTweakingFramework.Rendering.NativeWindow;

namespace WindowsTweakingFramework.Rendering;

// One layout coordinator per display. Separate windows leave gaps between panels click-through.
internal sealed class StartMenuSurface(ScreenThread screen)
{
    private sealed class Content(StartMenuSurface surface, Plugin owner, UiNode node, StartAnchor anchor) : IDisposable
    {
        internal readonly Desktop.CallbackScope Scope = owner.CaptureScope();
        private Widget? widget;
        private Panel? panel;
        private PixelSize desired;
        private DrawChain? available;

        internal void Layout(StartLayout layout, DrawChain space)
        {
            if (Scope.Closed || owner.Stopping.IsCancellationRequested) return;
            using var restore = Scope.Enter();
            try
            {
                if (widget == null)
                {
                    widget = Widget.ForIcon(_ => node, surface.MeasureText);
                    widget.Invalidated += surface.Invalidate;
                }
                float scale = space.Scale;
                bool dirty = widget.NeedsRender || available != space;
                if (dirty)
                {
                    desired = widget.MeasureNatural(space);
                    available = space;
                }
                if (layout.Place(anchor, (int)Math.Ceiling(desired.Width * scale),
                        (int)Math.Ceiling(desired.Height * scale)) is not { } rect)
                {
                    Hide();
                    return;
                }
                int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
                if (panel != null && panel.Size == (width, height, scale))
                {
                    panel.Move(rect);
                    if (dirty) panel.Paint(widget);
                    return;
                }

                // Keep the previous frame visible until the resized surface has presented.
                var next = new Panel(space.Monitor, rect, scale);
                try
                {
                    next.Paint(widget);
                    if (Scope.Closed || widget == null) return;
                    next.Show(panel == null);
                    panel?.Dispose();
                    panel = next;
                }
                finally { if (panel != next) next.Dispose(); }
            }
            catch (Exception e) when (owner.Screen.ReportFailure != null)
            {
                Hide();
                owner.Screen.ReportFailure(owner.Id, e);
            }
        }

        private void Hide()
        {
            panel?.Dispose();
            panel = null;
        }

        internal void Close()
        {
            Hide();
            widget?.Dispose();
            widget = null;
            available = null;
        }

        public void Dispose()
        {
            ContributionRegistry.VerifyThread(owner);
            Scope.Cleanup.Remove(Dispose);
            if (!surface.items.Remove(this)) return;
            Close();
            surface.Refresh();
        }
    }

    private sealed class Panel : IDisposable
    {
        private readonly nint window;
        private readonly BarRenderer renderer;
        private readonly DrawChain canvas;
        private readonly DrawBatch background;
        private WindowRect bounds;
        private bool disposed;
        internal readonly (int Width, int Height, float Scale) Size;

        internal Panel(MonitorContext monitor, WindowRect rect, float scale)
        {
            bounds = rect;
            Size = (rect.Right - rect.Left, rect.Bottom - rect.Top, scale);
            canvas = new(monitor, Size.Width / scale, Size.Height / scale, scale);
            var context = new DrawContext(canvas);
            context.Rectangle(.5f, .5f, canvas.Bounds.Width - 1, canvas.Bounds.Height - 1,
                Chrome.Navy, Chrome.Border, cornerRadius: 10);
            background = context.Finish();
            // NOACTIVATE | NOREDIRECTIONBITMAP | TOOLWINDOW | TRANSPARENT | TOPMOST
            window = CreateWindowExW(0x082000A8, "STATIC", "Windows Tweaking Framework · Start", 0x80000000,
                rect.Left, rect.Top, Size.Width, Size.Height, 0, 0, 0, 0);
            if (window == 0) throw new Win32Exception();
            try { renderer = new(window, canvas); }
            catch { DestroyWindow(window); throw; }
        }

        internal void Move(WindowRect rect)
        {
            if (rect == bounds && IsTopmost(window)) return;
            Place(window, rect.Left, rect.Top, Size.Width, Size.Height);
            bounds = rect;
        }

        internal void Paint(Widget widget)
        {
            var batches = widget.Record(canvas, Orientation.Horizontal);
            if (!disposed) renderer.Render(canvas, [background, .. batches]);
        }

        internal void Show(bool entering)
        {
            if (entering && SystemParametersInfoW(0x1042, 0, out int enabled, 0) && enabled != 0)
                renderer.Slide(Edge.Bottom, 1, 0, .16f);
            ShowWindow(window, 8);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            renderer.Dispose();
            DestroyWindow(window);
        }
    }

    private readonly List<Content> items = [];
    private BarRenderer? metrics;
    private bool open, queued;
    private Size MeasureText(string text, float size, Typeface font) =>
        (metrics ??= new(0, new(screen.Monitor, 1, 1, 1))).MeasureText(text, size, font);
    private CancellationTokenSource? active;
    private nint following;

    [DllImport("user32", ExactSpelling = true)]
    private static extern bool SystemParametersInfoW(uint action, uint size, out int enabled, uint flags);

    internal static IDisposable Attach(Plugin owner, UiNode node, StartAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!Enum.IsDefined(anchor)) throw new ArgumentOutOfRangeException(nameof(anchor));
        var surface = owner.Screen.StartSurface;
        var content = new Content(surface, owner, node, anchor);
        content.Scope.Cleanup.Add(content.Dispose);
        if (surface.items.Count == 0) owner.Screen.DesktopChanged += surface.Refresh;
        surface.items.Add(content);
        surface.Refresh();
        return content;
    }

    private void Refresh()
    {
        if (items.Count == 0) screen.DesktopChanged -= Refresh;
        if (items.Count == 0 || screen.Display == null || !DesktopNative.IsStartHost(screen.ForegroundWindow))
        {
            active?.Cancel();
            Close();
            return;
        }
        if (active is { IsCancellationRequested: false } && following == screen.ForegroundWindow)
        {
            Invalidate();
            return;
        }
        active?.Cancel();
        following = screen.ForegroundWindow;
        _ = Follow(active = new());
    }

    private async Task Follow(CancellationTokenSource session)
    {
        try
        {
            long started = Stopwatch.GetTimestamp();
            while (!session.IsCancellationRequested && screen.Display is { } display)
            {
                var hwnd = GetForegroundWindow();
                if (hwnd != screen.ForegroundWindow) break;
                Update(display, hwnd);
                // Foreground can change before DWM uncloaks Start. Retry promptly
                // during the transition without polling at frame rate while idle.
                bool opening = !open && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 350;
                await Task.Delay(opening ? 12 : 200, session.Token);
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (Exception e) { screen.ReportFailure?.Invoke("start-menu", e); }
        finally
        {
            if (active == session) { active = null; Close(); }
            session.Dispose();
        }
    }

    private void Invalidate()
    {
        if (queued || !open) return;
        queued = true;
        screen.PostWindowAction(() =>
        {
            queued = false;
            if (open && screen.Display is { } display && following == GetForegroundWindow())
                Update(display, following);
        });
    }

    private void Update(DisplayInfo display, nint hwnd)
    {
        if (!TryGetMonitorInfo(MonitorFromWindow(hwnd, 0), out var info) ||
            info.Left != display.X || info.Top != display.Y || !DesktopNative.StartVisible(hwnd) ||
            !GetWindowRect(hwnd, out var start))
        {
            Close();
            return;
        }
        open = true;
        int gap = (int)Math.Round(6 * display.Scale);
        var work = new WindowRect(info.WorkLeft, info.WorkTop, info.WorkRight, info.WorkBottom);
        var layout = new StartLayout(work, start, gap);
        layout.Exclude(start);
        foreach (var bar in screen.Windows)
            if (IsWindowVisible(bar.Handle) && GetWindowRect(bar.Handle, out var rect)) layout.Exclude(rect);
        var space = new DrawChain(screen.Monitor, (work.Right - work.Left) / display.Scale,
            (work.Bottom - work.Top) / display.Scale, display.Scale);
        foreach (var item in items.ToArray()) item.Layout(layout, space);
        metrics?.FinishMeasurement();
    }

    private void Close()
    {
        if (!open) return;
        open = false;
        foreach (var item in items.ToArray()) item.Close();
        metrics?.Dispose();
        metrics = null;
    }
}
