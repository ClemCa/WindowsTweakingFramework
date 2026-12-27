using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using static WindowsTweakingFramework.UI;

[Plugin("org.windowstweakingframework.examples.counter", Name = "Counter", Description = "A per-display taskbar counter.", Version = "1.0")]
public sealed class Counter : Plugin
{
    public override void Initialize()
    {
        var count = Signal(0);
        string Label() => $"Count: {count.Value}";
        void Increment() => count.Value = checked(count.Value + 1);

        Settings.Widget("counter", Row(
            Text(Label).Width(Fill),
            Button(Text("Increment"), Increment).Label("Increment").Width(120).Height(36))
            .Size(Fill));

        var bar = Desktop.Bar(Id, Edge.Top, 36);
        var region = bar.Region("counter", Fill);
        region.Widget("count", Text(Label).Padding(8));
        region.Widget("increment", Button(Text("Increment"), Increment)
            .Label("Increment").Padding(8).Height(36));
    }
}
