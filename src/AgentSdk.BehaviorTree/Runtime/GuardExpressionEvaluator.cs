using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace AgentSdk.BehaviorTree;

internal static class GuardExpressionEvaluator
{
    internal readonly record struct GuardReadView(
        decimal RemainingBudgetUsd,
        IReadOnlySet<string> PassedGates,
        IReadOnlySet<string> PresentArtifacts,
        IReadOnlyDictionary<string, int> SpentCounts,
        IReadOnlyDictionary<string, string> Variables)
    {
        public static GuardReadView FromState(BehaviorState state) =>
            new(
                state.RemainingBudgetUsd,
                state.PassedGates,
                state.PresentArtifacts,
                state.SpentCounts,
                state.Variables);
    }

    internal enum GuardOp : byte
    {
        PushBool,
        PushNumber,
        PushString,
        LoadBudgetRemaining,
        LoadEventByOwner,
        LoadEventBy,
        LoadEventConfidence,
        LoadEventCue,
        CallGatePassed,
        CallArtifactExists,
        CallCountSpent,
        CallCtxVar,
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

    internal readonly record struct GuardInstruction(
        GuardOp Op,
        bool BoolValue = false,
        decimal NumberValue = 0m,
        string? StringValue = null);

    internal sealed class CompiledGuard(GuardInstruction[] instructions, int maxStackDepth)
    {
        public GuardInstruction[] Instructions { get; } = instructions;
        public int MaxStackDepth { get; } = maxStackDepth;
    }

    private const int InlineStackSize = 16;

    private enum TokenKind : byte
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

    private readonly ref struct SpanToken(
        TokenKind kind,
        ReadOnlySpan<char> text,
        decimal numberValue = 0m,
        bool boolValue = false)
    {
        public readonly TokenKind Kind = kind;
        public readonly ReadOnlySpan<char> Text = text;
        public readonly decimal NumberValue = numberValue;
        public readonly bool BoolValue = boolValue;
    }

    private enum ValueKind : byte
    {
        Null,
        Bool,
        Number,
        String,
    }

    private readonly record struct GuardValue(ValueKind Kind, bool BoolValue, decimal NumberValue, string? StringValue)
    {
        public static readonly GuardValue Null = new(ValueKind.Null, false, 0m, null);
        public static GuardValue FromBool(bool value) => new(ValueKind.Bool, value, 0m, null);
        public static GuardValue FromNumber(decimal value) => new(ValueKind.Number, false, value, null);
        public static GuardValue FromString(string? value) =>
            value is null ? Null : new(ValueKind.String, false, 0m, value);
    }

    [InlineArray(InlineStackSize)]
    private struct GuardStack16
    {
        private GuardValue _element0;
    }

    private static readonly SearchValues<char> WhitespaceChars =
        SearchValues.Create(" \t\r\n");

    private static readonly SearchValues<char> IdentStopChars =
        SearchValues.Create(" \t\r\n()=!<>\"'&|");

    private static readonly SearchValues<char> NumberChars =
        SearchValues.Create("0123456789.");

    private static readonly FrozenSet<string> KnownValueAccessors = new[]
    {
        "budget.remaining_usd",
        "event.by_owner",
        "event.by",
        "event.confidence",
        "event.cue",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> KnownValueAccessorsLookup =
        KnownValueAccessors.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> KnownCallAccessors = new[]
    {
        "gates.passed",
        "artifacts.exists",
        "counts.spent",
        "ctx.var",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> KnownCallAccessorsLookup =
        KnownCallAccessors.GetAlternateLookup<ReadOnlySpan<char>>();

    public static string? ValidateExpression(string expression, Func<string, bool>? isCountDeclared = null)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return "Guard expression must not be empty.";
        }

        SpanParser parser = new(expression.AsSpan(), isCountDeclared, onUndeclaredCount: null);
        return parser.Validate();
    }

    public static string? ValidateExpressionSinglePass(
        string expression,
        Func<string, bool> isCountDeclared,
        Action<string> onUndeclaredCount)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return "Guard expression must not be empty.";
        }

        SpanParser parser = new(expression.AsSpan(), isCountDeclared, onUndeclaredCount);
        return parser.Validate();
    }

    public static IReadOnlyList<string> ExtractReferencedCounts(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return [];
        }

        SpanLexer lexer = new(expression.AsSpan());
        List<string>? counts = null;

        if (!lexer.TryNext(out SpanToken prev, out _))
        {
            return [];
        }

        while (prev.Kind != TokenKind.End)
        {
            if (prev.Kind == TokenKind.Ident && prev.Text.SequenceEqual("counts.spent"))
            {
                if (!lexer.TryNext(out SpanToken lp, out _))
                {
                    break;
                }

                if (lp.Kind == TokenKind.LParen &&
                    lexer.TryNext(out SpanToken arg, out _) &&
                    arg.Kind == TokenKind.String &&
                    lexer.TryNext(out SpanToken rp, out _) &&
                    rp.Kind == TokenKind.RParen)
                {
                    counts ??= [];
                    counts.Add(arg.Text.ToString());
                }

                if (!lexer.TryNext(out prev, out _))
                {
                    break;
                }

                continue;
            }

            if (!lexer.TryNext(out prev, out _))
            {
                break;
            }
        }

        return counts is null ? [] : counts;
    }

    public static bool ReferencesBudgetRemaining(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return false;
        }

        SpanLexer lexer = new(expression.AsSpan());
        while (lexer.TryNext(out SpanToken tok, out _) && tok.Kind != TokenKind.End)
        {
            if (tok.Kind == TokenKind.Ident && tok.Text.SequenceEqual("budget.remaining_usd"))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryCompile(string expression, out CompiledGuard? compiled, out string? error)
    {
        compiled = null;
        if (string.IsNullOrWhiteSpace(expression))
        {
            error = "Guard expression must not be empty.";
            return false;
        }

        List<GuardInstruction> instructions = [];
        SpanCompiler compiler = new(expression.AsSpan(), instructions);
        if (!compiler.TryCompile(out error))
        {
            return false;
        }

        compiled = new CompiledGuard([.. instructions], Math.Max(1, compiler.MaxStackDepth));
        return true;
    }

    public static bool TryEvaluate(
        CompiledGuard compiled,
        in GuardReadView state,
        BehaviorInput input,
        ref int stepsSpent,
        int maxSteps,
        out bool result,
        out string? error)
    {
        result = false;
        error = null;
        GuardInstruction[] instructions = compiled.Instructions;

        GuardStack16 inlineStack = default;
        GuardValue[]? rented = null;
        Span<GuardValue> stack = compiled.MaxStackDepth <= InlineStackSize
            ? inlineStack
            : (rented = ArrayPool<GuardValue>.Shared.Rent(compiled.MaxStackDepth));

        int sp = 0;
        int maxSp = 0;
        try
        {
            for (int i = 0; i < instructions.Length; i++)
            {
                stepsSpent++;
                if (stepsSpent > maxSteps)
                {
                    error = "Guard step budget exceeded.";
                    return false;
                }

                ExecuteInstruction(in instructions[i], in state, input, stack, ref sp);
                if (sp > maxSp)
                {
                    maxSp = sp;
                }
            }

            if (sp != 1)
            {
                error = "Invalid compiled guard stack state.";
                return false;
            }

            result = stack[0].Kind == ValueKind.Bool && stack[0].BoolValue;
            return true;
        }
        finally
        {
            if (rented is not null)
            {
                Array.Clear(rented, 0, maxSp);
                ArrayPool<GuardValue>.Shared.Return(rented);
            }
        }
    }

    private static void ExecuteInstruction(
        in GuardInstruction ins,
        in GuardReadView state,
        BehaviorInput input,
        Span<GuardValue> stack,
        ref int sp)
    {
        switch (ins.Op)
        {
            case GuardOp.PushBool:
                stack[sp++] = GuardValue.FromBool(ins.BoolValue);
                break;
            case GuardOp.PushNumber:
                stack[sp++] = GuardValue.FromNumber(ins.NumberValue);
                break;
            case GuardOp.PushString:
                stack[sp++] = GuardValue.FromString(ins.StringValue);
                break;
            case GuardOp.LoadBudgetRemaining:
                stack[sp++] = GuardValue.FromNumber(state.RemainingBudgetUsd);
                break;
            case GuardOp.LoadEventByOwner:
                stack[sp++] = GuardValue.FromBool(input.IsOwner);
                break;
            case GuardOp.LoadEventBy:
                stack[sp++] = GuardValue.FromString(input.By);
                break;
            case GuardOp.LoadEventConfidence:
                stack[sp++] = input.Confidence is { } conf
                    ? GuardValue.FromNumber(Convert.ToDecimal(conf, CultureInfo.InvariantCulture))
                    : GuardValue.Null;
                break;
            case GuardOp.LoadEventCue:
                stack[sp++] = GuardValue.FromString(input.Cue);
                break;
            case GuardOp.CallGatePassed:
                stack[sp++] = GuardValue.FromBool(state.PassedGates.Contains(ins.StringValue!));
                break;
            case GuardOp.CallArtifactExists:
                stack[sp++] = GuardValue.FromBool(state.PresentArtifacts.Contains(ins.StringValue!));
                break;
            case GuardOp.CallCountSpent:
                stack[sp++] = GuardValue.FromNumber(
                    state.SpentCounts.TryGetValue(ins.StringValue!, out int count) ? count : 0);
                break;
            case GuardOp.CallCtxVar:
                stack[sp++] = GuardValue.FromString(
                    state.Variables.TryGetValue(ins.StringValue!, out string? v) ? v : null);
                break;
            case GuardOp.Not:
            case GuardOp.And:
            case GuardOp.Or:
                ExecuteBooleanOp(ins.Op, stack, ref sp);
                break;
            default:
                {
                    ref readonly GuardValue right = ref stack[--sp];
                    ref readonly GuardValue left = ref stack[sp - 1];
                    stack[sp - 1] = Compare(in left, ins.Op, in right);
                    break;
                }
        }
    }

    private static void ExecuteBooleanOp(GuardOp op, Span<GuardValue> stack, ref int sp)
    {
        if (op == GuardOp.Not)
        {
            ref readonly GuardValue inner = ref stack[sp - 1];
            stack[sp - 1] = GuardValue.FromBool(!(inner.Kind == ValueKind.Bool && inner.BoolValue));
            return;
        }

        ref readonly GuardValue right = ref stack[--sp];
        ref readonly GuardValue left = ref stack[sp - 1];
        bool lhs = left.Kind == ValueKind.Bool && left.BoolValue;
        bool rhs = right.Kind == ValueKind.Bool && right.BoolValue;
        stack[sp - 1] = GuardValue.FromBool(op == GuardOp.And ? lhs && rhs : lhs || rhs);
    }

    public static bool TryEvaluate(
        string expression,
        in GuardReadView state,
        BehaviorInput input,
        ref int stepsSpent,
        int maxSteps,
        out bool result,
        out string? error)
    {
        if (!TryCompile(expression, out CompiledGuard? compiled, out error))
        {
            result = false;
            return false;
        }

        return TryEvaluate(compiled!, in state, input, ref stepsSpent, maxSteps, out result, out error);
    }

    public static bool TryEvaluate(
        string expression,
        BehaviorState state,
        BehaviorInput input,
        ref int stepsSpent,
        int maxSteps,
        out bool result,
        out string? error)
    {
        GuardReadView view = GuardReadView.FromState(state);
        return TryEvaluate(expression, in view, input, ref stepsSpent, maxSteps, out result, out error);
    }

    private static bool IsComparisonOp(TokenKind kind) =>
        kind is TokenKind.Eq or TokenKind.Ne or TokenKind.Lt or TokenKind.Le or TokenKind.Gt or TokenKind.Ge;

    private static GuardOp ToCompareOp(TokenKind kind) => kind switch
    {
        TokenKind.Eq => GuardOp.Eq,
        TokenKind.Ne => GuardOp.Ne,
        TokenKind.Lt => GuardOp.Lt,
        TokenKind.Le => GuardOp.Le,
        TokenKind.Gt => GuardOp.Gt,
        _ => GuardOp.Ge,
    };

    private static GuardValue Compare(in GuardValue left, GuardOp op, in GuardValue right)
    {
        if (op == GuardOp.Eq)
        {
            return GuardValue.FromBool(ValuesEqual(in left, in right));
        }

        if (op == GuardOp.Ne)
        {
            return GuardValue.FromBool(!ValuesEqual(in left, in right));
        }

        if (left.Kind != ValueKind.Number || right.Kind != ValueKind.Number)
        {
            return GuardValue.FromBool(false);
        }

        return GuardValue.FromBool(op switch
        {
            GuardOp.Lt => left.NumberValue < right.NumberValue,
            GuardOp.Le => left.NumberValue <= right.NumberValue,
            GuardOp.Gt => left.NumberValue > right.NumberValue,
            GuardOp.Ge => left.NumberValue >= right.NumberValue,
            _ => false,
        });
    }

    private static bool ValuesEqual(in GuardValue left, in GuardValue right)
    {
        if (left.Kind == ValueKind.Null && right.Kind == ValueKind.Null)
        {
            return true;
        }

        if (left.Kind != right.Kind)
        {
            return false;
        }

        return left.Kind switch
        {
            ValueKind.Bool => left.BoolValue == right.BoolValue,
            ValueKind.Number => left.NumberValue == right.NumberValue,
            ValueKind.String => string.Equals(left.StringValue, right.StringValue, StringComparison.Ordinal),
            _ => false,
        };
    }

    private ref struct SpanLexer(ReadOnlySpan<char> src)
    {
        private readonly ReadOnlySpan<char> _src = src;
        private int _pos;

        public bool TryNext(out SpanToken token, out string? error)
        {
            error = null;
            SkipWhitespace();

            if (_pos >= _src.Length)
            {
                token = new SpanToken(TokenKind.End, ReadOnlySpan<char>.Empty);
                return true;
            }

            char ch = _src[_pos];
            char next = _pos + 1 < _src.Length ? _src[_pos + 1] : '\0';

            if (TryReadTwoCharOp(ch, next, out token) || TryReadSingleCharOp(ch, out token))
            {
                return true;
            }

            if (ch is '=' or '&' or '|')
            {
                error = $"Unexpected operator '{ch}' at position {_pos}.";
                token = default;
                return false;
            }

            if (ch is '\'' or '"')
            {
                return TryReadString(out token, out error);
            }

            if (char.IsDigit(ch) || (ch == '-' && _pos + 1 < _src.Length && char.IsDigit(_src[_pos + 1])))
            {
                return TryReadNumber(out token, out error);
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                token = ReadIdentifierOrKeyword();
                return true;
            }

            error = $"Unexpected character '{ch}' at position {_pos}.";
            token = default;
            return false;
        }

        private void SkipWhitespace()
        {
            while (_pos < _src.Length && char.IsWhiteSpace(_src[_pos]))
            {
                _pos++;
            }
        }

        private bool TryReadTwoCharOp(char c, char next, out SpanToken token)
        {
            TokenKind kind = (c, next) switch
            {
                ('=', '=') => TokenKind.Eq,
                ('!', '=') => TokenKind.Ne,
                ('<', '=') => TokenKind.Le,
                ('>', '=') => TokenKind.Ge,
                ('&', '&') => TokenKind.And,
                ('|', '|') => TokenKind.Or,
                _ => TokenKind.End,
            };

            if (kind == TokenKind.End)
            {
                token = default;
                return false;
            }

            token = new SpanToken(kind, _src.Slice(_pos, 2));
            _pos += 2;
            return true;
        }

        private bool TryReadSingleCharOp(char c, out SpanToken token)
        {
            TokenKind kind = c switch
            {
                '(' => TokenKind.LParen,
                ')' => TokenKind.RParen,
                '!' => TokenKind.Not,
                '<' => TokenKind.Lt,
                '>' => TokenKind.Gt,
                _ => TokenKind.End,
            };

            if (kind == TokenKind.End)
            {
                token = default;
                return false;
            }

            token = new SpanToken(kind, _src.Slice(_pos, 1));
            _pos++;
            return true;
        }

        private bool TryReadString(out SpanToken token, out string? error)
        {
            char quote = _src[_pos++];
            int start = _pos;
            int endOffset = _src[start..].IndexOf(quote);
            if (endOffset < 0)
            {
                error = $"Unterminated string literal at position {start - 1}.";
                token = default;
                return false;
            }

            int end = start + endOffset;
            token = new SpanToken(TokenKind.String, _src[start..end]);
            _pos = end + 1;
            error = null;
            return true;
        }

        private bool TryReadNumber(out SpanToken token, out string? error)
        {
            int start = _pos;
            if (_src[_pos] == '-')
            {
                _pos++;
            }

            int stopOffset = _src[_pos..].IndexOfAnyExcept(NumberChars);
            _pos = stopOffset < 0 ? _src.Length : _pos + stopOffset;

            ReadOnlySpan<char> text = _src[start.._pos];
            if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number))
            {
                error = $"Invalid numeric literal '{text.ToString()}'.";
                token = default;
                return false;
            }

            error = null;
            token = new SpanToken(TokenKind.Number, text, numberValue: number);
            return true;
        }

        private SpanToken ReadIdentifierOrKeyword()
        {
            int start = _pos;
            while (_pos < _src.Length)
            {
                char c = _src[_pos];
                if (!char.IsLetterOrDigit(c) && c is not ('_' or '.'))
                {
                    break;
                }

                _pos++;
            }

            ReadOnlySpan<char> text = _src[start.._pos];
            return text switch
            {
                "true" => new SpanToken(TokenKind.Bool, text, boolValue: true),
                "false" => new SpanToken(TokenKind.Bool, text, boolValue: false),
                "and" => new SpanToken(TokenKind.And, text),
                "or" => new SpanToken(TokenKind.Or, text),
                "not" => new SpanToken(TokenKind.Not, text),
                _ => new SpanToken(TokenKind.Ident, text),
            };
        }
    }

    private ref struct SpanParser
    {
        private SpanLexer _lexer;
        private SpanToken _current;
        private readonly Func<string, bool>? _isCountDeclared;
        private readonly Action<string>? _onUndeclaredCount;

        public SpanParser(
            ReadOnlySpan<char> src,
            Func<string, bool>? isCountDeclared,
            Action<string>? onUndeclaredCount)
        {
            _lexer = new SpanLexer(src);
            _current = default;
            _isCountDeclared = isCountDeclared;
            _onUndeclaredCount = onUndeclaredCount;
        }

        public string? Validate()
        {
            if (!_lexer.TryNext(out _current, out string? lexErr))
            {
                return lexErr;
            }

            string? err = ParseOr();
            if (err is not null)
            {
                return err;
            }

            return _current.Kind == TokenKind.End
                ? null
                : $"Unexpected token '{_current.Text.ToString()}' in guard expression.";
        }

        private string? Advance() =>
            _lexer.TryNext(out _current, out string? lexErr) ? null : lexErr;

        private string? ParseOr()
        {
            string? err = ParseAnd();
            while (err is null && _current.Kind == TokenKind.Or)
            {
                err = Advance() ?? ParseAnd();
            }

            return err;
        }

        private string? ParseAnd()
        {
            string? err = ParseNot();
            while (err is null && _current.Kind == TokenKind.And)
            {
                err = Advance() ?? ParseNot();
            }

            return err;
        }

        private string? ParseNot()
        {
            if (_current.Kind == TokenKind.Not)
            {
                return Advance() ?? ParseNot();
            }

            return ParseComparison();
        }

        private string? ParseComparison()
        {
            string? err = ParsePrimary();
            if (err is not null)
            {
                return err;
            }

            if (IsComparisonOp(_current.Kind))
            {
                return Advance() ?? ParsePrimary();
            }

            return null;
        }

        private string? ParsePrimary()
        {
            TokenKind kind = _current.Kind;
            if (kind == TokenKind.LParen)
            {
                string? err = Advance() ?? ParseOr();
                if (err is not null)
                {
                    return err;
                }

                if (_current.Kind != TokenKind.RParen)
                {
                    return "Missing closing ')' in guard expression.";
                }

                return Advance();
            }

            if (kind is TokenKind.Bool or TokenKind.Number or TokenKind.String)
            {
                return Advance();
            }

            if (kind == TokenKind.Ident)
            {
                return ParseAccessor(_current.Text);
            }

            return $"Unexpected token '{_current.Text.ToString()}' in guard expression.";
        }

        private string? ParseAccessor(ReadOnlySpan<char> name)
        {
            bool isValue = KnownValueAccessorsLookup.Contains(name);
            bool isCall = !isValue && KnownCallAccessorsLookup.Contains(name);
            if (!isValue && !isCall)
            {
                return $"Unknown guard identifier '{name.ToString()}'.";
            }

            bool isCountsSpent = isCall && name.SequenceEqual("counts.spent");
            if (Advance() is { } advErr)
            {
                return advErr;
            }

            return isValue ? null : ParseCallArgument(name, isCountsSpent);
        }

        private string? ParseCallArgument(ReadOnlySpan<char> name, bool isCountsSpent)
        {
            if (_current.Kind != TokenKind.LParen)
            {
                return $"Expected '(' after '{name.ToString()}'.";
            }

            if (Advance() is { } lpErr)
            {
                return lpErr;
            }

            if (_current.Kind != TokenKind.String)
            {
                return $"Expected string literal argument for '{name.ToString()}'.";
            }

            if (isCountsSpent && _isCountDeclared is not null && CheckUndeclaredCount(_current.Text) is { } countErr)
            {
                return countErr;
            }

            if (Advance() is { } argErr)
            {
                return argErr;
            }

            return _current.Kind != TokenKind.RParen
                ? $"Expected ')' after argument to '{name.ToString()}'."
                : Advance();
        }

        private string? CheckUndeclaredCount(ReadOnlySpan<char> argSpan)
        {
            string arg = argSpan.ToString();
            if (_isCountDeclared!(arg))
            {
                return null;
            }

            if (_onUndeclaredCount is not null)
            {
                _onUndeclaredCount(arg);
                return null;
            }

            return $"Undeclared count '{arg}' referenced in guard.";
        }
    }

    private ref struct SpanCompiler
    {
        private SpanLexer _lexer;
        private SpanToken _current;
        private readonly List<GuardInstruction> _output;
        private int _stackDepth;
        public int MaxStackDepth { get; private set; }

        public SpanCompiler(ReadOnlySpan<char> src, List<GuardInstruction> output)
        {
            _lexer = new SpanLexer(src);
            _current = default;
            _output = output;
            _stackDepth = 0;
            MaxStackDepth = 0;
        }

        private void Emit(GuardInstruction instruction, int stackDelta)
        {
            _output.Add(instruction);
            _stackDepth += stackDelta;
            if (_stackDepth > MaxStackDepth)
            {
                MaxStackDepth = _stackDepth;
            }
        }

        public bool TryCompile(out string? error)
        {
            if (!_lexer.TryNext(out _current, out error))
            {
                return false;
            }

            if (!TryCompileOr(out error))
            {
                return false;
            }

            if (_current.Kind != TokenKind.End)
            {
                error = $"Unexpected token '{_current.Text.ToString()}' in guard expression.";
                return false;
            }

            return true;
        }

        private bool Advance(out string? error) => _lexer.TryNext(out _current, out error);

        private bool TryCompileOr(out string? error)
        {
            if (!TryCompileAnd(out error))
            {
                return false;
            }

            while (_current.Kind == TokenKind.Or)
            {
                if (!Advance(out error) || !TryCompileAnd(out error))
                {
                    return false;
                }

                Emit(new GuardInstruction(GuardOp.Or), -1);
            }

            return true;
        }

        private bool TryCompileAnd(out string? error)
        {
            if (!TryCompileNot(out error))
            {
                return false;
            }

            while (_current.Kind == TokenKind.And)
            {
                if (!Advance(out error) || !TryCompileNot(out error))
                {
                    return false;
                }

                Emit(new GuardInstruction(GuardOp.And), -1);
            }

            return true;
        }

        private bool TryCompileNot(out string? error)
        {
            if (_current.Kind == TokenKind.Not)
            {
                if (!Advance(out error) || !TryCompileNot(out error))
                {
                    return false;
                }

                Emit(new GuardInstruction(GuardOp.Not), 0);
                return true;
            }

            return TryCompileComparison(out error);
        }

        private bool TryCompileComparison(out string? error)
        {
            if (!TryCompilePrimary(out error))
            {
                return false;
            }

            if (!IsComparisonOp(_current.Kind))
            {
                return true;
            }

            GuardOp op = ToCompareOp(_current.Kind);
            if (!Advance(out error) || !TryCompilePrimary(out error))
            {
                return false;
            }

            Emit(new GuardInstruction(op), -1);
            return true;
        }

        private bool TryCompilePrimary(out string? error)
        {
            return _current.Kind switch
            {
                TokenKind.LParen => TryCompileGroup(out error),
                TokenKind.Bool => TryEmitLiteral(new GuardInstruction(GuardOp.PushBool, BoolValue: _current.BoolValue), out error),
                TokenKind.Number => TryEmitLiteral(new GuardInstruction(GuardOp.PushNumber, NumberValue: _current.NumberValue), out error),
                TokenKind.String => TryEmitLiteral(new GuardInstruction(GuardOp.PushString, StringValue: _current.Text.ToString()), out error),
                TokenKind.Ident => TryCompileAccessor(_current.Text, out error),
                _ => FailUnexpectedToken(out error),
            };
        }

        private bool TryCompileGroup(out string? error)
        {
            if (!Advance(out error) || !TryCompileOr(out error))
            {
                return false;
            }

            if (_current.Kind != TokenKind.RParen)
            {
                error = "Missing closing ')' in guard expression.";
                return false;
            }

            return Advance(out error);
        }

        private bool TryEmitLiteral(GuardInstruction instruction, out string? error)
        {
            if (!Advance(out error))
            {
                return false;
            }

            Emit(instruction, 1);
            return true;
        }

        private bool FailUnexpectedToken(out string? error)
        {
            error = $"Unexpected token '{_current.Text.ToString()}' in guard expression.";
            return false;
        }

        private bool TryCompileAccessor(ReadOnlySpan<char> name, out string? error)
        {
            GuardOp? valueOp = name switch
            {
                "budget.remaining_usd" => GuardOp.LoadBudgetRemaining,
                "event.by_owner" => GuardOp.LoadEventByOwner,
                "event.by" => GuardOp.LoadEventBy,
                "event.confidence" => GuardOp.LoadEventConfidence,
                "event.cue" => GuardOp.LoadEventCue,
                _ => null,
            };

            if (valueOp is { } op)
            {
                return TryEmitLiteral(new GuardInstruction(op), out error);
            }

            GuardOp? callOp = name switch
            {
                "gates.passed" => GuardOp.CallGatePassed,
                "artifacts.exists" => GuardOp.CallArtifactExists,
                "counts.spent" => GuardOp.CallCountSpent,
                "ctx.var" => GuardOp.CallCtxVar,
                _ => null,
            };

            if (callOp is not { } cOp)
            {
                error = $"Unknown guard accessor '{name.ToString()}'.";
                return false;
            }

            return TryCompileCallAccessor(name, cOp, out error);
        }

        private bool TryCompileCallAccessor(ReadOnlySpan<char> name, GuardOp cOp, out string? error)
        {
            if (!Advance(out error))
            {
                return false;
            }

            if (_current.Kind != TokenKind.LParen)
            {
                error = $"Expected '(' after '{name.ToString()}'.";
                return false;
            }

            if (!Advance(out error))
            {
                return false;
            }

            if (_current.Kind != TokenKind.String)
            {
                error = $"Expected string literal argument for '{name.ToString()}'.";
                return false;
            }

            string arg = _current.Text.ToString();
            if (!Advance(out error))
            {
                return false;
            }

            if (_current.Kind != TokenKind.RParen)
            {
                error = $"Expected ')' after argument to '{name.ToString()}'.";
                return false;
            }

            if (!Advance(out error))
            {
                return false;
            }

            Emit(new GuardInstruction(cOp, StringValue: arg), 1);
            return true;
        }
    }
}
