using System.Diagnostics;
using System.Text.Json;
using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Queries;
using WindowsTweakingFramework.Rendering;
using TemporaryDirectory = WindowsTweakingFramework.Tests.ModuleTests.TemporaryDirectory;

namespace WindowsTweakingFramework.Tests;

public class BindingTests
{
    [Fact]
    public async Task CancelledRegistrationDoesNotStartTheInstaller()
    {
        // Keep the 1.0.x named argument usable by existing callers.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PluginLauncher.RegisterAsync(assemblyPath: "sample.dll", token: new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task DisabledIdCanImmediatelyMoveToAnotherPath()
    {
        using var temp = new TemporaryDirectory();
        await using var catalog = new Catalog((_, error) => throw error, new LocalSettingsStore(temp.Path),
            installed: new PluginStore(temp.Path));
        var first = Path.Combine(temp.Path, "first.dll");
        var second = Path.Combine(temp.Path, "second.dll");
        File.Copy(typeof(HelloWorld).Assembly.Location, first);
        File.Copy(first, second);

        await catalog.DebugAsync(first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.DebugAsync(second));
        await catalog.DisableAsync("sample.hello");
        await catalog.DebugAsync(second);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.DebugAsync(first));
        File.Copy(typeof(Counter).Assembly.Location, first, overwrite: true);
        await catalog.DebugAsync(first);
        await catalog.DisableAsync("sample.hello");
        File.Delete(first);
        await ((IPluginManagement)catalog).SetEnabledAsync("sample.hello", true);
    }

    [Plugin("future", ApiVersion = int.MaxValue)]
    public sealed class Future : Plugin
    {
        public override void Initialize() => throw new Exception();
    }

    [Fact]
    public void ChecksApiBeforeCreatingPlugins()
    {
        Assert.Equal("1.1.1", Framework.Version);
        Assert.Equal(Framework.Version, CoreRelease.Current.ToString(3));
        Assert.Equal(Framework.Version + ".0",
            System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Framework).Assembly.Location).FileVersion);
        Assert.Equal(new Version(1, 0, 0, 0), typeof(Framework).Assembly.GetName().Version);
        Assert.True(Framework.Supports(1));
        Assert.False(Framework.Supports(0));
        Assert.False(Framework.Supports(Framework.ApiVersion + 1));
        Assert.Equal(1, new PluginRegistration(typeof(Observer)).Metadata.ApiVersion);
        Assert.Throws<InvalidOperationException>(() => new PluginRegistration(typeof(Future)));
        foreach (int version in new[] { 0, int.MaxValue })
        {
            var plugin = ExecutableProbe.Parse(JsonSerializer.SerializeToUtf8Bytes(new { id = "future", apiVersion = version }));
            Assert.Throws<InvalidOperationException>(() => new PluginRegistration(plugin, () => new Future()));
        }
    }

    [Fact]
    public void DesktopDescriptionsCannotRegisterAsDisplayPlugins()
    {
        var plugin = ExecutableProbe.Parse("""{"id":"clock","name":"Clock","version":"1.0","permissions":"desktop"}"""u8.ToArray());
        Assert.Equal(PluginPermissions.Desktop, plugin.Permissions);
        Assert.Throws<InvalidOperationException>(() => new PluginRegistration(plugin, () => new Observer()));
    }

    [Theory]
    [InlineData("""{"id":"clock"}""")]
    [InlineData("""{"id":"clock","apiVersion":1,"apiVersion":2}""")]
    [InlineData("""{"id":"clock","apiVersion":1,"permissions":"desktop"}""")]
    [InlineData("""{"id":"clock","apiVersion":1,"name":42}""")]
    public void RejectsInvalidDescriptions(string json) =>
        Assert.Throws<InvalidDataException>(() => ExecutableProbe.Parse(System.Text.Encoding.UTF8.GetBytes(json)));

    [Plugin("watch")]
    public sealed class Observer : Plugin
    {
        internal static PluginBus Messages = null!;
        internal static IBar Bar = null!;
        internal static QuerySession Session = null!;
        internal static QuerySession AsyncSession = null!;
        internal static IRegion Tray = null!;
        public override void Initialize()
        {
            Messages = Bus;
            Session = Query("probe.query");
            AsyncSession = Query("probe.async");
            Bar = Desktop.Bar("bar", Edge.Bottom, 40);
            Bar.Visible = false;
            var taskbar = Desktop.Bar("taskbar", Edge.Bottom, 40);
            taskbar.Visible = false;
            Tray = taskbar.Region("tray", UI.Auto);
        }
    }

    private sealed class BindingFactAttribute : FactAttribute
    {
        public BindingFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("WTF_BINDINGS") == null)
                Skip = "Build the probes and set WTF_BINDINGS to the frameworks directory.";
        }
    }

    private sealed class BindingTheoryAttribute : TheoryAttribute
    {
        public BindingTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable("WTF_BINDINGS") == null)
                Skip = "Build the probes and set WTF_BINDINGS to the frameworks directory.";
        }
    }

    private const string GoProbe = "go/testdata/probe.exe";
    private const string TypeScriptProbe = "ts/test.mjs";

    private static string StageProbe(string directory, string entry)
    {
        var source = Path.Combine(Environment.GetEnvironmentVariable("WTF_BINDINGS")!, entry);
        var path = Path.Combine(directory, Path.GetFileName(source));
        File.Copy(source, path);
        if (entry == TypeScriptProbe)
        {
            var package = Path.GetDirectoryName(source)!;
            File.Copy(Path.Combine(package, "package.json"), Path.Combine(directory, "package.json"));
            var dist = Directory.CreateDirectory(Path.Combine(directory, "dist"));
            foreach (var script in Directory.EnumerateFiles(Path.Combine(package, "dist"), "*.js"))
                File.Copy(script, Path.Combine(dist.FullName, Path.GetFileName(script)));
        }
        return path;
    }

    [BindingTheory]
    [InlineData(GoProbe)]
    [InlineData(TypeScriptProbe)]
    public async Task FailedInitializationNeverReportsEnabledAndCrashLimitSurvivesWriteFailure(string entry)
    {
        using var temp = new TemporaryDirectory();
        var path = StageProbe(temp.Path, entry);
        File.WriteAllText(Path.Combine(temp.Path, "fail-initialization"), "");
        var store = new LocalSettingsStore(temp.Path);
        await using var host = new ScreenFixture();
        var writeError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        int failures = 0;
        await using var catalog = new Catalog((id, error) =>
        {
            if (id == "probe" && error.Message.EndsWith("broken init", StringComparison.Ordinal))
                Interlocked.Increment(ref failures);
            else writeError.TrySetResult(error);
        }, store, installed: new PluginStore(temp.Path));
        await catalog.AttachAsync(host.Screen);
        IPluginManagement management = catalog;
        await catalog.SerializeAsync(() => catalog.DebugAsync(path));
        using var locked = File.OpenRead(Path.Combine(temp.Path, "settings-core.plugins.json"));
        async Task<PluginState> State() => (await management.ListAsync()).Single(p => p.Id == "probe").State;
        Assert.Equal(PluginState.Starting, await State());
        File.WriteAllText(Path.Combine(temp.Path, "allow-init-failure"), "");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!writeError.Task.IsCompleted)
        {
            Assert.NotEqual(PluginState.Enabled, await State());
            await Task.Delay(20, timeout.Token);
        }
        Assert.IsType<IOException>(await writeError.Task);
        Assert.Equal(CrashWindow.Limit, failures);
        Assert.Equal(PluginState.Disabled, await State());
    }

    [BindingTheory]
    [InlineData(GoProbe, "exit")]
    [InlineData(TypeScriptProbe, "exit")]
    [InlineData(GoProbe, "malformed")]
    [InlineData(TypeScriptProbe, "malformed")]
    [InlineData(GoProbe, "stall")]
    [InlineData(TypeScriptProbe, "stall")]
    [InlineData(GoProbe, "unload")]
    [InlineData(TypeScriptProbe, "unload")]
    public async Task ForeignCallbackFailureIsIsolated(string entry, string mode)
    {
        using var temp = new TemporaryDirectory();
        var path = StageProbe(temp.Path, entry);
        File.WriteAllText(Path.Combine(temp.Path, "failure-probe"), "");
        var registration = await ExternalPlugin.ReadAsync(path);
        registration.Directory = temp.Path;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var host = new ScreenFixture(typeof(Observer));
        BusContract ready = new("ready", BusShape.Integer);
        BusContract entered = new("entered-fault", BusShape.Integer);
        BusContract fault = new("fault", BusShape.String);
        BusContract reply = new("reply", BusShape.Any);
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("watch");
            host.Manager.Register(registration);
            Assert.True(host.Manager.Load("probe"));
        });
        await UntilAsync(host, () => Observer.Messages.Get(ready)?.GetInt32() == 7, timeout.Token);
        var ack = await host.Screen.InvokeAsync(() => Observer.Messages.SendAsync(fault, reply,
            fault.MessageFrom(mode == "unload" ? "stall" : mode)));
        Assert.True((await ack.AsTask().WaitAsync(timeout.Token))!.Value.GetBoolean());

        if (mode is "stall" or "unload")
        {
            await UntilAsync(host, () => Observer.Messages.Get(entered) != null, timeout.Token);
            // The screen must still process work while the child is in its stalled callback.
            int processId = await host.Screen.InvokeAsync(() =>
            {
                Assert.True(host.Manager.IsLoaded("probe"));
                return Observer.Messages.Get(entered)!.Value.GetInt32();
            }).WaitAsync(TimeSpan.FromSeconds(2));
            if (mode == "unload")
            {
                using var process = Process.GetProcessById(processId);
                await host.Screen.InvokeAsync(() => host.Manager.Unload("probe")).WaitAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
            }
        }

        await UntilAsync(host, () => !host.Manager.IsLoaded("probe"), timeout.Token);
        await host.Screen.InvokeAsync(() =>
        {
            var failures = host.Errors.ToArray();
            host.Errors.Clear();
            if (mode == "unload")
                Assert.Empty(failures);
            else
            {
                var failure = Assert.Single(failures);
                Assert.Equal("probe", failure.Id);
                switch (mode)
                {
                    case "exit": Assert.IsAssignableFrom<IOException>(failure.Error.GetBaseException()); break;
                    case "malformed": Assert.IsAssignableFrom<JsonException>(failure.Error.GetBaseException()); break;
                    case "stall": Assert.IsType<TimeoutException>(failure.Error); break;
                }
            }
            Assert.True(host.Manager.IsLoaded("watch"));
            Assert.Equal(0, Observer.Bar.Order);
            Assert.Null(Observer.Messages.Get(ready));
            Assert.Null(Observer.Messages.Get(entered));
            Assert.True(host.Manager.Load("probe"));
        });
        await UntilAsync(host, () => Observer.Messages.Get(ready)?.GetInt32() == 7, timeout.Token);
    }

    private static async Task UntilAsync(ScreenFixture host, Func<bool> ready, CancellationToken token)
    {
        while (!await host.Screen.InvokeAsync(ready).WaitAsync(token))
            await Task.Delay(10, token);
    }

    [BindingFact]
    public async Task CounterExamples()
    {
        var root = Environment.GetEnvironmentVariable("WTF_BINDINGS")!;
        foreach (var (file, id) in new[] { ("go/example/counter.exe", "sample.go"), ("ts/dist/example.js", "sample.ts") })
        {
            var path = Path.Combine(root, file);
            var registration = await ExternalPlugin.ReadAsync(path);
            Assert.Equal(id, registration.Id);
            registration.Directory = Path.GetDirectoryName(path);
            await using var host = new ScreenFixture(typeof(Observer));
            await host.Screen.InvokeAsync(() =>
            {
                host.Manager.Load("watch");
                host.Manager.Register(registration);
                host.Manager.Load(registration.Id);
            });
            using var timeout = new CancellationTokenSource(5000);
            await UntilAsync(host, () => Observer.Tray.Items.Count != 0 &&
                host.Screen.Settings.Snapshot().Length != 0, timeout.Token);
            await host.Screen.InvokeAsync(() =>
            {
                Assert.Single(Observer.Tray.Items);
                Assert.Single(host.Screen.Settings.Snapshot());
                host.Manager.Unload(registration.Id);
                Assert.Empty(Observer.Tray.Items);
                Assert.Empty(host.Screen.Settings.Snapshot());
            });
        }
    }

    [BindingTheory]
    [InlineData(GoProbe)]
    [InlineData(TypeScriptProbe)]
    [InlineData(TypeScriptProbe, "node", ".ts")]
    [InlineData(TypeScriptProbe, "bun", ".mjs")]
    [InlineData(TypeScriptProbe, "bun", ".ts")]
    public async Task ForeignCallbacks(string entry, string? runtime = null, string? extension = null)
    {
        using var temp = new TemporaryDirectory();
        var path = StageProbe(temp.Path, entry);
        if (runtime != null)
        {
            string source = File.ReadAllText(path);
            path = Path.ChangeExtension(path, extension);
            string type = extension == ".ts" ? ": boolean" : "";
            File.WriteAllText(path, $"#!/usr/bin/env {runtime}\nconst bun{type} = !!process.versions.bun;\n" +
                $"if (bun !== {(runtime == "bun" ? "true" : "false")}) throw Error('Wrong runtime');\n" + source);
        }
        Catalog.ValidateEntry(path);
        // Exercise callback ordering even when a shared runner deschedules the child for a frame.
        var registration = await ExternalPlugin.ReadAsync(path, confidenceBudgetMs: 1000);
        registration.Directory = temp.Path;
        await using var host = new ScreenFixture(typeof(Observer));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Register(registration);
            host.Manager.Load("probe");
            host.Manager.Load("watch");
        });
        using var timeout = new CancellationTokenSource(8000);
        await UntilAsync(host, () => Observer.Messages.Get(new("reply", BusShape.Any)) != null, timeout.Token);
        await host.Screen.InvokeAsync(() =>
        {
            var row = Assert.Single(host.Screen.Settings.Snapshot());
            var area = Engine.Instance.GetScreen(host.Screen.Monitor.Id);
            using var renderer = new BarRenderer(0, area, software: true);
            row.Render(renderer, area, [], () => { });
        });
        foreach (var flag in new[] { "restored", "cancelled", "loaded", "aborted", "sent" })
            await UntilAsync(host, () => Observer.Messages.Get(new(flag, BusShape.Boolean))?.GetBoolean() == true, timeout.Token);
        var response = await host.Screen.InvokeAsync(() => Observer.Messages.SendAsync(
            new("request", BusShape.Any), new("reply", BusShape.Any),
            JsonSerializer.SerializeToElement("from C#")));
        var answer = await response.AsTask().WaitAsync(timeout.Token);
        Assert.Equal("from C#", answer!.Value.GetProperty("payload").GetString());
        await host.Screen.InvokeAsync(() =>
        {
            Assert.Equal(42, Observer.Bar.Order);
            var reply = Observer.Messages.Get(new("reply", BusShape.Any))!.Value;
            Assert.Equal("probe", reply.GetProperty("owner").GetString());
            Assert.Equal("nested", reply.GetProperty("payload")[0].GetString());
            Assert.Empty(Observer.Session.Search("preview"));
        });
        await UntilAsync(host, () => Observer.Session.Results.Count != 0, timeout.Token);
        await UntilAsync(host, () =>
        {
            var preview = Assert.Single(Observer.Session.Results);
            Assert.Equal("preview", preview.Title);
            var area = new DrawContext(Engine.Instance.GetScreen(host.Screen.Monitor.Id));
            preview.Render(area);
            if (area.Finish().Commands.Count == 0) return false;
            var pixels = Assert.IsType<DrawPixels>(Assert.Single(area.Finish().Commands));
            Assert.Equal(new Color(1, 2, 3), pixels.Pixels.Span[0]);
            return true;
        }, timeout.Token);
        await host.Screen.InvokeAsync(() => Assert.Empty(Observer.AsyncSession.Search("old")));
        await UntilAsync(host, () =>
            Observer.Messages.Get(new("ready", BusShape.Integer))?.GetInt32() == 7 &&
            Observer.Messages.Get(new("computed", BusShape.Integer))?.GetInt32() == 9 &&
            Observer.Messages.Get(new("failure", BusShape.String))?.GetString()?.Contains("lookup failed") == true &&
            Observer.Messages.Get(new("started", BusShape.Boolean))?.GetBoolean() == true, timeout.Token);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await host.Screen.InvokeAsync(() =>
        {
            Observer.AsyncSession.Changed += () =>
            {
                if (Observer.AsyncSession.Results.Count != 0) changed.TrySetResult();
            };
            Assert.Empty(Observer.AsyncSession.Search("new"));
        });
        await changed.Task.WaitAsync(timeout.Token);
        await host.Screen.InvokeAsync(() =>
        {
            Assert.Equal("probe:new", Assert.Single(Observer.AsyncSession.Results).Title);
            host.Manager.Unload("probe");
            Assert.Equal(0, Observer.Bar.Order);
            Assert.Null(Observer.Messages.Get(new("reply", BusShape.Any)));
        });
    }
}
