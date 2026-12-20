using System.Diagnostics;
using WindowsTaskbarFramework.Core.Interface;

namespace WindowsTaskbarFramework.Core.Default;

public sealed class StartMenuPlugin : PluginBase
{
    public const string PluginId = "core.startmenu";
    public override string Id => PluginId;

    public override void Initialize(PluginContext context) => context.CreateStartMenu(Programs);

    public static IReadOnlyList<LauncherEntry> Programs()
    {
        List<LauncherEntry> result = [Shortcut("All apps", "shell:AppsFolder")];
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };
        var paths = new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms }
            .Select(Environment.GetFolderPath)
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", options))
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".lnk" or ".url" or ".appref-ms")
            .OrderBy(Path.GetFileNameWithoutExtension, StringComparer.CurrentCultureIgnoreCase);
        foreach (var path in paths) result.Add(Shortcut(Path.GetFileNameWithoutExtension(path), path));
        return result;
    }

    private static LauncherEntry Shortcut(string label, string path) =>
        new(label, () => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose());
}
