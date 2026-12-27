using System.Reflection;
using System.Runtime.Loader;
using WindowsTweakingFramework;

namespace TaskbarDesktop;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var ready = Console.Out;
        // Keep the host's readiness pipe separate from plugin diagnostics.
        Console.SetOut(Console.Error);
        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.EnableVisualStyles();

            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath("plugin.dll"));
            var types = assembly.GetExportedTypes()
                .Where(type => type.IsDefined(typeof(PluginAttribute), inherit: false)).ToArray();
            if (types.Length != 1)
                throw new InvalidDataException("Expected exactly one exported [Plugin] type.");

            var type = types[0];
            var metadata = type.GetCustomAttribute<PluginAttribute>(inherit: false)!;
            if (metadata.Permissions != PluginPermissions.Desktop ||
                !typeof(DesktopPlugin).IsAssignableFrom(type) || type.IsAbstract || type.ContainsGenericParameters)
                throw new InvalidDataException("Expected a concrete DesktopPlugin with desktop permissions.");
            Framework.Require(metadata.Id, metadata.ApiVersion);

            using var plugin = (DesktopPlugin)Activator.CreateInstance(type)!;
            using var tray = new PluginTrayIcon(assembly, plugin.Surfaces);
            plugin.Attach(metadata.Id, tray.Set);
            using var keyboard = new PluginKeyboard(plugin.Input);
            using var surfaces = plugin.Surfaces;
            using var context = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            using var binding = DesktopBinding.Open(assembly, plugin);
            if (binding == null) plugin.Initialize();
            ready.WriteLine("READY");
            ready.Flush();
            Application.Run();
            return Environment.ExitCode;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
