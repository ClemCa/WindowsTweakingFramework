namespace WindowsTweakingFramework;

/// <summary>Local wall time, refreshed on interval boundaries. Defaults to one minute.</summary>
public delegate IReadOnlySignal<DateTime> ClockSource(TimeSpan? interval = null,
    double? seconds = null, double? minutes = null, double? hours = null);

public abstract partial class Plugin
{
    protected ClockSource Clock => field ??= CreateClock;

    private IReadOnlySignal<DateTime> CreateClock(TimeSpan? interval, double? seconds, double? minutes, double? hours)
    {
        var period = ClockExtensions.Period(interval, seconds, minutes, hours);
        var now = new Signal<DateTime>(DateTime.Now);
        Schedule(period, null, now);
        return now;
    }

    internal IDisposable Schedule(TimeSpan period, Func<CancellationToken, Task>? work, Signal<DateTime>? time)
    {
        Stopping.ThrowIfCancellationRequested();
        var scope = CaptureScope();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Stopping);
        var token = cancellation.Token;
        var registration = new ScheduleRegistration(() =>
        {
            ContributionRegistry.VerifyThread(this);
            if (!token.IsCancellationRequested) cancellation.Cancel();
        });
        scope.Cleanup.Add(registration.Dispose);
        _ = Run();
        return registration;

        async Task Run()
        {
            try
            {
                while (!token.IsCancellationRequested && !scope.Closed)
                {
                    if (work != null)
                    {
                        using var restore = scope.Enter();
                        await work(token);
                    }
                    var delay = time == null ? period : TimeSpan.FromTicks(period.Ticks - DateTime.Now.Ticks % period.Ticks);
                    await Task.Delay(delay < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : delay, token);
                    if (time != null && !token.IsCancellationRequested && !scope.Closed)
                    {
                        using var restore = scope.Enter();
                        time.Value = DateTime.Now;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e) when (screen.ReportFailure != null) { screen.ReportFailure(Id, e); }
            finally
            {
                scope.Cleanup.Remove(registration.Dispose);
                registration.End();
                cancellation.Dispose();
            }
        }
    }

    private sealed class ScheduleRegistration(Action cancel) : IDisposable
    {
        private Action? stop = cancel;
        public void Dispose() => stop?.Invoke();
        internal void End() => stop = null;
    }
}

public static class ClockExtensions
{
    internal static TimeSpan Period(TimeSpan? interval, double? seconds, double? minutes, double? hours)
    {
        if (interval.HasValue && (seconds.HasValue || minutes.HasValue || hours.HasValue))
            throw new ArgumentException("Choose a TimeSpan or named units.");
        if (seconds < 0 || minutes < 0 || hours < 0) throw new ArgumentOutOfRangeException(nameof(interval));
        var period = interval ?? (seconds == null && minutes == null && hours == null
            ? TimeSpan.FromMinutes(1)
            : TimeSpan.FromSeconds((seconds ?? 0) + (minutes ?? 0) * 60 + (hours ?? 0) * 3600));
        if (period.TotalMilliseconds is < 1 or > 4294967294)
            throw new ArgumentOutOfRangeException(nameof(interval));
        return period;
    }

    [Obsolete("No interval specified. Clock.Every defaults to one minute. Specify minutes: 1 to confirm.", DiagnosticId = "WTF001")]
    public static IDisposable Every(this ClockSource clock, Func<CancellationToken, Task> work) =>
        clock.Every(1, work);

    public static IDisposable Every(this ClockSource clock, double minutes, Func<CancellationToken, Task> callback) =>
        clock.Every(callback, minutes: minutes);

    public static IDisposable Every(this ClockSource clock, TimeSpan interval, Func<CancellationToken, Task> callback) =>
        clock.Every(callback, interval: interval);

    /// <summary>Run immediately and wait one interval after each completion. Calls never overlap.</summary>
    public static IDisposable Every(this ClockSource clock, Func<CancellationToken, Task> work,
        TimeSpan? interval = null, double? seconds = null, double? minutes = null, double? hours = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (clock.Target is not Plugin owner) throw new ArgumentException("Use the plugin's Clock.", nameof(clock));
        return owner.Schedule(Period(interval, seconds, minutes, hours), work, null);
    }
}
