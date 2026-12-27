using WindowsTweakingFramework.Rendering;
using static WindowsTweakingFramework.UI;

namespace WindowsTweakingFramework.BuiltIn;

[Plugin("core.start-clock", Name = "Start clock")]
internal sealed class StartClockPlugin : Plugin
{
    public override void Initialize()
    {
        var now = Clock(seconds: 1);
        StartMenu(Text(() => now.Value.ToString("T")).FontSize(17).Font(Chrome.Semibold)
            .Color(Chrome.Foreground).Padding(10));
    }
}
