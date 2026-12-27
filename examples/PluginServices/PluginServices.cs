using WindowsTweakingFramework;
using static WindowsTweakingFramework.UI;

[Plugin("sample.services", Name = "Plugin Services", Version = "1.0",
    Description = "Demonstrates plugin bus, local settings, and asynchronous work.")]
public sealed class PluginServices : Plugin
{
    private static readonly BusContract Status = new("sample.services.status",
        ("text", BusField.String), ("count", BusField.Integer));
    private static readonly BusContract ReadCount = new("sample.services.read-count");
    private static readonly BusContract CountReply = new("sample.services.count-reply",
        ("count", BusField.Integer), ("ready", BusField.Boolean));

    public override void Initialize()
    {
        var count = Signal(0);
        var state = Signal("Loading...");
        var ready = false;
        var saving = false;
        var pending = false;
        var settingsKey = $"count/{Desktop.Monitor.Id}";

        _ = RunAsync(
            async token =>
            {
                try { return (Value: await Config.ReadAsync(settingsKey, 0, token), Error: (string?)null); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) { return (Value: 0, Error: (string?)error.Message); }
            },
            result =>
            {
                if (result.Error is not null) { state.Value = $"Load failed: {result.Error}"; return; }
                count.Value = result.Value;
                ready = true;
                state.Value = "Ready";
            });

        // Other plugins can subscribe to Status or invoke ReadCount using the same contracts.
        Bus.Subscribe(Status, message =>
            Console.WriteLine($"{message.GetProperty("text").GetString()} " +
                $"({message.GetProperty("count").GetInt64()})"));
        Bus.Handle(ReadCount, CountReply, _ =>
            CountReply.Message(("count", count.Value), ("ready", ready)));

        void SaveNext()
        {
            if (saving || !pending) return;
            saving = true;
            pending = false;
            var snapshot = count.Value;
            state.Value = "Saving...";
            _ = RunAsync(async token =>
            {
                try
                {
                    await Config.WriteAsync(settingsKey, snapshot, token);
                    return (string?)null;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) { return error.Message; }
            }, error =>
            {
                saving = false;
                // Never assign snapshot back to count: newer clicks may already exist.
                state.Value = error is null ? "Saved" : $"Save failed: {error}";
                SaveNext();
            });
        }

        void Change(int delta)
        {
            if (!ready) return;
            count.Value += delta;
            var snapshot = count.Value;
            Bus.Publish(Status, Status.Message(("text", "Count updated"), ("count", snapshot)));
            pending = true;
            SaveNext();
        }

        var bar = Desktop.Bar(Id, Edge.Top, 36);
        var region = bar.Region("counter", Auto);
        region.Widget("value", Text(() => $"Count: {count.Value} ({state.Value})").Padding(8));
        region.Widget("increment", Button(Text("+1"), () => Change(1)).Width(56));
        region.Widget("read", Button(Text("Read via bus"), () =>
        {
            var reply = Bus.Send(ReadCount, CountReply, ReadCount.Message());
            if (reply is { } data && data.GetProperty("ready").GetBoolean())
                state.Value = $"Bus count: {data.GetProperty("count").GetInt32()}";
        }).Width(120));
    }
}
