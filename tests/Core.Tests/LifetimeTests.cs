using static WindowsTaskbarFramework.UI;

namespace WindowsTaskbarFramework.Tests;

public class LifetimeTests
{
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
