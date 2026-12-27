using WindowsTweakingFramework.Hosting;

namespace WindowsTweakingFramework.Tests;

internal sealed class ScreenFixture : IAsyncDisposable
{
    internal readonly ScreenThread Screen;
    internal readonly PluginManager Manager;
    internal readonly List<(string Id, Exception Error)> Errors = [];

    internal ScreenFixture(params Type[] plugins) : this(Guid.NewGuid().ToString(), plugins) { }

    internal ScreenFixture(string id, params Type[] plugins)
    {
        Engine.Instance.SetScreen(id, 800, 600);
        Screen = Engine.Instance.StartScreenThread(id);
        Screen.ReportFailure = (id, error) => Errors.Add((id, error));
        Manager = new(Screen, Screen.ReportFailure);
        Screen.Stopping += Manager.Shutdown;
        foreach (var type in plugins) Manager.Register(new(type));
    }

    public async ValueTask DisposeAsync()
    {
        await Screen.DisposeAsync();
        Engine.Instance.ForgetScreen(Screen.Monitor);
        Assert.Empty(Errors);
    }
}
