using WindowsTweakingFramework;
using static WindowsTweakingFramework.UI;

[Plugin("com.example.greeting", Name = "Greeting", Version = "1.0")]
public sealed class GreetingPlugin : Plugin
{
    public override void Initialize()
    {
        var message = Signal("Hello from my plugin");
        var region = Desktop.Bar(Id, Edge.Top, 36).Region("main", Fill);
        region.Widget("greeting", Text(() => message.Value).Padding(8));
    }
}
