using WindowsTweakingFramework.BuiltIn;
using WindowsTweakingFramework.BuiltIn.Graph;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework.Queries;

namespace WindowsTweakingFramework.Tests;

public class BuiltInQueryTests
{
    [Plugin("test.reader")]
    public sealed class Reader : Plugin
    {
        public static QuerySession Calculator = null!, Actions = null!;
        public override void Initialize()
        {
            Calculator = Queries("core.calculator");
            Actions = Queries(Taskbar.Queries);
        }
    }

    private sealed class Clipboard : IPaletteAction
    {
        public string? Feedback { get; set; }
        public string? Text { get; private set; }
        public bool CopyText(string text) { Text = text; return true; }
        public bool CopyImage(Action<DrawContext>? draw = null) => false;
    }

    [Fact]
    public async Task IndependentCalculatorResultsWorkBeforePainting()
    {
        await using var host = new ScreenFixture(typeof(Reader), typeof(CalculatorPlugin));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("test.reader");
            host.Manager.Load("core.calculator");
            var first = Assert.Single(Reader.Calculator.Search("2+3"));
            var second = Assert.Single(Reader.Actions.Search("=6*7"));
            var clipboard = new Clipboard();
            second.Run(clipboard);
            Assert.Equal("42", clipboard.Text);
            first.Run(clipboard);
            Assert.Equal("5", clipboard.Text);
        });
    }

    [Fact]
    public async Task LateRegistrationRefreshesSearchAndUnloadDisablesGraphControls()
    {
        await using var host = new ScreenFixture(typeof(Reader), typeof(GraphPlugin));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("test.reader");
            Assert.Empty(Reader.Actions.Search("x+y"));
            host.Manager.Load("core.graph");
        });
        await host.Screen.InvokeAsync(() =>
        {
            var graph = Assert.Single(Reader.Actions.Results);
            var screen = Engine.Instance.GetScreen(host.Screen.Monitor.Id);
            var controls = graph.Render(new(screen));
            Assert.NotNull(controls?.RightDrag);
            Assert.NotNull(controls.Scroll);
            controls.RightDrag(new(screen), 8, 2);
            controls.Scroll(new(screen), 1);
            host.Manager.Unload("core.graph");
            Assert.Null(graph.Render(new(screen)));
            Assert.Empty(Reader.Actions.Results);
        });
    }
}
