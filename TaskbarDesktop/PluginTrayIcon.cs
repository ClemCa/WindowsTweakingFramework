using System.Reflection;
using System.Runtime.InteropServices;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Rendering;

namespace TaskbarDesktop;

internal sealed class PluginTrayIcon : IDisposable
{
    private readonly Assembly assembly;
    private readonly NotifyIcon notifyIcon = new();
    private Icon? icon;
    private Func<IReadOnlyList<MenuEntry>>? entries;
    private Action? click;

    internal PluginTrayIcon(Assembly assembly, DesktopSurfaces surfaces)
    {
        this.assembly = assembly;
        notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                click?.Invoke();
            else if (e.Button == MouseButtons.Right)
            {
                var point = Cursor.Position;
                surfaces.ShowTray(notifyIcon.Text, entries?.Invoke() ?? [], point.X, point.Y);
            }
        };
    }

    internal void Set(string tooltip, string? resource, Func<IReadOnlyList<MenuEntry>> menuEntries, Action? onClick)
    {
        var next = resource == null ? null : LoadIcon(resource);
        try
        {
            notifyIcon.Text = tooltip;
            notifyIcon.Icon = next ?? SystemIcons.Application;
        }
        catch
        {
            next?.Dispose();
            throw;
        }
        icon?.Dispose();
        icon = next;
        entries = menuEntries;
        click = onClick;
        notifyIcon.Visible = true;
    }

    private Icon LoadIcon(string resource)
    {
        using var stream = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException($"Tray icon resource '{resource}' was not found.");
        using var bitmap = new Bitmap(stream);
        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    public void Dispose()
    {
        notifyIcon.Dispose();
        icon?.Dispose();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint handle);
}
