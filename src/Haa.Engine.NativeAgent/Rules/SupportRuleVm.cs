using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Haa.Engine.NativeAgent.Rules;

public enum StatSlot : byte
{
    Hp = 0,
    Atk = 1,
    Level = 2,
    Skill = 3,
    SaLv = 4,
    ArLv = 5,
    SLevel = 6,
    SSkill = 7,
    SHp = 8,
    SAtk = 9,
    IsFriend = 10
}

public enum StringFieldSlot : byte
{
    Character = 0,
    Ar = 1,
    ArEffect = 2,
    Element = 3
}

public enum ScoreOpcode : byte
{
    PushConst = 1,
    LoadStat = 2,
    Add = 3,
    Sub = 4,
    Mul = 5,
    DivSafe = 6,
    FloorModSafe = 7,
    Neg = 8,
    Abs = 9,
    Min = 10,
    Max = 11
}

public readonly record struct ScoreInstruction(ScoreOpcode Opcode, double Number = 0.0, int Arg = 0);

public enum NumericCmpOp : byte
{
    Gte = 0,
    Gt = 1,
    Lte = 2,
    Lt = 3,
    Eq = 4,
    Ne = 5
}

public enum FilterOpcode : byte
{
    PushTrue = 1,
    PushFriendTruthy = 2,
    PushNumCmp = 3,
    PushStrEq = 4,
    PushStrRegex = 5,
    Not = 6,
    And = 7,
    Or = 8
}

public readonly record struct FilterInstruction(
    FilterOpcode Opcode,
    int Slot = 0,
    int SubOp = 0,
    double Target = 0.0,
    bool Negate = false);

/// <summary>
/// 88-byte stack-allocated numeric stat block for zero-allocation rule_bc.v1 evaluation.
/// </summary>
public readonly struct SupportCardStats
{
    public double Hp { get; init; }
    public double Atk { get; init; }
    public double Level { get; init; }
    public double Skill { get; init; }
    public double SaLv { get; init; }
    public double ArLv { get; init; }
    public double SLevel { get; init; }
    public double SSkill { get; init; }
    public double SHp { get; init; }
    public double SAtk { get; init; }
    public double IsFriend { get; init; }

    public double ReadSlot(StatSlot slot) => slot switch
    {
        StatSlot.Hp => Hp != 0.0 ? Hp : SHp,
        StatSlot.Atk => Atk != 0.0 ? Atk : SAtk,
        StatSlot.Level => Level != 0.0 ? Level : SLevel,
        StatSlot.Skill => Skill != 0.0 ? Skill : SSkill,
        StatSlot.SaLv => SaLv,
        StatSlot.ArLv => ArLv,
        StatSlot.SLevel => SLevel,
        StatSlot.SSkill => SSkill,
        StatSlot.SHp => SHp,
        StatSlot.SAtk => SAtk,
        StatSlot.IsFriend => IsFriend != 0.0 ? 1.0 : 0.0,
        _ => 0.0
    };

    public static SupportCardStats FromDictionary(IReadOnlyDictionary<string, double>? values)
    {
        if (values is null)
            return default;

        double Get(string key) => values.TryGetValue(key, out var v) ? v : 0.0;
        return new SupportCardStats
        {
            Hp = Get("HP"),
            Atk = Get("ATK"),
            Level = Get("Level"),
            Skill = Get("Skill"),
            SaLv = Get("S.A.Lv"),
            ArLv = Get("AR_Lv"),
            SLevel = Get("SLevel"),
            SSkill = Get("SSkill"),
            SHp = Get("SHP"),
            SAtk = Get("SATK"),
            IsFriend = Get("is_friend")
        };
    }
}

public readonly struct SupportCardCandidate
{
    public SupportCardStats Stats { get; init; }
    public string? Character { get; init; }
    public IReadOnlyList<string>? ArNames { get; init; }
    public IReadOnlyList<string>? ArEffects { get; init; }
    public string? Element { get; init; }
}

public readonly record struct ScoreEvalResult(bool Ok, double Score, string Error);

public sealed class CompiledScoreFormula
{
    public string FormatVersion => SupportRuleVm.BytecodeFormatVersion;
    public string Source { get; }
    public ScoreInstruction[] Instructions { get; }
    public int MaxStackDepth { get; }
    public IReadOnlySet<string> UsedVariables { get; }

    internal CompiledScoreFormula(
        string source,
        ScoreInstruction[] instructions,
        int maxStackDepth,
        HashSet<string> usedVariables)
    {
        Source = source;
        Instructions = instructions;
        MaxStackDepth = maxStackDepth;
        UsedVariables = usedVariables;
    }

    public ScoreEvalResult Evaluate(in SupportCardStats stats)
    {
        Span<double> stack = MaxStackDepth <= 64
            ? stackalloc double[64]
            : new double[MaxStackDepth];
        var sp = 0;
        var code = Instructions;

        for (var ip = 0; ip < code.Length; ip++)
        {
            var inst = code[ip];
            switch (inst.Opcode)
            {
                case ScoreOpcode.PushConst:
                    stack[sp++] = inst.Number;
                    break;
                case ScoreOpcode.LoadStat:
                    stack[sp++] = stats.ReadSlot((StatSlot)inst.Arg);
                    break;
                case ScoreOpcode.Add:
                {
                    var b = stack[--sp];
                    stack[sp - 1] += b;
                    break;
                }
                case ScoreOpcode.Sub:
                {
                    var b = stack[--sp];
                    stack[sp - 1] -= b;
                    break;
                }
                case ScoreOpcode.Mul:
                {
                    var b = stack[--sp];
                    stack[sp - 1] *= b;
                    break;
                }
                case ScoreOpcode.DivSafe:
                {
                    var b = stack[--sp];
                    if (b == 0.0)
                        return new ScoreEvalResult(false, 0.0, "Division by zero.");
                    stack[sp - 1] /= b;
                    break;
                }
                case ScoreOpcode.FloorModSafe:
                {
                    var b = stack[--sp];
                    if (b == 0.0)
                        return new ScoreEvalResult(false, 0.0, "Modulo by zero.");
                    var a = stack[sp - 1];
                    var r = a % b;
                    if (r != 0.0 && (r < 0.0) != (b < 0.0))
                        r += b;
                    stack[sp - 1] = r == 0.0 ? 0.0 : r;
                    break;
                }
                case ScoreOpcode.Neg:
                    stack[sp - 1] = -stack[sp - 1];
                    break;
                case ScoreOpcode.Abs:
                    stack[sp - 1] = Math.Abs(stack[sp - 1]);
                    break;
                case ScoreOpcode.Min:
                {
                    var argc = inst.Arg;
                    var best = stack[sp - argc];
                    for (var i = 1; i < argc; i++)
                    {
                        var v = stack[sp - argc + i];
                        if (v < best) best = v;
                    }
                    sp -= argc - 1;
                    stack[sp - 1] = best;
                    break;
                }
                case ScoreOpcode.Max:
                {
                    var argc = inst.Arg;
                    var best = stack[sp - argc];
                    for (var i = 1; i < argc; i++)
                    {
                        var v = stack[sp - argc + i];
                        if (v > best) best = v;
                    }
                    sp -= argc - 1;
                    stack[sp - 1] = best;
                    break;
                }
                default:
                    return new ScoreEvalResult(false, 0.0, $"Unknown score opcode {inst.Opcode}.");
            }
        }

        if (sp != 1)
            return new ScoreEvalResult(false, 0.0, "Invalid bytecode stack balance.");

        var result = stack[0];
        if (!double.IsFinite(result))
            return new ScoreEvalResult(false, 0.0, "Non-finite score result.");

        return new ScoreEvalResult(true, result == 0.0 ? 0.0 : result, "");
    }
}

public sealed record ScoreCompileResult(
    bool IsValid,
    CompiledScoreFormula? Program,
    string Error,
    IReadOnlySet<string> UsedVariables);

public sealed class CompiledFilterExpression
{
    public string FormatVersion => SupportRuleVm.BytecodeFormatVersion;
    public string Source { get; }
    public FilterInstruction[] Instructions { get; }
    public string[] StringPool { get; }
    public Regex[] RegexPool { get; }
    public int MaxStackDepth { get; }
    public IReadOnlySet<string> UsedVariables { get; }

    internal CompiledFilterExpression(
        string source,
        FilterInstruction[] instructions,
        string[] stringPool,
        Regex[] regexPool,
        int maxStackDepth,
        HashSet<string> usedVariables)
    {
        Source = source;
        Instructions = instructions;
        StringPool = stringPool;
        RegexPool = regexPool;
        MaxStackDepth = maxStackDepth;
        UsedVariables = usedVariables;
    }

    public bool Evaluate(in SupportCardCandidate candidate)
    {
        try
        {
            Span<bool> stack = MaxStackDepth <= 64
                ? stackalloc bool[64]
                : new bool[MaxStackDepth];
            var sp = 0;
            var code = Instructions;

            for (var ip = 0; ip < code.Length; ip++)
            {
                var inst = code[ip];
                switch (inst.Opcode)
                {
                    case FilterOpcode.PushTrue:
                        stack[sp++] = true;
                        break;
                    case FilterOpcode.PushFriendTruthy:
                        stack[sp++] = candidate.Stats.IsFriend != 0.0;
                        break;
                    case FilterOpcode.PushNumCmp:
                    {
                        var actual = candidate.Stats.ReadSlot((StatSlot)inst.Slot);
                        stack[sp++] = CompareNumeric(actual, (NumericCmpOp)inst.SubOp, inst.Target);
                        break;
                    }
                    case FilterOpcode.PushStrEq:
                    {
                        var expected = StringPool[inst.SubOp];
                        var hit = MatchStringEq((StringFieldSlot)inst.Slot, candidate, expected);
                        stack[sp++] = inst.Negate ? !hit : hit;
                        break;
                    }
                    case FilterOpcode.PushStrRegex:
                    {
                        var rx = RegexPool[inst.SubOp];
                        var hit = MatchStringRegex((StringFieldSlot)inst.Slot, candidate, rx);
                        stack[sp++] = inst.Negate ? !hit : hit;
                        break;
                    }
                    case FilterOpcode.Not:
                        stack[sp - 1] = !stack[sp - 1];
                        break;
                    case FilterOpcode.And:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = stack[sp - 1] && b;
                        break;
                    }
                    case FilterOpcode.Or:
                    {
                        var b = stack[--sp];
                        stack[sp - 1] = stack[sp - 1] || b;
                        break;
                    }
                }
            }

            return sp == 1 && stack[0];
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail closed at the root so negated predicates (!~ and !(...)) never fail open to true.
            return false;
        }
    }

    private static bool CompareNumeric(double actual, NumericCmpOp op, double target) => op switch
    {
        NumericCmpOp.Gte => actual >= target,
        NumericCmpOp.Gt => actual > target,
        NumericCmpOp.Lte => actual <= target,
        NumericCmpOp.Lt => actual < target,
        NumericCmpOp.Eq => Math.Abs(actual - target) < 1e-9,
        NumericCmpOp.Ne => Math.Abs(actual - target) >= 1e-9,
        _ => false
    };

    private static bool MatchStringEq(StringFieldSlot field, in SupportCardCandidate cand, string expectedLower)
    {
        switch (field)
        {
            case StringFieldSlot.Character:
            {
                var c = (cand.Character ?? "").Trim();
                return c.Length > 0 && string.Equals(c, expectedLower, StringComparison.OrdinalIgnoreCase);
            }
            case StringFieldSlot.Element:
            {
                var e = NormalizeElement(cand.Element);
                return e.Length > 0 && string.Equals(e, expectedLower, StringComparison.OrdinalIgnoreCase);
            }
            case StringFieldSlot.Ar:
            {
                var list = cand.ArNames;
                if (list is null) return false;
                for (var i = 0; i < list.Count; i++)
                {
                    var v = list[i];
                    if (!string.IsNullOrEmpty(v) && string.Equals(v, expectedLower, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            case StringFieldSlot.ArEffect:
            {
                var list = cand.ArEffects;
                if (list is null) return false;
                for (var i = 0; i < list.Count; i++)
                {
                    var v = list[i];
                    if (!string.IsNullOrEmpty(v) && string.Equals(v, expectedLower, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            default:
                return false;
        }
    }

    private static bool MatchStringRegex(StringFieldSlot field, in SupportCardCandidate cand, Regex rx)
    {
        switch (field)
        {
            case StringFieldSlot.Character:
            {
                var c = (cand.Character ?? "").Trim();
                return c.Length > 0 && rx.IsMatch(c);
            }
            case StringFieldSlot.Element:
            {
                var e = NormalizeElement(cand.Element);
                return e.Length > 0 && rx.IsMatch(e);
            }
            case StringFieldSlot.Ar:
            {
                var list = cand.ArNames;
                if (list is null) return false;
                for (var i = 0; i < list.Count; i++)
                {
                    var v = list[i];
                    if (!string.IsNullOrEmpty(v) && rx.IsMatch(v))
                        return true;
                }
                return false;
            }
            case StringFieldSlot.ArEffect:
            {
                var list = cand.ArEffects;
                if (list is null) return false;
                for (var i = 0; i < list.Count; i++)
                {
                    var v = list[i];
                    if (!string.IsNullOrEmpty(v) && rx.IsMatch(v))
                        return true;
                }
                return false;
            }
            default:
                return false;
        }
    }

    private static string NormalizeElement(string? raw)
        => SupportRuleVocabulary.NormalizeElementValue(raw);
}

public sealed record FilterCompileResult(
    bool IsValid,
    CompiledFilterExpression? Program,
    string Error,
    IReadOnlySet<string> UsedVariables);

/// <summary>
/// Cross-language deterministic flat stack bytecode compiler and evaluator (`rule_bc.v1`)
/// matching Python `support_rules.py` semantics 100%.
/// </summary>
public static class SupportRuleVm
{
    public const string BytecodeFormatVersion = "rule_bc.v1";
    public const int MaxExpressionLength = 4096;
    public const int MaxRecursionDepth = 64;
    public const int MaxRegexPatternLength = 128;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    // 100% identical to Python support_rules._VAR_ALIASES (23 entries).
    private static readonly Dictionary<string, (string Canonical, StatSlot Slot)> VariableAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["hp"] = ("HP", StatSlot.Hp),
            ["atk"] = ("ATK", StatSlot.Atk),
            ["lv"] = ("Level", StatSlot.Level),
            ["level"] = ("Level", StatSlot.Level),
            ["skl"] = ("Skill", StatSlot.Skill),
            ["skill"] = ("Skill", StatSlot.Skill),
            ["sa"] = ("S.A.Lv", StatSlot.SaLv),
            ["sal"] = ("S.A.Lv", StatSlot.SaLv),
            ["salv"] = ("S.A.Lv", StatSlot.SaLv),
            ["sa_lv"] = ("S.A.Lv", StatSlot.SaLv),
            ["s_a_lv"] = ("S.A.Lv", StatSlot.SaLv),
            ["arlv"] = ("AR_Lv", StatSlot.ArLv),
            ["ar_lv"] = ("AR_Lv", StatSlot.ArLv),
            ["slv"] = ("SLevel", StatSlot.SLevel),
            ["slevel"] = ("SLevel", StatSlot.SLevel),
            ["sskl"] = ("SSkill", StatSlot.SSkill),
            ["sskill"] = ("SSkill", StatSlot.SSkill),
            ["shp"] = ("SHP", StatSlot.SHp),
            ["satk"] = ("SATK", StatSlot.SAtk),
            ["frd"] = ("is_friend", StatSlot.IsFriend),
            ["friend"] = ("is_friend", StatSlot.IsFriend),
            ["isfriend"] = ("is_friend", StatSlot.IsFriend),
            ["is_friend"] = ("is_friend", StatSlot.IsFriend),
        };

    private static readonly Dictionary<string, (string Canonical, StringFieldSlot Slot)> StringAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["char"] = ("character", StringFieldSlot.Character),
            ["character"] = ("character", StringFieldSlot.Character),
            ["ar"] = ("ar", StringFieldSlot.Ar),
            ["areff"] = ("ar_effect", StringFieldSlot.ArEffect),
            ["elem"] = ("element", StringFieldSlot.Element),
            ["element"] = ("element", StringFieldSlot.Element),
        };

    public static int AliasCount => VariableAliases.Count;

    public static ScoreCompileResult CompileScoreFormula(string? expression)
    {
        var expr = (expression ?? "").Trim();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(expr))
            return new ScoreCompileResult(false, null, "Formula cannot be empty.", used);
        if (expr.Length > MaxExpressionLength)
            return new ScoreCompileResult(false, null, $"Formula exceeds maximum length ({MaxExpressionLength}).", used);

        try
        {
            var compiler = new ScoreCompiler(expr, used);
            compiler.CompileRoot();
            var program = new CompiledScoreFormula(
                expr,
                compiler.Instructions.ToArray(),
                Math.Max(1, compiler.MaxStackDepth),
                used);
            return new ScoreCompileResult(true, program, "", used);
        }
        catch (FormatException ex)
        {
            return new ScoreCompileResult(false, null, ex.Message, used);
        }
    }

    public static ScoreEvalResult EvaluateScore(string? expression, in SupportCardStats stats)
    {
        var compiled = CompileScoreFormula(expression);
        if (!compiled.IsValid || compiled.Program is null)
            return new ScoreEvalResult(false, 0.0, compiled.Error);
        return compiled.Program.Evaluate(stats);
    }

    public static FilterCompileResult CompileFilterExpression(string? expression)
    {
        var expr = (expression ?? "").Trim();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(expr))
        {
            var emptyProg = new CompiledFilterExpression(
                "",
                [new FilterInstruction(FilterOpcode.PushTrue)],
                [],
                [],
                1,
                used);
            return new FilterCompileResult(true, emptyProg, "", used);
        }

        if (expr.Length > MaxExpressionLength)
            return new FilterCompileResult(false, null, $"Filter expression exceeds maximum length ({MaxExpressionLength}).", used);

        try
        {
            var tokens = TokenizeFilter(expr);
            var compiler = new FilterCompiler(tokens, used);
            compiler.CompileRoot();
            var program = new CompiledFilterExpression(
                expr,
                compiler.Instructions.ToArray(),
                compiler.StringPool.ToArray(),
                compiler.RegexPool.ToArray(),
                Math.Max(1, compiler.MaxStackDepth),
                used);
            return new FilterCompileResult(true, program, "", used);
        }
        catch (FormatException ex)
        {
            return new FilterCompileResult(false, null, ex.Message, used);
        }
    }

    public static (bool IsValid, bool Matched, string Error) EvaluateFilter(
        string? expression,
        in SupportCardCandidate candidate)
    {
        var compiled = CompileFilterExpression(expression);
        if (!compiled.IsValid || compiled.Program is null)
            return (false, false, compiled.Error);
        try
        {
            return (true, compiled.Program.Evaluate(candidate), "");
        }
        catch (RegexMatchTimeoutException)
        {
            return (true, false, "");
        }
    }

    private sealed class ScoreCompiler
    {
        private readonly string _s;
        private readonly HashSet<string> _used;
        private int _pos;
        private int _depth;
        private int _currentStack;

        public List<ScoreInstruction> Instructions { get; } = [];
        public int MaxStackDepth { get; private set; }

        public ScoreCompiler(string s, HashSet<string> used)
        {
            _s = s;
            _used = used;
        }

        public void CompileRoot()
        {
            ParseExpression();
            SkipWs();
            if (_pos < _s.Length)
                throw new FormatException($"Unexpected trailing characters: '{_s[_pos..]}'");
        }

        private void Emit(ScoreInstruction inst, int stackDelta)
        {
            Instructions.Add(inst);
            _currentStack += stackDelta;
            if (_currentStack > MaxStackDepth)
                MaxStackDepth = _currentStack;
        }

        private void EnterDepth()
        {
            _depth++;
            if (_depth > MaxRecursionDepth)
                throw new FormatException($"Expression nesting exceeds limit ({MaxRecursionDepth}).");
        }

        private void ParseExpression()
        {
            EnterDepth();
            try
            {
                ParseTerm();
                while (true)
                {
                    SkipWs();
                    if (Match('+'))
                    {
                        ParseTerm();
                        Emit(new ScoreInstruction(ScoreOpcode.Add), -1);
                    }
                    else if (Match('-'))
                    {
                        ParseTerm();
                        Emit(new ScoreInstruction(ScoreOpcode.Sub), -1);
                    }
                    else
                    {
                        break;
                    }
                }
            }
            finally
            {
                _depth--;
            }
        }

        private void ParseTerm()
        {
            ParseUnary();
            while (true)
            {
                SkipWs();
                if (Match('*'))
                {
                    ParseUnary();
                    Emit(new ScoreInstruction(ScoreOpcode.Mul), -1);
                }
                else if (Match('/'))
                {
                    ParseUnary();
                    Emit(new ScoreInstruction(ScoreOpcode.DivSafe), -1);
                }
                else if (Match('%'))
                {
                    ParseUnary();
                    Emit(new ScoreInstruction(ScoreOpcode.FloorModSafe), -1);
                }
                else
                {
                    break;
                }
            }
        }

        private void ParseUnary()
        {
            var unaryCount = 0;
            var negate = false;
            try
            {
                while (true)
                {
                    SkipWs();
                    if (Match('+'))
                    {
                        EnterDepth();
                        unaryCount++;
                    }
                    else if (Match('-'))
                    {
                        EnterDepth();
                        unaryCount++;
                        negate = !negate;
                    }
                    else
                    {
                        break;
                    }
                }

                ParsePrimary();
                if (negate)
                    Emit(new ScoreInstruction(ScoreOpcode.Neg), 0);
            }
            finally
            {
                _depth -= unaryCount;
            }
        }

        private void ParsePrimary()
        {
            SkipWs();
            if (_pos >= _s.Length)
                throw new FormatException("Incomplete formula.");

            if (Match('('))
            {
                ParseExpression();
                SkipWs();
                if (!Match(')'))
                    throw new FormatException("Missing closing parenthesis ')'.");
                return;
            }

            if (char.IsDigit(_s[_pos]) || _s[_pos] == '.')
            {
                ParseNumber();
                return;
            }

            if (char.IsLetter(_s[_pos]) || _s[_pos] == '_')
            {
                ParseIdentifierOrCall();
                return;
            }

            throw new FormatException($"Unrecognized character: '{_s[_pos]}'");
        }

        private void ParseNumber()
        {
            var start = _pos;
            var hasDot = false;
            while (_pos < _s.Length)
            {
                var ch = _s[_pos];
                if (char.IsDigit(ch)) _pos++;
                else if (ch == '.' && !hasDot)
                {
                    hasDot = true;
                    _pos++;
                }
                else break;
            }

            if (_pos < _s.Length && (_s[_pos] == 'e' || _s[_pos] == 'E'))
                throw new FormatException("Scientific notation literals are not supported.");

            if (_pos < _s.Length && _s[_pos] == '_')
                throw new FormatException("Numeric literals with underscores are not supported.");

            var token = _s[start.._pos];
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                throw new FormatException($"Invalid numeric literal: '{token}'");

            Emit(new ScoreInstruction(ScoreOpcode.PushConst, Number: val), +1);
        }

        private void ParseIdentifierOrCall()
        {
            var start = _pos;
            while (_pos < _s.Length && (char.IsLetterOrDigit(_s[_pos]) || _s[_pos] == '_'))
                _pos++;
            var ident = _s[start.._pos];
            SkipWs();

            if (_pos < _s.Length && _s[_pos] == '.')
                throw new FormatException("Dotted identifiers are forbidden; use standard aliases (e.g. SA, SA_Lv, S_A_Lv, AR_Lv, ARLV).");

            if (Match('('))
            {
                var argc = 0;
                SkipWs();
                if (!Match(')'))
                {
                    while (true)
                    {
                        SkipWs();
                        if (_pos < _s.Length && _s[_pos] == ')')
                            throw new FormatException("Trailing comma in function argument list is not allowed.");
                        ParseExpression();
                        argc++;
                        SkipWs();
                        if (Match(','))
                        {
                            SkipWs();
                            if (_pos < _s.Length && _s[_pos] == ')')
                                throw new FormatException("Trailing comma in function argument list is not allowed.");
                            continue;
                        }
                        if (Match(')'))
                            break;
                        throw new FormatException($"Function '{ident}' is missing closing parenthesis ')'.");
                    }
                }

                var lower = ident.ToLowerInvariant();
                switch (lower)
                {
                    case "min":
                        if (argc < 2)
                            throw new FormatException($"Function '{ident}' requires at least 2 arguments.");
                        Emit(new ScoreInstruction(ScoreOpcode.Min, Arg: argc), -(argc - 1));
                        return;
                    case "max":
                        if (argc < 2)
                            throw new FormatException($"Function '{ident}' requires at least 2 arguments.");
                        Emit(new ScoreInstruction(ScoreOpcode.Max, Arg: argc), -(argc - 1));
                        return;
                    case "abs":
                        if (argc != 1)
                            throw new FormatException($"Function '{ident}' requires exactly 1 argument.");
                        Emit(new ScoreInstruction(ScoreOpcode.Abs), 0);
                        return;
                    default:
                        throw new FormatException($"Unsupported function: '{ident}' (only min, max, abs are allowed).");
                }
            }

            if (!VariableAliases.TryGetValue(ident, out var entry))
                throw new FormatException($"Unknown score variable: '{ident}'.");

            _used.Add(entry.Canonical);
            Emit(new ScoreInstruction(ScoreOpcode.LoadStat, Arg: (int)entry.Slot), +1);
        }

        private void SkipWs()
        {
            while (_pos < _s.Length && char.IsWhiteSpace(_s[_pos])) _pos++;
        }

        private bool Match(char expected)
        {
            if (_pos < _s.Length && _s[_pos] == expected)
            {
                _pos++;
                return true;
            }
            return false;
        }
    }

    private enum FilterTokKind { Eof, LParen, RParen, And, Or, Not, Op, Ident, Number, String }
    private readonly record struct FilterTok(FilterTokKind Kind, string Text);

    private static List<FilterTok> TokenizeFilter(string s)
    {
        var list = new List<FilterTok>();
        var i = 0;
        while (i < s.Length)
        {
            var ch = s[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            if (ch == '(') { list.Add(new FilterTok(FilterTokKind.LParen, "(")); i++; continue; }
            if (ch == ')') { list.Add(new FilterTok(FilterTokKind.RParen, ")")); i++; continue; }

            if (ch == '&')
            {
                i += (i + 1 < s.Length && s[i + 1] == '&') ? 2 : 1;
                list.Add(new FilterTok(FilterTokKind.And, "&&"));
                continue;
            }
            if (ch == '|')
            {
                i += (i + 1 < s.Length && s[i + 1] == '|') ? 2 : 1;
                list.Add(new FilterTok(FilterTokKind.Or, "||"));
                continue;
            }
            if (ch == '!')
            {
                if (i + 1 < s.Length && s[i + 1] == '=') { list.Add(new FilterTok(FilterTokKind.Op, "!=")); i += 2; continue; }
                if (i + 1 < s.Length && s[i + 1] == '~') { list.Add(new FilterTok(FilterTokKind.Op, "!~")); i += 2; continue; }
                list.Add(new FilterTok(FilterTokKind.Not, "!"));
                i++;
                continue;
            }
            if (ch == '~')
            {
                if (i + 1 < s.Length && s[i + 1] == '=') { list.Add(new FilterTok(FilterTokKind.Op, "~=")); i += 2; continue; }
                throw new FormatException("Use '~=' or '!~' for regex matching.");
            }
            if (ch is '>' or '<' or '=')
            {
                if (i + 1 < s.Length && s[i + 1] == '=')
                {
                    list.Add(new FilterTok(FilterTokKind.Op, s.Substring(i, 2)));
                    i += 2;
                }
                else if (ch == '=')
                {
                    list.Add(new FilterTok(FilterTokKind.Op, "=="));
                    i++;
                }
                else
                {
                    list.Add(new FilterTok(FilterTokKind.Op, ch.ToString()));
                    i++;
                }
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
                if (!closed) throw new FormatException("Unterminated string literal.");
                list.Add(new FilterTok(FilterTokKind.String, sb.ToString()));
                continue;
            }
            // Intentional C# superset over legacy Python support_rules._tokenize_filter_expr
            // (which only starts numbers with ch.isdigit()): accept signed (-5, -0.5) and
            // leading-dot (.5, -.5) numeric literals while remaining 100% compatible with
            // support_rules_golden.json and rejecting bare '-', '.', and '-.'.
            if (char.IsDigit(ch) || ch == '.' || ch == '-')
            {
                var start = i;
                if (ch == '-')
                    i++;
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
                var tokenText = s[start..i];
                if (!hasDigit)
                    throw new FormatException($"Invalid numeric literal: '{tokenText}'");
                list.Add(new FilterTok(FilterTokKind.Number, tokenText));
                continue;
            }
            if (char.IsLetter(ch) || ch == '_')
            {
                var start = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                if (i < s.Length && s[i] == '.')
                    throw new FormatException("Dotted identifiers are forbidden; use standard aliases (e.g. SA, SA_Lv, S_A_Lv, AR_Lv, ARLV).");
                var word = s[start..i];
                var low = word.ToLowerInvariant();
                if (low == "and") list.Add(new FilterTok(FilterTokKind.And, word));
                else if (low == "or") list.Add(new FilterTok(FilterTokKind.Or, word));
                else if (low == "not") list.Add(new FilterTok(FilterTokKind.Not, word));
                else list.Add(new FilterTok(FilterTokKind.Ident, word));
                continue;
            }

            throw new FormatException($"Unrecognized character: '{ch}'");
        }
        list.Add(new FilterTok(FilterTokKind.Eof, ""));
        return list;
    }

    private sealed class FilterCompiler
    {
        private readonly List<FilterTok> _tokens;
        private readonly HashSet<string> _used;
        private int _pos;
        private int _depth;
        private int _currentStack;

        public List<FilterInstruction> Instructions { get; } = [];
        public List<string> StringPool { get; } = [];
        public List<Regex> RegexPool { get; } = [];
        public int MaxStackDepth { get; private set; }

        public FilterCompiler(List<FilterTok> tokens, HashSet<string> used)
        {
            _tokens = tokens;
            _used = used;
        }

        private FilterTok Current => _tokens[_pos];
        private FilterTok Next() => _tokens[_pos++];

        public void CompileRoot()
        {
            ParseOr();
            if (Current.Kind != FilterTokKind.Eof)
                throw new FormatException($"Unexpected trailing token: '{Current.Text}'");
        }

        private void Emit(FilterInstruction inst, int stackDelta)
        {
            Instructions.Add(inst);
            _currentStack += stackDelta;
            if (_currentStack > MaxStackDepth)
                MaxStackDepth = _currentStack;
        }

        private void EnterDepth()
        {
            _depth++;
            if (_depth > MaxRecursionDepth)
                throw new FormatException($"Filter expression nesting exceeds limit ({MaxRecursionDepth}).");
        }

        private void ParseOr()
        {
            EnterDepth();
            try
            {
                ParseAnd();
                while (Current.Kind == FilterTokKind.Or)
                {
                    Next();
                    ParseAnd();
                    Emit(new FilterInstruction(FilterOpcode.Or), -1);
                }
            }
            finally
            {
                _depth--;
            }
        }

        private void ParseAnd()
        {
            ParseNot();
            while (Current.Kind == FilterTokKind.And)
            {
                Next();
                ParseNot();
                Emit(new FilterInstruction(FilterOpcode.And), -1);
            }
        }

        private void ParseNot()
        {
            var negations = 0;
            try
            {
                while (Current.Kind == FilterTokKind.Not)
                {
                    Next();
                    EnterDepth();
                    negations++;
                }
                ParsePrimary();
                if ((negations & 1) == 1)
                    Emit(new FilterInstruction(FilterOpcode.Not), 0);
            }
            finally
            {
                _depth -= negations;
            }
        }

        private void ParsePrimary()
        {
            if (Current.Kind == FilterTokKind.LParen)
            {
                Next();
                ParseOr();
                if (Current.Kind != FilterTokKind.RParen)
                    throw new FormatException("Missing closing parenthesis ')'.");
                Next();
                return;
            }
            ParseComparison();
        }

        private void ParseComparison()
        {
            if (Current.Kind != FilterTokKind.Ident)
                throw new FormatException($"Expected field name, got '{Current.Text}'.");

            var ident = Next().Text;

            if (StringAliases.TryGetValue(ident, out var strEntry))
            {
                _used.Add(strEntry.Canonical);
                if (Current.Kind != FilterTokKind.Op)
                    throw new FormatException($"Missing operator after string field '{ident}'.");
                var op = Next().Text;
                if (op is not ("~=" or "!~" or "==" or "!="))
                    throw new FormatException($"Unsupported string operator '{op}' on '{ident}'.");
                if (Current.Kind is not (FilterTokKind.String or FilterTokKind.Ident))
                    throw new FormatException($"Missing match value after '{ident} {op}'.");
                var pattern = Next().Text;

                if (op is "~=" or "!~")
                {
                    var rx = CompileSafeRegex(pattern);
                    var rxIndex = RegexPool.Count;
                    RegexPool.Add(rx);
                    Emit(new FilterInstruction(FilterOpcode.PushStrRegex, Slot: (int)strEntry.Slot, SubOp: rxIndex, Negate: op == "!~"), +1);
                }
                else
                {
                    var strIndex = StringPool.Count;
                    var normalizedLiteral = strEntry.Slot == StringFieldSlot.Element
                        ? SupportRuleVocabulary.NormalizeElementValue(pattern)
                        : pattern.ToLowerInvariant();
                    StringPool.Add(normalizedLiteral);
                    Emit(new FilterInstruction(FilterOpcode.PushStrEq, Slot: (int)strEntry.Slot, SubOp: strIndex, Negate: op == "!="), +1);
                }
                return;
            }

            if (VariableAliases.TryGetValue(ident, out var numEntry))
            {
                _used.Add(numEntry.Canonical);
                if (numEntry.Slot == StatSlot.IsFriend && Current.Kind != FilterTokKind.Op)
                {
                    Emit(new FilterInstruction(FilterOpcode.PushFriendTruthy), +1);
                    return;
                }

                if (Current.Kind != FilterTokKind.Op)
                    throw new FormatException($"Missing comparison operator after numeric field '{ident}'.");
                var opText = Next().Text;
                var cmpOp = opText switch
                {
                    ">=" => NumericCmpOp.Gte,
                    ">" => NumericCmpOp.Gt,
                    "<=" => NumericCmpOp.Lte,
                    "<" => NumericCmpOp.Lt,
                    "==" => NumericCmpOp.Eq,
                    "!=" => NumericCmpOp.Ne,
                    _ => throw new FormatException($"Unsupported numeric operator '{opText}' on '{ident}'.")
                };

                if (Current.Kind != FilterTokKind.Number)
                    throw new FormatException($"Missing numeric operand after '{ident} {opText}'.");
                var numStr = Next().Text;
                if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var target))
                    throw new FormatException($"Invalid number: '{numStr}'.");

                Emit(new FilterInstruction(FilterOpcode.PushNumCmp, Slot: (int)numEntry.Slot, SubOp: (int)cmpOp, Target: target), +1);
                return;
            }

            throw new FormatException($"Unknown filter field: '{ident}'.");
        }
    }

    private sealed class RegexGroupFrame
    {
        public bool ContainsQuantifier;
        public bool ContainsAlternation;
    }

    public static Regex CompileSafeRegex(string pattern)
    {
        ValidateRegexPattern(pattern);
        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase, RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            throw new FormatException($"Invalid regex '{pattern}': {ex.Message}");
        }
        catch (NotSupportedException ex)
        {
            throw new FormatException($"Regex uses unsupported backtracking feature '{pattern}': {ex.Message}");
        }
    }

    private static void ValidateRegexPattern(string pattern)
    {
        if (pattern.Length > MaxRegexPatternLength)
            throw new FormatException($"Regex exceeds maximum length ({MaxRegexPatternLength}).");

        var groups = new Stack<RegexGroupFrame>();
        RegexGroupFrame? lastClosed = null;
        var inCharClass = false;
        var unboundedQuantifierCount = 0;
        var i = 0;

        while (i < pattern.Length)
        {
            var ch = pattern[i];
            if (ch == '\\')
            {
                if (i + 1 < pattern.Length && !inCharClass &&
                    (pattern[i + 1] is (>= '1' and <= '9') or 'k' or 'K'))
                {
                    throw new FormatException($"Backreferences are forbidden in regex '{pattern}'.");
                }
                i += (i + 1 < pattern.Length) ? 2 : 1;
                lastClosed = null;
                continue;
            }

            if (inCharClass)
            {
                if (ch == ']')
                {
                    inCharClass = false;
                    lastClosed = null;
                }
                i++;
                continue;
            }

            if (ch == '[')
            {
                inCharClass = true;
                lastClosed = null;
                i++;
                if (i < pattern.Length && pattern[i] == '^') i++;
                if (i < pattern.Length && pattern[i] == ']') i++;
                continue;
            }

            if (ch == '(')
            {
                groups.Push(new RegexGroupFrame());
                lastClosed = null;
                i++;
                if (i < pattern.Length && pattern[i] == '?')
                {
                    i++;
                    if (i < pattern.Length && pattern[i] is '=' or '!' or '<' or '>' or '(')
                        throw new FormatException($"Lookarounds and atomic groups are forbidden in regex '{pattern}'.");
                    while (i < pattern.Length && pattern[i] is not (':' or ')'))
                    {
                        if (pattern[i] is '=' or '!' or '<' or '>' or '(')
                            throw new FormatException($"Lookarounds and atomic groups are forbidden in regex '{pattern}'.");
                        i++;
                    }
                    if (i < pattern.Length && pattern[i] == ':')
                        i++;
                }
                continue;
            }

            if (ch == ')')
            {
                if (groups.Count > 0)
                {
                    lastClosed = groups.Pop();
                    if (groups.Count > 0)
                    {
                        var parent = groups.Peek();
                        parent.ContainsQuantifier |= lastClosed.ContainsQuantifier;
                        parent.ContainsAlternation |= lastClosed.ContainsAlternation;
                    }
                }
                else
                {
                    lastClosed = null;
                }
                i++;
                continue;
            }

            if (ch == '|')
            {
                if (groups.Count > 0)
                    groups.Peek().ContainsAlternation = true;
                lastClosed = null;
                i++;
                continue;
            }

            if (TryReadQuantifier(pattern, i, out var nextIdx, out var isRepeating, out var isVariable, out var isUnbounded))
            {
                if (isUnbounded)
                {
                    unboundedQuantifierCount++;
                    if (unboundedQuantifierCount > 2)
                        throw new FormatException($"Too many unbounded quantifiers in regex '{pattern}'.");
                }
                if (isRepeating && lastClosed is not null)
                {
                    if (lastClosed.ContainsQuantifier)
                        throw new FormatException($"Nested quantifiers are forbidden in regex '{pattern}'.");
                    if (lastClosed.ContainsAlternation)
                        throw new FormatException($"Alternation inside repeated group is forbidden in regex '{pattern}'.");
                }
                if (isVariable && groups.Count > 0)
                    groups.Peek().ContainsQuantifier = true;

                lastClosed = null;
                i = nextIdx;
                continue;
            }

            lastClosed = null;
            i++;
        }
    }

    private static bool TryReadQuantifier(
        string pattern,
        int index,
        out int nextIndex,
        out bool isRepeating,
        out bool isVariable,
        out bool isUnbounded)
    {
        nextIndex = index;
        isRepeating = false;
        isVariable = false;
        isUnbounded = false;

        var ch = pattern[index];
        if (ch is '*' or '+' or '?')
        {
            isRepeating = ch is '*' or '+';
            isVariable = true;
            isUnbounded = ch is '*' or '+';
            nextIndex = index + 1;
            if (nextIndex < pattern.Length && pattern[nextIndex] == '?')
                nextIndex++;
            return true;
        }

        if (ch == '{')
        {
            var j = index + 1;
            var minStart = j;
            while (j < pattern.Length && char.IsDigit(pattern[j])) j++;
            if (j == minStart || j >= pattern.Length)
                return false;

            if (!int.TryParse(pattern[minStart..j], NumberStyles.None, CultureInfo.InvariantCulture, out var minVal))
                minVal = int.MaxValue;

            var maxVal = minVal;
            if (pattern[j] == ',')
            {
                j++;
                var maxStart = j;
                while (j < pattern.Length && char.IsDigit(pattern[j])) j++;
                if (j == maxStart)
                    maxVal = int.MaxValue;
                else if (!int.TryParse(pattern[maxStart..j], NumberStyles.None, CultureInfo.InvariantCulture, out maxVal))
                    maxVal = int.MaxValue;
            }

            if (j < pattern.Length && pattern[j] == '}')
            {
                nextIndex = j + 1;
                if (nextIndex < pattern.Length && pattern[nextIndex] == '?')
                    nextIndex++;
                isRepeating = maxVal > 1;
                isVariable = isRepeating || minVal != maxVal;
                isUnbounded = maxVal == int.MaxValue;
                return true;
            }
        }

        return false;
    }
}
