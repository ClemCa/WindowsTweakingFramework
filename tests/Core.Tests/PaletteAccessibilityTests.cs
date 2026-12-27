using WindowsTweakingFramework;
using WindowsTweakingFramework.Rendering;

public class PaletteAccessibilityTests
{
    [Fact]
    public void NamesDescribeEntriesAndRunnablePreviews()
    {
        Assert.Equal("Terminal, Apps", PaletteAccessibility.Name(new("Terminal", "Apps", () => { }), null));
        Assert.Equal("Terminal", PaletteAccessibility.Name(new("Terminal", "", () => { }), null));
        Assert.Equal("Answer", PaletteAccessibility.Name(null, new("Answer")));
        Assert.Equal("Answer, Copy", PaletteAccessibility.Name(null, new("Answer", _ => false, "Copy")));
    }

    [Fact]
    public void StatusDescribesSelectionEmptyResultsAndFeedback()
    {
        Assert.Equal("No results", PaletteAccessibility.Status(0, 0, "", null));
        Assert.Equal("1 result. Answer, 1 of 1. Copied",
            PaletteAccessibility.Status(1, 0, "Answer", "Copied"));
        Assert.Equal("3 results. Terminal, 2 of 3",
            PaletteAccessibility.Status(3, 1, "Terminal", null));
    }

    [Fact]
    public void OldResultIdsDoNotResolveInNextGeneration()
    {
        int id = PaletteAccessibility.Id(4, 3);
        Assert.Equal(3, PaletteAccessibility.Index(4, id));
        Assert.True(PaletteAccessibility.Index(5, id) < 0);
    }
}
