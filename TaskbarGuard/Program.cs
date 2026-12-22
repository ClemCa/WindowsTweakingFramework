using System.Diagnostics;
using static Native;

// Keep the restoration owner independent of the renderer and its process lifetime.
if (!OperatingSystem.IsWindows()) return 1;
if (args is ["--inspect"])
{
    Console.WriteLine($"Explorer bars: {Bars().Count()}, auto-hide: {State() & 1}");
    return 0;
}
if (args is not ["--guard", var pid, var handle, var token] || !Guid.TryParseExact(token, "N", out _))
    return 1;

using var host = Process.GetProcessById(int.Parse(pid));
var window = nint.Parse(handle);
GetWindowThreadProcessId(window, out var owner);
if (owner != host.Id || !IsWindowVisible(window)) return 2;
using var stop = EventWaitHandle.OpenExisting(@"Local\WTF.Stop." + token);
using var single = new Mutex(true, @"Local\WindowsTaskbarFramework.Guard", out bool first);
if (!first || !RegisterHotKey(0, 1, 0x4007, 0x79)) return 3; // Ctrl+Alt+Shift+F10

var restoration = new Restoration();
bool failed = false;
long? hiddenSince = null;
void Suppress(nint hwnd)
{
    if (!IsWindowVisible(hwnd) || !IsBar(hwnd, out var pid)) return;
    restoration.Remember(hwnd, pid);
    ShowWindowAsync(hwnd, 0);
}

void Apply()
{
    var primary = FindWindowExW(0, 0, "Shell_TrayWnd", null);
    if (!IsBar(primary, out _)) return;
    if (restoration.EnableAutoHide(State()) is uint state) SetState(primary, state);
    foreach (var bar in Bars()) Suppress(bar);
}

void OnEvent(nint hook, uint kind, nint hwnd, int obj, int child, uint thread, uint time)
{
    if (obj != 0 || child != 0 || hwnd == 0) return;
    try
    {
        if (hwnd == window && kind is 0x8001 or 0x8003) stop.Set();
        if (kind == 0x8002 && IsBar(hwnd, out _))
        {
            hiddenSince = null;
            Apply();
        }
    }
    catch { failed = true; stop.Set(); }
}

WinEvent callback = OnEvent;
var events = SetWinEventHook(0x8001, 0x8003, 0, callback, 0, 0, 2); // destroy, show, hide; skip self
if (events == 0) return 4;
try
{
    if (!IsBar(FindWindowExW(0, 0, "Shell_TrayWnd", null), out _) || !IsWindowVisible(window)) return 5;
    Apply();
    if ((State() & 1) == 0) return 6;
    nint[] handles = [host.Handle, stop.SafeWaitHandle.DangerousGetHandle()];
    bool ready = false;
    long deadline = Environment.TickCount64 + 3000;
    while (!failed)
    {
        if (!ready)
        {
            // Explorer may show a secondary bar again during the initial layout change.
            if (!IsBar(FindWindowExW(0, 0, "Shell_TrayWnd", null), out _) || Bars().Any(IsWindowVisible))
                hiddenSince = null;
            else if (Environment.TickCount64 - (hiddenSince ??= Environment.TickCount64) >= 100)
            {
                Console.WriteLine("ready");
                Console.Out.Flush();
                ready = true;
            }
        }
        if (!ready && Environment.TickCount64 >= deadline) return 7;
        uint result = MsgWaitForMultipleObjectsEx(2, handles, ready ? uint.MaxValue : 30, 0x04FF, 4);
        if (result < 2) break;
        if (result == uint.MaxValue) return 8;
        for (int i = 0; i < 64 && PeekMessageW(out var msg, 0, 0, 0, 1); i++)
        {
            if (msg.Id is 0x312 or 0x12) return 0;
            DispatchMessageW(ref msg);
        }
    }
    return failed ? 9 : 0;
}
finally
{
    UnhookWinEvent(events);
    GC.KeepAlive(callback);
    var primary = FindWindowExW(0, 0, "Shell_TrayWnd", null);
    restoration.Restore(State, state => { if (IsBar(primary, out _)) SetState(primary, state); },
        hwnd => IsBar(hwnd, out var current) ? current : null, hwnd => ShowWindowAsync(hwnd, 4));
}
