using WindowsTaskbarFramework.Core.Interface;

namespace WindowsTaskbarFramework.Core.Default;

/// <summary>Built-in shell replacement using the same desktop API as other plugins.</summary>
public sealed class TaskbarPlugin(IDesktop desktop) : PluginBase
{
    public const string PluginId = "core.taskbar";
    public override string Id => PluginId;

    public const string BarId = "taskbar";
    public const string StartRegionId = "start";
    public const string ApplicationsRegionId = "applications";
    public const string TrayRegionId = "tray";

    private IDesktop Desktop { get; } = desktop;
}
