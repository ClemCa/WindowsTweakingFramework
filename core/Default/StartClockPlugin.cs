using WindowsTweakingFramework.Rendering;
using static WindowsTweakingFramework.UI;

namespace WindowsTweakingFramework.BuiltIn;

[Plugin("core.start-clock", Name = "Start clock")]
internal sealed class StartClockPlugin : Plugin
{
    internal static UiNode Display(IReadOnlySignal<DateTime> now)
    {
        var clock = Text(() => now.Value.ToString("T")).FontSize(17).Font(Chrome.Semibold)
            .ContentAlign(Alignment.Center).Color(Chrome.Foreground).Padding(10);
        // Keep local separators and the day period, reserving two digits even for a single-hour format.
        clock.TextSample = new string(DateTime.Today.AddHours(12).ToString("T")
            .Select(c => char.IsDigit(c) ? '0' : c).ToArray());
        return clock;
    }

    public override void Initialize()
    {
        StartMenu(Display(Clock(seconds: 1)));
    }
}
