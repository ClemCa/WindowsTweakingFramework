using WindowsTweakingFramework.Rendering;
using static WindowsTweakingFramework.UI;

namespace WindowsTweakingFramework.Tests;

public class SettingsTests
{
    [Plugin("preferences", Name = "Preferences")]
    public sealed class Preferences : Plugin
    {
        internal static Preferences Instance = null!;
        internal SettingsPage Page => Settings.Page("preferences", "Preferences");
        internal SettingsPage Private => Settings;
        internal int Clicks;
        internal int Builds;
        public override void Initialize()
        {
            Instance = this;
            var clicks = Signal(0);
            Page.Widget("action", layout =>
            {
                Builds++;
                return Button(Text(() => $"Clicks: {clicks.Value}"), () => Clicks = ++clicks.Value).Size(Fill);
            });
        }
    }

    [Plugin("extension")]
    public sealed class Extension : Plugin
    {
        public override void Initialize()
        {
            Settings.Page("preferences").Widget("action", Text("Shared"), order: -1);
            Desktop.WhenAvailable("target", _ => Settings.Widget("attached", Text("Attached")));
        }
    }

    [Plugin("target")]
    public sealed class Target : Plugin
    {
        public override void Initialize() => Desktop.Bar("target", Edge.Top, 36).Visible = false;
    }

    [Fact]
    public async Task PrivateAndSharedPagesHaveSeparateIdentitiesAndTitlesFollowActiveContributors()
    {
        await using var host = new ScreenFixture(typeof(Preferences), typeof(Extension));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("extension");
            var registry = host.Screen.Settings;
            var shared = Assert.Single(registry.Snapshot()).Page;
            Assert.Equal("preferences", shared.Title);
            host.Manager.Load("preferences");
            Assert.Equal("Preferences", shared.Title);
            var own = Preferences.Instance.Private;
            using (own.Widget("action", Text("Private")))
            {
                Assert.Null(own.SharedId);
                Assert.Equal(2, registry.Snapshot().Select(r => r.Page.Key).Distinct().Count());
            }
            host.Manager.Unload("preferences");
            Assert.Equal("preferences", shared.Title);
            host.Manager.Load("preferences");
            Assert.Equal("Preferences", shared.Title);
        });
    }

    [Fact]
    public async Task RowsAreOwnedOrderedAndRemovedWithTheirScope()
    {
        await using var host = new ScreenFixture(typeof(Preferences), typeof(Extension), typeof(Target));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("extension");
            host.Manager.Load("preferences");
            var registry = host.Screen.Settings;
            Assert.Equal(["extension", "preferences"], registry.Snapshot().Select(r => r.Owner.Id));
            Assert.Equal(0, Preferences.Instance.Builds);
            var page = Preferences.Instance.Page;
            Assert.Throws<InvalidOperationException>(() => page.Widget("action", Text("Duplicate")));
            Assert.Throws<ArgumentOutOfRangeException>(() => page.Widget("bad", Text("Bad"), float.NaN));
            using (page.Widget("temporary", Text("Temporary"))) Assert.Equal(3, registry.Snapshot().Length);
            host.Manager.Load("target");
            Assert.Contains(registry.Snapshot(), r => r.Id == "attached");
            host.Manager.Unload("target");
            Assert.DoesNotContain(registry.Snapshot(), r => r.Id == "attached");
            host.Manager.Unload("extension");
            Assert.Equal("preferences", Assert.Single(registry.Snapshot()).Owner.Id);
        });
        Assert.Throws<InvalidOperationException>(() => Preferences.Instance.Page.Widget("offscreen", Text("No")));
    }

    [Fact]
    public async Task OpenPageHandlesClicksAndReleasesUnloadedWidgets()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return;
        await using var host = new ScreenFixture(typeof(Preferences));
        SettingsWindow window = null!;
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("preferences");
            window = new(host.Screen, error => throw error);
            window.Open(show: false);
            Assert.Equal(1, Preferences.Instance.Builds);
            window.Pointer(0x201, 280, 90);
            window.Pointer(0x202, 280, 90);
            Assert.Equal(1, Preferences.Instance.Clicks);
            window.Navigate(reverse: true);
            window.Activate();
            Assert.Equal(2, Preferences.Instance.Clicks);
        });
        await host.Screen.InvokeAsync(() =>
        {
            var row = Assert.Single(host.Screen.Settings.Snapshot());
            Assert.False(row.Content!.NeedsRender);
            host.Manager.Unload("preferences");
            Assert.Null(row.Content);
            window.Activate();
            window.Pointer(0x201, 280, 90);
            window.Pointer(0x202, 280, 90);
            Assert.Equal(2, Preferences.Instance.Clicks);
        });
        await host.Screen.InvokeAsync(() => host.Manager.Load("preferences"));
        await host.Screen.InvokeAsync(() =>
        {
            using (window)
                Assert.Equal(1, Preferences.Instance.Builds);
            Assert.Null(Assert.Single(host.Screen.Settings.Snapshot()).Content);
        });
    }
}
