using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Rendering;
using static WindowsTweakingFramework.Rendering.Chrome;

// Keep consent in the registering process. Never forward a decision from the plugin runtime.
internal sealed class PermissionDialog
{
    private const int Width = 532;
    private const string Title = "Windows Tweaking Framework";
    private readonly AutoResetEvent wake = new(false);
    private readonly List<(string Text, PixelRect Rect, int Size, Typeface? Face, bool Muted)> lines = [];
    private readonly PixelRect[] buttons = new PixelRect[2];
    private readonly string[] labels = ["Do not run", "Allow"];
    private nint window;
    private BarRenderer renderer = null!;
    private DrawChain canvas = null!;
    private SettingsAutomation? automation;
    private int hover = -1, down = -1;
    private long ready;
    private bool? decision;
    private int invoked = -1;
    private bool dirty = true;

    internal static bool Allow(string name, string identity, string publisher, string source, string hash)
    {
        var dialog = new PermissionDialog();
        NativeWindow.Procedure callback = dialog.Message;
        try
        {
            return dialog.Show(callback, name, identity, publisher, source, hash);
        }
        finally
        {
            dialog.automation?.Disconnect();
            dialog.renderer?.Dispose();
            if (dialog.window != 0) NativeWindow.DestroyWindow(dialog.window);
            dialog.wake.Dispose();
            GC.KeepAlive(callback);
        }
    }

    private bool Show(NativeWindow.Procedure callback, string name, string identity, string publisher, string source, string hash)
    {
        // NOACTIVATE | NOREDIRECTIONBITMAP | TOOLWINDOW | TOPMOST
        window = NativeWindow.CreateWindowExW(0x08200088, "STATIC", Title, 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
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
        Paragraph(name, 22, 30, 24, Semibold);
        Paragraph(identity, 13, 21, 24, muted: true);
        y += 14;
        Paragraph("Allow desktop access?", 16, 25, 24, Semibold);
        Paragraph("This build can read and change your files, manage windows, register global shortcuts and launch programs. It runs with your account’s permissions, without administrator access.", 14, 21, 24);
        float panel = y + 16;
        y = panel + 11;
        Paragraph($"Publisher: {publisher}", 13, 20, 38, Semibold);
        Paragraph(source, 12, 18, 38, muted: true);
        y += 7;
        Paragraph("SHA-256", 12, 17, 38, Semibold);
        Paragraph(hash, 12, 18, 38, new("Consolas"), muted: true);
        y += 13;
        float panelHeight = y - panel;
        buttons[0] = new(24, y + 18, 236, 38);
        buttons[1] = new(272, y + 18, 236, 38);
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
            if (!invoke || id is not (0 or 1) || ready == 0 || Environment.TickCount64 < ready) return;
            Interlocked.CompareExchange(ref invoked, id, -1);
            try { wake.Set(); } catch (ObjectDisposedException) { }
        }, Title);
        automation.Update([..lines.Select((line,i) => new AutomationElement.Info(i+2,line.Text,Bounds(line.Rect),false,false)),
            new(0,labels[0],Bounds(buttons[0]),true,false), new(1,labels[1],Bounds(buttons[1]),true,false)]);
        while (decision == null)
        {
            if (dirty)
            {
                Draw(panel, panelHeight);
                dirty = false;
            }
            if (ready == 0)
            {
                ready = Environment.TickCount64 + 500;
                NativeWindow.ShowWindow(window, 4); // SW_SHOWNOACTIVATE
            }
            NativeWindow.Wait(wake);
            NativeWindow.Pump();
            if (Volatile.Read(ref invoked) >= 0) decision ??= invoked == 1;
        }
        return decision == true;
    }

    private void Draw(float panel, float height)
    {
        var hc = SettingsContrast.Read();
        var c = new DrawContext(canvas);
        c.Rectangle(.5f, .5f, Width - 1, c.Height - 1, hc?.Background ?? Navy, hc?.Text ?? Border, cornerRadius: 16);
        Mark(c, 24, 20, 26);
        c.Text(Title, new(61, 20, Width - 90, 26), 14, hc?.Text ?? Cyan, Semibold, Alignment.Left);
        c.Rectangle(24, panel, Width - 48, height, hc?.Background ?? Panel, hc?.Text ?? Divider, cornerRadius: 10);
        foreach (var line in lines)
            c.Text(line.Text, line.Rect, line.Size, hc?.Text ?? (line.Muted ? Muted : Foreground), line.Face, Alignment.Left);
        for (int i = 0; i < 2; i++)
        {
            bool hot = i == hover;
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
            case 0x21: return 3; // MA_NOACTIVATE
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
