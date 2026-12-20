using System.Diagnostics;
using WindowsTaskbarFramework.Core.Drawing;

namespace WindowsTaskbarFramework.Core.Animation;

/// <summary>One motion per component. Bind Value to any number of style getters.</summary>
public sealed class Motion(float rest = 0, float? whileHover = null, float? whilePressed = null,
    int durationMs = 120, bool linear = false)
{
    private readonly Signal<float> value = new(rest);
    private readonly float initial = rest;
    private float target = rest;
    private int revision;
    public float Value => value.Value;

    internal void Update(ScreenThread? screen, bool hover, bool pressed)
    {
        float next = (pressed ? whilePressed : null) ?? (hover ? whileHover : null) ?? initial;
        if (next == target) return;
        target = next;
        int version = ++revision;
        if (screen == null || durationMs <= 0) { value.Value = next; return; }
        float start = value.Value;
        long began = Stopwatch.GetTimestamp();
        Tick();
        void Tick()
        {
            if (version != revision) return;
            float t = (float)Stopwatch.GetElapsedTime(began).TotalMilliseconds / durationMs;
            if (t >= 1) { value.Value = next; return; }
            float progress = linear ? t : 1 - (1 - t) * (1 - t) * (1 - t);
            value.Value = start + (next - start) * progress;
            _ = Schedule();
        }
        async Task Schedule()
        {
            await Task.Delay(12).ConfigureAwait(false);
            screen.PostWindowAction(Tick);
        }
    }
}
