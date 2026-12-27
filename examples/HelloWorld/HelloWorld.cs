using WindowsTweakingFramework;
using WindowsTweakingFramework.BuiltIn;
using WindowsTweakingFramework.Drawing;
using static WindowsTweakingFramework.UI;

[Plugin("sample.hello", Name = "Hello World", Version = "1.0")]
public sealed class HelloWorld : Plugin
{
    public override void Initialize()
    {
        var count = Signal(0);
        void Greet() => count.Value++;
        string Greeting() => $"Hello, world! ({count.Value})";

        Settings.Widget("counter", Row(
            Text(Greeting).Width(Fill),
            Button(Text("Reset"), () => count.Value = 0).Width(96).Height(36)).Size(Fill));

        var bar = Desktop.Bar(Id, Edge.Top, 36);
        bar.Background = new(25, 32, 45);
        var region = bar.Region("greeting", Fill);
        region.Widget("counter", Text(Greeting).Padding(8));
        region.Widget("commands", widget =>
        {
            widget.Width(120);
            return Button(Text("Say hello"), () => widget.ShowPalette(query =>
                new PaletteEntry[] { new("Say hello", "Greeting", Greet), new("Reset", "Greeting", () => count.Value = 0) }
                    .Where(entry => entry.Label.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray()));
        });

        Desktop.WhenAvailable(Taskbar.Bar, Taskbar.Tray, tray => tray.Icon(Id, _ => Button(Text("Hi"), Greet)));
        StartMenu(() => [new("Say hello", Greet)]);
        StartMenu(() => [new("Say hello", Greet)], "actions");

        QueryProcessor("sample.hello.greeting",
            query => query.Equals("hello", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
            _ => new("Greeting", area => area.Text(Greeting(), 20, Colors.White, alignment: Alignment.Center),
                _ => { Greet(); return false; }, "Say hello"))
            .ContributeTo(Taskbar.Queries);
    }
}
