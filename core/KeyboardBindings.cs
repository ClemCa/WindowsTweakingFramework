using System.Runtime.InteropServices;

namespace WindowsTweakingFramework;

[Flags]
public enum Modifiers { None = 0, Alt = 1, Ctrl = 2, Shift = 4, Win = 8 }

/// <summary>Windows virtual keys. Other virtual-key codes can be cast to Key.</summary>
public enum Key
{
    Backspace = 8, Tab = 9, Enter = 13, Escape = 27, Space = 32,
    PageUp, PageDown, End, Home, Left, Up, Right, Down, Insert = 45, Delete,
    D0 = 48, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    A = 65, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    Numpad0 = 96, Numpad1, Numpad2, Numpad3, Numpad4, Numpad5, Numpad6, Numpad7, Numpad8, Numpad9,
    F1 = 112, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12
}

public readonly record struct KeyEvent(Key Key, Modifiers Modifiers, bool IsDown, bool IsRepeat);

public sealed class Hotkey : IDisposable
{
    internal Hotkey(Action remove) => this.remove = remove;
    private Action? remove;
    public bool IsRegistered { get; internal set; }
    public void Dispose()
    {
        remove?.Invoke();
        remove = null;
    }
}

/// <summary>Registrations belong to the owning UI thread.</summary>
public sealed class KeyboardBindings
{
    internal KeyboardBindings(bool bar = false) => this.bar = bar;
    private readonly bool bar;
    private readonly Dictionary<int, (Key Key, Modifiers Mods, Action Press, Hotkey Token)> shortcuts = [];
    private readonly List<Action<KeyEvent>> listeners = [];
    private nint window;
    private int next;
    internal static Func<nint, int, bool, bool>? ActionsBroker;

    private bool Bind(nint window, int id, Key key, Modifiers mods, bool enable)
    {
        if (bar && key == Key.A && mods == Modifiers.None && ActionsBroker is { } broker)
            return broker(window, id, enable);
        return enable ? RegisterHotKey(window, id, mods | NoRepeat, key) : UnregisterHotKey(window, id);
    }

    public Hotkey Hotkey(Key key, Action press, Modifiers modifiers = Modifiers.None)
    {
        ArgumentNullException.ThrowIfNull(press);
        if ((int)key is < 1 or > 254) throw new ArgumentOutOfRangeException(nameof(key));
        if ((uint)modifiers > 15) throw new ArgumentOutOfRangeException(nameof(modifiers));
        if (shortcuts.Count >= 0xbfff) throw new InvalidOperationException("Too many shortcuts.");
        do { next = next % 0xbfff + 1; } while (shortcuts.ContainsKey(next));
        int id = next;
        var token = new Hotkey(() =>
        {
            if (shortcuts.Remove(id, out var binding) && binding.Token.IsRegistered)
            {
                Bind(window, id, binding.Key, binding.Mods, false);
                binding.Token.IsRegistered = false;
            }
        });
        shortcuts.Add(id, (key, modifiers, press, token));
        if (window != 0) token.IsRegistered = Bind(window, id, key, modifiers, true);
        return token;
    }

    /// <summary>Observe key transitions in focused windows without consuming them.</summary>
    public IDisposable Listen(Action<KeyEvent> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        listeners.Add(listener);
        return new Subscription(() => listeners.Remove(listener));
    }

    internal sealed class Subscription(Action release) : IDisposable
    {
        private Action? cleanup = release;
        public void Dispose() => Interlocked.Exchange(ref cleanup, null)?.Invoke();
    }

    internal void Activate(nint handle, bool retry = false)
    {
        if (window == handle && !retry) return;
        foreach (var (id, binding) in shortcuts)
        {
            if (window == handle && binding.Token.IsRegistered) continue;
            if (binding.Token.IsRegistered) Bind(window, id, binding.Key, binding.Mods, false);
            binding.Token.IsRegistered = handle != 0 && Bind(handle, id, binding.Key, binding.Mods, true);
        }
        window = handle;
    }

    internal void Press(int id)
    {
        if (shortcuts.TryGetValue(id, out var binding) && binding.Token.IsRegistered) binding.Press();
    }

    internal void Observe(uint message, int key, nint flags)
    {
        if (listeners.Count == 0 || message is not (0x100 or 0x101 or 0x104 or 0x105)) return;
        bool down = message is 0x100 or 0x104;
        var mods = Modifiers.None;
        if (GetKeyState(16) < 0) mods |= Modifiers.Shift;
        if (GetKeyState(17) < 0) mods |= Modifiers.Ctrl;
        if (GetKeyState(18) < 0) mods |= Modifiers.Alt;
        if (GetKeyState(91) < 0 || GetKeyState(92) < 0) mods |= Modifiers.Win;
        var input = new KeyEvent((Key)key, mods, down, down && (flags & (1 << 30)) != 0);
        foreach (var listener in listeners.ToArray()) listener(input);
    }

    private const Modifiers NoRepeat = (Modifiers)0x4000;
    [DllImport("user32")] private static extern bool RegisterHotKey(nint window, int id, Modifiers modifiers, Key key);
    [DllImport("user32")] private static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32")] private static extern short GetKeyState(int key);
}
