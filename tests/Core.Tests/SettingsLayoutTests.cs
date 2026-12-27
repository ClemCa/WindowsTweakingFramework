using WindowsTweakingFramework.Rendering;

namespace WindowsTweakingFramework.Tests;

public class SettingsLayoutTests
{
    [Theory]
    [InlineData(760, 500, false)]
    [InlineData(319, 179, true)]
    [InlineData(760, 120, true)]
    [InlineData(30, 20, true)]
    public void LayoutKeepsRegionsInsideWindow(float width, float height, bool compact)
    {
        var layout = new SettingsLayout(width, height);
        Assert.Equal(compact, layout.Compact);
        foreach (var rect in compact
            ? new[] { layout.Close, layout.Previous, layout.Next, layout.Title, layout.Body }
            : new[] { layout.Close, layout.Body })
        {
            Assert.True(rect.X >= 0 && rect.Y >= 0 && rect.Width >= 0 && rect.Height >= 0);
            Assert.True(rect.X + rect.Width <= width && rect.Y + rect.Height <= height);
        }
        Assert.True(layout.Body.Width > 0 && layout.Body.Height > 0);
        if (compact)
        {
            Assert.True(layout.Previous.X + layout.Previous.Width <= layout.Next.X);
            Assert.True(layout.Next.X + layout.Next.Width <= layout.Title.X);
            Assert.True(layout.Title.X + layout.Title.Width <= layout.Close.X);
            Assert.True(layout.Close.Y + layout.Close.Height <= layout.Body.Y);
        }
    }

    [Theory]
    [InlineData(1000, 760)]
    [InlineData(320, 304)]
    [InlineData(20, 20)]
    [InlineData(1, 1)]
    public void WindowExtentFitsSmallWorkAreas(int available, int expected)
    {
        Assert.Equal(expected, SettingsLayout.WindowExtent(available, 760, 1));
    }
}
