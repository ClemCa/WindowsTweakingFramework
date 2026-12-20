using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Interface;
using WindowsTaskbarFramework.Core.Windows;

namespace WindowsTaskbarFramework.Core;

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PluginAttribute(string id) : Attribute
{
    public string Id { get; } = id;
    public string? Name { get; init; }
    public string? Author { get; init; }
    public string? Version { get; init; }
}

/// <summary>One instance per screen. Use the host services from Initialize onward.</summary>
public abstract class Plugin : IDisposable
{
    private PluginContext context = null!;
    public PluginAttribute Metadata { get; private set; } = null!;
    public string Id => Metadata.Id;
    protected IPluginManager Plugins { get; private set; } = null!;
    protected IDesktop Desktop { get; private set; } = null!;
    protected MonitorContext Monitor => context.Monitor;
    protected PluginData Shared => context.Shared;
    protected CancellationToken Stopping => context.Stopping;
    protected string PluginDirectory => context.PluginDirectory;
    protected bool IsDebug => context.IsDebug;
    protected IReadOnlyList<ApplicationWindow> Applications => context.Applications;
    protected nint ForegroundWindow => context.ForegroundWindow;
    protected bool TaskbarReplaced => context.TaskbarReplaced;
    protected event Action DesktopChanged
    {
        add => context.DesktopChanged += value;
        remove => context.DesktopChanged -= value;
    }

    internal void Attach(PluginAttribute metadata, IDesktop desktop, IPluginManager plugins, PluginContext context) =>
        (Metadata, Desktop, Plugins, this.context) = (metadata, desktop, plugins, context);

    public abstract void Initialize();
    public virtual void Dispose() { }

    protected IReadOnlyList<LauncherEntry> GetStartMenuEntries(string id = IStartMenu.DefaultId) =>
        context.GetStartMenuEntries(id);
    protected IStartMenu StartMenu(Func<IReadOnlyList<LauncherEntry>> entries,
        string id = IStartMenu.DefaultId, int order = 0) => context.StartMenu(entries, id, order);
    protected IStartMenu StandaloneMenu(string id, Action<IMenuHost> open, int order = 0) =>
        context.StandaloneMenu(id, open, order);
    protected Contributions<T> ContributionType<T>(string id) where T : class =>
        context.ContributionType<T>(id);
    protected IDisposable Contribute<T>(string id, T implementation) where T : class =>
        context.Contribute(id, implementation);
    protected Task PostAsync(Action apply) => context.PostAsync(apply);
    protected Task RunAsync<T>(Func<CancellationToken, Task<T>> compute, Action<T> apply) =>
        context.RunAsync(compute, apply);
}
