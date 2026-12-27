using WindowsTweakingFramework.Drawing;

namespace WindowsTweakingFramework.Tests;

public class PaletteStyleTests
{
    [Fact]
    public void UnstyledRemovesChromeButKeepsPlainTextAndInteraction()
    {
        var branded = PaletteTheme.Default.Backdrop(Colors.White)
            .SearchBox(.4f, .2f, Colors.Black, new("Arial"), 48, .3f)
            .Results(Colors.Black, new("Arial", 700), 21, 30)
            .TextColors(Colors.White, Colors.White, Colors.White)
            with { Title = "Switch", SearchHint = "Type", TabToConfirm = true };
        var plain = branded.Unstyled();
        var layout = Assert.IsType<PaletteTheme.Layout>(plain.Custom);
        Assert.Equal(Colors.Black, layout.Foreground);
        Assert.Equal(Typeface.Default, layout.QueryFont);
        Assert.Equal(Typeface.Default, layout.RowFont);
        Assert.Equal(12, layout.RowSize);
        Assert.Equal(0, layout.Radius);
        Assert.Equal(default, layout.Box);
        Assert.Equal(default, layout.Results);
        Assert.Equal(default, layout.Backdrop);
        Assert.Equal(default, plain.Selection);
        Assert.Null(layout.Logo);
        Assert.False(plain.HighlightMatches);
        Assert.True(plain.TabToConfirm);
        Assert.Equal("Switch", plain.Title);
        Assert.Equal("Type", plain.SearchHint);
        Assert.Equal(plain, plain.Unstyled());
        Assert.Equal(48, branded.Custom!.QuerySize);
        Assert.Null(PaletteTheme.Default.Custom);
    }

    [Fact]
    public void InvalidDimensionsAreRejectedBeforeOpening()
    {
        var theme = PaletteTheme.Default.Unstyled();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            theme.SearchBox(float.NaN, .2f, default, Typeface.Default, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            theme.Results(default, Typeface.Default, 30, 20));
    }

    [Fact]
    public void DisposedOrInactiveHotkeysCannotFire()
    {
        var bindings = new KeyboardBindings();
        bool pressed = false;
        var key = bindings.Hotkey(Key.F5, () => pressed = true);
        Assert.False(key.IsRegistered);
        bindings.Press(1);
        key.Dispose();
        key.Dispose();
        bindings.Press(1);
        Assert.False(pressed);
    }

    [Fact]
    public void ListenersCanUnsubscribeDuringKeyDispatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bindings = new KeyboardBindings();
        List<KeyEvent> events = [];
        IDisposable? first = null;
        first = bindings.Listen(e => { events.Add(e); first!.Dispose(); });
        using var second = bindings.Listen(events.Add);
        bindings.Observe(0x100, (int)Key.K, 1 << 30);
        bindings.Observe(0x101, (int)Key.K, 1 << 30);
        Assert.Equal(3, events.Count);
        Assert.Equal(events[0], events[1]);
        Assert.True(events[0].IsRepeat);
        Assert.False(events[2].IsRepeat);
        Assert.False(events[2].IsDown);
    }
}
