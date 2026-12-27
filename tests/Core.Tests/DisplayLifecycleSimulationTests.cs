using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework.Rendering;

namespace WindowsTweakingFramework.Tests;

public class DisplayLifecycleSimulationTests
{
    [Plugin("test.display")]
    public sealed class DisplayProbe : Plugin
    {
        internal static DisplayProbe Current = null!;
        public override void Initialize()
        {
            Current = this;
            Settings.Widget("test", UI.Text("Attached"));
            var contract = new BusContract("test.display.ready", ("ready", BusField.Boolean));
            Bus.Set(contract, contract.Message(("ready", true)));
        }
    }

    [Fact]
    public async Task ReusingMonitorIdStartsFreshScreenServicesAndRejectsLateDispatch()
    {
        string id = Guid.NewGuid().ToString();
        ScreenThread? retired = null;
        for (int i = 0; i < 10; i++)
        {
            await using (var fixture = new ScreenFixture(id, typeof(DisplayProbe)))
            {
                var screen = fixture.Screen;
                await screen.InvokeAsync(() =>
                {
                    Assert.NotSame(retired?.Monitor, screen.Monitor);
                    Assert.Empty(screen.BusEntries);
                    Assert.Empty(screen.Settings.Snapshot());
                    fixture.Manager.Load("test.display");
                    Assert.Single(screen.Settings.Snapshot());
                    Assert.Single(screen.BusEntries);
                    Assert.False(DisplayProbe.Current.Stopping.IsCancellationRequested);
                });
                retired = screen;
            }
            Assert.True(DisplayProbe.Current.Stopping.IsCancellationRequested);
            Assert.Empty(retired.BusEntries);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => retired.InvokeAsync(() => { }));
            Assert.Throws<KeyNotFoundException>(() => Engine.Instance.GetScreen(id));
        }
    }

    [Fact]
    public void UnplugReconnectAndGeometryChangeReconcileByStableId()
    {
        Windows.DisplayInfo main = new("main", 0, 0, 1920, 1080, 1, true);
        Windows.DisplayInfo external = new("external", 1920, 0, 2560, 1440, 1, false);
        string[] active = ["main", "external"];
        Assert.Empty(WindowsHost.DetachedScreens(active, [main, external]));
        Assert.Equal(["external"], WindowsHost.DetachedScreens(active, [main with { Width = 1600 }]));
        Assert.Empty(WindowsHost.DetachedScreens(["main"], [external, main]));
        Assert.Equal(active, WindowsHost.DetachedScreens(active, []));
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(7, true)]
    [InlineData(18, true)]
    [InlineData(4, false)]
    [InlineData(0, false)]
    public void OnlyResumePowerNotificationsTriggerRefresh(uint notification, bool expected) =>
        Assert.Equal(expected, WindowsHost.IsResume(notification));

    [Fact]
    public void ExplorerRestartForgetsRegistrationAndAcceptedPosition()
    {
        var registration = new AppBarRegistration<int>();
        int registrations = 0, placements = 0, removals = 0;
        void Arrange()
        {
            registration.Ensure(() => { registrations++; return true; });
            registration.Place(42, () => { placements++; return 42; });
        }
        Arrange();
        Arrange();
        Assert.Equal((1, 1), (registrations, placements));
        registration.ExplorerRestarted();
        Arrange();
        Assert.Equal((2, 2), (registrations, placements));
        registration.Remove(() => removals++);
        registration.Remove(() => removals++);
        Assert.Equal(1, removals);
    }

    [Fact]
    public void FailedRegistrationOrPlacementCanBeRetried()
    {
        var registration = new AppBarRegistration<int>();
        Assert.Throws<InvalidOperationException>(() => registration.Ensure(() => false));
        registration.Ensure(() => true);
        Assert.Throws<InvalidOperationException>(() => registration.Place(1, () => throw new InvalidOperationException()));
        int attempts = 0;
        registration.Place(1, () => { attempts++; return 1; });
        Assert.Equal(1, attempts);
    }
}
