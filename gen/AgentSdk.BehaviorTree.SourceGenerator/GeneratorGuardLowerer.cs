using System.Globalization;
using System.Text;

namespace AgentSdk.BehaviorTree.SourceGenerator;

/// <summary>
/// Self-contained <c>netstandard2.0</c> compiler lowering safe CEL guard expressions into native C#
/// expressions with exact operator, precedence, type-coercion, and null-semantics parity with
/// <c>GuardExpressionEvaluator</c>. Returns <c>null</c> for <c>ctx.var(...)</c> or any unsupported
/// construct so the generator routes the flow to engine-delegating mode without crashing.
/// </summary>
internal static class GeneratorGuardLowerer
{
    private enum TokenKind
    {
        End,
        LParen,
        RParen,
        Bool,
        Number,
        String,
        Ident,
        Eq,
        Ne,
        Lt,
        Le,
        Gt,
        Ge,
        And,
        Or,
        Not,
    }

    private readonly struct Token
    {
        public Token(TokenKind kind, string text, decimal numberValue = 0m, bool boolValue = false)
        {
            Kind = kind;
            Text = text;
            NumberValue = numberValue;
            BoolValue = boolValue;
        }

        public TokenKind Kind { get; }

        public string Text { get; }

        public decimal NumberValue { get; }

        public bool BoolValue { get; }
    }

    private enum ExprKind
    {
        Bool,
        Number,
        NullableNumber,
        String,
        NullableString,
    }

    private readonly struct LoweredExpr
    {
        public LoweredExpr(ExprKind kind, string code)
        {
            Kind = kind;
            Code = code;
        }

        public ExprKind Kind { get; }

        public string Code { get; }
    }

    /// <summary>
    /// Extracts every string literal artifact name referenced by <c>artifacts.exists("...")</c>
    /// inside <paramref name="expression"/>.
    /// </summary>
    public static IReadOnlyList<string> ExtractReferencedArtifacts(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression) || !Tokenize(expression!, out List<Token> tokens))
        {
            return [];
        }

        List<string> artifacts = [];
        for (int i = 0; i + 3 < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.Ident &&
                string.Equals(tokens[i].Text, "artifacts.exists", StringComparison.Ordinal) &&
                tokens[i + 1].Kind == TokenKind.LParen &&
                tokens[i + 2].Kind == TokenKind.String &&
                tokens[i + 3].Kind == TokenKind.RParen)
            {
                artifacts.Add(tokens[i + 2].Text);
            }
        }

        return artifacts;
    }

    /// <summary>
    /// Attempts to lower <paramref name="expression"/> into a self-contained C# boolean expression.
    /// Returns <c>null</c> if the expression references <c>ctx.var(...)</c>, contains an ambiguous
    /// count lookup (when <paramref name="getCountSlot"/> returns <c>null</c>), or fails to parse.
    /// </summary>
    public static string? TryLower(
        string expression,
        Func<string, int> getGateIndex,
        Func<string, int> getArtifactIndex,
        Func<string, int?> getCountSlot)
    {
        if (string.IsNullOrWhiteSpace(expression) || !Tokenize(expression, out List<Token> tokens))
        {
            return null;
        }

        Parser parser = new(tokens, getGateIndex, getArtifactIndex, getCountSlot);
        return parser.TryLowerToBool();
    }

    private static bool Tokenize(string src, out List<Token> tokens)
    {
        tokens = new List<Token>();
        int i = 0;
        while (i < src.Length)
        {
            if (char.IsWhiteSpace(src[i]))
            {
                i++;
                continue;
            }

            if (!TryReadNextToken(src, ref i, out Token token))
            {
                return false;
            }

            tokens.Add(token);
        }

        tokens.Add(new Token(TokenKind.End, string.Empty));
        return true;
    }

    private static bool TryReadNextToken(string src, ref int i, out Token token)
    {
        if (TryReadPunctuationOrOp(src, ref i, out token, out bool matchedPunct))
        {
            return matchedPunct;
        }

        char c = src[i];
        if (c is '\'' or '"')
        {
            return TryReadString(src, ref i, out token);
        }

        if (char.IsDigit(c) || (c == '-' && i + 1 < src.Length && char.IsDigit(src[i + 1])))
        {
            return TryReadNumber(src, ref i, out token);
        }

        if (char.IsLetter(c) || c == '_')
        {
            token = ReadIdentifierOrKeyword(src, ref i);
            return true;
        }

        token = default;
        return false;
    }

    private static bool TryReadPunctuationOrOp(string src, ref int i, out Token token, out bool ok)
    {
        ok = true;
        char c = src[i];
        char next = i + 1 < src.Length ? src[i + 1] : '\0';

        if (TryReadTwoCharOp(c, next, ref i, out token))
        {
            return true;
        }

        if (TryReadSingleCharOp(c, ref i, out token))
        {
            return true;
        }

        if (c is '=' or '&' or '|')
        {
            ok = false;
            token = default;
            return true;
        }

        token = default;
        return false;
    }

    private static bool TryReadTwoCharOp(char c, char next, ref int i, out Token token)
    {
        TokenKind kind;
        string text;
        if (c == '=' && next == '=')
        {
            kind = TokenKind.Eq;
            text = "==";
        }
        else if (c == '!' && next == '=')
        {
            kind = TokenKind.Ne;
            text = "!=";
        }
        else if (c == '<' && next == '=')
        {
            kind = TokenKind.Le;
            text = "<=";
        }
        else if (c == '>' && next == '=')
        {
            kind = TokenKind.Ge;
            text = ">=";
        }
        else if (c == '&' && next == '&')
        {
            kind = TokenKind.And;
            text = "&&";
        }
        else if (c == '|' && next == '|')
        {
            kind = TokenKind.Or;
            text = "||";
        }
        else
        {
            token = default;
            return false;
        }

        i += 2;
        token = new Token(kind, text);
        return true;
    }

    private static bool TryReadSingleCharOp(char c, ref int i, out Token token)
    {
        TokenKind kind;
        string text;
        switch (c)
        {
            case '(': kind = TokenKind.LParen; text = "("; break;
            case ')': kind = TokenKind.RParen; text = ")"; break;
            case '!': kind = TokenKind.Not; text = "!"; break;
            case '<': kind = TokenKind.Lt; text = "<"; break;
            case '>': kind = TokenKind.Gt; text = ">"; break;
            default:
                token = default;
                return false;
        }

        i++;
        token = new Token(kind, text);
        return true;
    }

    private static bool TryReadString(string src, ref int i, out Token token)
    {
        char quote = src[i++];
        int start = i;
        while (i < src.Length && src[i] != quote)
        {
            i++;
        }

        if (i >= src.Length)
        {
            token = default;
            return false;
        }

        string value = src.Substring(start, i - start);
        i++;
        token = new Token(TokenKind.String, value);
        return true;
    }

    private static bool TryReadNumber(string src, ref int i, out Token token)
    {
        int start = i;
        if (src[i] == '-')
        {
            i++;
        }

        while (i < src.Length && (char.IsDigit(src[i]) || src[i] == '.'))
        {
            i++;
        }

        string text = src.Substring(start, i - start);
        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number))
        {
            token = default;
            return false;
        }

        token = new Token(TokenKind.Number, text, numberValue: number);
        return true;
    }

    private static Token ReadIdentifierOrKeyword(string src, ref int i)
    {
        int start = i;
        while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] is '_' or '.'))
        {
            i++;
        }

        string text = src.Substring(start, i - start);
        return text switch
        {
            "true" => new Token(TokenKind.Bool, text, boolValue: true),
            "false" => new Token(TokenKind.Bool, text, boolValue: false),
            "and" => new Token(TokenKind.And, text),
            "or" => new Token(TokenKind.Or, text),
            "not" => new Token(TokenKind.Not, text),
            _ => new Token(TokenKind.Ident, text),
        };
    }

    private static bool IsComparisonOp(TokenKind kind) =>
        kind is TokenKind.Eq or TokenKind.Ne or TokenKind.Lt or TokenKind.Le or TokenKind.Gt or TokenKind.Ge;

    private static string ToBoolCode(LoweredExpr expr) =>
        expr.Kind == ExprKind.Bool ? expr.Code : "false";

    private static string ToDecimalLiteral(decimal value)
    {
        string formatted = value.ToString(CultureInfo.InvariantCulture) + "m";
        return value < 0m ? $"({formatted})" : formatted;
    }

    private static string ToCSharpLiteral(string value)
    {
        StringBuilder sb = new(value.Length + 2);
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (char.IsControl(c))
                    {
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static string DecimalOfNullableDouble(LoweredExpr expr) =>
        $"global::System.Convert.ToDecimal({expr.Code}.GetValueOrDefault(), global::System.Globalization.CultureInfo.InvariantCulture)";

    private static bool IsNumeric(ExprKind kind) =>
        kind is ExprKind.Number or ExprKind.NullableNumber;

    private static LoweredExpr LowerComparison(LoweredExpr left, TokenKind op, LoweredExpr right)
    {
        if (op == TokenKind.Eq)
        {
            return new LoweredExpr(ExprKind.Bool, LowerEquals(left, right));
        }

        if (op == TokenKind.Ne)
        {
            string eq = LowerEquals(left, right);
            if (string.Equals(eq, "false", StringComparison.Ordinal))
            {
                return new LoweredExpr(ExprKind.Bool, "true");
            }

            if (string.Equals(eq, "true", StringComparison.Ordinal))
            {
                return new LoweredExpr(ExprKind.Bool, "false");
            }

            return new LoweredExpr(ExprKind.Bool, $"!({eq})");
        }

        if (!IsNumeric(left.Kind) || !IsNumeric(right.Kind))
        {
            return new LoweredExpr(ExprKind.Bool, "false");
        }

        string opStr = op switch
        {
            TokenKind.Lt => "<",
            TokenKind.Le => "<=",
            TokenKind.Gt => ">",
            TokenKind.Ge => ">=",
            _ => "==",
        };

        return new LoweredExpr(ExprKind.Bool, LowerNumericComparison(left, opStr, right));
    }

    private static string LowerEquals(LoweredExpr left, LoweredExpr right)
    {
        if (left.Kind == ExprKind.Bool && right.Kind == ExprKind.Bool)
        {
            return $"({left.Code} == {right.Code})";
        }

        if (IsNumeric(left.Kind) && IsNumeric(right.Kind))
        {
            if (left.Kind == ExprKind.NullableNumber && right.Kind == ExprKind.NullableNumber)
            {
                return $"((!{left.Code}.HasValue && !{right.Code}.HasValue) || ({left.Code}.HasValue && {right.Code}.HasValue && ({DecimalOfNullableDouble(left)} == {DecimalOfNullableDouble(right)})))";
            }

            return LowerNumericComparison(left, "==", right);
        }

        if ((left.Kind is ExprKind.String or ExprKind.NullableString) &&
            (right.Kind is ExprKind.String or ExprKind.NullableString))
        {
            return $"global::System.String.Equals({left.Code}, {right.Code}, global::System.StringComparison.Ordinal)";
        }

        // Two distinct nullable accessors both evaluate to GuardValue.Null when null, which compare equal.
        if (left.Kind == ExprKind.NullableString && right.Kind == ExprKind.NullableNumber)
        {
            return $"(({left.Code} is null) && !{right.Code}.HasValue)";
        }

        if (left.Kind == ExprKind.NullableNumber && right.Kind == ExprKind.NullableString)
        {
            return $"(!{left.Code}.HasValue && ({right.Code} is null))";
        }

        return "false";
    }

    private static string LowerNumericComparison(LoweredExpr left, string opStr, LoweredExpr right)
    {
        if (left.Kind == ExprKind.Number && right.Kind == ExprKind.Number)
        {
            return $"({left.Code} {opStr} {right.Code})";
        }

        if (left.Kind == ExprKind.NullableNumber && right.Kind == ExprKind.Number)
        {
            return $"({left.Code}.HasValue && ({DecimalOfNullableDouble(left)} {opStr} {right.Code}))";
        }

        if (left.Kind == ExprKind.Number && right.Kind == ExprKind.NullableNumber)
        {
            return $"({right.Code}.HasValue && ({left.Code} {opStr} {DecimalOfNullableDouble(right)}))";
        }

        return $"({left.Code}.HasValue && {right.Code}.HasValue && ({DecimalOfNullableDouble(left)} {opStr} {DecimalOfNullableDouble(right)}))";
    }

    private sealed class Parser
    {
        private readonly List<Token> _tokens;
        private readonly Func<string, int> _getGateIndex;
        private readonly Func<string, int> _getArtifactIndex;
        private readonly Func<string, int?> _getCountSlot;
        private int _pos;

        public Parser(
            List<Token> tokens,
            Func<string, int> getGateIndex,
            Func<string, int> getArtifactIndex,
            Func<string, int?> getCountSlot)
        {
            _tokens = tokens;
            _getGateIndex = getGateIndex;
            _getArtifactIndex = getArtifactIndex;
            _getCountSlot = getCountSlot;
        }

        private Token Current => _pos < _tokens.Count ? _tokens[_pos] : _tokens[_tokens.Count - 1];

        public string? TryLowerToBool()
        {
            if (!TryParseOr(out LoweredExpr expr) || Current.Kind != TokenKind.End)
            {
                return null;
            }

            return ToBoolCode(expr);
        }

        private bool TryParseOr(out LoweredExpr expr)
        {
            if (!TryParseAnd(out expr))
            {
                return false;
            }

            while (Current.Kind == TokenKind.Or)
            {
                _pos++;
                if (!TryParseAnd(out LoweredExpr right))
                {
                    return false;
                }

                expr = new LoweredExpr(ExprKind.Bool, $"({ToBoolCode(expr)} || {ToBoolCode(right)})");
            }

            return true;
        }

        private bool TryParseAnd(out LoweredExpr expr)
        {
            if (!TryParseNot(out expr))
            {
                return false;
            }

            while (Current.Kind == TokenKind.And)
            {
                _pos++;
                if (!TryParseNot(out LoweredExpr right))
                {
                    return false;
                }

                expr = new LoweredExpr(ExprKind.Bool, $"({ToBoolCode(expr)} && {ToBoolCode(right)})");
            }

            return true;
        }

        private bool TryParseNot(out LoweredExpr expr)
        {
            if (Current.Kind == TokenKind.Not)
            {
                _pos++;
                if (!TryParseNot(out LoweredExpr inner))
                {
                    expr = default;
                    return false;
                }

                expr = new LoweredExpr(ExprKind.Bool, $"!({ToBoolCode(inner)})");
                return true;
            }

            return TryParseComparison(out expr);
        }

        private bool TryParseComparison(out LoweredExpr expr)
        {
            if (!TryParsePrimary(out expr))
            {
                return false;
            }

            if (!IsComparisonOp(Current.Kind))
            {
                return true;
            }

            TokenKind op = Current.Kind;
            _pos++;
            if (!TryParsePrimary(out LoweredExpr right))
            {
                return false;
            }

            expr = LowerComparison(expr, op, right);
            return true;
        }

        private bool TryParsePrimary(out LoweredExpr expr)
        {
            Token tok = Current;
            if (tok.Kind == TokenKind.LParen)
            {
                _pos++;
                if (!TryParseOr(out expr))
                {
                    return false;
                }

                if (Current.Kind != TokenKind.RParen)
                {
                    return false;
                }

                _pos++;
                if (expr.Kind == ExprKind.Bool)
                {
                    expr = new LoweredExpr(ExprKind.Bool, $"({expr.Code})");
                }

                return true;
            }

            if (tok.Kind == TokenKind.Bool)
            {
                _pos++;
                expr = new LoweredExpr(ExprKind.Bool, tok.BoolValue ? "true" : "false");
                return true;
            }

            if (tok.Kind == TokenKind.Number)
            {
                _pos++;
                expr = new LoweredExpr(ExprKind.Number, ToDecimalLiteral(tok.NumberValue));
                return true;
            }

            if (tok.Kind == TokenKind.String)
            {
                _pos++;
                expr = new LoweredExpr(ExprKind.String, ToCSharpLiteral(tok.Text));
                return true;
            }

            if (tok.Kind == TokenKind.Ident)
            {
                return TryParseAccessor(tok.Text, out expr);
            }

            expr = default;
            return false;
        }

        private bool TryParseAccessor(string name, out LoweredExpr expr)
        {
            _pos++;
            switch (name)
            {
                case "budget.remaining_usd":
                    expr = new LoweredExpr(ExprKind.Number, "state.RemainingBudgetUsd");
                    return true;
                case "event.by_owner":
                    expr = new LoweredExpr(ExprKind.Bool, "isOwner");
                    return true;
                case "event.by":
                    expr = new LoweredExpr(ExprKind.NullableString, "inputBy");
                    return true;
                case "event.confidence":
                    expr = new LoweredExpr(ExprKind.NullableNumber, "confidence");
                    return true;
                case "event.cue":
                    expr = new LoweredExpr(ExprKind.String, "rawCue");
                    return true;
            }

            if (string.Equals(name, "ctx.var", StringComparison.Ordinal))
            {
                // Variables require a dynamic dictionary; route this flow to engine-delegating mode.
                expr = default;
                return false;
            }

            if (Current.Kind != TokenKind.LParen)
            {
                expr = default;
                return false;
            }

            _pos++;
            if (Current.Kind != TokenKind.String)
            {
                expr = default;
                return false;
            }

            string arg = Current.Text;
            _pos++;
            if (Current.Kind != TokenKind.RParen)
            {
                expr = default;
                return false;
            }

            _pos++;
            switch (name)
            {
                case "gates.passed":
                    {
                        int gateIdx = _getGateIndex(arg);
                        string code = gateIdx >= 0
                            ? $"((state.PassedGates & (1UL << {gateIdx.ToString(CultureInfo.InvariantCulture)})) != 0UL)"
                            : "false";
                        expr = new LoweredExpr(ExprKind.Bool, code);
                        return true;
                    }

                case "artifacts.exists":
                    {
                        int artIdx = _getArtifactIndex(arg);
                        string code = artIdx >= 0
                            ? $"((state.PresentArtifacts & (1UL << {artIdx.ToString(CultureInfo.InvariantCulture)})) != 0UL)"
                            : "false";
                        expr = new LoweredExpr(ExprKind.Bool, code);
                        return true;
                    }

                case "counts.spent":
                    {
                        int? slot = _getCountSlot(arg);
                        if (!slot.HasValue)
                        {
                            expr = default;
                            return false;
                        }

                        string code = slot.Value >= 0
                            ? $"((decimal)GetCount_{slot.Value.ToString(CultureInfo.InvariantCulture)}(state))"
                            : "0m";
                        expr = new LoweredExpr(ExprKind.Number, code);
                        return true;
                    }

                default:
                    expr = default;
                    return false;
            }
        }
    }
}
