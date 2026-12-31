using System.Globalization;
using System.Text;

namespace ClassPoints.Core;

/// <summary>
/// 高级加分的公式编译与求值。纯函数、不碰 UI 与数据库。
/// 缺失值内部用 NaN 表示（FormulaEval.IsMissing）：
/// - MissingAsZero=true 时变量缺失在取值处直接变成 0；
/// - MissingAsZero=false 时四则运算遇到缺失继续传播缺失，AVG 跳过缺失，IF 把缺失条件当假分支。
/// </summary>
public readonly record struct FormulaEval(double Value, string? Error)
{
    public bool IsMissing => Error is null && double.IsNaN(Value);
    public static FormulaEval Missing => new(double.NaN, null);
    public static FormulaEval Ok(double v) =>
        double.IsNaN(v) || double.IsInfinity(v) ? new FormulaEval(double.NaN, "计算结果超出数值范围") : new FormulaEval(v, null);
    public static FormulaEval Fail(string message) => new(double.NaN, message);
}

public sealed record AdvancedFormulaCompileResult(
    AdvancedFormulaProgram? Program,
    string? Error,
    IReadOnlyList<string> ReferencedMetricIds)
{
    public bool Success => Program is not null && Error is null;
}

public sealed class AdvancedFormulaProgram
{
    private readonly AdvancedFormula.FNode _root;
    internal AdvancedFormulaProgram(AdvancedFormula.FNode root) => _root = root;

    public FormulaEval Evaluate(IReadOnlyDictionary<string, double?> valuesByMetricId, bool missingAsZero)
    {
        var ctx = new AdvancedFormula.FContext(valuesByMetricId, missingAsZero);
        var result = _root.Eval(ctx);
        if (result.Error is not null) return result;
        return double.IsInfinity(result.Value) ? FormulaEval.Fail("计算结果超出数值范围") : result;
    }
}

public static class AdvancedFormula
{
    /// <summary>已知函数（英文大写 + 中文别名统一映射到这里）。</summary>
    internal static string? CanonicalFunction(string name)
    {
        var key = name.Trim().ToUpperInvariant();
        return key switch
        {
            "AVG" or "AVERAGE" or "平均" or "平均值" or "均值" => "AVG",
            "SUM" or "求和" or "合计" => "SUM",
            "MIN" or "最小" or "最小值" => "MIN",
            "MAX" or "最大" or "最大值" => "MAX",
            "IF" or "如果" => "IF",
            "ROUND" or "四舍五入" => "ROUND",
            "FLOOR" or "INT" or "向下取整" => "FLOOR",
            "CEILING" or "CEIL" or "向上取整" => "CEILING",
            "ABS" or "绝对值" => "ABS",
            "SQRT" or "开方" or "平方根" => "SQRT",
            "POW" or "POWER" or "幂" => "POW",
            "COUNT" or "计数" => "COUNT",
            _ => null,
        };
    }

    internal static bool CheckArity(string canonical, int count, out string? error)
    {
        error = null;
        var ok = canonical switch
        {
            "AVG" or "SUM" or "MIN" or "MAX" or "COUNT" => count >= 1,
            "IF" => count is 2 or 3,
            "ROUND" => count is 1 or 2,
            "FLOOR" or "CEILING" or "ABS" or "SQRT" => count == 1,
            "POW" => count == 2,
            _ => false,
        };
        if (!ok) error = $"函数「{canonical}」参数个数不对（给了 {count} 个）。";
        return ok;
    }

    /// <summary>别名规范化：去空白、转大写，方便中文别名与代码统一查找。</summary>
    public static string NormalizeSymbol(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Normalize(NormalizationForm.FormKC).Trim();
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            if (!char.IsWhiteSpace(ch)) sb.Append(char.ToUpperInvariant(ch));
        return sb.ToString();
    }

    public static AdvancedFormulaCompileResult Compile(string? formula, IReadOnlyList<AdvancedMetric> metrics)
    {
        if (string.IsNullOrWhiteSpace(formula))
            return new AdvancedFormulaCompileResult(null, "请填写计算公式，或点下面的公式模板。", []);

        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in metrics)
        {
            foreach (var candidate in new[] { m.Code, m.Label })
            {
                var key = NormalizeSymbol(candidate);
                if (key.Length == 0) continue;
                if (CanonicalFunction(key) is not null) continue;
                if (symbols.TryGetValue(key, out var owner) && owner != m.Id)
                    return new AdvancedFormulaCompileResult(null,
                        $"变量名「{candidate}」同时指向两个变量，请换一个不重复的变量别名（或直接用 A、B 这样的代号）。", []);
                symbols[key] = m.Id;
            }
        }

        var referenced = new List<string>();
        try
        {
            var tokens = Lex(formula!);
            var parser = new Parser(tokens, symbols, referenced, formula!);
            var root = parser.Parse();
            var ids = referenced.Distinct().ToList();
            return new AdvancedFormulaCompileResult(new AdvancedFormulaProgram(root), null, ids);
        }
        catch (FormulaSyntaxException ex)
        {
            return new AdvancedFormulaCompileResult(null, ex.Message, referenced.Distinct().ToList());
        }
    }

    private sealed class FormulaSyntaxException(string message) : Exception(message);

    private enum TokKind
    {
        Number, Ident, Plus, Minus, Star, Slash, Caret,
        LParen, RParen, Comma, Gt, Ge, Lt, Le, Eq, Ne, And, Or, Bang, End,
    }

    private readonly record struct Tok(TokKind Kind, string Text, double Value = 0);

    private static List<Tok> Lex(string text)
    {
        var list = new List<Tok>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (c == '[')
            {
                var close = text.IndexOf(']', i + 1);
                if (close < 0) throw new FormulaSyntaxException("「[」后面的变量名没有用「]」合上。");
                var inner = text[(i + 1)..close].Trim();
                if (inner.Length == 0) throw new FormulaSyntaxException("方括号「[]」里不能为空。");
                list.Add(new Tok(TokKind.Ident, inner));
                i = close + 1;
                continue;
            }

            if (char.IsDigit(c) || (c == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
            {
                var start = i;
                while (i < text.Length && char.IsDigit(text[i])) i++;
                if (i < text.Length && text[i] == '.')
                {
                    i++;
                    while (i < text.Length && char.IsDigit(text[i])) i++;
                }
                if (i < text.Length && (text[i] is 'e' or 'E'))
                {
                    var save = i++;
                    if (i < text.Length && (text[i] is '+' or '-')) i++;
                    var expStart = i;
                    while (i < text.Length && char.IsDigit(text[i])) i++;
                    if (expStart == i) i = save;
                }
                var numText = text[start..i];
                if (!double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                    throw new FormulaSyntaxException($"数字「{numText}」无法识别。");
                if (i < text.Length && text[i] == '%')
                {
                    val /= 100.0;
                    i++;
                }
                list.Add(new Tok(TokKind.Number, numText, val));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i++;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                var word = text[start..i];
                if (word.Equals("AND", StringComparison.OrdinalIgnoreCase)) list.Add(new Tok(TokKind.And, word));
                else if (word.Equals("OR", StringComparison.OrdinalIgnoreCase)) list.Add(new Tok(TokKind.Or, word));
                else if (word.Equals("NOT", StringComparison.OrdinalIgnoreCase)) list.Add(new Tok(TokKind.Bang, word));
                else list.Add(new Tok(TokKind.Ident, word));
                continue;
            }

            i++;
            switch (c)
            {
                case '+': list.Add(new Tok(TokKind.Plus, "+")); break;
                case '-': case '−': case '－': list.Add(new Tok(TokKind.Minus, "-")); break;
                case '*': case '×': list.Add(new Tok(TokKind.Star, "*")); break;
                case '/': case '÷': list.Add(new Tok(TokKind.Slash, "/")); break;
                case '^': list.Add(new Tok(TokKind.Caret, "^")); break;
                case '(': case '（': list.Add(new Tok(TokKind.LParen, "(")); break;
                case ')': case '）': list.Add(new Tok(TokKind.RParen, ")")); break;
                case ',': case '，': case '、': list.Add(new Tok(TokKind.Comma, ",")); break;
                case '>':
                    if (i < text.Length && text[i] == '=') { i++; list.Add(new Tok(TokKind.Ge, ">=")); }
                    else list.Add(new Tok(TokKind.Gt, ">"));
                    break;
                case '<':
                    if (i < text.Length && text[i] == '=') { i++; list.Add(new Tok(TokKind.Le, "<=")); }
                    else if (i < text.Length && text[i] == '>') { i++; list.Add(new Tok(TokKind.Ne, "!=")); }
                    else list.Add(new Tok(TokKind.Lt, "<"));
                    break;
                case '=':
                    if (i < text.Length && text[i] == '=') i++;
                    list.Add(new Tok(TokKind.Eq, "="));
                    break;
                case '!':
                    if (i < text.Length && text[i] == '=') { i++; list.Add(new Tok(TokKind.Ne, "!=")); }
                    else list.Add(new Tok(TokKind.Bang, "!"));
                    break;
                case '&':
                    if (i < text.Length && text[i] == '&') i++;
                    list.Add(new Tok(TokKind.And, "&&"));
                    break;
                case '|':
                    if (i < text.Length && text[i] == '|') i++;
                    list.Add(new Tok(TokKind.Or, "||"));
                    break;
                default:
                    throw new FormulaSyntaxException($"公式里有不认识的符号「{c}」。");
            }
        }
        list.Add(new Tok(TokKind.End, ""));
        return list;
    }

    private sealed class Parser(List<Tok> tokens, Dictionary<string, string> symbols, List<string> referenced, string source)
    {
        private int _pos;
        private Tok Peek => tokens[_pos];
        private Tok Next() => tokens[_pos++];

        public FNode Parse()
        {
            var node = ParseOr();
            if (Peek.Kind != TokKind.End)
                throw new FormulaSyntaxException($"公式在「{Peek.Text}」附近写错了：检查是否漏了 +、-、*、/ 或括号没合上。");
            _ = source;
            return node;
        }

        private bool Match(TokKind kind)
        {
            if (Peek.Kind != kind) return false;
            _pos++;
            return true;
        }

        private FNode ParseOr()
        {
            var left = ParseAnd();
            while (Match(TokKind.Or)) left = new FBinary("OR", left, ParseAnd());
            return left;
        }

        private FNode ParseAnd()
        {
            var left = ParseCompare();
            while (Match(TokKind.And)) left = new FBinary("AND", left, ParseAndOperand());
            return left;

            FNode ParseAndOperand() => ParseCompare();
        }

        private FNode ParseCompare()
        {
            var left = ParseAdd();
            while (true)
            {
                var op = Peek.Kind switch
                {
                    TokKind.Gt => ">", TokKind.Ge => ">=", TokKind.Lt => "<", TokKind.Le => "<=",
                    TokKind.Eq => "=", TokKind.Ne => "!=", _ => null,
                };
                if (op is null) break;
                Next();
                left = new FBinary(op, left, ParseAdd());
            }
            return left;
        }

        private FNode ParseAdd()
        {
            var left = ParseMul();
            while (true)
            {
                if (Match(TokKind.Plus)) left = new FBinary("+", left, ParseMul());
                else if (Match(TokKind.Minus)) left = new FBinary("-", left, ParseMul());
                else break;
            }
            return left;
        }

        private FNode ParseMul()
        {
            var left = ParseUnary();
            while (true)
            {
                if (Match(TokKind.Star)) left = new FBinary("*", left, ParseUnary());
                else if (Match(TokKind.Slash)) left = new FBinary("/", left, ParseUnary());
                else break;
            }
            return left;
        }

        private FNode ParseUnary()
        {
            if (Match(TokKind.Minus)) return new FUnary("-", ParseUnary());
            if (Match(TokKind.Plus)) return ParseUnary();
            if (Match(TokKind.Bang)) return new FUnary("!", ParseUnary());
            return ParsePower();
        }

        private FNode ParsePower()
        {
            var left = ParsePrimary();
            if (Match(TokKind.Caret)) return new FBinary("^", left, ParseUnary());
            return left;
        }

        private FNode ParsePrimary()
        {
            var t = Next();
            if (t.Kind == TokKind.Number) return new FConst(t.Value);
            if (t.Kind == TokKind.LParen)
            {
                var inner = ParseOr();
                if (!Match(TokKind.RParen)) throw new FormulaSyntaxException("公式里少了一个右括号「)」。");
                return inner;
            }
            if (t.Kind == TokKind.Ident)
            {
                if (Match(TokKind.LParen))
                {
                    var canonical = CanonicalFunction(t.Text)
                        ?? throw new FormulaSyntaxException($"不认识函数「{t.Text}」。可用 AVG、SUM、MIN、MAX、IF、ROUND 等。");
                    var args = new List<FNode>();
                    if (!Match(TokKind.RParen))
                    {
                        while (true)
                        {
                            args.Add(ParseOr());
                            if (Match(TokKind.Comma)) continue;
                            if (Match(TokKind.RParen)) break;
                            throw new FormulaSyntaxException($"函数「{t.Text}」的参数之间要用逗号隔开，最后用「)」结束。");
                        }
                    }
                    if (!CheckArity(canonical, args.Count, out var arityErr))
                        throw new FormulaSyntaxException(arityErr!);
                    return new FCall(canonical, args);
                }

                var key = NormalizeSymbol(t.Text);
                if (symbols.TryGetValue(key, out var metricId))
                {
                    referenced.Add(metricId);
                    return new FVar(metricId, t.Text);
                }

                var available = string.Join("、", symbols.Keys.Where(k => k.Length <= 12).Take(10));
                throw new FormulaSyntaxException($"公式里的「{t.Text}」不是已定义的变量或函数。可用变量代号/别名：{available}");
            }

            throw new FormulaSyntaxException(t.Kind == TokKind.End
                ? "公式没写完就结尾了。"
                : $"「{t.Text}」这里应该是数字、变量或左括号。");
        }
    }

    internal sealed record FContext(IReadOnlyDictionary<string, double?> Values, bool MissingAsZero);

    internal abstract record FNode
    {
        public abstract FormulaEval Eval(FContext ctx);

        protected static FormulaEval Arithmetic(string op, FormulaEval a, FormulaEval b)
        {
            if (a.Error is not null) return a;
            if (b.Error is not null) return b;
            if (a.IsMissing || b.IsMissing) return FormulaEval.Missing;
            var x = a.Value;
            var y = b.Value;
            switch (op)
            {
                case "+": return FormulaEval.Ok(x + y);
                case "-": return FormulaEval.Ok(x - y);
                case "*": return FormulaEval.Ok(x * y);
                case "/": return y == 0 ? FormulaEval.Fail("除数为 0") : FormulaEval.Ok(x / y);
                case "^": return FormulaEval.Ok(Math.Pow(x, y));
                case ">": return FormulaEval.Ok(x > y ? 1 : 0);
                case ">=": return FormulaEval.Ok(x >= y ? 1 : 0);
                case "<": return FormulaEval.Ok(x < y ? 1 : 0);
                case "<=": return FormulaEval.Ok(x <= y ? 1 : 0);
                case "=": return FormulaEval.Ok(Math.Abs(x - y) < 1e-9 ? 1 : 0);
                case "!=": return FormulaEval.Ok(Math.Abs(x - y) >= 1e-9 ? 1 : 0);
                case "AND": return FormulaEval.Ok(x != 0 && y != 0 ? 1 : 0);
                case "OR": return FormulaEval.Ok(x != 0 || y != 0 ? 1 : 0);
                default: return FormulaEval.Fail("未知运算符");
            }
        }
    }

    private sealed record FConst(double Value) : FNode
    {
        public override FormulaEval Eval(FContext ctx) => new(Value, null);
    }

    private sealed record FVar(string MetricId, string Display) : FNode
    {
        public override FormulaEval Eval(FContext ctx)
        {
            _ = Display;
            if (!ctx.Values.TryGetValue(MetricId, out var v) || v is not double d || double.IsNaN(d))
                return ctx.MissingAsZero ? new FormulaEval(0, null) : FormulaEval.Missing;
            return new FormulaEval(d, null);
        }
    }

    private sealed record FUnary(string Op, FNode Inner) : FNode
    {
        public override FormulaEval Eval(FContext ctx)
        {
            var v = Inner.Eval(ctx);
            if (v.Error is not null || v.IsMissing) return v;
            return Op == "-" ? FormulaEval.Ok(-v.Value) : FormulaEval.Ok(v.Value == 0 ? 1 : 0);
        }
    }

    private sealed record FBinary(string Op, FNode Left, FNode Right) : FNode
    {
        public override FormulaEval Eval(FContext ctx)
        {
            // AND / OR 短路：一边已经能定真假时不强求另一边
            if (Op == "AND")
            {
                var l = Left.Eval(ctx);
                if (l.Error is not null) return l;
                if (!l.IsMissing && l.Value == 0) return new FormulaEval(0, null);
                var r = Right.Eval(ctx);
                if (r.Error is not null) return r;
                if (l.IsMissing || r.IsMissing) return FormulaEval.Missing;
                return new FormulaEval(r.Value != 0 ? 1 : 0, null);
            }
            if (Op == "OR")
            {
                var l = Left.Eval(ctx);
                if (l.Error is not null) return l;
                if (!l.IsMissing && l.Value != 0) return new FormulaEval(1, null);
                var r = Right.Eval(ctx);
                if (r.Error is not null) return r;
                if (l.IsMissing || r.IsMissing) return FormulaEval.Missing;
                return new FormulaEval(r.Value != 0 ? 1 : 0, null);
            }
            return Arithmetic(Op, Left.Eval(ctx), Right.Eval(ctx));
        }
    }

    private sealed record FCall(string Name, List<FNode> Args) : FNode
    {
        public override FormulaEval Eval(FContext ctx)
        {
            if (Name == "IF")
            {
                var cond = Args[0].Eval(ctx);
                if (cond.Error is not null) return cond;
                var branch = !cond.IsMissing && cond.Value != 0 ? Args[1] : (Args.Count >= 3 ? Args[2] : null);
                return branch is null ? new FormulaEval(0, null) : branch.Eval(ctx);
            }

            var vals = new List<FormulaEval>(Args.Count);
            foreach (var a in Args)
            {
                var v = a.Eval(ctx);
                if (v.Error is not null) return v;
                vals.Add(v);
            }

            var present = vals.Where(v => !v.IsMissing).Select(v => v.Value).ToList();
            switch (Name)
            {
                case "AVG":
                    return present.Count == 0 ? FormulaEval.Missing : FormulaEval.Ok(present.Average());
                case "SUM":
                    return FormulaEval.Ok(present.Sum());
                case "MIN":
                    return present.Count == 0 ? FormulaEval.Missing : FormulaEval.Ok(present.Min());
                case "MAX":
                    return present.Count == 0 ? FormulaEval.Missing : FormulaEval.Ok(present.Max());
                case "COUNT":
                    return FormulaEval.Ok(present.Count);
                case "ROUND":
                {
                    if (present.Count == 0) return FormulaEval.Missing;
                    var digits = 0;
                    if (vals.Count > 1)
                    {
                        if (vals[1].IsMissing) return FormulaEval.Missing;
                        digits = (int)Math.Clamp(Math.Round(vals[1].Value), 0, 6);
                    }
                    return FormulaEval.Ok(Math.Round(vals[0].Value, digits, MidpointRounding.AwayFromZero));
                }
                case "FLOOR":
                    return vals[0].IsMissing ? FormulaEval.Missing : FormulaEval.Ok(Math.Floor(vals[0].Value));
                case "CEILING":
                    return vals[0].IsMissing ? FormulaEval.Missing : FormulaEval.Ok(Math.Ceiling(vals[0].Value));
                case "ABS":
                    return vals[0].IsMissing ? FormulaEval.Missing : FormulaEval.Ok(Math.Abs(vals[0].Value));
                case "SQRT":
                    return vals[0].IsMissing ? FormulaEval.Missing
                        : vals[0].Value < 0 ? FormulaEval.Fail("负数不能开平方") : FormulaEval.Ok(Math.Sqrt(vals[0].Value));
                case "POW":
                    return vals[0].IsMissing || vals[1].IsMissing ? FormulaEval.Missing
                        : FormulaEval.Ok(Math.Pow(vals[0].Value, vals[1].Value));
                default:
                    return FormulaEval.Fail("未知函数");
            }
        }
    }
}
