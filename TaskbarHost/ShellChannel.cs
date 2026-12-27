using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Rendering;
using MonitorInfo = WindowsTweakingFramework.Rendering.NativeWindow.MonitorInfo;

internal sealed class ShellChannel(NamedPipeServerStream pipe) : IDisposable
{
    private static string Name(string channel) => $"WindowsTweakingFramework.shell.{channel}";

    [DllImport("kernel32")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("user32")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32")]
    private static extern bool PostMessageW(nint window, uint message, nuint w, nint l);
    [DllImport("user32")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint window, StringBuilder text, int size);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint window, StringBuilder name, int size);

    internal static async Task<ShellChannel> AcceptAsync(string channel)
    {
        var server = new NamedPipeServerStream(Name(channel), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await server.WaitForConnectionAsync(timeout.Token);
            return new(server);
        }
        catch { server.Dispose(); throw; }
    }

    private const int TrayRequest = int.MinValue;
    private const int ActionsRequest = int.MinValue + 1;
    internal bool ActionsKey(nint window, int id, bool enable) =>
        Send(window, (Edge)(enable ? id : -id), ActionsRequest, null).Flags != 0;

    internal void Tray(nint window, nint icon, string tooltip)
    {
        byte[] payload = new byte[8 + 254];
        BitConverter.TryWriteBytes(payload, (long)icon);
        Encoding.Unicode.GetBytes(tooltip.AsSpan(0, Math.Min(127, tooltip.Length)), payload.AsSpan(8));
        Send(window, default, TrayRequest, payload);
    }

    internal MonitorInfo Request(nint window, Edge edge, int pixels) => Send(window, edge, pixels, null);
    private MonitorInfo Send(nint window, Edge edge, int pixels, byte[]? extra)
    {
        lock (pipe)
        {
            Span<byte> request = stackalloc byte[16];
            BitConverter.TryWriteBytes(request, (long)window);
            BitConverter.TryWriteBytes(request[8..], (int)edge);
            BitConverter.TryWriteBytes(request[12..], pixels);
            pipe.Write(request);
            if (extra != null) pipe.Write(extra);
            MonitorInfo info = default;
            pipe.ReadExactly(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref info, 1)));
            if (info.Size == -1) throw new IOException("Shell request failed. See supervisor log.");
            return info;
        }
    }

    internal static async Task ServeAsync(string channel, int pid, CancellationToken token)
    {
        using var client = new NamedPipeClientStream(".", Name(channel), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
        await client.ConnectAsync(10000, token);
        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint owner) || owner != pid)
            throw new UnauthorizedAccessException("Unexpected shell channel owner.");
        await Task.Factory.StartNew(() => Pump(client, pid, token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static void Pump(Stream stream, int pid, CancellationToken token)
    {
        NativeWindow.EnablePerMonitorDpi();
        using var trayHook = new ExplorerTrayHook();
        using var explorer = ExplorerIntegration.Start(trayHook);
        using var wake = new AutoResetEvent(false);
        Dictionary<nint, (Edge Edge, AppBar Bar)> bars = [];
        Dictionary<nint, IDisposable> holds = [];
        HashSet<nint> icons = [];
        using var actions = new ActionsShortcut(pid);
        byte[] request = new byte[16];
        try
        {
            while (true)
            {
                var read = stream.ReadExactlyAsync(request, token).AsTask();
                _ = read.ContinueWith(_ => wake.Set(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                while (!read.IsCompleted)
                {
                    NativeWindow.Wait(wake);
                    NativeWindow.Pump();
                }
                read.GetAwaiter().GetResult();
                NativeWindow.Pump();
                MonitorInfo result;
                try
                {
                    result = Apply(checked((nint)BitConverter.ToInt64(request)), (Edge)BitConverter.ToInt32(request, 8),
                        BitConverter.ToInt32(request, 12));
                }
                catch (Exception e)
                {
                    Program.Log("shell", e.Message);
                    result = new() { Size = -1 };
                }
                stream.WriteAsync(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref result, 1)).ToArray(), token)
                    .AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            foreach (var window in icons) TrayMenu.Register(window, 0, "");
            foreach (var hold in holds.Values) hold.Dispose();
            foreach (var item in bars.Values) item.Bar.Dispose();
        }

        MonitorInfo Apply(nint window, Edge edge, int pixels)
        {
            if (pixels == ActionsRequest)
                return new() { Flags = actions.Change(window, (int)edge) ? 1 : 0 };
            if (pixels == TrayRequest)
            {
                var payload = new byte[8 + 254];
                stream.ReadExactlyAsync(payload, token).AsTask().GetAwaiter().GetResult();
                if (!Owned()) throw new InvalidDataException("Invalid tray owner.");
                nint icon = checked((nint)BitConverter.ToInt64(payload));
                string tip = Encoding.Unicode.GetString(payload, 8, 254).TrimEnd('\0');
                if (icon == 0) icons.Remove(window);
                else icons.Add(window);
                if (!TrayMenu.Register(window, icon, tip) && icon != 0) Program.Log("tray", "Explorer rejected the icon.");
                return default;
            }
            if (pixels == -1 && window == 0) return new() { Flags = AppBar.ReadAutoHide() ? 1 : 0 };
            if (pixels is ExplorerTaskbar.HoldVisible or ExplorerTaskbar.ReleaseVisible)
            {
                if (holds.Remove(window, out var previous)) previous.Dispose();
                if (pixels == ExplorerTaskbar.HoldVisible && edge == Edge.Bottom && explorer != null &&
                    Owned() && IsActiveBar(window) &&
                    explorer.TryKeepVisible(NativeWindow.MonitorFromWindow(window, 0)) is { } hold)
                    holds.Add(window, hold);
                return default;
            }
            if (!Enum.IsDefined(edge) || pixels < 0 || !Owned()) throw new InvalidDataException("Invalid appbar request.");
            if (pixels == 0)
            {
                if (bars.Remove(window, out var item)) item.Bar.Dispose();
                return default;
            }
            var monitor = NativeWindow.Monitor(window).Info;
            if (pixels > (edge is Edge.Left or Edge.Right ? monitor.Right - monitor.Left : monitor.Bottom - monitor.Top))
                throw new InvalidDataException("Appbar exceeds monitor.");
            if (!bars.TryGetValue(window, out var entry))
            {
                entry = (edge, new AppBar(edge, monitor, () =>
                {
                    if (Owned()) PostMessageW(window, AppBar.Callback, 1, 0);
                }));
                bars.Add(window, entry);
            }
            if (entry.Edge != edge) throw new InvalidDataException("Appbar edge changed.");
            return entry.Bar.Arrange(monitor, pixels);
            bool Owned() => GetWindowThreadProcessId(window, out uint owner) != 0 && owner == pid;
        }
    }

    private static bool IsActiveBar(nint window)
    {
        if (!IsWindowVisible(window) || (NativeWindow.UnderPointer() != window && GetForegroundWindow() != window))
            return false;
        var text = new StringBuilder(32);
        return GetClassNameW(window, text, text.Capacity) != 0 &&
            text.ToString().Equals("Static", StringComparison.OrdinalIgnoreCase) &&
            GetWindowTextW(window, text, text.Capacity) != 0 && text.ToString() == "WindowsTweakingFramework";
    }

    public void Dispose() => pipe.Dispose();

    // Windows can suppress low-integrity hotkeys while a normal desktop app has focus.
    // Expose only the actions key, and independently verify hover even if the runtime stalls.
    private sealed class ActionsShortcut : IDisposable
    {
        private readonly int pid;
        private readonly NativeWindow.Procedure callback;
        private readonly nint receiver;
        private nint bar;
        private int id;

        internal ActionsShortcut(int pid)
        {
            this.pid = pid;
            callback = Message;
            receiver = NativeWindow.Create(0, 0, callback);
        }

        private bool Active(nint window) =>
            GetWindowThreadProcessId(window, out uint owner) != 0 && owner == pid && IsActiveBar(window);

        internal bool Change(nint window, int request)
        {
            if (request < 0)
            {
                if (window == bar && request == -id) Release();
                return false;
            }
            if (request is < 1 or > 0xbfff || !Active(window)) return false;
            if (bar != 0 && Active(bar)) return false;
            Release();
            if (!RegisterHotKey(receiver, 1, 0x4000, (uint)Key.A)) return false;
            bar = window;
            id = request;
            if (SetTimer(receiver, 1, 100, 0) == 0) Release();
            return bar != 0;
        }

        private nint Message(nint hwnd, uint message, nuint w, nint l, nuint subclass, nuint data)
        {
            if (message is 0x113 or 0x312 && bar != 0)
            {
                if (!Active(bar)) Release();
                else if (message == 0x312)
                {
                    AllowSetForegroundWindow((uint)pid);
                    PostMessageW(bar, message, (nuint)id, l);
                }
                return 0;
            }
            return NativeWindow.DefSubclassProc(hwnd, message, w, l);
        }

        private void Release()
        {
            if (bar == 0) return;
            KillTimer(receiver, 1);
            UnregisterHotKey(receiver, 1);
            bar = 0;
        }

        public void Dispose()
        {
            Release();
            NativeWindow.DestroyWindow(receiver);
        }

        [DllImport("user32")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
        [DllImport("user32")] private static extern bool UnregisterHotKey(nint hwnd, int id);
        [DllImport("user32")] private static extern bool AllowSetForegroundWindow(uint pid);
        [DllImport("user32")] private static extern nuint SetTimer(nint hwnd, nuint id, uint ms, nint callback);
        [DllImport("user32")] private static extern bool KillTimer(nint hwnd, nuint id);
    }
}
