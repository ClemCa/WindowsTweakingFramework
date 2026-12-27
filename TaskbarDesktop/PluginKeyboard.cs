using WindowsTweakingFramework;

namespace TaskbarDesktop;

internal sealed class PluginKeyboard : NativeWindow, IMessageFilter, IDisposable
{
    private readonly KeyboardBindings keyboard;

    internal PluginKeyboard(KeyboardBindings keyboard)
    {
        this.keyboard = keyboard;
        CreateHandle(new CreateParams { Parent = -3 }); // HWND_MESSAGE
        keyboard.Activate(Handle);
        Application.AddMessageFilter(this);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312) keyboard.Press((int)m.WParam);
        else base.WndProc(ref m);
    }

    public bool PreFilterMessage(ref Message m)
    {
        keyboard.Observe((uint)m.Msg, (int)m.WParam, m.LParam);
        return false;
    }

    public void Dispose()
    {
        Application.RemoveMessageFilter(this);
        keyboard.Activate(0);
        DestroyHandle();
    }
}
