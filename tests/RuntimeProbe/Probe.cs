using WindowsTweakingFramework;
using static WindowsTweakingFramework.UI;

[Plugin("test.runtime-probe")]
public sealed class Probe : Plugin
{
    public override void Initialize()
    {
        if (!Desktop.Monitor.IsMain || Environment.GetEnvironmentVariable("WTF_VERIFY_RUNTIME") != "1") return;
        var bar = Desktop.Bar(Id, Edge.Top, 32);
        bar.AutoHide = false;
        bar.Region("probe", Fill).Widget("label", Text("Checking Explorer recovery"));
        _ = Check(bar);
    }

    private async Task Check(IBar bar)
    {
        const string key = @"../probe\count";
        try
        {
            int previous = await Config.ReadAsync(key, 0);
            await Task.Delay(500, Stopping);
            if (previous == 0)
            {
                await using var guard = await bar.ReplaceExplorerAsync(Stopping);
                await Task.Delay(300, Stopping);
                if (!Desktop.TaskbarReplaced) throw new InvalidOperationException("Guard exited early");
            }
            await Config.WriteAsync(key, previous + 1);
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
        catch (Exception e) { await Config.WriteAsync("error", e.ToString()); }
    }
}
