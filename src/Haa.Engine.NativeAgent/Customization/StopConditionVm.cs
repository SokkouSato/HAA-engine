using System.Globalization;
using System.Text;

namespace Haa.Engine.NativeAgent.Customization;

public enum StopConditionField : byte
{
    SpentAp = 0,
    Runs = 1,
    RemainingAp = 2,
    PotionsUsed = 3,
    ElapsedSec = 4
}

public enum StopConditionOpcode : byte
{
    PushConst = 1,
    PushBool = 2,
    LoadField = 3,
    LoadDrop = 4,
    Add = 5,
    Sub = 6,
    Mul = 7,
    Neg = 8,
    CmpEq = 9,
    CmpNe = 10,
    CmpLt = 11,
    CmpLe = 12,
    CmpGt = 13,
    CmpGe = 14,
    Not = 15,
    And = 16,
    Or = 17
}

public readonly record struct StopConditionInstruction(
    StopConditionOpcode Opcode,
    double Number = 0.0,
    int Arg = 0);

/// <summary>
/// Stack-allocated progress observation evaluated by <see cref="StopConditionProgram.Evaluate"/>
/// with zero heap allocations.
/// </summary>
public readonly struct RunProgressObservation
{
    public int SpentAp { get; init; }
    public int Runs { get; init; }
    public int RemainingAp { get; init; }
    public int PotionsUsed { get; init; }
    public double ElapsedSec { get; init; }
    public IReadOnlyDictionary<string, int>? Drops { get; init; }
    public Func<string, int>? DropLookup { get; init; }
}

/// <summary>
/// Compiled deterministic stack-bytecode program (`stop_condition.v1`) with zero-allocation evaluation.
/// </summary>
public sealed class StopConditionProgram
{
    public string FormatVersion => StopConditionVm.BytecodeFormatVersion;
    public string Source { get; }
    public StopConditionInstruction[] Instructions { get; }
    public string[] StringPool { get; }
    public int MaxStackDepth { get; }

    internal StopConditionProgram(
        string source,
        StopConditionInstruction[] instructions,
        string[] stringPool,
        int maxStackDepth)
    {
        Source = source;
        Instructions = instructions;
        StringPool = stringPool;
        MaxStackDepth = maxStackDepth;
    }

    public bool Evaluate(in RunProgressObservation obs)
    {
        Span<double> stack = stackalloc double[StopConditionVm.MaxInstructions];
        var sp = 0;
        var code = Instructions;
        var pool = StringPool;

        for (var ip = 0; ip < code.Length; ip++)
        {
            var inst = code[ip];
            switch (inst.Opcode)
            {
                case StopConditionOpcode.PushConst:
                    stack[sp++] = inst.Number;
                    break;
                case StopConditionOpcode.PushBool:
                    stack[sp++] = inst.Arg != 0 ? 1.0 : 0.0;
                    break;
                case StopConditionOpcode.LoadField:
                    stack[sp++] = ReadField(obs, (StopConditionField)inst.Arg);
                    break;
                case StopConditionOpcode.LoadDrop:
                    stack[sp++] = ReadDrop(obs, pool[inst.Arg]);
                    break;
                case StopConditionOpcode.Add:
                {
                    var b = stack[--sp];
                    stack[sp - 1] += b;
                    break;
                }
                case StopConditionOpcode.Sub:
                {
                    var b = stack[--sp];
                    stack[sp - 1] -= b;
                    break;
                }
                case StopConditionOpcode.Mul:
                {
                    var b = stack[--sp];
                    stack[sp - 1] *= b;
                    break;
                }
                case StopConditionOpcode.Neg:
                    stack[sp - 1] = -stack[sp - 1];
                    break;
                case StopConditionOpcode.CmpEq:
                {
                    var b = stack[--sp];
                    var a = stack[sp - 1];
                    stack[sp - 1] = (!double.IsNaN(a) && !double.IsNaN(b) && Math.Abs(a - b) < 1e-9) ? 1.0 : 0.0;
                    break;
                }
                case StopConditionOpcode.CmpNe:
                {
                    var b = stack[--sp];
                    var a = stack[sp - 1];
                    stack[sp - 1] = (double.IsNaN(a) || double.IsNaN(b) || Math.Abs(a - b) >= 1e-9) ? 1.0 : 0.0;
                    break;
                }
                case StopConditionOpcode.CmpLt:
                {
                    var b = stack[--sp];
                    stack[sp - 1] = stack[sp - 1] < b ? 1.0 : 0.0;
                    break;
                }
                case StopConditionOpcode.CmpLe:
                {
                    var b = stack[--sp];
                    stack[sp - 1] = stack[sp - 1] <= b ? 1.0 : 0.0;
                    break;
                }
                case StopConditionOpcode.CmpGt:
                {
                    var b = stack[--sp];
                    stack[sp - 1] = stack[sp - 1] > b ? 1.0 : 0.0;
                    break;
                }
                case StopConditionOpcode.CmpGe:
                {
                    var b = stack[--sp];
                    stack[sp - 1] = stack[sp - 1] >= b ? 1.0 : 0.0;
                    break;
                }
                case StopConditionOpcode.Not:
                    stack[sp - 1] = stack[sp - 1] == 0.0 ? 1.0 : 0.0;
                    break;
                case StopConditionOpcode.And:
                {
                    var b = stack[--sp];
                    stack[sp - 1] = (stack[sp - 1] != 0.0 && b != 0.0) ? 1.0 : 0.0;
                    break;
                }
                case StopConditionOpcode.Or:
                {
                    var b = stack[--sp];
                    stack[sp - 1] = (stack[sp - 1] != 0.0 || b != 0.0) ? 1.0 : 0.0;
                    break;
                }
                default:
                    return false;
            }
        }

        return sp == 1 && stack[0] != 0.0;
    }

    private static double ReadField(in RunProgressObservation obs, StopConditionField field) => field switch
    {
        StopConditionField.SpentAp => obs.SpentAp,
        StopConditionField.Runs => obs.Runs,
        StopConditionField.RemainingAp => obs.RemainingAp,
        StopConditionField.PotionsUsed => obs.PotionsUsed,
        StopConditionField.ElapsedSec => obs.ElapsedSec,
        _ => 0.0
    };

    private static int ReadDrop(in RunProgressObservation obs, string key)
    {
        if (obs.Drops is not null && obs.Drops.TryGetValue(key, out var count))
            return count;
        if (obs.DropLookup is not null)
            return obs.DropLookup(key);
        return 0;
    }
}

/// <summary>
/// Deterministic, NativeAOT-safe compiler and zero-allocation stack VM (`stop_condition.v1`)
/// for user stop-condition expressions.
/// </summary>
public static class StopConditionVm
{
    public const string BytecodeFormatVersion = "stop_condition.v1";
    public const int MaxExpressionLength = 512;
    public const int MaxAstDepth = 32;
    public const int MaxInstructions = 128;

    public static (bool IsValid, StopConditionProgram? Program, string? Error) Compile(string? expression)
    {
        var expr = (expression ?? "").Trim();
        if (expr.Length == 0)
            return (false, null, "Stop condition expression cannot be empty.");
        if (expr.Length > MaxExpressionLength)
            return (false, null, $"Stop condition expression exceeds maximum length ({MaxExpressionLength}).");

        try
        {
            var tokens = Tokenize(expr);
            var compiler = new Compiler(tokens);
            compiler.CompileRoot();
            var program = new StopConditionProgram(
                expr,
                compiler.Instructions.ToArray(),
                compiler.StringPool.ToArray(),
                Math.Max(1, compiler.MaxStackDepth));
            return (true, program, null);
        }
        catch (FormatException ex)
        {
            return (false, null, ex.Message);
        }
    }

    private enum TokKind : byte
    {
        Eof,
        LParen,
        RParen,
        LBracket,
        RBracket,
        And,
        Or,
        Not,
        Plus,
        Minus,
        Star,
        CmpOp,
        Number,
        String,
        Ident
    }

    private readonly record struct Tok(TokKind Kind, string Text);

    private enum ExprType : byte
    {
        Numeric,
        Boolean
    }

    private static List<Tok> Tokenize(string s)
    {
        var list = new List<Tok>();
        var i = 0;
        while (i < s.Length)
        {
            var ch = s[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            switch (ch)
            {
                case '(':
                    list.Add(new Tok(TokKind.LParen, "("));
                    i++;
                    continue;
                case ')':
                    list.Add(new Tok(TokKind.RParen, ")"));
                    i++;
                    continue;
                case '[':
                    list.Add(new Tok(TokKind.LBracket, "["));
                    i++;
                    continue;
                case ']':
                    list.Add(new Tok(TokKind.RBracket, "]"));
                    i++;
                    continue;
                case '+':
                    list.Add(new Tok(TokKind.Plus, "+"));
                    i++;
                    continue;
                case '-':
                    list.Add(new Tok(TokKind.Minus, "-"));
                    i++;
                    continue;
                case '*':
                    list.Add(new Tok(TokKind.Star, "*"));
                    i++;
                    continue;
            }

            if (ch == '&')
            {
                if (i + 1 < s.Length && s[i + 1] == '&')
                {
                    list.Add(new Tok(TokKind.And, "&&"));
                    i += 2;
                    continue;
                }
                throw new FormatException("Unexpected '&'; use '&&' or 'and'.");
            }

            if (ch == '|')
            {
                if (i + 1 < s.Length && s[i + 1] == '|')
                {
                    list.Add(new Tok(TokKind.Or, "||"));
                    i += 2;
                    continue;
                }
                throw new FormatException("Unexpected '|'; use '||' or 'or'.");
            }

            if (ch == '!')
            {
                if (i + 1 < s.Length && s[i + 1] == '=')
                {
                    list.Add(new Tok(TokKind.CmpOp, "!="));
                    i += 2;
                    continue;
                }
                list.Add(new Tok(TokKind.Not, "!"));
                i++;
                continue;
            }

            if (ch == '=')
            {
                if (i + 1 < s.Length && s[i + 1] == '=')
                {
                    list.Add(new Tok(TokKind.CmpOp, "=="));
                    i += 2;
                    continue;
                }
                throw new FormatException("Unexpected '='; use '==' for equality comparison.");
            }

            if (ch is '<' or '>')
            {
                if (i + 1 < s.Length && s[i + 1] == '=')
                {
                    list.Add(new Tok(TokKind.CmpOp, s.Substring(i, 2)));
                    i += 2;
                    continue;
                }
                list.Add(new Tok(TokKind.CmpOp, ch.ToString()));
                i++;
                continue;
            }

            if (ch is '"' or '\'')
            {
                var quote = ch;
                i++;
                var sb = new StringBuilder();
                var closed = false;
                while (i < s.Length)
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        sb.Append(s[i + 1]);
                        i += 2;
                        continue;
                    }
                    if (s[i] == quote)
                    {
                        closed = true;
                        i++;
                        break;
                    }
                    sb.Append(s[i]);
                    i++;
                }
                if (!closed)
                    throw new FormatException("Unterminated string literal.");
                list.Add(new Tok(TokKind.String, sb.ToString()));
                continue;
            }

            if (char.IsDigit(ch) || ch == '.')
            {
                var start = i;
                var hasDot = false;
                var hasDigit = false;
                while (i < s.Length)
                {
                    var cur = s[i];
                    if (char.IsDigit(cur))
                    {
                        hasDigit = true;
                        i++;
                    }
                    else if (cur == '.' && !hasDot)
                    {
                        hasDot = true;
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }
                if (i < s.Length && (char.IsLetter(s[i]) || s[i] == '_' || s[i] == '.'))
                    throw new FormatException($"Malformed numeric literal starting at '{s[start..Math.Min(s.Length, i + 1)]}'.");
                var text = s[start..i];
                if (!hasDigit)
                    throw new FormatException($"Invalid numeric literal: '{text}'.");
                list.Add(new Tok(TokKind.Number, text));
                continue;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                var start = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_'))
                    i++;
                var word = s[start..i];
                var low = word.ToLowerInvariant();
                if (low == "and")
                    list.Add(new Tok(TokKind.And, word));
                else if (low == "or")
                    list.Add(new Tok(TokKind.Or, word));
                else if (low == "not")
                    list.Add(new Tok(TokKind.Not, word));
                else
                    list.Add(new Tok(TokKind.Ident, word));
                continue;
            }

            throw new FormatException($"Unrecognized character: '{ch}'.");
        }

        list.Add(new Tok(TokKind.Eof, ""));
        return list;
    }

    private sealed class Compiler
    {
        private readonly List<Tok> _tokens;
        private readonly Dictionary<string, int> _stringIntern = new(StringComparer.Ordinal);
        private int _pos;
        private int _depth;
        private int _currentStack;

        public List<StopConditionInstruction> Instructions { get; } = [];
        public List<string> StringPool { get; } = [];
        public int MaxStackDepth { get; private set; }

        public Compiler(List<Tok> tokens)
        {
            _tokens = tokens;
        }

        private Tok Current => _tokens[_pos];
        private Tok Next() => _tokens[_pos++];

        public void CompileRoot()
        {
            var rootType = ParseOr();
            if (Current.Kind != TokKind.Eof)
                throw new FormatException($"Unexpected trailing token: '{Current.Text}'.");
            if (rootType != ExprType.Boolean)
                throw new FormatException("Stop condition expression must evaluate to a boolean value.");
        }

        private void Emit(StopConditionInstruction inst, int stackDelta)
        {
            if (Instructions.Count >= MaxInstructions)
                throw new FormatException($"Compiled program exceeds maximum instruction count ({MaxInstructions}).");
            Instructions.Add(inst);
            _currentStack += stackDelta;
            if (_currentStack > MaxStackDepth)
                MaxStackDepth = _currentStack;
        }

        private void EnterDepth()
        {
            _depth++;
            if (_depth > MaxAstDepth)
                throw new FormatException($"Expression AST depth exceeds maximum ({MaxAstDepth}).");
        }

        private ExprType ParseOr()
        {
            EnterDepth();
            try
            {
                var left = ParseAnd();
                while (Current.Kind == TokKind.Or)
                {
                    if (left != ExprType.Boolean)
                        throw new FormatException("Operator '||'/'or' requires boolean operands.");
                    Next();
                    var right = ParseAnd();
                    if (right != ExprType.Boolean)
                        throw new FormatException("Operator '||'/'or' requires boolean operands.");
                    Emit(new StopConditionInstruction(StopConditionOpcode.Or), -1);
                }
                return left;
            }
            finally
            {
                _depth--;
            }
        }

        private ExprType ParseAnd()
        {
            var left = ParseNot();
            while (Current.Kind == TokKind.And)
            {
                if (left != ExprType.Boolean)
                    throw new FormatException("Operator '&&'/'and' requires boolean operands.");
                Next();
                var right = ParseNot();
                if (right != ExprType.Boolean)
                    throw new FormatException("Operator '&&'/'and' requires boolean operands.");
                Emit(new StopConditionInstruction(StopConditionOpcode.And), -1);
            }
            return left;
        }

        private ExprType ParseNot()
        {
            var negations = 0;
            try
            {
                while (Current.Kind == TokKind.Not)
                {
                    Next();
                    EnterDepth();
                    negations++;
                }

                var inner = ParseComparison();
                if (negations > 0)
                {
                    if (inner != ExprType.Boolean)
                        throw new FormatException("Boolean negation operator ('!'/'not') requires a boolean operand.");
                    if ((negations & 1) == 1)
                        Emit(new StopConditionInstruction(StopConditionOpcode.Not), 0);
                    return ExprType.Boolean;
                }
                return inner;
            }
            finally
            {
                _depth -= negations;
            }
        }

        private ExprType ParseComparison()
        {
            var left = ParseAddSub();
            if (Current.Kind != TokKind.CmpOp)
                return left;

            if (left != ExprType.Numeric)
                throw new FormatException($"Comparison operator '{Current.Text}' requires numeric operands.");

            var opText = Next().Text;
            var right = ParseAddSub();
            if (right != ExprType.Numeric)
                throw new FormatException($"Comparison operator '{opText}' requires numeric operands.");

            var opcode = opText switch
            {
                "==" => StopConditionOpcode.CmpEq,
                "!=" => StopConditionOpcode.CmpNe,
                "<" => StopConditionOpcode.CmpLt,
                "<=" => StopConditionOpcode.CmpLe,
                ">" => StopConditionOpcode.CmpGt,
                ">=" => StopConditionOpcode.CmpGe,
                _ => throw new FormatException($"Unsupported comparison operator '{opText}'.")
            };

            Emit(new StopConditionInstruction(opcode), -1);
            return ExprType.Boolean;
        }

        private ExprType ParseAddSub()
        {
            var left = ParseMul();
            while (Current.Kind is TokKind.Plus or TokKind.Minus)
            {
                if (left != ExprType.Numeric)
                    throw new FormatException($"Arithmetic operator '{Current.Text}' requires numeric operands.");
                var op = Next();
                var right = ParseMul();
                if (right != ExprType.Numeric)
                    throw new FormatException($"Arithmetic operator '{op.Text}' requires numeric operands.");
                Emit(new StopConditionInstruction(op.Kind == TokKind.Plus ? StopConditionOpcode.Add : StopConditionOpcode.Sub), -1);
            }
            return left;
        }

        private ExprType ParseMul()
        {
            var left = ParseUnary();
            while (Current.Kind == TokKind.Star)
            {
                if (left != ExprType.Numeric)
                    throw new FormatException("Arithmetic operator '*' requires numeric operands.");
                Next();
                var right = ParseUnary();
                if (right != ExprType.Numeric)
                    throw new FormatException("Arithmetic operator '*' requires numeric operands.");
                Emit(new StopConditionInstruction(StopConditionOpcode.Mul), -1);
            }
            return left;
        }

        private ExprType ParseUnary()
        {
            var unaryCount = 0;
            var negate = false;
            try
            {
                while (Current.Kind is TokKind.Plus or TokKind.Minus)
                {
                    EnterDepth();
                    unaryCount++;
                    if (Next().Kind == TokKind.Minus)
                        negate = !negate;
                }

                var inner = ParsePrimary();
                if (unaryCount > 0)
                {
                    if (inner != ExprType.Numeric)
                        throw new FormatException("Unary '+'/'-' requires a numeric operand.");
                    if (negate)
                        Emit(new StopConditionInstruction(StopConditionOpcode.Neg), 0);
                }
                return inner;
            }
            finally
            {
                _depth -= unaryCount;
            }
        }

        private ExprType ParsePrimary()
        {
            if (Current.Kind == TokKind.LParen)
            {
                Next();
                var innerType = ParseOr();
                if (Current.Kind != TokKind.RParen)
                    throw new FormatException("Missing closing parenthesis ')'.");
                Next();
                return innerType;
            }

            if (Current.Kind == TokKind.Number)
            {
                var numStr = Next().Text;
                if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ||
                    !double.IsFinite(val))
                {
                    throw new FormatException($"Invalid numeric literal: '{numStr}'.");
                }
                Emit(new StopConditionInstruction(StopConditionOpcode.PushConst, Number: val), +1);
                return ExprType.Numeric;
            }

            if (Current.Kind == TokKind.Ident)
            {
                var ident = Next().Text;
                var lower = ident.ToLowerInvariant();
                if (lower == "drops")
                {
                    if (Current.Kind != TokKind.LBracket)
                        throw new FormatException("Expected '[' after 'drops' (e.g. drops[\"item_key\"]).");
                    Next();
                    if (Current.Kind != TokKind.String)
                        throw new FormatException("Expected string literal key inside drops[...].");
                    var itemKey = Next().Text;
                    if (string.IsNullOrEmpty(itemKey))
                        throw new FormatException("Drop item key inside drops[...] cannot be empty.");
                    if (Current.Kind != TokKind.RBracket)
                        throw new FormatException("Missing closing bracket ']' after drop item key.");
                    Next();

                    var keyIdx = InternString(itemKey);
                    Emit(new StopConditionInstruction(StopConditionOpcode.LoadDrop, Arg: keyIdx), +1);
                    return ExprType.Numeric;
                }

                if (lower == "true")
                {
                    Emit(new StopConditionInstruction(StopConditionOpcode.PushBool, Arg: 1), +1);
                    return ExprType.Boolean;
                }

                if (lower == "false")
                {
                    Emit(new StopConditionInstruction(StopConditionOpcode.PushBool, Arg: 0), +1);
                    return ExprType.Boolean;
                }

                var field = lower switch
                {
                    "spent_ap" => StopConditionField.SpentAp,
                    "runs" => StopConditionField.Runs,
                    "remaining_ap" => StopConditionField.RemainingAp,
                    "potions_used" => StopConditionField.PotionsUsed,
                    "elapsed_sec" => StopConditionField.ElapsedSec,
                    _ => throw new FormatException($"Unknown stop condition field: '{ident}'.")
                };

                Emit(new StopConditionInstruction(StopConditionOpcode.LoadField, Arg: (int)field), +1);
                return ExprType.Numeric;
            }

            throw new FormatException($"Unexpected token: '{Current.Text}'.");
        }

        private int InternString(string value)
        {
            if (_stringIntern.TryGetValue(value, out var idx))
                return idx;
            idx = StringPool.Count;
            StringPool.Add(value);
            _stringIntern[value] = idx;
            return idx;
        }
    }
}
