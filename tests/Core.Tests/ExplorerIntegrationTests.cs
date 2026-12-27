namespace WindowsTweakingFramework.Tests;

public sealed class ExplorerIntegrationTests
{
    private sealed class Resource(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    [Fact]
    public void HoldsAreSharedPerMonitorAndExpireOnRestartAndShutdown()
    {
        using var ready = new AutoResetEvent(false);
        List<nint> acquired = [], released = [];
        using var integration = new ExplorerIntegration(() => new(42, 1, 123, Known),
            _ => true, _ => ready.Set(), (_, monitor) =>
            {
                acquired.Add(monitor);
                return new Resource(() => released.Add(monitor));
            });
        Assert.True(ready.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Null(integration.TryKeepVisible(0));
        using var first = integration.TryKeepVisible(1)!;
        using var second = integration.TryKeepVisible(1)!;
        using var other = integration.TryKeepVisible(2)!;
        Assert.Equal(new nint[] { 1, 2 }, acquired);
        first.Dispose();
        first.Dispose();
        Assert.Empty(released);
        other.Dispose();
        Assert.Equal(new nint[] { 2 }, released);
        integration.Refresh();
        Assert.Equal(new nint[] { 2, 1 }, released);
        Assert.True(ready.WaitOne(TimeSpan.FromSeconds(5)));
        using var next = integration.TryKeepVisible(1)!;
        second.Dispose();
        Assert.Equal(2, released.Count);
        integration.Dispose();
        Assert.Equal(new nint[] { 2, 1, 1 }, released);
        Assert.Null(integration.TryKeepVisible(1));
    }

    [Fact]
    public void UnknownBuildAndLostOwnershipDisableHolds()
    {
        using var ready = new AutoResetEvent(false);
        bool owned = true;
        int acquired = 0, released = 0;
        var build = Known;
        using var integration = new ExplorerIntegration(() => new(42, 1, 123, build),
            _ => owned, _ => ready.Set(), (_, _) =>
            {
                acquired++;
                return new Resource(() => released++);
            });
        Assert.True(ready.WaitOne(TimeSpan.FromSeconds(5)));
        using var hold = integration.TryKeepVisible(1);
        Assert.NotNull(hold);
        owned = false;
        Assert.Null(integration.TryKeepVisible(1));
        Assert.Equal(1, released);
        Assert.True(ready.WaitOne(TimeSpan.FromSeconds(5)));
        build = default;
        owned = true;
        integration.Refresh();
        Assert.True(ready.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Null(integration.TryKeepVisible(1));
        Assert.Equal(1, acquired);
    }

    [Fact]
    public void HoldRequestRediscoversShellAfterMissedRestart()
    {
        using var ready = new AutoResetEvent(false);
        int pid = 42;
        using var integration = new ExplorerIntegration(() => new(pid, 1, 123, Known),
            session => session.Pid == pid, _ => ready.Set(), (_, _) => new Resource(() => { }));
        Assert.True(ready.WaitOne(TimeSpan.FromSeconds(5)));
        pid++;
        Assert.Null(integration.TryKeepVisible(1));
        Assert.True(ready.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Equal(pid, integration.Current?.Pid);
        using var hold = integration.TryKeepVisible(1);
        Assert.NotNull(hold);
    }

    [Fact]
    public void UnavailableOrFailingHoldDoesNotPreventCleanup()
    {
        List<string> errors = [];
        var session = new ExplorerIntegration.Session(42, 1, 123, Known);
        Assert.Null(new TaskbarVisibility((_, _) => null, errors.Add).TryKeepVisible(session, 1));
        int released = 0;
        var visibility = new TaskbarVisibility((_, monitor) => monitor switch
        {
            1 => throw new InvalidOperationException("acquire"),
            2 => new Resource(() => throw new InvalidOperationException("release")),
            _ => new Resource(() => released++)
        }, errors.Add);
        Assert.Null(visibility.TryKeepVisible(session, 1));
        using var broken = visibility.TryKeepVisible(session, 2);
        using var good = visibility.TryKeepVisible(session, 3);
        visibility.Reset();
        Assert.Equal(1, released);
        Assert.Equal(new[] { "acquire", "release" }, errors);
    }

    private static readonly ExplorerIntegration.Build Known = new(
        new(new("786A3A16-1D8F-A48D-74B7-D7EE48508A9D"), 1),
        new(new("F0063490-8704-4EE4-AF8D-328EDFB47BC5"), 1));

    [Fact]
    public void BothComponentsMustMatch()
    {
        Assert.True(Known.Recognized);
        Assert.False((Known with { Taskbar = Known.Taskbar with { Age = 2 } }).Recognized);
        Assert.False((Known with { View = Known.View with { Guid = Guid.Empty } }).Recognized);
        Assert.False(default(ExplorerIntegration.Build).Recognized);
    }

    [Fact]
    public void RestartDiscardsInFlightResultAndRechecksOwnership()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var done = new AutoResetEvent(false);
        int calls = 0;
        bool owned = true;
        ExplorerIntegration.Session Inspect()
        {
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                started.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            }
            return new(42, call, 123, call == 1 ? Known : default);
        }

        using var integration = new ExplorerIntegration(Inspect, _ => owned, _ => done.Set(), (_, _) => null);
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        integration.Refresh();
        integration.Refresh();
        Assert.Null(integration.Current);
        release.Set();
        Assert.True(done.WaitOne(TimeSpan.FromSeconds(5)));
        var current = Assert.IsType<ExplorerIntegration.Session>(integration.Current);
        Assert.Equal(2, current.Started);
        Assert.False(current.Modules.Recognized);
        Assert.Same(current, integration.Current);
        Assert.Equal(2, calls);
        owned = false;
        Assert.Null(integration.Current);
    }

    [Fact]
    public void FailureClearsSessionAndNextRefreshCanRecover()
    {
        using var done = new AutoResetEvent(false);
        int calls = 0;
        using var integration = new ExplorerIntegration(
            () => ++calls == 2 ? throw new BadImageFormatException() : new(42, calls, 123, Known),
            _ => true, _ => done.Set(), (_, _) => null);
        Assert.True(done.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.NotNull(integration.Current);
        integration.Refresh();
        Assert.True(done.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Null(integration.Current);
        integration.Refresh();
        Assert.True(done.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Equal(3, integration.Current?.Started);
    }
}
