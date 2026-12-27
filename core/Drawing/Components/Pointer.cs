namespace WindowsTweakingFramework.Rendering;

internal sealed partial class Widget
{
    [Flags]
    private enum Flags { Hover = 1, InHover = 2, Pressed = 4, InPressed = 8 }

    private sealed partial class State
    {
        internal State? Parent;
        internal PixelRect HitBounds;
        internal int First, End;
        internal Flags Active;
        internal bool Includes(State? target) => target != null && target.First >= First && target.First < End;
    }

    // Arrangement order is paint order. Each subtree occupies a contiguous range.
    private readonly List<State> targets = [], listeners = [], active = [];
    private State? arranging, hovered, pressed, pressedButton;
    private Point? pointer;
    private bool dispatching, dispatchAgain;

    private State? Hit(Point point)
    {
        if (itemChain == null) return null;
        var local = itemChain.Resolve(point);
        var pixel = new PixelPoint(itemChain.Bounds.X + local.X, itemChain.Bounds.Y + local.Y);
        // Index zero is the host allocation, not a component in the user's tree.
        for (int i = targets.Count - 1; i > 0; i--)
            if (targets[i].HitBounds.Contains(pixel)) return targets[i];
        return null;
    }

    private static State? ButtonAt(State? state)
    {
        while (state != null && state.Node.Click == null) state = state.Parent;
        return state;
    }

    internal IEnumerable<(UiNode Button, PixelRect Bounds)> FocusableButtons()
    {
        foreach (var state in targets)
            if (state.Node.Click != null && state.HitBounds.Width > 0 && state.HitBounds.Height > 0)
                yield return (state.Node, state.HitBounds);
    }

    internal IEnumerable<(UiNode Node, string Name, PixelRect Bounds)> AccessibleElements()
    {
        foreach (var state in targets)
        {
            if (state.HitBounds.Width <= 0 || state.HitBounds.Height <= 0) continue;
            if (state.Node.Click != null)
            {
                string text = state.Node.AccessibleName ?? string.Join(" ", targets
                    .Skip(state.First + 1).Take(state.End - state.First - 1)
                    .Where(s => s.Content.Length > 0 && ButtonAt(s) == state).Select(s => s.Content));
                yield return (state.Node, string.IsNullOrWhiteSpace(text) ? "Button" : text, state.HitBounds);
            }
            else if (ButtonAt(state) == null && (state.Node.AccessibleName ?? state.Content) is { Length: > 0 } label)
                yield return (state.Node, label, state.HitBounds);
        }
    }

    public bool Click(Point point)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (ButtonAt(Hit(point))?.Node.Click is not { } click) return false;
        click();
        return true;
    }

    internal bool HasButtonAt(Point point) => ButtonAt(Hit(point)) != null;

    internal bool OpenContextMenu(Point point)
    {
        if (ButtonAt(Hit(point))?.Node.Context is not { } open) return false;
        open();
        return true;
    }

    public void PointerMove(Point point)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        pointer = point;
        var next = Hit(point);
        if (next == hovered) return;
        hovered = next;
        Dispatch();
    }

    public void PointerLeave()
    {
        pointer = null;
        hovered = null;
        Dispatch();
    }

    public void PointerDown(Point point)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        pointer = point;
        pressed = hovered = Hit(point);
        pressedButton = ButtonAt(pressed);
        Dispatch();
    }

    public bool PointerUp(Point point)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        pointer = point;
        hovered = Hit(point);
        var button = pressedButton;
        pressedButton = pressed = null;
        Dispatch();
        if (disposed || button == null || button != ButtonAt(hovered)) return false;
        button.Node.Click!();
        return true;
    }

    public void CancelPress()
    {
        pressedButton = pressed = null;
        Dispatch();
    }

    internal void ResetPointer()
    {
        pointer = null;
        hovered = pressedButton = pressed = null;
        Dispatch();
    }

    private bool Attached(State s) => s.First < targets.Count && targets[s.First] == s &&
        s.HitBounds.Width > 0 && s.HitBounds.Height > 0;

    private void RefreshPointer()
    {
        if (pointer is { } point) hovered = Hit(point);
        if (pressed != null && (!Attached(pressed) || ButtonAt(pressed) != pressedButton))
            pressedButton = pressed = null;
        Dispatch();
    }

    private Flags Current(State s)
    {
        if (!Attached(s)) return 0;
        Flags result = 0;
        if (s.Includes(hovered)) result |= Flags.Hover;
        if (hovered?.Includes(s) == true) result |= Flags.InHover;
        if (s.Includes(pressed)) result |= Flags.Pressed;
        if (pressed?.Includes(s) == true) result |= Flags.InPressed;
        return result;
    }

    private void Dispatch()
    {
        if (dispatching) { dispatchAgain = true; return; }
        dispatching = true;
        try
        {
            do
            {
                dispatchAgain = false;
                // End old states before entering new ones, including replaced Show branches.
                for (int i = active.Count - 1; i >= 0; i--)
                {
                    var s = active[i];
                    var keep = s.Active & Current(s);
                    if (keep == 0) active.RemoveAt(i);
                    Notify(s, keep);
                }
                for (int i = 0; i < listeners.Count; i++)
                {
                    var s = listeners[i];
                    var next = Current(s);
                    if (next == 0) continue;
                    if (s.Active == 0) active.Add(s);
                    Notify(s, next);
                }
            } while (dispatchAgain);
        }
        finally { dispatching = false; }
    }

    private void Notify(State s, Flags next)
    {
        var changed = s.Active ^ next;
        s.Active = next;
        var events = s.Node.Events!;
        events.Animation?.Update(itemChain?.Monitor.Worker, (next & Flags.Hover) != 0, (next & Flags.Pressed) != 0);
        if ((changed & Flags.Hover) != 0) events.Hover?.Invoke((next & Flags.Hover) != 0);
        if ((changed & Flags.InHover) != 0) events.InHover?.Invoke((next & Flags.InHover) != 0);
        if ((changed & Flags.Pressed) != 0) events.Pressed?.Invoke((next & Flags.Pressed) != 0);
        if ((changed & Flags.InPressed) != 0) events.InPressed?.Invoke((next & Flags.InPressed) != 0);
    }
}
