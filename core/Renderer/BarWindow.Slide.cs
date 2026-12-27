using System.Diagnostics;

namespace WindowsTweakingFramework.Rendering;

internal sealed partial class BarWindow
{
    private bool? concealed;
    private Edge slideEdge;
    private float slideFrom, slideSeconds;
    private long slideStart;
    private int slideVersion;
    private bool slidingOut;

    private void UpdateSlide()
    {
        bool hide = Collapsed;
        if (concealed == hide && slideEdge == edge) return;
        int version = ++slideVersion;
        float target = hide ? 1 : 0;
        float from = target;
        if (concealed.HasValue && slideEdge == edge && autoHide)
        {
            float previous = concealed.Value ? 1 : 0;
            float remaining = slideSeconds <= 0 ? 0 : Math.Max(0,
                1 - (float)Stopwatch.GetElapsedTime(slideStart).TotalSeconds / slideSeconds);
            from = previous + (slideFrom - previous) * remaining * remaining;
        }
        slideFrom = from;
        slideSeconds = MathF.Abs(target - from) * (hide ? .13f : .115f);
        slideStart = Stopwatch.GetTimestamp();
        slideEdge = edge;
        renderer!.Slide(edge, from, target, slideSeconds);
        concealed = hide;
        slidingOut = hide && slideSeconds > 0;
        if (hide)
        {
            pointer = null;
            ClearInput();
            if (slidingOut) _ = FinishSlideAsync(version, (int)(slideSeconds * 1000) + 20);
        }
    }

    private async Task FinishSlideAsync(int version, int milliseconds)
    {
        await Task.Delay(milliseconds).ConfigureAwait(false);
        screen.PostWindowAction(() =>
        {
            if (version != slideVersion) return;
            slidingOut = false;
            ScheduleMovement();
        });
    }
}
