using WindowsTweakingFramework.Drawing;

namespace WindowsTweakingFramework.Tests;

public class ThemeTests
{
    [Plugin("colors")]
    public sealed class Provider : Plugin
    {
        internal static IThemeContribution Ocean = null!;
        public override void Initialize() =>
            Ocean = Themes.Add("ocean", "Ocean", new Theme { Accent = new(1, 2, 3) });
    }

    [Plugin("viewer")]
    public sealed class Viewer : Plugin
    {
        internal static IThemes Catalog = null!;
        public override void Initialize() => Catalog = Themes;
    }

    [Fact]
    public async Task SelectionAndForwardingFollowLoadUpdateAndUnload()
    {
        await using var host = new ScreenFixture(typeof(Provider), typeof(Viewer));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("viewer");
            var themes = Viewer.Catalog;
            var id = new Signal<string>("colors/ocean");
            var selected = themes.Get(() => id.Value);
            var alias = themes.Add("current", "Current", selected);
            var current = themes.Get("viewer/current");
            Assert.Same(current, themes.Get("viewer/current"));
            Assert.Equal(Theme.Default.Accent, current.Accent);
            host.Manager.Load("colors");
            Assert.Equal(new Color(1, 2, 3), current.Accent);
            Assert.Contains(themes.Available.Value, t => t.Id == "colors/ocean" && t.Owner.Id == "colors");
            var snapshot = current with { Muted = Colors.White };
            int accents = 0, backgrounds = 0;
            using var accent = new Binding(() =>
            {
                accents++;
                Assert.Equal(Colors.Black, current.Foreground);
            });
            using var background = new Binding(() => backgrounds++);
            accent.Read(() => current.Accent);
            background.Read(() => current.Background);
            var ocean = Provider.Ocean;
            ocean.Update(t => t with { Accent = Colors.White, Foreground = Colors.Black });
            Assert.Equal(1, accents);
            Assert.Equal(0, backgrounds);
            Assert.Equal(Colors.White, current.Accent);
            Assert.Equal(new Color(1, 2, 3), snapshot.Accent);
            id.Value = "viewer/current";
            Assert.Equal(Theme.Default.Accent, current.Accent);
            id.Value = "colors/ocean";
            Assert.Equal(Colors.White, current.Accent);
            host.Manager.Unload("colors");
            Assert.Equal(Theme.Default.Accent, current.Accent);
            Assert.Single(themes.Available.Value);
            Assert.Throws<ObjectDisposedException>(() => ocean.Update(t => t));
            host.Manager.Load("colors");
            Assert.Equal(new Color(1, 2, 3), current.Accent);
            alias.Update(t => t with { Accent = Colors.Black });
            Assert.Equal(Colors.Black, current.Accent);
            Assert.Equal(new Color(1, 2, 3), selected.Accent);
            alias.Dispose();
            Assert.Equal(Theme.Default.Accent, current.Accent);
        });
    }

    [Fact]
    public async Task ContributionsHaveIndependentOwnershipAndRejectDuplicates()
    {
        await using var host = new ScreenFixture(typeof(Viewer));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("viewer");
            var themes = Viewer.Catalog;
            var first = themes.Add("first", "First", Theme.Default);
            var second = themes.Add("second", "Second", Theme.Default);
            Assert.Throws<ArgumentException>(() => themes.Add("first", "Duplicate", Theme.Default));
            first.Update(t => t with { Background = Colors.White });
            Assert.Equal(Colors.White, first.Theme.Background);
            Assert.Equal(Theme.Default.Background, second.Theme.Background);
            first.Dispose();
            first.Dispose();
            Assert.Throws<ObjectDisposedException>(() => first.Update(t => t));
            Assert.Equal("viewer/second", Assert.Single(themes.Available.Value).Id);
        });
    }
}
