using System.Reflection;
using System.Runtime.InteropServices;
using WindowsTweakingFramework;

namespace TaskbarDesktop;

internal sealed class PluginTrayIcon : IDisposable
{
    private readonly Assembly assembly;
    private readonly NotifyIcon notifyIcon = new();
    private readonly ContextMenuStrip menu = new();
    private Icon? icon;
    private Func<IReadOnlyList<LauncherEntry>>? entries;
    private Action? click;

    internal PluginTrayIcon(Assembly assembly)
    {
        this.assembly = assembly;
        notifyIcon.ContextMenuStrip = menu;
        menu.Opening += (_, e) =>
        {
            foreach (var item in menu.Items.Cast<ToolStripItem>().ToArray())
                item.Dispose();
            foreach (var entry in entries?.Invoke() ?? [])
                menu.Items.Add(new ToolStripMenuItem(entry.Label.Replace("&", "&&"), null, (_, _) => entry.Launch()));
            e.Cancel = menu.Items.Count == 0;
        };
        notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                click?.Invoke();
        };
    }

    internal void Set(string tooltip, string? resource, Func<IReadOnlyList<LauncherEntry>> menuEntries, Action? onClick)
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
        menu.Dispose();
        icon?.Dispose();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint handle);
}
