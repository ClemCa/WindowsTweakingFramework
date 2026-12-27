using System.Diagnostics;
using System.Runtime.InteropServices;
using WindowsTweakingFramework;
using WindowsTweakingFramework.BuiltIn;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework.Rendering;
using WindowsTweakingFramework.Windows;
using Automation = System.Windows.Automation;

if (args is ["--caption-window"])
{
    CaptionCheck.RunWindow();
    return;
}
if (args is ["--check-captions"])
{
    await CaptionCheck.Run();
    return;
}

if (args is ["--verify-live"])
{
    var before = Native.Bars().ToArray();
    uint state = Native.State();
    if (before.Length == 0 || !before.All(Native.IsWindowVisible))
        throw new InvalidOperationException("Expected visible Explorer taskbars before starting.");
    Console.WriteLine($"Explorer: {before.Length} bars, auto-hide {state & 1}");
    foreach (var mode in new[] { "normal", "abrupt" })
    {
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--child {mode}")
            { UseShellExecute = false })!;
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: false); // Leave the guard alive.
            if (!SpinWait.SpinUntil(() => before.All(Native.IsWindowVisible) && Native.State() == state, 5000))
                throw new InvalidOperationException("Explorer restoration failed.");
        }
        if (child.ExitCode != (mode == "abrupt" ? 42 : 0)) throw new Exception($"Child failed: {child.ExitCode}");
        Console.WriteLine($"{mode}: original visibility and appbar state restored");
    }
    return;
}
bool isolated = args is ["--check-accessibility"];
bool speech = args is ["--check-narrator"];
bool focusOnly = speech || args is ["--check-focus"];
bool watchShell = args is ["--watch-shell"];
bool uiOnly = args is ["--check-ui"];
if (!isolated && !uiOnly && !focusOnly && !watchShell && args is not ["--child", "normal" or "abrupt"])
{
    Console.WriteLine("--check-ui checks taskbars and Settings on the current displays without hiding Explorer.");
    Console.WriteLine("--check-captions verifies window tracking and counts desktop scans during title changes.");
    Console.WriteLine("--check-accessibility checks UI Automation on hidden windows.");
    Console.WriteLine("--check-focus temporarily gives keyboard focus to a test taskbar.");
    Console.WriteLine("--check-narrator pauses on focused controls for a running screen reader.");
    Console.WriteLine("--watch-shell hides Explorer and waits for an external shell restart.");
    Console.WriteLine("--verify-live temporarily hides Explorer and opens Settings on each display.");
    return;
}

static void Fail(Exception error) => throw new InvalidOperationException("Live desktop failure", error);
await using var host = await WindowsHost.StartAsync(screen => screen.InvokeAsync(() =>
{
    screen.ReportFailure = (_, error) => Fail(error);
    var manager = new PluginManager(screen, screen.ReportFailure);
    screen.Stopping += manager.Shutdown;
    if (!isolated && !focusOnly)
    {
        manager.Register(new(typeof(TaskbarPlugin)));
        manager.Load(Taskbar.Id);
    }
    manager.Register(new(typeof(Probe)));
    manager.Load("probe");
}));
var primary = host.Screens.Single(s => s.Display!.Primary);
if (focusOnly)
{
    await CheckBar(host.Screens.Single(s => s.Display!.Id == DesktopNative.Displays()[DesktopNative.PointerMonitor()].Id), show: true, speech: speech);
    return;
}
if (isolated)
{
    await CheckBar(primary);
    await PaletteCheck.Run(primary);
    int count = 0;
    foreach (var palette in new[] {
        new SettingsContrast(Colors.White, Colors.Black, new(0, 0, 128), Colors.White),
        new SettingsContrast(Colors.Black, Colors.White, new(255, 255, 0), Colors.Black) })
    {
        var window = new SettingsWindow(primary, Fail) { ReadContrast = () => palette };
        await primary.InvokeAsync(() => window.Open(show: false));
        try
        {
            if (Native.IsWindowVisible(window.Handle)) throw new Exception("Expected a hidden Settings window.");
            var root = Automation.AutomationElement.FromHandle(window.Handle);
            var rootId = root.GetRuntimeId();
            var counter = root.FindFirst(Automation.TreeScope.Children,
                new Automation.PropertyCondition(Automation.AutomationElement.NameProperty, $"Count {count}"))
                ?? throw new Exception("Missing counter.");
            string expected = $"Count {++count}";
            var focused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var renamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Automation.Automation.AddAutomationFocusChangedEventHandler((sender, _) =>
            {
                if (counter.Equals(sender)) focused.TrySetResult();
            });
            Automation.Automation.AddAutomationPropertyChangedEventHandler(counter, Automation.TreeScope.Element,
                (_, e) => { if (Equals(e.NewValue, expected)) renamed.TrySetResult(); },
                Automation.AutomationElement.NameProperty);
            Automation.Automation.AddStructureChangedEventHandler(root, Automation.TreeScope.Element,
                (_, e) =>
                {
                    if (e.StructureChangeType == Automation.StructureChangeType.ChildrenInvalidated &&
                        rootId.SequenceEqual(e.GetRuntimeId())) changed.TrySetResult();
                });
            SendMessageW(window.Handle, 0x100, 9, 0);
            await Check(focused, "focus");
            SendMessageW(window.Handle, 0x100, 93, 0);
            await primary.InvokeAsync(() => { });
            if (Probe.Menus != count) throw new Exception("Settings context menu key failed.");
            SendMessageW(window.Handle, 0x100, 13, 0);
            await Check(renamed, "name");
            SendMessageW(window.Handle, 0x100, 40, 0);
            await Check(changed, "structure");
            if (root.FindFirst(Automation.TreeScope.Children,
                new Automation.PropertyCondition(Automation.AutomationElement.NameProperty, "Remove item")) == null)
                throw new Exception("Missing second page.");
            Console.WriteLine($"Hidden Settings ({palette.Background}): focus, name and structure events passed.");
        }
        finally
        {
            Automation.Automation.RemoveAllEventHandlers();
            await primary.InvokeAsync(window.Dispose);
        }
    }
    return;

    static async Task Check(TaskCompletionSource completion, string name)
    {
        try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
        catch (TimeoutException) { throw new Exception($"Missing UI Automation {name} event."); }
    }
}
foreach (var screen in host.Screens)
{
    // Registration, visibility evaluation and first presentation are separate screen turns.
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (!await screen.InvokeAsync(() => screen.Windows.Count == 1 && Native.IsWindowVisible(screen.Windows[0].Handle)))
        await Task.Delay(20, timeout.Token);
    await screen.InvokeAsync(() =>
    {
        var d = screen.Display!;
        var bar = screen.Windows.Single().Handle;
        var (monitor, scale) = NativeWindow.Monitor(bar);
        Console.WriteLine($"{d.Id} {d.Width}x{d.Height} at {d.X},{d.Y} display scale {d.Scale}, bar scale {scale}");
        if (!Native.IsWindowVisible(bar) || monitor.Left != d.X || monitor.Top != d.Y || scale != d.Scale ||
            !AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(bar), -4))
        {
            GetWindowRect(bar, out var actual);
            throw new Exception($"Bar monitor or DPI mismatch at {monitor.Left},{monitor.Top}: {actual}, PMv2 {AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(bar), -4)}");
        }
        if (!GetWindowRect(bar, out var rect) || rect.Left != monitor.WorkLeft || rect.Right != monitor.WorkRight ||
            rect.Bottom > monitor.Bottom || rect.Top < monitor.Top ||
            (rect.Bottom - rect.Top != 1 && rect.Bottom - rect.Top != Math.Round(40 * scale) &&
             rect.Bottom - rect.Top != Math.Round(36 * scale)))
            throw new Exception($"Bar bounds: {rect}");
    });
    if (watchShell || (!uiOnly && args[1] != "normal")) continue;
    var settings = new SettingsWindow(screen, Fail);
    await screen.InvokeAsync(() => settings.Open());
    try
    {
        var rect = await screen.InvokeAsync(() =>
        {
            var d = screen.Display!;
            var (info, scale) = NativeWindow.Monitor(settings.Handle);
            if (scale != d.Scale || info.Left != d.X || info.Top != d.Y || !GetWindowRect(settings.Handle, out var r)
                || r.Left < info.WorkLeft || r.Top < info.WorkTop || r.Right > info.WorkRight || r.Bottom > info.WorkBottom
                || r.Right - r.Left != Math.Min((int)(760 * scale), info.WorkRight - info.WorkLeft - 16)
                || r.Bottom - r.Top != Math.Min((int)(500 * scale), info.WorkBottom - info.WorkTop - 16))
                throw new Exception("Settings monitor, scale or placement mismatch.");
            // FromPoint hits the topmost process. Windows may deny foreground activation
            // to a test launched by an unattended terminal.
            NativeWindow.Place(settings.Handle, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            return r;
        });
        var root = Automation.AutomationElement.FromHandle(settings.Handle);
        var children = root.FindAll(Automation.TreeScope.Children, Automation.Condition.TrueCondition)
            .Cast<Automation.AutomationElement>().ToArray();
        Console.WriteLine($"Settings UIA: {string.Join(", ", children.Select(c => c.Current.Name))}");
        if (!children.Any(c => c.Current.Name == "Taskbar height") ||
            !children.Any(c => c.Current.Name is "Compact" or "Standard" &&
                c.TryGetCurrentPattern(Automation.InvokePattern.Pattern, out _)))
            throw new Exception("Settings controls missing from UI Automation.");
        var counter = children.Single(c => c.Current.Name == "Count 0");
        var bounds = counter.Current.BoundingRectangle;
        double scale = screen.Display!.Scale;
        if (Math.Abs(bounds.Height - 56 * scale) > 1 || Math.Abs(bounds.Top - rect.Top - 128 * scale) > 1 ||
            Math.Abs(bounds.Left - rect.Left - 240 * scale) > 1 || bounds.Right > rect.Right)
            throw new Exception($"Counter bounds {bounds} in {rect} at {scale}");
        if (!counter.Current.IsKeyboardFocusable || counter.Current.ControlType != Automation.ControlType.Button)
            throw new Exception("Counter role or focusability mismatch.");
        var center = new System.Windows.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var hit = Automation.AutomationElement.FromPoint(center).Current;
        if (hit.Name != "Count 0")
            throw new Exception($"UI Automation hit {hit.ControlType.ProgrammaticName} (own window: {hit.ProcessId == Environment.ProcessId}) at {center}, expected {bounds} in {rect}.");
        async Task Input(uint message, nuint key = 0, nint point = 0)
        {
            await screen.InvokeAsync(() => SendMessageW(settings.Handle, message, key, point));
            await screen.InvokeAsync(() => { });
            await screen.InvokeAsync(() => { });
        }
        ((Automation.InvokePattern)counter.GetCurrentPattern(Automation.InvokePattern.Pattern)).Invoke();
        await screen.InvokeAsync(() => { });
        await screen.InvokeAsync(() => { });
        if (counter.Current.Name != "Count 1") throw new Exception($"Stale automation name: {counter.Current.Name}");
        if (!counter.Current.HasKeyboardFocus) throw new Exception("Missing automation focus after Invoke.");
        await Input(0x100, 13);
        await Input(0x100, 32);
        if (counter.Current.Name != "Count 3") throw new Exception("Enter/Space failed.");
        nint point = ((int)(center.Y - rect.Top) << 16) | (int)(center.X - rect.Left);
        await Input(0x201, 1, point);
        await Input(0x202, 0, point);
        if (counter.Current.Name != "Count 4") throw new Exception("Mouse hit testing disagrees with automation bounds.");
        await Input(0x100, 9);
        await Input(0x100, 9);
        if (!counter.Current.HasKeyboardFocus) throw new Exception("Tab focus mismatch.");
        await Input(0x100, 9);
        if (!children.Single(c => c.Current.Name == "Close").Current.HasKeyboardFocus ||
            counter.Current.HasKeyboardFocus) throw new Exception("Close button focus mismatch.");
        await Input(0x100, 40);
        Automation.AutomationElement? Named(string name) => root.FindFirst(Automation.TreeScope.Children,
            new Automation.PropertyCondition(Automation.AutomationElement.NameProperty, name));
        if (Named("Remove item") == null || Named("Count 4") != null) throw new Exception("Page navigation or icon label failed.");
        await Input(0x100, 34);
        if (Named("Last row") == null || Named("Remove item") != null) throw new Exception("Accessibility tree did not scroll.");
        await Input(0x100, 33);
        await Input(0x100, 38);
        if (Named("Count 4") == null) throw new Exception("Failed to return to the first page.");
        Console.WriteLine($"Verified physical bounds, UIA hit testing, invocation, mouse, keyboard, pages and scrolling at {scale:P0}");
        if (screen.Display.Primary) await Input(0x100, 27);
        else
        {
            Named("Close")!.SetFocus();
            await screen.InvokeAsync(() => { });
            await screen.InvokeAsync(() => { });
            if (Named("Close")?.Current.HasKeyboardFocus != true) throw new Exception("UIA SetFocus failed.");
            await Input(0x100, 13);
        }
        await screen.InvokeAsync(() =>
        {
            if (Native.IsWindowVisible(settings.Handle)) throw new Exception("Keyboard close failed.");
        });
    }
    finally { await screen.InvokeAsync(settings.Dispose); }
}
if (uiOnly) return;
await using var session = await primary.InvokeAsync(() =>
    ExplorerTaskbar.HideAsync(primary.Windows.Single())).Unwrap();
for (int i = 0; i <= 10; i++)
{
    if (i > 0) await Task.Delay(50);
    if (!ExplorerTaskbar.IsReplaced || Native.Bars().Any(Native.IsWindowVisible))
        throw new Exception($"Explorer was visible {i * 50} ms after guard readiness.");
}
Console.WriteLine("Guard ready; Explorer hidden.");
if (watchShell)
{
    var before = Native.Bars().ToHashSet();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
    int stable = 0;
    while (stable < 40)
    {
        await Task.Delay(50, deadline.Token);
        var bars = Native.Bars().ToArray();
        stable = bars.Length == host.Screens.Count() && bars.All(b => !before.Contains(b) && !Native.IsWindowVisible(b))
            && ExplorerTaskbar.IsReplaced ? stable + 1 : 0;
    }
    Console.WriteLine("Replacement survived Explorer restart.");
    return;
}
if (args[1] == "abrupt") Environment.Exit(42);

[DllImport("user32")]
static extern nint SendMessageW(nint hwnd, uint message, nuint w, nint l);

[DllImport("user32")]
static extern bool PostMessageW(nint hwnd, uint message, nuint w, nint l);

static async Task CheckBar(ScreenThread screen, bool show = false, bool speech = false)
{
    int clicks = 0, menus = 0;
    var (bar, widget) = await screen.InvokeAsync(() =>
    {
        var bar = new BarWindow(screen, Edge.Top, 40, autoHide: true);
        void OpenMenu()
        {
            if (!show) { menus++; return; }
            // Deliver navigation only to this popup's owner, inside TrackPopupMenuEx.
            PostMessageW(bar.Handle, 0x100, 40, 0);
            PostMessageW(bar.Handle, 0x100, 13, 0);
            using var timeout = new System.Threading.Timer(_ => PostMessageW(bar.Handle, 0x1F, 0, 0),
                null, 3000, Timeout.Infinite);
            screen.OpenMenu(bar.Handle, () => NativeMenu.Open(bar.Handle, Edge.Top, 96, 0,
                [new LauncherEntry("Select", () => menus++)]));
        }
        var widget = new Widget(_ => UI.Row(
            UI.Button(UI.Text("First"), () => clicks++).Width(96),
            UI.Button(UI.Text("Second"), () => clicks += 10).ContextMenu(OpenMenu).Width(96)
        ).Size(UI.Fill), (text, size) => bar.MeasureText(text, size));
        bar.Add(widget, root => root);
        bar.Show(show);
        return (bar, widget);
    });
    try
    {
        var previous = DesktopNative.GetForegroundWindow();
        await screen.InvokeAsync(() => { });
        var root = Automation.AutomationElement.FromHandle(bar.Handle);
        async Task FocusBar()
        {
            // Windows grants foreground activation to the process with recent input.
            // Simulate that condition in this visible test without moving the pointer.
            if (show) mouse_event(1, 0, 0, 0, 0);
            var reveal = root.FindFirst(Automation.TreeScope.Children,
                new Automation.PropertyCondition(Automation.AutomationElement.NameProperty, "Show taskbar"));
            (reveal ?? Find("First")).SetFocus();
            if (!show) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (DesktopNative.GetForegroundWindow() != bar.Handle && !timeout.IsCancellationRequested)
                await Task.Delay(20);
            if (DesktopNative.GetForegroundWindow() != bar.Handle) throw new Exception("Foreground activation denied.");
        }
        await FocusBar();
        await screen.InvokeAsync(() => { });
        if (Native.IsWindowVisible(bar.Handle) != show) throw new Exception("Incorrect test bar visibility.");
        if (show && DesktopNative.GetForegroundWindow() != bar.Handle) throw new Exception("Foreground activation denied.");
        Automation.AutomationElement Find(string name) => root.FindFirst(Automation.TreeScope.Children,
            new Automation.PropertyCondition(Automation.AutomationElement.NameProperty, name))
            ?? throw new Exception($"Missing taskbar control {name}: {bar.LastError}");
        using (var deadline = new CancellationTokenSource(2000))
        {
            while (root.FindFirst(Automation.TreeScope.Children,
                       new Automation.PropertyCondition(Automation.AutomationElement.NameProperty, "First")) == null &&
                   !deadline.IsCancellationRequested) await Task.Delay(20);
        }
        if (!Find("First").Current.HasKeyboardFocus) throw new Exception("Missing taskbar focus.");
        if (speech) { Console.WriteLine("Focused First"); await Task.Delay(4500); }
        foreach (nuint key in new nuint[] { 13, 9, 93, 32 })
        {
            SendMessageW(bar.Handle, 0x100, key, 0);
            if (speech && key == 9) { Console.WriteLine("Focused Second"); await Task.Delay(4000); }
        }
        await screen.InvokeAsync(() => { });
        var second = Find("Second");
        if (!second.Current.HasKeyboardFocus || second.Current.BoundingRectangle.IsEmpty)
            throw new Exception("Missing second taskbar focus or bounds.");
        ((Automation.InvokePattern)second.GetCurrentPattern(Automation.InvokePattern.Pattern)).Invoke();
        await screen.InvokeAsync(() => { });
        if (clicks != 21 || menus != 1) throw new Exception($"Taskbar clicks={clicks}, menus={menus}.");
        SendMessageW(bar.Handle, 0x100, 27, 0);
        await screen.InvokeAsync(() => { });
        if (show && previous != 0 && DesktopNative.GetForegroundWindow() != previous)
            throw new Exception("Previous foreground window was not restored.");
        if (show) mouse_event(1, 0, 0, 0, 0);
        const int blank = (10 << 16) | 500;
        await screen.InvokeAsync(() =>
        {
            SendMessageW(bar.Handle, 0x200, 0, blank);
            SendMessageW(bar.Handle, 0x201, 1, blank);
            SendMessageW(bar.Handle, 0x202, 0, blank);
            SendMessageW(bar.Handle, 0x2A3, 0, 0);
        });
        await screen.InvokeAsync(() => { });
        if (!await screen.InvokeAsync(() => screen.PinnedDepth.ContainsKey(Edge.Top)) ||
            show && DesktopNative.GetForegroundWindow() != bar.Handle ||
            Find("First").Current.HasKeyboardFocus || clicks != 21)
            throw new Exception("Background click did not select the row independently of its buttons.");
        SendMessageW(bar.Handle, 0x100, 27, 0);
        await screen.InvokeAsync(() => { });
        if (await screen.InvokeAsync(() => screen.PinnedDepth.ContainsKey(Edge.Top)) ||
            show && previous != 0 && DesktopNative.GetForegroundWindow() != previous)
            throw new Exception("Escape did not release background selection.");
        Console.WriteLine($"Taskbar (visible={show}): keyboard, context menu, focus, bounds and UIA invocation passed.");
        if (show)
        {
            await FocusBar();
            try { await PaletteCheck.Run(screen, bar.Handle); }
            finally { if (previous != 0) await screen.InvokeAsync(() => SetForegroundWindow(previous)); }
        }
    }
    finally { await screen.InvokeAsync(() => { bar.Dispose(); widget.Dispose(); }); }
}

[DllImport("user32")]
static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);

[DllImport("user32")]
static extern bool SetForegroundWindow(nint hwnd);

[DllImport("user32")]
static extern bool GetWindowRect(nint hwnd, out WindowRect rect);

[DllImport("user32")]
static extern nint GetWindowDpiAwarenessContext(nint hwnd);
[DllImport("user32")]
static extern bool AreDpiAwarenessContextsEqual(nint first, nint second);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct WindowRect(int Left, int Top, int Right, int Bottom);

[Plugin("probe")]
public sealed class Probe : Plugin
{
    internal static int Menus;
    public override void Initialize()
    {
        var count = UI.Signal(0);
        SettingsPage(Taskbar.Id).Widget("probe",
            UI.Button(UI.Text(() => $"Count {count.Value}"), () => count.Value++).ContextMenu(() => Menus++).Size(UI.Fill));
        var page = SettingsPage("test", "Test");
        page.Widget("remove", UI.Button(UI.Text("×"), () => { }).Size(UI.Fill).Label("Remove item"));
        for (int i = 0; i < 10; i++) page.Widget($"row{i}", UI.Text($"Row {i}"));
        page.Widget("last", UI.Text("Last row"));
    }
}
