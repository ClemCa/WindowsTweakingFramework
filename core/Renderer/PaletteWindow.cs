using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using static WindowsTweakingFramework.Rendering.NativeWindow;

namespace WindowsTweakingFramework.Rendering;

// Modeless: the regular screen pump continues to service the bar and plugin lifetime.
internal sealed class PaletteWindow(MonitorContext monitorContext, Action<Action> post, Widget? owner, PaletteTheme theme,
    Func<string, IReadOnlyList<MenuEntry>> search, PalettePreview? preview, QuerySession? queries,
    Action closed, Action<Exception> failed, string title = "Quick actions", string? searchHint = null,
    bool keepOpen = false) : IDisposable
{
    internal PaletteWindow(ScreenThread screen, Widget? owner, PaletteTheme theme,
        Func<string, IReadOnlyList<MenuEntry>> search, PalettePreview? preview, QuerySession? queries,
        Action closed, Action<Exception> failed, string title = "Quick actions", string? searchHint = null,
        bool keepOpen = false) : this(screen.Monitor, screen.PostWindowAction, owner, theme, search, preview,
            queries, closed, failed, title, searchHint, keepOpen) { }

    private const int Width = 680, Footer = 46;
    private int Header = 88, Row = 44;
    internal int RowHeight { get; init; } = 44;
    internal string InitialQuery { get; init; } = "";
    internal string? NavigationHint { get; set; }
    internal string EmptyMessage { get; set; } = "No matches. Try another name.";
    internal bool DismissOnDeactivate { get; set; } = true;
    private float inset = 12, boxTop, boxHeight, inputLeft;
    private string queryText = "";
    private PaletteTheme.Layout? layout;
    private static readonly Typeface Icons = new("Segoe Fluent Icons"), Bold = new(Weight: 600);
    internal Func<SettingsContrast?> ReadContrast { get; init; } = SettingsContrast.Read;
    private SettingsContrast? contrast;
    private Color Accent => contrast?.Text ?? theme.Accent;
    private Color Quiet => contrast?.Text ?? theme.Muted;
    private Color Text => contrast?.Text ?? theme.Foreground;
    private Color Input => contrast?.Background ?? theme.Input;
    private Color Background => contrast?.Background ?? theme.Background;
    private Paint Selection => contrast?.Highlight ?? theme.Selection;
    private string Hint => searchHint ?? theme.SearchHint ?? (preview == null && queries == null
        ? "Search actions, apps and windows" : "Search actions, calculate or plot a function");
    private static uint ColorRef(Color c) => (uint)(c.R | c.G << 8 | c.B << 16);
    private NativeWindow.Procedure callback = null!;
    private nint window, edit, resultsWindow, font, brush, returnFocus;
    private SettingsAutomation? automation;
    private int generation;
    private string? announcement;
    private bool cueEnabled;
    private BarRenderer? renderer;
    private DrawChain canvas = null!;
    private sealed class Preview(PaletteResult result, DrawBatch drawing)
    {
        internal readonly PaletteResult Result = result;
        internal DrawBatch Drawing = drawing;
    }

    private readonly List<(MenuEntry? Entry, Preview? Preview)> items = [];
    private int Count => items.Count;
    private Preview? At(int index) => index >= 0 && index < Count ? items[index].Preview : null;
    private bool Expanded => Count == 1 && At(0) != null;
    private string? feedback;
    private DrawContext PreviewArea(int lines) =>
        new(canvas.Child(new Rect(inset, Header, canvas.GetSize().Width - 2 * inset, Row * lines)));
    private int rows, selected, first, down = -1;
    private bool disposed;
    private int dragIndex = -1;
    private bool dragging => dragIndex >= 0;
    private float lastX, lastY;
    private float scale;
    internal Widget? Owner => owner;
    internal nint Handle => window;
    internal nint EditHandle => edit;
    internal nint ResultsHandle => resultsWindow;
    private int Px(float value) => (int)MathF.Round(value * scale);

    internal void Open(nint bar, bool show = true, nint display = 0, float displayScale = 1)
    {
        var (monitor, dpi) = display == 0 ? NativeWindow.Monitor(bar)
            : NativeWindow.TryGetMonitorInfo(display, out var info) ? (info, displayScale) : throw new Win32Exception();
        scale = dpi;
        Row = RowHeight;
        contrast = ReadContrast();
        layout = contrast == null ? theme.Custom : null;
        int left = monitor.WorkLeft + Px(8), top = monitor.WorkTop + Px(8);
        int right = monitor.WorkRight - Px(8), bottom = monitor.WorkBottom - Px(8);
        rows = Math.Clamp((int)(((bottom - top) / scale - Header - Footer) / Row), 1, 8);
        int width = Math.Min(Px(Width), right - left), height = Px(Header + rows * Row + Footer);
        if (width < Px(240) || height > bottom - top) throw new InvalidOperationException("Insufficient popup space.");
        int x = Math.Clamp((monitor.Left + monitor.Right - width) / 2, left, right - width);
        int y = Math.Clamp((monitor.Top + monitor.Bottom - height) / 2, top, bottom - height);
        if (layout is { } style)
        {
            x = monitor.Left;
            y = monitor.Top;
            width = monitor.Right - x;
            height = monitor.Bottom - y;
            inset = width / scale * (1 - style.Width) / 2;
            boxHeight = height / scale * style.Height;
            boxTop = (height / scale - boxHeight) / 2;
            inputLeft = inset + 10 + (style.Logo == null ? 0 : boxHeight * style.LogoSize + 6);
            Header = (int)Math.Round(boxTop + boxHeight * (1 + style.Gap)) + 5;
            Row = style.RowHeight;
            rows = (int)((height / scale - Header - 5) / Row);
            if (rows < 1 || width / scale - inset - inputLeft < 20)
                throw new InvalidOperationException("Insufficient space for palette layout.");
        }
        canvas = new(monitorContext, width / scale, height / scale, scale);
        callback = Message;
        // The native EDIT child needs a redirected backing surface for GDI text.
        window = NativeWindow.CreateWindowExW(layout == null ? 0x88u : 0x200088u, "STATIC", theme.Title ?? title,
            0x82000000, x, y, width, height, bar, 0, 0, 0);
        if (window == 0 || !NativeWindow.SetWindowSubclass(window, callback, 1, 0)) throw new Win32Exception();
        float size = layout?.QuerySize ?? 16;
        edit = NativeWindow.CreateWindowExW(0, "EDIT", InitialQuery, 0x50000080,
            Px(layout == null ? 49 : inputLeft), Px(layout == null ? 23 : boxTop + boxHeight / 2 - size * .65f),
            width - Px(layout == null ? 80 : inputLeft + inset + 10), Px(size * 1.5f), window, 0, 0, 0);
        if (edit == 0 || !NativeWindow.SetWindowSubclass(edit, callback, 2, 0)) throw new Win32Exception();
        font = CreateFontW(-Px(size), 0, 0, 0, layout?.QueryFont.Weight ?? 400, 0, 0, 0, 1, 0, 0, 5, 0,
            layout?.QueryFont.Family ?? "Segoe UI");
        brush = CreateSolidBrush(ColorRef(Input));
        SendMessageW(edit, 0x30, font, 1);
        SendMessageW(edit, 0xC5, 256, 0);
        cueEnabled = SendMessageTextW(edit, 0x1501, 1, Hint) != 0;
        // Take input before device creation, the initial search and any secondary
        // display backdrops. A visible topmost popup alone doesn't own the keyboard.
        if (show)
        {
            returnFocus = GetForegroundWindow();
            NativeWindow.ShowWindow(window, 5);
            if (GetForegroundWindow() != window) SetForegroundWindow(window);
            if (GetForegroundWindow() == window) SetFocus(edit);
            if (GetForegroundWindow() != window || GetFocus() != edit)
            {
                Dispose();
                return;
            }
        }
        renderer = new(window, canvas, software: false, aboveChildren: layout != null);
        // A separate HWND hosts only the virtual results. The window's native UIA
        // tree therefore continues to expose the real EDIT, including its value
        // and actual keyboard focus.
        resultsWindow = NativeWindow.CreateWindowExW(0x20, "STATIC", "Results", 0x50000000,
            Px(inset), Px(Header), width - Px(2 * inset), Px(rows * Row), window, 0, 0, 0);
        if (resultsWindow == 0 || !NativeWindow.SetWindowSubclass(resultsWindow, callback, 3, 0))
            throw new Win32Exception();
        automation = new SettingsAutomation(resultsWindow, default, Automate, "Results");
        if (queries != null) queries.Changed += Refresh;
        Filter();
    }

    private void Refresh() => Queue(Filter);

    internal void Update(string? message = null)
    {
        if (!disposed) Filter(message, false);
    }

    private void Filter() => Filter(null, false);

    private void Filter(string? message, bool keepPreview)
    {
        filterBinding?.Dispose();
        filterBinding = new Binding(Refresh);
        filterBinding.Read(() => { FilterCore(message, keepPreview); return true; });
    }
    private Binding? filterBinding;

    private void FilterCore(string? message, bool keepPreview)
    {
        EndDrag();
        var text = new StringBuilder(257);
        GetWindowTextW(edit, text, text.Capacity);
        var query = queryText = text.ToString();
        var previous = explicitSelection && selected < Count ? items[selected].Entry?.Id : null;
        highlight = theme.HighlightMatches ? query.Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
        items.Clear();
        generation++;
        feedback = message;
        var entries = search(query);
        var trimmed = query.Trim();
        var matches = queries?.Search(trimmed) ?? [];
        int next = 0;
        foreach (var match in matches)
        {
            var area = PreviewArea(entries.Count == 0 && matches.Count == 1 ? rows : 1);
            Insert(match.Render(area), area);
        }
        if (queries == null && preview != null && trimmed.Length > 0)
        {
            var area = PreviewArea(entries.Count == 0 ? rows : 1);
            Insert(preview(trimmed, area), area);
        }
        while (next < entries.Count) items.Add((entries[next++], null));
        selected = keepPreview && At(selected) != null ? selected : 0;
        if (theme.TabToConfirm)
        {
            int restored = previous == null ? -1 : items.FindIndex(item => item.Entry?.Id == previous);
            explicitSelection = restored >= 0;
            selected = Math.Max(0, restored);
        }
        first = Math.Clamp(keepPreview ? first : 0, selected - rows + 1, selected);
        down = -1;
        Draw();

        void Insert(PaletteResult? result, DrawContext area)
        {
            if (result == null) return;
            while (next < entries.Count && entries[next].Confidence >= result.Confidence)
                items.Add((entries[next++], null));
            items.Add((null, new(result, area.Finish())));
        }
    }

    private readonly Dictionary<string, Widget> icons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim IconWorkers = new(3);

    private Widget Icon(string source, string glyph)
    {
        if (icons.TryGetValue(source, out var icon)) return icon;
        var fallback = UI.Text(glyph).Font(Icons).FontSize(17).Color(Quiet).Size(UI.Fill);
        var visual = UI.OnDemand(async token =>
        {
            await IconWorkers.WaitAsync(token);
            try
            {
                var image = await Task.Run(() => BarRenderer.DecodeIcon(source), token);
                return image == null ? fallback : UI.Canvas(c => c.Icon(image, c.Bounds)).Size(UI.Fill);
            }
            finally { IconWorkers.Release(); }
        }, fallback).Size(UI.Fill);
        icon = Widget.ForIcon(_ => visual, renderer!.MeasureText);
        icon.Invalidated += () => Queue(Draw);
        icons.Add(source, icon);
        return icon;
    }

    private bool explicitSelection;
    private string[] highlight = [];

    private void Label(DrawContext c, string label, int y, Color foreground)
    {
        float x = layout == null ? 58 : inset + 10, end = c.Width - (layout == null ? 102 : inset + 10);
        float size = layout?.RowSize ?? 15;
        var face = layout?.RowFont;
        int start = 0;
        while (start < label.Length && x < end)
        {
            int next = label.Length, length = 0;
            foreach (var term in highlight)
            {
                int match = label.IndexOf(term, start, StringComparison.OrdinalIgnoreCase);
                if (match >= 0 && match < next) (next, length) = (match, term.Length);
            }
            bool matched = next == start;
            int stop = matched ? start + length : next;
            var part = label[start..stop];
            c.Text(part, new(x, y, end - x, Row), size,
                matched && contrast == null ? Accent : foreground, face, Alignment.Left);
            if (stop == label.Length) break;
            x += renderer!.MeasureText(part, size, face).Width.Value;
            start = stop;
        }
    }

    private void DrawCustom(DrawContext c, PaletteTheme.Layout style)
    {
        float width = c.Width - 2 * inset, radius = style.Radius * boxHeight;
        c.Fill(style.Backdrop);
        c.Rectangle(inset, boxTop, width, boxHeight, style.Box, cornerRadius: radius);
        if (radius > 0) c.Rectangle(inset, boxTop + boxHeight - radius, width, radius, style.Box);
        if (style.Logo is { } logo)
        {
            float side = boxHeight * style.LogoSize;
            c.Icon(logo, new(inset + 10, boxTop + (boxHeight - side) / 2, side, side));
        }
        if (style.Foreground.A != 0)
            c.Text(queryText.Length == 0 ? theme.SearchHint ?? "" : queryText,
                new(inputLeft, boxTop, c.Width - inset - inputLeft - 10, boxHeight),
                style.QuerySize, style.Foreground, style.QueryFont, Alignment.Left);
        c.Rectangle(inset, Header - 5, width, (Expanded ? rows : Math.Min(rows, Count)) * Row + 10, style.Results);
        for (int i = first; i < Math.Min(first + rows, Count); i++)
        {
            int y = Header + (i - first) * Row;
            if (selected == i && (!theme.TabToConfirm || explicitSelection))
                c.Rectangle(inset + 2, y - 2, width - 4, Row + 4, Selection);
            if (style.Foreground.A != 0 && items[i].Entry is { } entry)
                Label(c, entry.Label, y, style.Foreground);
        }
        Render(c);
    }

    private void Draw()
    {
        var c = new DrawContext(canvas);
        if (layout != null) { DrawCustom(c, layout); return; }
        float w = c.Width, h = c.Height;
        c.Rectangle(.5f, .5f, w - 1, h - 1, Background, contrast?.Text ?? Quiet with { A = 60 }, cornerRadius: 10);
        c.Rectangle(12, 12, w - 24, 44, Input, Accent, cornerRadius: 6);
        c.Text("\uE721", new(25, 12, 22, 44), 16, Accent, Icons, Alignment.Left);
        var result = At(selected)?.Result;
        c.Text(result?.Heading ?? theme.Title ?? title,
            new(22, 57, w - 44, 30), 12, Quiet, Bold, Alignment.Left);
        c.Line(1, h - 39, w - 1, h - 39, contrast?.Text ?? Quiet with { A = 42 });
        if (Count == 0)
            c.Text(EmptyMessage, new(12, Header, w - 24, Row * rows), 14, Quiet, alignment: Alignment.Center);
        for (int i = first; i < Math.Min(first + rows, Count); i++)
        {
            int y = Header + Row * (i - first);
            if (i == selected && !Expanded && (!theme.TabToConfirm || explicitSelection))
            {
                c.Rectangle(11, y + 1, w - 24, Row - 2, Selection, cornerRadius: 6);
            }
            if (items[i].Entry is not { } entry) continue;
            var foreground = i == selected ? contrast?.HighlightText ?? Text : Text;
            if (entry.Icon == null)
                c.Text(entry.Glyph, new(26, y, 24, Row), 17, i == selected ? contrast?.HighlightText ?? Accent : Quiet, Icons, Alignment.Left);
            var secondary = i == selected ? contrast?.HighlightText ?? Quiet : Quiet;
            if (entry.Subtitle is { } subtitle)
            {
                float width = w - 166;
                bool description = !string.IsNullOrWhiteSpace(entry.Description);
                float top = y + (Row - (description ? 60 : 42)) / 2f;
                c.Text(renderer!.Ellipsize(entry.Label, width, 15, Bold), new(58, top, width, 22),
                    15, foreground, Bold, Alignment.Left);
                c.Text(renderer.Ellipsize(subtitle, width, 12), new(58, top + 22, width, 19),
                    12, i == selected ? contrast?.HighlightText ?? Accent : secondary, alignment: Alignment.Left);
                if (description)
                    c.Text(renderer.Ellipsize(entry.Description!, width, 13), new(58, top + 41, width, 19),
                        13, secondary, alignment: Alignment.Left);
                var ink = i == selected ? contrast?.HighlightText ?? Accent : secondary;
                c.Rectangle(w - 99, y + (Row - 30) / 2, 74, 30, null, ink, cornerRadius: 6);
                c.Text(entry.Category, new(w - 99, y, 74, Row), 13, ink, Bold, Alignment.Center);
            }
            else
            {
                Label(c, entry.Label, y, foreground);
                c.Text(entry.Category, new(w - 98, y, 70, Row), 13, secondary, alignment: Alignment.Right);
            }
        }
        if (Count > rows)
        {
            float track = rows * Row, thumb = Math.Max(24, track * rows / Count);
            c.Rectangle(w - 8, Header + (track - thumb) * first / (Count - rows),
                4, thumb, Quiet with { A = 160 }, cornerRadius: 2);
        }
        if (result?.Run != null)
            c.Text(feedback ?? $"Enter or click  ·  {result.ActionLabel}" +
                (w >= 580 && result.InputHint != null ? $"     ·     {result.InputHint}" : ""), new(22, h - 39, w - 135, 39),
                13, Accent, Bold, Alignment.Left);
        else
            c.Text(feedback ?? (w < 440 ? "↑ ↓   Enter   Esc" : NavigationHint ?? (theme.TabToConfirm
                ? "↑ ↓  Navigate     ·     Tab  Select / confirm     ·     Enter  Switch     ·     Esc  Close"
                : "↑ ↓  Navigate      ·      Enter to run      ·      Esc to close")),
                new(22, h - 39, w - 115, 39), 13, Quiet, alignment: Alignment.Left);
        c.Text(Expanded ? "Esc to close" : $"{(Count == 0 ? 0 : selected + 1)} / {Count}",
            new(w - 110, h - 37, 90, 37), 12, Quiet, alignment: Alignment.Right);
        Render(c);
    }

    private void Render(DrawContext c)
    {
        List<DrawBatch> batches = [c.Finish()];
        for (int i = first; i < Math.Min(first + rows, Count); i++)
        {
            if (layout == null && items[i].Entry is { Icon: { } source } entry)
            {
                var slot = canvas.Child(new Rect(24, Header + Row * (i - first) + 10, 24, 24));
                batches.AddRange(Icon(source, entry.Glyph).Render(slot));
            }
            if (At(i)?.Drawing is not { } drawing) continue;
            // The processor records local coordinates once; scrolling only moves the batch.
            float y = Header + Row * (i - first);
            var bounds = drawing.Bounds with { Y = y };
            batches.Add(drawing with { Bounds = bounds, Clip = bounds });
        }
        renderer!.Render(canvas, batches);
        PublishAccessibility();
    }

    private void Move(int index)
    {
        if (Count == 0) return;
        explicitSelection = true;
        feedback = null;
        selected = Math.Clamp(index, 0, Count - 1);
        first = Math.Clamp(first, selected - rows + 1, selected);
        Draw();
    }

    private string ResultName(int index)
    {
        var (entry, previewItem) = items[index];
        return PaletteAccessibility.Name(entry, previewItem?.Result);
    }

    private void PublishAccessibility()
    {
        if (automation == null || !GetWindowRect(resultsWindow, out var bounds)) return;
        automation.SetBounds(new(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top));
        List<AutomationElement.Info> elements = [];
        for (int i = first; i < Math.Min(first + rows, Count); i++)
        {
            int height = Expanded ? rows * Row : Row;
            bool actionable = items[i].Entry != null || At(i)?.Result.Run != null;
            elements.Add(new(PaletteAccessibility.Id(generation, i), ResultName(i),
                new(bounds.Left, bounds.Top + Px(Row * (i - first)),
                    bounds.Right - bounds.Left, Px(height)), actionable, false));
        }
        automation.Update(elements);
        string status = Count == 0 ? EmptyMessage : PaletteAccessibility.Status(Count, selected, ResultName(selected), feedback);
        if (status == announcement) return;
        announcement = status;
        try { UiaRaiseNotificationEvent(automation, 4, 1, status, "PaletteResults"); }
        catch (EntryPointNotFoundException) { }
    }

    private void Automate(int id, bool invoke) => Queue(() =>
    {
        int index = PaletteAccessibility.Index(generation, id);
        if (index < 0 || index >= Count || index < first || index >= first + rows) return;
        Move(index);
        if (IsWindowVisible(window)) SetFocus(edit);
        if (invoke) Run();
    });

    private void Run()
    {
        if (At(selected) is { } target)
        {
            if (target.Result.Run == null) return;
            var action = new PreviewAction(window, draw => Image(target.Drawing, draw), () => PreviewArea(rows));
            bool close = target.Result.Run(action);
            if (action.Completion is { } pending) _ = CompleteAsync(pending);
            else Finish(close);
            return;

            async Task CompleteAsync(Task<bool> task)
            {
                try { Finish(await task); }
                catch (OperationCanceledException) { }
                catch (Exception e) { failed(e); }
            }

            void Finish(bool dismiss)
            {
                if (disposed || target != At(selected)) return;
                if (dismiss) Dispose();
                else Filter(action.Feedback, true);
            }
        }
        if (Count == 0) return;
        var entry = items[selected].Entry!;
        if (!keepOpen) Dispose();
        entry.Run();
    }

    private byte[] Image(DrawBatch batch, Action<DrawContext>? draw)
    {
        if (draw != null)
        {
            var area = PreviewArea(rows);
            draw(area);
            batch = area.Finish();
        }
        return renderer!.ImageData(canvas, batch, Background);
    }

    private sealed class PreviewAction(nint hwnd, Func<Action<DrawContext>?, byte[]> image,
        Func<DrawContext> create) : IPaletteAction, IDeferredPaletteAction
    {
        public Task<bool>? Completion { get; set; }
        public DrawContext CreateImage() => create();
        public string? Feedback { get; set; }
        public bool CopyText(string text) => Clipboard.Write(hwnd, 13, Encoding.Unicode.GetBytes(text + '\0'));
        public bool CopyImage(Action<DrawContext>? draw = null) => Clipboard.Write(hwnd, 8, image(draw));
    }

    // Keep callbacks and rendering out of the native window procedure.
    private void Queue(Action action) => post(() =>
    {
        if (disposed) return;
        try { action(); }
        catch (Exception e) { Dispose(); failed(e); }
    });

    private int Hit(float x, float y)
    {
        int row = (int)MathF.Floor((y - Header) / Row);
        if (row < 0 || row >= rows || x < inset || x >= canvas.GetSize().Width - inset) return -1;
        return Expanded ? 0 : first + row < Count ? first + row : -1;
    }

    private void RedrawPreview(int index, Action<DrawContext> update)
    {
        var target = At(index);
        if (target == null) return;
        Queue(() =>
        {
            if (target != At(index)) return;
            var area = new DrawContext(PreviewArea(Expanded ? rows : 1).Chain)
            {
                Publish = batch =>
                {
                    if (disposed || target != At(index)) return;
                    target.Drawing = batch;
                    Draw();
                }
            };
            update(area);
            target.Drawing = area.Finish();
            feedback = null;
            selected = index;
            Draw();
        });
    }

    private void EndDrag()
    {
        if (!dragging) return;
        dragIndex = -1;
        if (NativeWindow.GetCapture() == window) NativeWindow.ReleaseCapture();
    }

    [DllImport("user32")] private static extern bool ScreenToClient(nint hwnd, ref System.Drawing.Point point);

    private nint Message(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data)
    {
        if (!disposed && id == 2)
        {
            if (message == 0x87 && theme.TabToConfirm) // WM_GETDLGCODE: handle Tab and Enter in the edit
                return NativeWindow.DefSubclassProc(hwnd, message, w, l) | 6;
            // EM_SETCUEBANNER requires a version 6 common-controls manifest in the embedding host.
            if (message == 0xF && !cueEnabled && SendMessageW(edit, 0xE, 0, 0) == 0)
            {
                var result = NativeWindow.DefSubclassProc(hwnd, message, w, l);
                var dc = GetDC(edit);
                if (dc == 0) return result;
                var previous = SelectObject(dc, font);
                GetClientRect(edit, out var rect);
                rect.Left = Px(3);
                SetTextColor(dc, ColorRef(Quiet));
                SetBkMode(dc, 1);
                DrawTextW(dc, Hint, -1, ref rect, 0x8020);
                SelectObject(dc, previous);
                ReleaseDC(edit, dc);
                return result;
            }
            if (message == 0x100)
            {
                switch (w)
                {
                    case 27:
                        Queue(() =>
                        {
                            if (returnFocus != 0 && GetForegroundWindow() == window)
                                SetForegroundWindow(returnFocus);
                            Dispose();
                        });
                        return 0;
                    case 13: Queue(Run); return 0;
                    case 9 when theme.TabToConfirm:
                        if ((l & (1 << 30)) == 0) Queue(() => { if (explicitSelection) Run(); else Move(0); });
                        return 0;
                    case 38: Queue(() => Move(theme.TabToConfirm && !explicitSelection ? Count - 1 : selected - 1)); return 0;
                    case 40: Queue(() => Move(theme.TabToConfirm && !explicitSelection ? 0 : selected + 1)); return 0;
                    case 33: Queue(() => Move(selected - rows)); return 0;
                    case 34: Queue(() => Move(selected + rows)); return 0;
                    case 36 when (GetKeyState(0x11) & 0x8000) != 0: Queue(() => Move(0)); return 0;
                    case 35 when (GetKeyState(0x11) & 0x8000) != 0: Queue(() => Move(Count - 1)); return 0;
                }
            }
            if (message == 0x102)
            {
                if (w == 1) { SendMessageW(edit, 0xB1, 0, -1); return 0; }
                if (w is 13 or 27 || w == 9 && theme.TabToConfirm) return 0;
            }
        }
        if (!disposed && id == 1)
        {
            switch (message)
            {
                case 7 when edit != 0: // WM_SETFOCUS, including reactivation by keyboard
                    SetFocus(edit);
                    return 0;
                case 0x84: return 1;
                case 0xF: NativeWindow.ValidateRect(hwnd, 0); return 0;
                case 0x14: return 1;
                case 0x10 or 0x2E0:
                case 0x1F when DismissOnDeactivate && IsWindowVisible(window):
                case 6 when DismissOnDeactivate && (w & 0xFFFF) == 0 && IsWindowVisible(window):
                    Queue(Dispose); return 0;
                case 0x15 or 0x1A:
                    Queue(() =>
                    {
                        contrast = ReadContrast();
                        if (brush != 0) DeleteObject(brush);
                        brush = CreateSolidBrush(ColorRef(Input));
                        InvalidateRect(edit, 0, true);
                        Draw();
                    });
                    return 0;
                case 0x133:
                    SetTextColor((nint)w, ColorRef(Text));
                    SetBkColor((nint)w, ColorRef(Input));
                    return brush;
                case 0x111 when l == edit && w >> 16 == 0x300: Queue(Filter); return 0;
                case 0x204:
                    lastX = (short)l / scale;
                    lastY = (short)(l >> 16) / scale;
                    int hit = Hit(lastX, lastY);
                    if (At(hit)?.Result.RightDrag != null)
                    {
                        down = -1;
                        NativeWindow.SetCapture(window);
                        if (NativeWindow.GetCapture() == window) dragIndex = hit;
                    }
                    return 0;
                case 0x215: dragIndex = -1; return 0;
                case 0x200 or 0x205 when dragging:
                    float nextX = (short)l / scale, nextY = (short)(l >> 16) / scale;
                    float dx = nextX - lastX, dy = nextY - lastY;
                    (lastX, lastY) = (nextX, nextY);
                    if ((dx != 0 || dy != 0) && At(dragIndex)?.Result.RightDrag is { } drag)
                        RedrawPreview(dragIndex, area => drag(area, dx, dy));
                    if (message == 0x205) EndDrag();
                    return 0;
                case 0x201 or 0x202 when dragging: return 0;
                case 0x200 or 0x201 or 0x202:
                    float y = (short)(l >> 16) / scale;
                    float x = (short)l / scale;
                    Queue(() =>
                    {
                        int index = Hit(x, y);
                        if (message == 0x201) { down = index; SetFocus(edit); }
                        if (index >= 0 && index != selected) Move(index);
                        if (message == 0x202)
                        {
                            if (index != -1 && down == index) Run();
                            else if (layout != null && index < 0 && (x < inset || x >= canvas.GetSize().Width - inset ||
                                y < boxTop || y > boxTop + boxHeight)) Dispose();
                            down = -1;
                        }
                    });
                    return 0;
            }
        }
        if (!disposed && id == 3)
        {
            if (message == 0x3D && l == -25)
            {
                var provider = automation!.Connect(w, l);
                announcement = null;
                PublishAccessibility();
                return provider;
            }
            if (message == 0x84) return -1; // HTTRANSPARENT: parent handles mouse interaction.
            if (message == 0xF) { NativeWindow.ValidateRect(hwnd, 0); return 0; }
            if (message == 0x14) return 1;
        }
        if (!disposed && message == 0x20A)
        {
            var point = new System.Drawing.Point((short)l, (short)(l >> 16));
            float steps = (short)(w >> 16) / 120f;
            int hit = ScreenToClient(window, ref point) ? Hit(point.X / scale, point.Y / scale) : -1;
            if (At(hit)?.Result.Scroll is { } scroll)
                RedrawPreview(hit, area => scroll(area, steps));
            else if (!dragging) Queue(() => Move(selected + (steps < 0 ? 1 : -1)));
            return 0;
        }
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }

    public void Dispose()
    {
        filterBinding?.Dispose();
        if (disposed) return;
        disposed = true;
        foreach (var icon in icons.Values) icon.Dispose();
        icons.Clear();
        EndDrag();
        if (queries != null)
        {
            queries.Changed -= Refresh;
            queries.Reset();
        }
        automation?.Disconnect();
        renderer?.Dispose();
        if (window != 0) NativeWindow.DestroyWindow(window);
        if (font != 0) DeleteObject(font);
        if (brush != 0) DeleteObject(brush);
        closed();
    }

    [DllImport("user32")] private static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("UIAutomationCore", CharSet = CharSet.Unicode)]
    private static extern int UiaRaiseNotificationEvent(IRawProvider provider, int kind, int processing,
        [MarshalAs(UnmanagedType.BStr)] string displayString, [MarshalAs(UnmanagedType.BStr)] string activityId);
    [DllImport("user32")] private static extern nint SendMessageW(nint hwnd, uint message, nint w, nint l);
    [DllImport("user32", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTextW(nint hwnd, uint message, nint w, string text);
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, out WindowRect r);
    [DllImport("user32")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DrawTextW(nint dc, string text, int length, ref WindowRect rect, uint flags);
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
