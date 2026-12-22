namespace WindowsTaskbarFramework.Tests;

public class RecoveryTests
{
    [Theory]
    [InlineData(0u, 8u)]
    [InlineData(1u, 9u)]
    public void GuardPreservesOtherFlagsAndSkipsMissingOrReusedWindows(uint initial, uint expected)
    {
        var guard = new Restoration();
        uint state = guard.EnableAutoHide(initial) ?? initial;
        Assert.Null(guard.EnableAutoHide(state));
        state |= 8;
        guard.Remember(1, 10);
        guard.Remember(1, 10);
        guard.Remember(2, 20);
        guard.Remember(3, 30);
        List<nint> shown = [];
        guard.Restore(() => state, value => state = value,
            hwnd => hwnd switch { 1 => 10u, 2 => 21u, _ => null }, shown.Add);
        Assert.Equal(expected, state);
        Assert.Equal((nint)1, Assert.Single(shown));
    }

    [Fact]
    public void RecoveryCountsOnlyFailuresWithinTheLastMinute()
    {
        var window = new CrashWindow();
        for (int i = 0; i < CrashWindow.Limit; i++) Assert.Equal(i + 1, window.Record(i));
        Assert.Equal(CrashWindow.Limit, window.Record(60_000));
        Assert.Equal(1, window.Record(120_000));
    }
}
