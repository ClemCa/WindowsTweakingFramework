using System.Runtime.InteropServices;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework.Rendering;
using Automation = System.Windows.Automation;

internal static class PaletteCheck
{
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint ex, string cls, string name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint hwnd);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32")] private static extern nint SendMessageW(nint hwnd, uint message, nint w, nint l);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern uint GetTextColor(nint dc);
    [DllImport("gdi32")] private static extern uint GetBkColor(nint dc);

    internal static async Task Run(ScreenThread screen, nint visibleOwner = 0)
    {
        bool show = visibleOwner != 0;
        int alpha = 0, beta = 0, previewRuns = 0;
        SettingsContrast colors = new(Colors.White, Colors.Black, new(0, 0, 128), Colors.White);
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var palette = new PaletteWindow(screen, null, PaletteTheme.Default,
            query => new PaletteEntry[] {
                new("Alpha", "Apps", () => alpha++),
                new("Beta", "Commands", () => beta++)
            }.Where(e => e.Label.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray(),
            (query, _) => query == "preview"
                ? new PaletteResult("Preview result", action => { previewRuns++; action.Feedback = "Done"; return false; }, "Apply")
                : null, null, () => { }, e => failure.TrySetResult(e), "Test palette", keepOpen: true)
            { ReadContrast = () => colors };
        nint owner = 0;
        try
        {
            await screen.InvokeAsync(() =>
            {
                if (show) { palette.Open(visibleOwner); return; }
                var display = screen.Display!;
                owner = CreateWindowExW(0, "STATIC", "", 0x80000000,
                    display.X, display.Y, 1, 1, 0, 0, 0, 0);
                if (owner == 0) throw new Exception("Could not create hidden palette owner.");
                palette.Open(owner, show: false);
            });
            if (IsWindowVisible(owner) || IsWindowVisible(palette.Handle) != show)
                throw new Exception("Incorrect palette visibility.");
            await screen.InvokeAsync(() =>
            {
                var dc = CreateCompatibleDC(0);
                if (dc == 0) throw new Exception("Could not create test DC.");
                try
                {
                    SendMessageW(palette.Handle, 0x133, dc, palette.EditHandle);
                    if (GetTextColor(dc) != 0 || GetBkColor(dc) != 0xFFFFFF)
                        throw new Exception("High-contrast edit colors were not applied.");
                }
                finally { DeleteDC(dc); }
            });

            // UIA omits native child HWNDs from a hidden parent's tree. Query the
            // actual HWNDs directly; their providers and descendants are unchanged.
            var edit = Automation.AutomationElement.FromHandle(palette.EditHandle);
            if (edit.Current.ControlType != Automation.ControlType.Edit)
                throw new Exception("Search HWND is not exposed as a native UIA edit.");
            var results = Automation.AutomationElement.FromHandle(palette.ResultsHandle);
            if (results.Current.Name != "Results") throw new Exception("Results provider missing.");
            Automation.AutomationElement Named(string name) =>
                results.FindFirst(Automation.TreeScope.Children,
                    new Automation.PropertyCondition(Automation.AutomationElement.NameProperty, name))
                ?? throw new Exception($"Missing palette result {name}.");
            async Task Drain()
            {
                await screen.InvokeAsync(() => { });
                await screen.InvokeAsync(() => { });
                if (failure.Task.IsCompleted) throw new Exception("Palette callback failed.", await failure.Task);
            }

            var alphaItem = Named("Alpha, Apps");
            if (show)
            {
                var root = Automation.AutomationElement.FromHandle(palette.Handle);
                if (!edit.Current.HasKeyboardFocus || root.FindFirst(Automation.TreeScope.Descendants,
                    new Automation.PropertyCondition(Automation.AutomationElement.NameProperty, "Alpha, Apps")) == null)
                    throw new Exception("Palette search focus or visible results tree missing.");
            }
            var betaItem = Named("Beta, Commands");
            if (!betaItem.TryGetCurrentPattern(Automation.InvokePattern.Pattern, out var invoke))
                throw new Exception("Result does not support Invoke.");
            ((Automation.InvokePattern)invoke).Invoke();
            await Drain();
            if (beta != 1 || alpha != 0) throw new Exception("UIA invoked the wrong result.");
            var bounds = betaItem.Current.BoundingRectangle;
            if (!GetWindowRect(palette.ResultsHandle, out var hostBounds) || bounds.IsEmpty || bounds.Height <= 0 ||
                bounds.Left < hostBounds.Left || bounds.Top < hostBounds.Top ||
                bounds.Right > hostBounds.Right || bounds.Bottom > hostBounds.Bottom)
                throw new Exception($"Invalid result bounds {bounds}; host {hostBounds.Left},{hostBounds.Top},{hostBounds.Right},{hostBounds.Bottom}.");

            if (!edit.TryGetCurrentPattern(Automation.ValuePattern.Pattern, out var value))
                throw new Exception("Native search edit is missing ValuePattern.");
            ((Automation.ValuePattern)value).SetValue("preview");
            await Drain();
            if (((Automation.ValuePattern)edit.GetCurrentPattern(Automation.ValuePattern.Pattern)).Current.Value != "preview")
                throw new Exception("Native edit value did not update.");
            var preview = Named("Preview result, Apply");
            if (results.FindFirst(Automation.TreeScope.Children,
                new Automation.PropertyCondition(Automation.AutomationElement.NameProperty, "Alpha, Apps")) != null)
                throw new Exception("Filtering left stale results in the UIA tree.");
            ((Automation.InvokePattern)preview.GetCurrentPattern(Automation.InvokePattern.Pattern)).Invoke();
            await Drain();
            if (previewRuns != 1) throw new Exception("Preview UIA invocation failed.");
            ((Automation.InvokePattern)alphaItem.GetCurrentPattern(Automation.InvokePattern.Pattern)).Invoke();
            await Drain();
            if (alpha != 0) throw new Exception("Stale UIA result invoked a different action.");

            ((Automation.ValuePattern)value).SetValue("");
            await Drain();
            nint editHandle = (nint)edit.Current.NativeWindowHandle;
            await screen.InvokeAsync(() => SendMessageW(editHandle, 0x100, 40, 0));
            await Drain();
            await screen.InvokeAsync(() => SendMessageW(editHandle, 0x100, 13, 0));
            await Drain();
            if (beta != 2) throw new Exception("Keyboard selection and Enter failed.");
            ((Automation.ValuePattern)value).SetValue("no matches");
            await Drain();
            if (results.FindAll(Automation.TreeScope.Children, Automation.Condition.TrueCondition).Count != 0)
                throw new Exception("No-match search retained accessible results.");
            Console.WriteLine($"Palette (visible={show}): native edit, UIA discovery, bounds, filtering, invocation and keyboard passed.");
        }
        finally
        {
            await screen.InvokeAsync(() => { palette.Dispose(); if (owner != 0) DestroyWindow(owner); });
        }
    }
}
