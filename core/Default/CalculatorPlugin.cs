using System.Globalization;
using WindowsTweakingFramework.BuiltIn.Shared;

namespace WindowsTweakingFramework.BuiltIn;

[Plugin("core.calculator", Name = "Calculator")]
internal sealed class CalculatorPlugin : Plugin
{
    public override void Initialize()
    {
        QueryProcessor(Id, query =>
        {
            List<string> steps = [];
            var expression = MathExpression.Parse(query, graph: false, out _, steps);
            if (expression == null) return null;
            double confidence = query.StartsWith('=') ? 1 :
                double.TryParse(query.Replace('−', '-'), NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                    ? .2 : .9;
            return new(confidence, Calculate);

            QueryResult Calculate()
            {
                double result = expression(0, 0);
                var answer = double.IsFinite(result) ? result.ToString("G15", CultureInfo.InvariantCulture)
                    : double.IsNaN(result) ? "Undefined" : "No finite result";
                return new QueryResult("Calculator",
                    area => Draw(area, query.TrimStart('=').TrimStart(), answer, steps),
                    action =>
                    {
                        action.Feedback = action.CopyText(answer) ? "Copied!" : "Couldn’t copy. Try again.";
                        return false;
                    }, "Copy result");
            }
        }).ContributeTo(Taskbar.Queries);
    }

    private static void Draw(DrawContext area, string query, string answer, List<string> steps)
    {
        Color accent = PaletteTheme.Default.Accent, muted = PaletteTheme.Default.Muted;
        float width = area.Width - 28;
        if (area.Height < 88)
        {
            float split = width * .5f;
            area.Text(query, new(14, 0, split - 6, area.Height), 15, Colors.White, alignment: Alignment.Left);
            area.Text($"= {answer}", new(14 + split, 0, width - split, area.Height),
                Math.Min(18, split / (.65f * (answer.Length + 2))), accent, new(Weight: 600), Alignment.Right);
            return;
        }
        area.Text(query, new(14, 0, width, 32), 19, Colors.White, alignment: Alignment.Left);
        area.Text($"= {answer}", new(14, 32, width, 56), Math.Min(40, width / (.65f * (answer.Length + 2))),
            accent, new(Weight: 600), Alignment.Left);
        if (steps.Count < 2 || area.Height < 170) return;
        area.Line(14, 101, area.Width - 14, 101, muted with { A = 48 });
        area.Text("Calculation steps", new(14, 110, width, 26), 13, muted, new(Weight: 600), Alignment.Left);
        int lines = (int)((area.Height - 140) / 26);
        for (int i = 0; i < Math.Min(lines, steps.Count); i++)
        {
            string line = i == lines - 1 && steps.Count > lines ? $"…  {steps[^1]}" : steps[i];
            area.Text(line, new(14, 140 + i * 26, width, 26), 15, Colors.White, alignment: Alignment.Left);
        }
    }
}
