using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Rendering;
using static WindowsTweakingFramework.Rendering.Chrome;

// Consent stays in the registering process or supervisor, outside the plugin runtime.
internal sealed class HostDialog(string heading, string subtitle, string dismiss, string? accept = null)
{
    private const int Width = 532;
    private const string Title = "Windows Tweaking Framework";
    private readonly AutoResetEvent wake = new(false);
    private readonly List<(string Text, PixelRect Rect, int Size, Typeface? Face, bool Muted)> lines = [];
    private readonly PixelRect[] buttons = new PixelRect[accept == null ? 1 : 2];
    private readonly string[] labels = accept == null ? [dismiss] : [dismiss, accept];
    internal string? Details { get; init; }
    internal string DetailsHeading { get; init; } = "What’s new";
    private (string Publisher, string Source, string Hash)? permission;
    private int percent, displayed = -1, focus;
    private Task? operation;
    private nint window;
    private BarRenderer renderer = null!;
    private DrawChain canvas = null!;
    private SettingsAutomation? automation;
    private int hover = -1, down = -1;
    private long ready;
    private bool? decision;
    private int invoked = -1;
    private bool dirty = true;

    internal static bool Allow(string name, string identity, string publisher, string source, string hash, CancellationToken token) =>
        new HostDialog(name, identity, "Do not run", "Allow") { permission = (publisher, source, hash) }.Show(token);

    private void Wake()
    {
        try { wake.Set(); } catch (ObjectDisposedException) { }
    }

    internal void Report(int value)
    {
        if (Interlocked.Exchange(ref percent, value) != value) Wake();
    }

    internal bool Show(CancellationToken token = default, Task? progress = null)
    {
        NativeWindow.Procedure callback = Message;
        try
        {
            using var registration = token.Register(Wake);
            operation = progress;
            progress?.ConfigureAwait(false).GetAwaiter().OnCompleted(Wake);
            return Run(callback, token);
        }
        finally
        {
            automation?.Disconnect();
            renderer?.Dispose();
            if (window != 0) NativeWindow.DestroyWindow(window);
            wake.Dispose();
            GC.KeepAlive(callback);
        }
    }

    private bool Run(NativeWindow.Procedure callback, CancellationToken token)
    {
        // Show without stealing focus. Update windows can take keyboard focus on click.
        window = NativeWindow.CreateWindowExW(permission != null ? 0x08200088u : 0x00200088u,
            "STATIC", Title, 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
        if (window == 0 || !NativeWindow.SetWindowSubclass(window, callback, 1, 0)) return false;
        var (monitor, dpi) = NativeWindow.Monitor(window);
        float scale = Math.Min(dpi, (monitor.WorkRight - monitor.WorkLeft - 16f) / Width);
        if (scale <= 0) return false;
        var context = new MonitorContext(new("main", null, null), "main");
        canvas = new(context, Width, 480, scale);
        renderer = new(0, canvas);
        float y = 63;
        void Paragraph(string value, int size, int line, int x, Typeface? face = null, bool muted = false)
        {
            string rest = string.Concat(value.Select(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? ' ' : c));
            int width = Width - x * 2;
            while (rest.Length > 0)
            {
                int low = 1, high = Math.Min(rest.Length, 256);
                while (low < high)
                {
                    int mid = (low + high + 1) / 2;
                    if (renderer.MeasureText(rest[..mid], size, face).Width.Value <= width) low = mid;
                    else high = mid - 1;
                }
                if (low < rest.Length && rest.LastIndexOf(' ', low - 1) is int space && space > low / 2) low = space + 1;
                lines.Add((rest[..low], new(x, y, width, line), size, face, muted));
                rest = rest[low..];
                y += line;
            }
        }
        Paragraph(heading, 22, 30, 24, Semibold);
        Paragraph(subtitle, 13, 21, 24, muted: true);
        if (permission != null)
        {
            y += 14;
            Paragraph("Allow desktop access?", 16, 25, 24, Semibold);
            Paragraph("This build can read and change your files, manage windows, register global shortcuts and launch programs. It runs with your account’s permissions, without administrator access.", 14, 21, 24);
        }
        float panel = y + 16;
        if (permission is { } grant)
        {
            y = panel + 11;
            Paragraph($"Publisher: {grant.Publisher}", 13, 20, 38, Semibold);
            Paragraph(grant.Source, 12, 18, 38, muted: true);
            y += 7;
            Paragraph("SHA-256", 12, 17, 38, Semibold);
            Paragraph(grant.Hash, 12, 18, 38, new("Consolas"), muted: true);
            y += 13;
        }
        else if (!string.IsNullOrWhiteSpace(Details))
        {
            y = panel + 12;
            Paragraph(DetailsHeading, 14, 24, 38, Semibold);
            int limit = lines.Count + 9;
            foreach (var line in Details.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                Paragraph(line, 14, 21, 38);
                if (lines.Count <= limit) continue;
                y -= (lines.Count - limit) * 21;
                lines.RemoveRange(limit, lines.Count - limit);
                Paragraph("…", 14, 21, 38, muted: true);
                break;
            }
            y += 12;
        }
        else if (operation != null) y = panel + 66;
        float panelHeight = Math.Max(0, y - panel);
        for (int i = 0; i < buttons.Length; i++)
            buttons[i] = new(24 + i * 248, y + 18, buttons.Length == 1 ? 484 : 236, 38);
        float height = y + 78;
        scale = Math.Min(scale, (monitor.WorkBottom - monitor.WorkTop - 16f) / height);
        if (scale < .75f) return false;
        canvas = new(context, Width, height, scale);
        int w = (int)Math.Ceiling(Width * scale), h = (int)Math.Ceiling(height * scale);
        int x = (monitor.WorkLeft + monitor.WorkRight - w) / 2, top = (monitor.WorkTop + monitor.WorkBottom - h) / 2;
        NativeWindow.Place(window, x, top, w, h);
        var measuring = renderer;
        try { renderer = new(window, canvas); }
        finally { measuring.Dispose(); }
        AutomationRect Bounds(PixelRect r) => new(x + r.X * scale, top + r.Y * scale, r.Width * scale, r.Height * scale);
        automation = new(window, new(x, top, w, h), (id, invoke) =>
        {
            if (!invoke || (uint)id >= buttons.Length || ready == 0 || Environment.TickCount64 < ready) return;
            Interlocked.CompareExchange(ref invoked, id, -1);
            Wake();
        }, Title);
        while (decision == null)
        {
            if (token.IsCancellationRequested) return false;
            if (operation?.IsCompleted == true) return true;
            if (displayed != Volatile.Read(ref percent))
            {
                displayed = Volatile.Read(ref percent);
                List<AutomationElement.Info> elements = [..lines.Select((line,i) => new AutomationElement.Info(i+2,line.Text,Bounds(line.Rect),false,false))];
                if (operation != null) elements.Add(new(lines.Count + 2, Status, Bounds(new(38, panel, 456, panelHeight)), false, false));
                for (int i = 0; i < buttons.Length; i++) elements.Add(new(i, labels[i], Bounds(buttons[i]), true, false));
                automation.Update(elements);
                dirty = true;
            }
            if (dirty)
            {
                Draw(panel, panelHeight);
                dirty = false;
            }
            if (ready == 0)
            {
                ready = Environment.TickCount64 + (buttons.Length == 2 ? 500 : 0);
                NativeWindow.ShowWindow(window, 4); // SW_SHOWNOACTIVATE
            }
            NativeWindow.Wait(wake);
            NativeWindow.Pump();
            if (Volatile.Read(ref invoked) >= 0) decision ??= invoked == 1;
        }
        return decision == true && !token.IsCancellationRequested;
    }

    private string Status => displayed == 100 ? "Verifying and installing…" : $"Downloading…  {displayed}%";

    private void Draw(float panel, float height)
    {
        var hc = SettingsContrast.Read();
        var c = new DrawContext(canvas);
        c.Rectangle(.5f, .5f, Width - 1, c.Height - 1, hc?.Background ?? Navy, hc?.Text ?? Border, cornerRadius: 16);
        Mark(c, 24, 20, 26);
        c.Text(Title, new(61, 20, Width - 90, 26), 14, hc?.Text ?? Cyan, Semibold, Alignment.Left);
        if (height > 0) c.Rectangle(24, panel, Width - 48, height, hc?.Background ?? Panel, hc?.Text ?? Divider, cornerRadius: 10);
        if (operation != null)
        {
            c.Text(Status, new(38, panel + 10, 456, 22), 14, hc?.Text ?? Foreground, Semibold, Alignment.Left);
            c.Rectangle(38, panel + 42, 456, 6, hc?.Text ?? Divider, cornerRadius: 3);
            if (displayed > 0) c.Rectangle(38, panel + 42, 456f * displayed / 100, 6, hc?.Highlight ?? Cyan, cornerRadius: 3);
        }
        foreach (var line in lines)
            c.Text(line.Text, line.Rect, line.Size, hc?.Text ?? (line.Muted ? Muted : Foreground), line.Face, Alignment.Left);
        for (int i = 0; i < buttons.Length; i++)
        {
            bool hot = i == hover || (hover < 0 && i == focus && NativeWindow.GetForegroundWindow() == window);
            var fill = i == 0 ? hot ? Selected : Tile : hot ? new Color(147, 228, 255) : Cyan;
            c.Rectangle(buttons[i], hc == null ? fill : hot ? hc.Highlight : hc.Background,
                hc?.Text ?? (i == 0 ? Border : Cyan), cornerRadius: 8);
            c.Text(labels[i], buttons[i], 14, hc == null ? i == 0 ? Foreground : Navy :
                hot ? hc.HighlightText : hc.Text, Semibold, Alignment.Center);
        }
        renderer.Render(canvas, [c.Finish()]);
    }

    private nint Message(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data)
    {
        switch (message)
        {
            case 0x21: return permission != null ? 3 : 1;
            case 0x7 or 0x8: dirty = true; break;
            case 0x100 when permission == null && ready != 0:
                if (w == 27) decision = false;
                if (w is 9 or 37 or 39) { focus = (focus + 1) % buttons.Length; hover = -1; dirty = true; }
                if (w is 13 or 32 && Environment.TickCount64 >= ready) decision ??= focus == 1;
                return 0;
            case 0x84: return 1;
            case 0xF: NativeWindow.ValidateRect(hwnd, 0); return 0;
            case 0x14: return 1;
            case 0x3D when l == -25: return automation?.Connect(w, l) ?? 0;
            case 0x10 or 0x1F or 0x2E0: decision = false; return 0;
            case 0x2A3: hover = down = -1; dirty = true; return 0;
            case 0x200 or 0x201 or 0x202 when ready != 0:
                NativeWindow.TrackLeave(hwnd);
                PixelPoint point = new((short)l / canvas.Scale, (short)(l >> 16) / canvas.Scale);
                int hit = Array.FindIndex(buttons, b => b.Contains(point));
                if (hover != hit) { hover = hit; dirty = true; }
                if (message == 0x201) down = Environment.TickCount64 >= ready ? hit : -1;
                if (message == 0x202)
                {
                    if (hit >= 0 && hit == down) decision ??= hit == 1;
                    down = -1;
                }
                return 0;
        }
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }
}
