using static WindowsTweakingFramework.UI;

namespace WindowsTweakingFramework.Tests;

public class LifetimeTests
{
    [Plugin("watcher")]
    public sealed class Watcher : Plugin
    {
        internal static Watcher Instance = null!;
        internal Contributions<string> Reader = null!;
        internal int Calls;
        internal void Subscribe() => Desktop.Changed += OnChange;
        internal IDisposable Publish() => Contribute("attached.type", new object());
        private void OnChange()
        {
            Calls++;
            Settings.Widget("from-event", Text("Attached"));
        }
        public override void Initialize()
        {
            Instance = this;
            Desktop.WhenAvailable("bar", _ =>
            {
                Reader = ContributionType<string>("attached.type");
                Subscribe();
            });
        }
    }

    [Fact]
    public async Task DesktopEventsAndContributionContractsEndWithAttachment()
    {
        await using var host = new ScreenFixture(typeof(Parent), typeof(Watcher));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("watcher");
            host.Manager.Load("parent");
            var watcher = Watcher.Instance;
            Assert.Throws<InvalidOperationException>(watcher.Publish);
            host.Screen.UpdateDesktop(new(host.Screen.Monitor.Id, 0, 0, 800, 600, 1, true), false, [], 1);
            Assert.Single(host.Screen.Settings.Snapshot());
            host.Manager.Unload("parent");
            Assert.Empty(host.Screen.Settings.Snapshot());
            host.Screen.UpdateDesktop(host.Screen.Display!, false, [], 2);
            Assert.Equal(1, watcher.Calls);
            Assert.Throws<ObjectDisposedException>(() => watcher.Reader.Get());
            using var replacement = watcher.Publish();
        });
        Assert.Throws<InvalidOperationException>(Watcher.Instance.Subscribe);
    }

    [Plugin("parent")]
    public sealed class Parent : Plugin
    {
        public static IRegion Region = null!;
        public override void Initialize() => Region = Desktop.Bar("bar", Edge.Top, 40).Region("tools", Fill);
    }

    [Plugin("child", Author = "Plugin author")]
    public sealed class Child : Plugin
    {
        public static CancellationToken Token;
        public override void Initialize()
        {
            Desktop.GetBar("bar").GetRegion("tools").Widget("button", widget =>
            {
                Token = widget.Stopping;
                return Text("Ready");
            });
        }
    }

    [Plugin("broken")]
    public sealed class Broken : Plugin
    {
        public override void Initialize()
        {
            Desktop.GetBar("bar").GetRegion("tools").Widget("partial", Text("Partial"));
            throw new InvalidOperationException("Failed initialization");
        }
    }

    [Fact]
    public async Task ForeignItemsKeepCreatorMetadataAndFollowBothLifetimes()
    {
        await using var host = new ScreenFixture(typeof(Parent), typeof(Child), typeof(Broken));
        var manager = host.Manager;
        await host.Screen.InvokeAsync(() =>
        {
            manager.Load("parent");
            Assert.Throws<InvalidOperationException>(() => manager.Load("broken"));
            Assert.Empty(Parent.Region.Items);
            Assert.Single(manager.Loaded);
            manager.Load("child");
            var owner = Parent.Region.GetItem("button").Owner;
            Assert.Same(manager.Get("child"), owner);
            Assert.Equal("Plugin author", owner.Author);
            Assert.False(Child.Token.IsCancellationRequested);
            manager.Unload("child");
            Assert.True(Child.Token.IsCancellationRequested);
            Assert.Empty(Parent.Region.Items);
            manager.Load("child");
            manager.Unload("parent");
            Assert.True(Child.Token.IsCancellationRequested);
            Assert.True(manager.IsLoaded("child"));
        });
    }
}
