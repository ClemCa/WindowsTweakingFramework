using WindowsTweakingFramework.Rendering;

namespace WindowsTweakingFramework;

public abstract partial class Plugin
{
    private DesktopSurfaces? surfaces;
    private KeyboardBindings? shortcuts;
    private NativeWindow.Procedure? shortcutProc;
    private nint shortcutWindow;

    /// <summary>Draw a temporary click-through layer on this display. Origins are physical desktop pixels.</summary>
    protected void ShowOverlay(Action<DrawContext, int, int> draw, TimeSpan duration)
    {
        ContributionRegistry.VerifyThread(this);
        Stopping.ThrowIfCancellationRequested();
        if (Screen.Display is { } display)
            (surfaces ??= new()).ShowOverlay(draw, duration, [(Monitor, display)]);
    }

    protected void HideOverlay()
    {
        ContributionRegistry.VerifyThread(this);
        surfaces?.HideOverlay();
    }

    /// <summary>Register globally from the primary display instance, independent of bar focus.</summary>
    protected Hotkey Hotkey(Key key, Action press, Modifiers modifiers = Modifiers.None)
    {
        ArgumentNullException.ThrowIfNull(press);
        Stopping.ThrowIfCancellationRequested();
        var scope = CaptureScope();
        if (shortcuts == null)
        {
            shortcuts = new();
            Screen.DesktopChanged += RefreshShortcuts;
            RefreshShortcuts();
        }
        var token = shortcuts.Hotkey(key, () =>
        {
            if (scope.Closed || Stopping.IsCancellationRequested) return;
            using var restore = scope.Enter();
            try { press(); }
            catch (Exception e) when (Screen.ReportFailure != null) { Screen.ReportFailure(Id, e); }
        }, modifiers);
        scope.Cleanup.Add(token.Dispose);
        return token;
    }

    private void RefreshShortcuts()
    {
        if (Screen.Display?.Primary != true || !OperatingSystem.IsWindows())
        {
            ReleaseShortcuts();
            return;
        }
        if (shortcutWindow != 0) return;
        shortcutProc = (hwnd, message, w, l, _, _) =>
        {
            if (message != 0x312) return NativeWindow.DefSubclassProc(hwnd, message, w, l);
            Screen.PostWindowAction(() =>
            {
                if (shortcutWindow == hwnd) shortcuts!.Press((int)w);
            });
            return 0;
        };
        shortcutWindow = NativeWindow.Create(0, 0, shortcutProc);
        shortcuts!.Activate(shortcutWindow);
        // The previous primary may still be processing its display change.
        _ = RetryAfterHandoff(shortcutWindow);
    }

    private async Task RetryAfterHandoff(nint window)
    {
        try { await Task.Delay(500, Stopping); }
        catch (OperationCanceledException) { return; }
        if (!Stopping.IsCancellationRequested && shortcutWindow == window)
            shortcuts!.Activate(window, retry: true);
    }

    private void ReleaseShortcuts()
    {
        if (shortcutWindow == 0) return;
        shortcuts!.Activate(0);
        NativeWindow.DestroyWindow(shortcutWindow);
        shortcutWindow = 0;
        shortcutProc = null;
    }
}
