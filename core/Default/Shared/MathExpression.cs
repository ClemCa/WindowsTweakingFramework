using System.Globalization;

namespace WindowsTaskbarFramework.Core.Default.Shared;

internal delegate double Formula(double x, double y);

// Parse once per query. Sampling a graph only calls the resulting numeric functions.
internal sealed class MathExpression(string text, List<string>? steps)
{
    private static readonly string[] PlotPrefixes = ["plot ", "graph "];
    private int pos;
    private char Current => pos < text.Length ? text[pos] : '\0';

    internal static Formula? Parse(string query, bool graph, out bool surface, List<string>? steps = null)
    {
        surface = false;
        if (query.Length > 256) return null;
        var source = query.Trim().ToLowerInvariant();
        bool plot = false;
        foreach (var prefix in PlotPrefixes)
        {
            if (!source.StartsWith(prefix, StringComparison.Ordinal)) continue;
            source = source[prefix.Length..].TrimStart();
            plot = true;
            break;
        }
        char? parameter = null;
        int equals = source.IndexOf('=');
        if (equals > 0)
        {
            var name = source[..equals].Replace(" ", "");
            if (name is "f(x)" or "f(y)")
                parameter = name[2];
            else if (name == "y") parameter = 'x';
            else if (name is "z" or "f(x,y)") surface = true;
            else return null;
            source = source[(equals + 1)..].TrimStart();
            plot = true;
        }
        bool explicitCalculation = source.StartsWith('=');
        if (explicitCalculation) source = source[1..].TrimStart();
        if (source.Length == 0 || (plot && !graph) || (explicitCalculation && graph)) return null;
        if (!plot && !explicitCalculation && source == "e") return null;
        // Avoid interpreting app names and initials like "exe" as products of constants.
        bool hasX = false, hasY = false;
        for (int i = 0; i < source.Length; i++)
        {
            if (!char.IsAsciiLetter(source[i])) continue;
            int start = i;
            while (i + 1 < source.Length && char.IsAsciiLetter(source[i + 1])) i++;
            var word = source.AsSpan(start, i - start + 1);
            if (word is "e" or "pi" or "pow" or "sin" or "cos" or "tan" or "sqrt" or "cbrt" or "abs"
                or "log" or "ln" or "exp") continue;
            if (word is not ("x" or "y" or "xpow" or "ypow" or "xy" or "yx")) return null;
            hasX |= word.Contains('x');
            hasY |= word.Contains('y');
        }
        if (graph != (plot || hasX || hasY) || parameter == 'x' && hasY || parameter == 'y' && hasX) return null;
        surface |= hasX && hasY;
        source = source.Replace('−', '-').Replace('×', '*').Replace('·', '*')
            .Replace('÷', '/').Replace("**", "^").Replace("²", "^2").Replace("³", "^3");
        var parser = new MathExpression(source, steps);
        try
        {
            var result = parser.Sum();
            parser.Space();
            return parser.pos == source.Length ? result : null;
        }
        catch (FormatException) { return null; }
    }

    private void Space()
    {
        while (char.IsWhiteSpace(Current)) pos++;
    }

    private bool Take(string token)
    {
        Space();
        if (!text.AsSpan(pos).StartsWith(token, StringComparison.Ordinal)) return false;
        pos += token.Length;
        return true;
    }

    private void Require(string token)
    {
        if (!Take(token)) throw new FormatException();
    }

    private Formula Binary(Formula left, string symbol, Formula right, Formula operation) => (x, y) =>
    {
        double a = left(x, y), b = right(x, y), value = operation(a, b);
        if (steps != null && double.IsFinite(value))
            steps.Add(FormattableString.Invariant($"{a:G15} {symbol} {b:G15} = {value:G15}"));
        return value;
    };

    private Formula Sum()
    {
        var value = Product();
        while (true)
        {
            if (Take("+")) value = Binary(value, "+", Product(), static (a, b) => a + b);
            else if (Take("-")) value = Binary(value, "−", Product(), static (a, b) => a - b);
            else return value;
        }
    }

    private Formula Product()
    {
        var value = Unary();
        while (true)
        {
            if (Take("/")) value = Binary(value, "÷", Unary(), static (a, b) => a / b);
            else if (Take("*") || Current is '(' or 'π' or '√' or '∛' || char.IsAsciiLetter(Current))
            {
                value = Binary(value, "×", Unary(), static (a, b) => a * b);
            }
            else return value;
        }
    }

    private Formula Unary()
    {
        if (Take("+")) return Unary();
        if (Take("-")) { var operand = Unary(); return (x, y) => -operand(x, y); }
        var value = Atom();
        if (Take("^") || Take(".pow") || Take("pow"))
        {
            var power = Unary();
            return Binary(value, "^", power, Math.Pow);
        }
        return value;
    }

    private Formula Atom()
    {
        if (Take("("))
        {
            var group = Sum();
            Require(")");
            return group;
        }
        if (Take("x")) return (x, _) => x;
        if (Take("y")) return (_, y) => y;
        if (Take("π") || Take("pi")) return (_, _) => Math.PI;
        if (Take("pow"))
        {
            Require("(");
            var number = Sum();
            Require(",");
            var exponent = Sum();
            Require(")");
            return Binary(number, "^", exponent, Math.Pow);
        }
        if (char.IsAsciiDigit(Current) || Current == '.') return Number();
        Func<double, double> function;
        if (Take("√") || Take("sqrt")) function = Math.Sqrt;
        else if (Take("∛") || Take("cbrt")) function = Math.Cbrt;
        else if (Take("sin")) function = Math.Sin;
        else if (Take("cos")) function = Math.Cos;
        else if (Take("tan")) function = Math.Tan;
        else if (Take("abs")) function = Math.Abs;
        else if (Take("ln")) function = Math.Log;
        else if (Take("log")) function = Math.Log10;
        else if (Take("exp")) function = Math.Exp;
        else if (Take("e")) return (_, _) => Math.E;
        else throw new FormatException();
        Space();
        var argument = Current == '(' ? Atom() : Unary();
        return (x, y) => function(argument(x, y));
    }

    private Formula Number()
    {
        int start = pos;
        while (char.IsAsciiDigit(Current)) pos++;
        if (Current == '.' && !text.AsSpan(pos).StartsWith(".pow", StringComparison.Ordinal))
        {
            pos++;
            while (char.IsAsciiDigit(Current)) pos++;
        }
        if (Current == 'e')
        {
            int exponent = pos++;
            if (Current is '+' or '-') pos++;
            if (!char.IsAsciiDigit(Current)) pos = exponent;
            else while (char.IsAsciiDigit(Current)) pos++;
        }
        double number = double.Parse(text.AsSpan(start, pos - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        return (_, _) => number;
    }
}
