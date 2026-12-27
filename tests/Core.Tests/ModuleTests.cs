using System.Diagnostics;
using System.Runtime.CompilerServices;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Queries;
using WindowsTweakingFramework.Rendering;
using Xunit.Abstractions;

namespace WindowsTweakingFramework.Tests;

public class ModuleTests(ITestOutputHelper output)
{
    [Plugin("isolated")]
    public sealed class Participant : Plugin
    {
        public override void Initialize()
        {
            BusContract contract = new("screen", ("ready", BusField.Boolean));
            Bus.Set(contract, contract.Message(("ready", true)));
            Desktop.WhenAvailable("future", bar => bar.Order = 7);
            Settings.Widget("test", UI.Button(UI.Text("Reload"), () => _ = Id).Size(UI.Fill));
            Menu("tools", () => [new("Reload", () => _ = Id)]);
            Contribute("reload", "ready");
            QueryProcessor("reload.query", _ => new(1, () => new QueryResult("Reload",
                area => area.Text(Id, 12, Colors.White))));
        }
    }

    [Plugin("observer")]
    public sealed class Observer : Plugin
    {
        internal static Observer Instance = null!;
        internal QuerySession Session = null!;
        internal Contributions<string> Sources = null!;
        public override void Initialize()
        {
            Instance = this;
            Session = Query("reload.query");
            Sources = ContributionType<string>("reload");
        }
    }

    [Fact]
    public async Task CachedSnapshotsDoNotKeepReloadedModulesAlive()
    {
        await using var host = new ScreenFixture(typeof(Observer));
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "Module.dll");
        File.Copy(typeof(Participant).Assembly.Location, path);
        List<WeakReference> contexts = [];
        List<(MenuEntry Entry, Contribution<string> Source, QueryPreview Preview)> cached = [];
        SettingsWindow? window = null;
        Catalog.PluginAssembly? loaded = null;
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("observer");
            if (OperatingSystem.IsWindows() && Environment.UserInteractive)
            {
                window = new(host.Screen, error => throw error);
                window.Open(show: false);
            }
        });
        try
        {
            int cycles = int.TryParse(Environment.GetEnvironmentVariable("WTF_RELOAD_CYCLES"), out var requested)
                ? Math.Clamp(requested, 20, 5000) : 20;
            const int warmupCycles = 5;
            long allocated = 0, elapsedTicks = 0;
            for (int i = 0; i < cycles; i++)
            {
                bool measure = i >= warmupCycles;
                await host.Screen.InvokeAsync(() =>
                {
                    long start = Stopwatch.GetTimestamp();
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    loaded = new Catalog.PluginAssembly(path, false);
                    var assembly = loaded.ReadAssembly(path);
                    host.Manager.Register(new(assembly.GetType(typeof(Participant).FullName!, true)!));
                    host.Manager.Load("isolated");
                    if (measure)
                    {
                        allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                        elapsedTicks += Stopwatch.GetTimestamp() - start;
                    }
                    contexts.Add(new(loaded));
                });
                await host.Screen.InvokeAsync(() =>
                {
                    var observer = Observer.Instance;
                    if (window != null) Assert.NotNull(Assert.Single(host.Screen.Settings.Snapshot()).Content);
                    cached.Add((Assert.Single(host.Screen.GetMenuEntries("tools")), Assert.Single(observer.Sources.Get()),
                        Assert.Single(observer.Session.Search("test"))));
                    long start = Stopwatch.GetTimestamp();
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    host.Manager.Unregister("isolated");
                    loaded!.Unload();
                    loaded = null;
                    if (measure)
                    {
                        allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                        elapsedTicks += Stopwatch.GetTimestamp() - start;
                    }
                    Assert.Empty(host.Screen.Settings.Snapshot());
                    Assert.Empty(host.Screen.BusEntries);
                    Assert.Empty(observer.Session.Results);
                });
            }
            int measured = cycles - warmupCycles;
            double bytesPerReload = allocated / (double)measured;
            double msPerReload = elapsedTicks * 1000d / Stopwatch.Frequency / measured;
            output.WriteLine($"Plugin reload ({measured} measured): {bytesPerReload:F1} B/cycle, {msPerReload:F3} ms/cycle");
            Assert.True(bytesPerReload <= 256 * 1024, $"Allocated {bytesPerReload:F1} B/reload (budget: 256 KiB).");
            await host.Screen.InvokeAsync(() =>
            {
                foreach (var (entry, source, preview) in cached)
                {
                    entry.Run();
                    Assert.False(source.TryInvoke(_ => throw new Exception("Stale callback")));
                    Assert.False(preview.Run(null!));
                }
            });
            for (int i = 0; i < 10 && contexts.Any(c => c.IsAlive); i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.Equal(0, contexts.Count(c => c.IsAlive));
            GC.KeepAlive(cached);
        }
        finally
        {
            await host.Screen.InvokeAsync(() =>
            {
                window?.Dispose();
                Observer.Instance = null!;
            });
        }
    }

    [Fact]
    public async Task ScreenRegistriesAreIndependent()
    {
        await using var a = new ScreenFixture(typeof(Participant));
        await using var b = new ScreenFixture(typeof(Participant));
        await a.Screen.InvokeAsync(() => a.Manager.Load("isolated"));
        await b.Screen.InvokeAsync(() =>
        {
            Assert.Empty(b.Screen.BusEntries);
            b.Manager.Load("isolated");
        });
        await a.Screen.InvokeAsync(() => a.Manager.Unload("isolated"));
        await b.Screen.InvokeAsync(() => Assert.Single(b.Screen.BusEntries));
    }

    [Fact]
    public async Task ChangedModuleExpiresAndCanBeCollectedWhileScreenRuns()
    {
        await using var host = new ScreenFixture();
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "Module.dll");
        File.Copy(typeof(Participant).Assembly.Location, path);
        WeakReference reference = null!;
        await host.Screen.InvokeAsync(() => reference = LoadAndRelease(host, path));
        await host.Screen.InvokeAsync(() => Assert.Empty(host.Screen.BusEntries));
        for (int i = 0; i < 10 && reference.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(reference.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadAndRelease(ScreenFixture host, string path)
    {
        var context = new Catalog.PluginAssembly(path, false);
        var assembly = context.ReadAssembly(path);
        Assert.True(context.IsCurrent);
        host.Manager.Register(new(assembly.GetType(typeof(Participant).FullName!, true)!));
        host.Manager.Load("isolated");
        Assert.Single(host.Screen.BusEntries);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
        Assert.False(context.IsCurrent);
        host.Manager.Unregister("isolated");
        context.Unload();
        return new(context);
    }

    internal sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
