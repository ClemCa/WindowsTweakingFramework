using WindowsTweakingFramework;
using static WindowsTweakingFramework.UI;

[Plugin("sample.services", Name = "Plugin Services", Version = "1.0",
    Description = "A persistent per-display counter with plugin bus requests and notifications.")]
public sealed class PluginServices : Plugin
{
    private static readonly BusContract Status = new("sample.services.status",
        ("text", BusField.String), ("count", BusField.Integer));
    private static readonly BusContract ReadCount = new("sample.services.read-count");
    private static readonly BusContract CountReply = new("sample.services.count-reply",
        ("count", BusField.Integer), ("ready", BusField.Boolean));

    public override void Initialize()
    {
        var state = Signal("Loading...");
        var ready = false;
        var count = Config.PerMonitor.Signal("count", 0, error =>
        {
            if (error != null)
            {
                state.Value = $"{(ready ? "Save" : "Load")} failed: {error.Message}";
                return;
            }
            state.Value = ready ? "Saved" : "Ready";
            ready = true;
        });

        // Other plugins can subscribe to Status or invoke ReadCount using the same contracts.
        Bus.Subscribe(Status, message =>
            Console.WriteLine($"{message.GetProperty("text").GetString()} " +
                $"({message.GetProperty("count").GetInt64()})"));
        Bus.Handle(ReadCount, CountReply, _ =>
            CountReply.Message(("count", count.Value), ("ready", ready)));

        void Change(int delta)
        {
            if (!ready) return;
            state.Value = "Saving...";
            count.Value += delta;
            Bus.Publish(Status, Status.Message(("text", "Count updated"), ("count", count.Value)));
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
