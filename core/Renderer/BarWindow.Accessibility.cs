using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WindowsTaskbarFramework.Rendering;

internal sealed partial class BarWindow
{
    private bool offscreen, keyboard;
    private nint previousWindow;
    private SettingsContrast? contrast = SettingsContrast.Read();
    private SettingsAutomation? automation;
    private (Widget Widget, UiNode Node)? focusedButton;
    private sealed record Identity(int Value);
    private readonly ConditionalWeakTable<Widget, ConditionalWeakTable<UiNode, Identity>> identities = new();
    private int sequence;

    private int IdentityFor(Widget widget, UiNode node) =>
        identities.GetOrCreateValue(widget).GetValue(node, _ => new(++sequence)).Value;

    private IEnumerable<(Widget Widget, UiNode Node, PixelRect Bounds)> Buttons()
    {
        foreach (var hit in hits)
            foreach (var (node, bounds) in hit.Widget.FocusableButtons())
                yield return (hit.Widget, node, bounds);
    }

    private void BeginKeyboard(nint previous)
    {
        if (keyboard) return;
        previousWindow = previous;
        keyboard = true;
        Reveal(true);
        if (offscreen) return;
        SetForegroundWindow(Handle);
        SetFocus(Handle);
        if (GetFocus() != Handle) EndKeyboard(false);
        else UpdateExplorerHold();
    }

    private void EndKeyboard(bool restore)
    {
        keyboard = false;
        focusedButton = null;
        UpdateExplorerHold();
        if (!visible) return;
        Invalidate();
        Leave();
        if (restore && !offscreen && previousWindow != 0 && GetForegroundWindow() == Handle)
            SetForegroundWindow(previousWindow);
    }

    private void Key(nuint key, bool shift)
    {
        if (!keyboard || !visible) return;
        if (key == 27) { EndKeyboard(true); return; }
        var buttons = Buttons().ToArray();
        if (buttons.Length == 0) { EndKeyboard(true); return; }
        int index = Array.FindIndex(buttons, b => focusedButton == (b.Widget, b.Node));
        if (key is 13 or 32 or 93 or 121)
        {
            if (index >= 0)
            {
                var button = buttons[index];
                var action = key is 93 or 121 ? button.Node.Context : button.Node.Click;
                if (action != null) Dispatch(button.Widget, (_, _) => action());
            }
            return;
        }
        index = key switch
        {
            36 => 0,
            35 => buttons.Length - 1,
            37 or 38 or 9 when key != 9 || shift => index <= 0 ? buttons.Length - 1 : index - 1,
            _ => (index + 1) % buttons.Length
        };
        focusedButton = (buttons[index].Widget, buttons[index].Node);
        Invalidate();
    }

    private void DrawFocus()
    {
        var button = Buttons().FirstOrDefault(b => focusedButton == (b.Widget, b.Node));
        if (button.Node == null)
        {
            button = Buttons().FirstOrDefault();
            if (button.Node == null) { EndKeyboard(true); return; }
            focusedButton = (button.Widget, button.Node);
        }
        var r = button.Bounds;
        var ring = new DrawContext(bar);
        ring.Rectangle(r.X - bar.Bounds.X, r.Y - bar.Bounds.Y, r.Width, r.Height,
            stroke: contrast?.Highlight ?? Colors.White, thickness: 2, cornerRadius: 4);
        batches.Add(ring.Finish());
    }

    private void PublishAccessibility()
    {
        if (painted == null || !GetWindowRect(Handle, out var rect)) return;
        automation!.SetBounds(new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top));
        List<AutomationElement.Info> elements = [];
        if (Collapsed && Buttons().Any())
            elements.Add(new(-1, "Show taskbar", automation.BoundingRectangle, true, false));
        else if (!Collapsed)
            foreach (var hit in hits)
                foreach (var (node, name, r) in hit.Widget.AccessibleElements())
                {
                    var origin = painted.Bounds;
                    var bounds = new AutomationRect(rect.Left + (r.X - origin.X) * painted.Scale,
                        rect.Top + (r.Y - origin.Y) * painted.Scale, r.Width * painted.Scale, r.Height * painted.Scale);
                    elements.Add(new(IdentityFor(hit.Widget, node), name, bounds, node.Click != null,
                        keyboard && focusedButton == (hit.Widget, node)));
                }
        automation.Update(elements);
    }

    private void Automate(int id, bool invoke)
    {
        if (!visible) return;
        if (id == -1 && Collapsed && Buttons().Any())
        {
            BeginKeyboard(GetForegroundWindow());
            Key(36, false);
            return;
        }
        if (Collapsed) return;
        foreach (var (widget, node, _) in Buttons())
        {
            if (IdentityFor(widget, node) != id) continue;
            if (invoke) Dispatch(widget, (_, _) => node.Click!());
            else
            {
                BeginKeyboard(GetForegroundWindow());
                if (!keyboard) return;
                focusedButton = (widget, node);
                Invalidate();
            }
            return;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern bool GetWindowRect(nint hwnd, out WindowRect rect);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32")] private static extern nint GetFocus();
    [DllImport("user32")] private static extern short GetKeyState(int key);
}
