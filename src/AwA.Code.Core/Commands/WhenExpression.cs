using System.Globalization;
using System.Text;

namespace AwA.Code.Core.Commands;

/// <summary>
/// Options controlling capability declaration checks during <see cref="WhenExpression"/> evaluation.
/// </summary>
public sealed record WhenEvaluationOptions
{
    public static WhenEvaluationOptions Default { get; } = new();

    /// <summary>
    /// Prefix for keys that require explicit declaration in <see cref="DeclaredCapabilities"/>.
    /// Defaults to <c>"capability."</c>.
    /// </summary>
    public string CapabilityKeyPrefix { get; init; } = "capability.";

    /// <summary>
    /// Optional set of declared capability keys (full key names or suffixes without prefix).
    /// When a key starting with <see cref="CapabilityKeyPrefix"/> is not declared, the entire rule fails closed.
    /// </summary>
    public IReadOnlySet<string>? DeclaredCapabilities { get; init; }

    /// <summary>
    /// Optional strict allowlist of permitted context keys. If specified, any key outside this set
    /// fails closed with <see cref="CommandDiagnosticCode.WhenUndeclaredCapability"/>.
    /// </summary>
    public IReadOnlySet<string>? AllowedKeys { get; init; }
}

public sealed record WhenEvaluationResult(
    bool IsMatch,
    bool HasErrors,
    IReadOnlyList<CommandDiagnostic> Diagnostics)
{
    public static WhenEvaluationResult Matched { get; } = new(true, false, []);
    public static WhenEvaluationResult NotMatched { get; } = new(false, false, []);
}

/// <summary>
/// Safe, script-free compiled AST for VS Code-style <c>when</c> and <c>enablement</c> expressions.
/// Supports existence, <c>!</c>, <c>&amp;&amp;</c>, <c>||</c>, parentheses <c>()</c>, <c>==</c>, and <c>!=</c>.
/// Unknown syntax, unsupported operators, type mismatches, or undeclared capabilities invalidate the whole rule (fail-closed)
/// with source-span diagnostics.
/// </summary>
public sealed class WhenExpression
{
    private const int MaxTokens = 512;
    private const int MaxDepth = 64;

    private static readonly IReadOnlySet<string> EmptyKeys = new HashSet<string>(StringComparer.Ordinal);
    private static readonly IReadOnlyList<CommandDiagnostic> EmptyDiagnostics = [];

    public static WhenExpression Always { get; } = new(
        source: null,
        root: new BoolLiteralNode(true, 0, 0),
        referencedKeys: EmptyKeys,
        keySpans: [],
        parseDiagnostics: EmptyDiagnostics,
        isAlways: true);

    public static WhenExpression Never { get; } = new(
        source: "false",
        root: new BoolLiteralNode(false, 0, 5),
        referencedKeys: EmptyKeys,
        keySpans: [],
        parseDiagnostics: EmptyDiagnostics,
        isAlways: false);

    private readonly AstNode? root;
    private readonly IReadOnlyList<KeyReferenceSpan> keySpans;

    private WhenExpression(
        string? source,
        AstNode? root,
        IReadOnlySet<string> referencedKeys,
        IReadOnlyList<KeyReferenceSpan> keySpans,
        IReadOnlyList<CommandDiagnostic> parseDiagnostics,
        bool isAlways)
    {
        Source = source;
        this.root = root;
        ReferencedKeys = referencedKeys;
        this.keySpans = keySpans;
        ParseDiagnostics = parseDiagnostics;
        IsAlways = isAlways;
    }

    public string? Source { get; }
    public bool IsAlways { get; }
    public bool IsValid => root is not null && ParseDiagnostics.Count == 0;
    public IReadOnlySet<string> ReferencedKeys { get; }
    public IReadOnlyList<CommandDiagnostic> ParseDiagnostics { get; }

    /// <summary>
    /// Parses an optional expression string. Null or whitespace represents an unconditional rule (<see cref="Always"/>).
    /// </summary>
    public static WhenExpression ParseOptional(string? expression)
        => string.IsNullOrWhiteSpace(expression) ? Always : Parse(expression);

    /// <summary>
    /// Parses a non-empty <c>when</c> expression into a compiled AST.
    /// Invalid expressions never throw; they return an invalid <see cref="WhenExpression"/> with diagnostics
    /// that always evaluates to <c>false</c>.
    /// </summary>
    public static WhenExpression Parse(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return Invalid(
                expression,
                new CommandDiagnostic(
                    CommandDiagnosticCode.InvalidWhenExpression,
                    CommandDiagnosticSeverity.Error,
                    "When expression cannot be empty.",
                    Position: 0,
                    Length: expression?.Length ?? 0));
        }

        var lexer = new Lexer(expression);
        if (!lexer.Tokenize(out var tokens, out var lexError))
            return Invalid(expression, lexError!);

        var parser = new Parser(tokens);
        var node = parser.ParseRoot(out var parseError);
        if (parseError is not null || node is null)
            return Invalid(expression, parseError ?? new CommandDiagnostic(
                CommandDiagnosticCode.InvalidWhenExpression,
                CommandDiagnosticSeverity.Error,
                "Failed to parse when expression.",
                Position: 0,
                Length: expression.Length));

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var spans = new List<KeyReferenceSpan>();
        CollectKeys(node, keys, spans);

        return new WhenExpression(
            source: expression,
            root: node,
            referencedKeys: keys,
            keySpans: spans,
            parseDiagnostics: EmptyDiagnostics,
            isAlways: node is BoolLiteralNode { Value: true });
    }

    /// <summary>
    /// Returns true if any key in <paramref name="changedKeys"/> is referenced by this expression.
    /// Useful for selective recomputation when context keys change.
    /// </summary>
    public bool DependsOnAny(IReadOnlySet<string> changedKeys)
    {
        ArgumentNullException.ThrowIfNull(changedKeys);
        if (ReferencedKeys.Count == 0 || changedKeys.Count == 0)
            return false;

        foreach (var key in ReferencedKeys)
        {
            if (changedKeys.Contains(key))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if this expression logically implies <paramref name="other"/> (<c>this =&gt; other</c>),
    /// matching Code OSS <c>whenIsEntirelyIncluded(defaultWhen, removalWhen)</c> semantics for keybinding removal rules.
    /// For example, <c>editorTextFocus &amp;&amp; !editorReadonly</c> implies <c>editorTextFocus</c>,
    /// whereas <c>editorTextFocus</c> does NOT imply <c>editorTextFocus &amp;&amp; !editorReadonly</c>.
    /// </summary>
    public bool Implies(WhenExpression other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (!IsValid || !other.IsValid || root is null || other.root is null)
            return false;

        if (other.IsAlways)
            return true;

        if (ReferenceEquals(this, other))
            return true;

        if (!TryBuildDnf(root, negated: false, out var antecedentDnf) ||
            !TryBuildDnf(other.root, negated: false, out var consequentDnf))
        {
            return string.Equals(Source?.Trim(), other.Source?.Trim(), StringComparison.Ordinal);
        }

        // Unsatisfiable antecedent vacuously implies any valid expression.
        if (antecedentDnf.Count == 0)
            return true;

        // Satisfiable antecedent cannot imply an unsatisfiable consequent.
        if (consequentDnf.Count == 0)
            return false;

        // D => R holds iff every disjunct D_i of D entails at least one disjunct R_j of R.
        foreach (var dClause in antecedentDnf)
        {
            bool clauseEntailsAny = false;
            foreach (var rClause in consequentDnf)
            {
                if (ClauseEntails(dClause, rClause))
                {
                    clauseEntailsAny = true;
                    break;
                }
            }

            if (!clauseEntailsAny)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Evaluates the compiled AST against <paramref name="context"/>.
    /// Any parse error, type mismatch, or undeclared capability invalidates the entire rule and returns <c>IsMatch = false</c>.
    /// </summary>
    public WhenEvaluationResult Evaluate(IContextKeyLookup context, WhenEvaluationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!IsValid || root is null)
            return new WhenEvaluationResult(false, true, ParseDiagnostics);

        var effectiveOptions = options ?? WhenEvaluationOptions.Default;
        List<CommandDiagnostic>? diagnostics = null;

        // Validate declared capabilities / allowlist up front so short-circuiting cannot hide undeclared capabilities.
        if (keySpans.Count > 0)
        {
            var capPrefix = effectiveOptions.CapabilityKeyPrefix;
            foreach (var keySpan in keySpans)
            {
                if (!string.IsNullOrEmpty(capPrefix) &&
                    keySpan.Key.StartsWith(capPrefix, StringComparison.Ordinal))
                {
                    var suffix = keySpan.Key[capPrefix.Length..];
                    var declared = effectiveOptions.DeclaredCapabilities is not null &&
                        (effectiveOptions.DeclaredCapabilities.Contains(keySpan.Key) ||
                         effectiveOptions.DeclaredCapabilities.Contains(suffix));
                    if (!declared)
                    {
                        diagnostics ??= [];
                        diagnostics.Add(new CommandDiagnostic(
                            CommandDiagnosticCode.WhenUndeclaredCapability,
                            CommandDiagnosticSeverity.Error,
                            $"Undeclared capability key '{keySpan.Key}'.",
                            keySpan.Position,
                            keySpan.Length));
                    }
                }

                if (effectiveOptions.AllowedKeys is not null &&
                    !effectiveOptions.AllowedKeys.Contains(keySpan.Key))
                {
                    diagnostics ??= [];
                    diagnostics.Add(new CommandDiagnostic(
                        CommandDiagnosticCode.WhenUndeclaredCapability,
                        CommandDiagnosticSeverity.Error,
                        $"Context key '{keySpan.Key}' is not in the declared key allowlist.",
                        keySpan.Position,
                        keySpan.Length));
                }
            }
        }

        if (diagnostics is { Count: > 0 })
            return new WhenEvaluationResult(false, true, diagnostics);

        var matched = EvaluateNode(root, context, ref diagnostics);
        if (diagnostics is { Count: > 0 })
            return new WhenEvaluationResult(false, true, diagnostics);

        return matched ? WhenEvaluationResult.Matched : WhenEvaluationResult.NotMatched;
    }

    public override string ToString() => Source ?? "<always>";

    private static WhenExpression Invalid(string? source, CommandDiagnostic diagnostic)
        => new(source, null, EmptyKeys, [], [diagnostic], isAlways: false);

    private static void CollectKeys(AstNode node, HashSet<string> keys, List<KeyReferenceSpan> spans)
    {
        switch (node)
        {
            case KeyExistsNode exists:
                keys.Add(exists.Key);
                spans.Add(new KeyReferenceSpan(exists.Key, exists.Position, exists.Length));
                break;
            case ComparisonNode cmp:
                keys.Add(cmp.Key);
                spans.Add(new KeyReferenceSpan(cmp.Key, cmp.KeyPosition, cmp.KeyLength));
                break;
            case NotNode not:
                CollectKeys(not.Operand, keys, spans);
                break;
            case BinaryNode bin:
                CollectKeys(bin.Left, keys, spans);
                CollectKeys(bin.Right, keys, spans);
                break;
        }
    }

    private static bool EvaluateNode(AstNode node, IContextKeyLookup context, ref List<CommandDiagnostic>? diagnostics)
    {
        switch (node)
        {
            case BoolLiteralNode lit:
                return lit.Value;

            case KeyExistsNode exists:
                return context.TryGetValue(exists.Key, out var value) && value.EvaluateTruthiness();

            case NotNode not:
                var operand = EvaluateNode(not.Operand, context, ref diagnostics);
                return diagnostics is null && !operand;

            case BinaryNode bin:
            {
                // Evaluate both sides so a runtime type error on the right side is never masked into true.
                var left = EvaluateNode(bin.Left, context, ref diagnostics);
                var right = EvaluateNode(bin.Right, context, ref diagnostics);
                if (diagnostics is not null)
                    return false;

                return bin.Operator == BinaryOperator.And ? left && right : left || right;
            }

            case ComparisonNode cmp:
            {
                if (!context.TryGetValue(cmp.Key, out var actual))
                    actual = ContextValue.Unset;

                if (!actual.TryCompareEquality(cmp.Expected, out var isEqual, out var typeError))
                {
                    diagnostics ??= [];
                    diagnostics.Add(new CommandDiagnostic(
                        CommandDiagnosticCode.WhenTypeError,
                        CommandDiagnosticSeverity.Error,
                        $"Type error evaluating '{cmp.Key}': {typeError}",
                        cmp.Position,
                        cmp.Length));
                    return false;
                }

                return cmp.IsEquals ? isEqual : !isEqual;
            }

            default:
                diagnostics ??= [];
                diagnostics.Add(new CommandDiagnostic(
                    CommandDiagnosticCode.InvalidWhenExpression,
                    CommandDiagnosticSeverity.Error,
                    "Unsupported AST node.",
                    node.Position,
                    node.Length));
                return false;
        }
    }

    private enum NormalizedLiteralKind
    {
        Exists = 0,
        NotExists = 1,
        Equals = 2,
        NotEquals = 3,
    }

    private readonly record struct NormalizedLiteral(
        NormalizedLiteralKind Kind,
        string Key,
        ContextValue Value = default);

    private const int MaxDnfClauses = 64;

    private static bool TryBuildDnf(AstNode node, bool negated, out List<HashSet<NormalizedLiteral>> clauses)
    {
        switch (node)
        {
            case BoolLiteralNode lit:
            {
                bool effective = negated ? !lit.Value : lit.Value;
                clauses = effective ? [[]] : [];
                return true;
            }

            case KeyExistsNode exists:
            {
                var lit = new NormalizedLiteral(
                    negated ? NormalizedLiteralKind.NotExists : NormalizedLiteralKind.Exists,
                    exists.Key);
                clauses = [[lit]];
                return true;
            }

            case ComparisonNode cmp:
            {
                bool effectiveEquals = negated ? !cmp.IsEquals : cmp.IsEquals;
                var lit = new NormalizedLiteral(
                    effectiveEquals ? NormalizedLiteralKind.Equals : NormalizedLiteralKind.NotEquals,
                    cmp.Key,
                    cmp.Expected);
                clauses = [[lit]];
                return true;
            }

            case NotNode not:
                return TryBuildDnf(not.Operand, !negated, out clauses);

            case BinaryNode bin:
            {
                var effectiveOp = negated
                    ? (bin.Operator == BinaryOperator.And ? BinaryOperator.Or : BinaryOperator.And)
                    : bin.Operator;

                if (!TryBuildDnf(bin.Left, negated, out var leftClauses) ||
                    !TryBuildDnf(bin.Right, negated, out var rightClauses))
                {
                    clauses = [];
                    return false;
                }

                if (effectiveOp == BinaryOperator.Or)
                {
                    if (leftClauses.Count + rightClauses.Count > MaxDnfClauses)
                    {
                        clauses = [];
                        return false;
                    }

                    clauses = [.. leftClauses, .. rightClauses];
                    return true;
                }

                // Conjunction: distribute over disjunctions.
                clauses = [];
                foreach (var lc in leftClauses)
                {
                    foreach (var rc in rightClauses)
                    {
                        var merged = new HashSet<NormalizedLiteral>(lc);
                        foreach (var lit in rc)
                            merged.Add(lit);

                        if (IsContradictoryClause(merged))
                            continue;

                        if (clauses.Count >= MaxDnfClauses)
                        {
                            clauses = [];
                            return false;
                        }

                        clauses.Add(merged);
                    }
                }
                return true;
            }

            default:
                clauses = [];
                return false;
        }
    }

    private static bool IsContradictoryClause(HashSet<NormalizedLiteral> clause)
    {
        foreach (var lit in clause)
        {
            switch (lit.Kind)
            {
                case NormalizedLiteralKind.Exists:
                    if (clause.Contains(new NormalizedLiteral(NormalizedLiteralKind.NotExists, lit.Key)))
                        return true;
                    break;
                case NormalizedLiteralKind.Equals:
                    if (clause.Contains(new NormalizedLiteral(NormalizedLiteralKind.NotEquals, lit.Key, lit.Value)))
                        return true;
                    break;
            }
        }
        return false;
    }

    private static bool ClauseEntails(HashSet<NormalizedLiteral> antecedent, HashSet<NormalizedLiteral> consequent)
    {
        foreach (var required in consequent)
        {
            if (antecedent.Contains(required))
                continue;

            // Basic sound semantic entailment: key == truthyLiteral implies key; key == false implies !key.
            bool entailed = false;
            if (required.Kind == NormalizedLiteralKind.Exists)
            {
                foreach (var lit in antecedent)
                {
                    if (lit.Kind == NormalizedLiteralKind.Equals &&
                        string.Equals(lit.Key, required.Key, StringComparison.Ordinal) &&
                        lit.Value.EvaluateTruthiness())
                    {
                        entailed = true;
                        break;
                    }
                }
            }
            else if (required.Kind == NormalizedLiteralKind.NotExists)
            {
                foreach (var lit in antecedent)
                {
                    if (lit.Kind == NormalizedLiteralKind.Equals &&
                        string.Equals(lit.Key, required.Key, StringComparison.Ordinal) &&
                        !lit.Value.EvaluateTruthiness())
                    {
                        entailed = true;
                        break;
                    }
                }
            }

            if (!entailed)
                return false;
        }

        return true;
    }

    private readonly record struct KeyReferenceSpan(string Key, int Position, int Length);

    private enum BinaryOperator
    {
        And,
        Or,
    }

    private abstract record AstNode(int Position, int Length);
    private sealed record BoolLiteralNode(bool Value, int Position, int Length) : AstNode(Position, Length);
    private sealed record KeyExistsNode(string Key, int Position, int Length) : AstNode(Position, Length);
    private sealed record NotNode(AstNode Operand, int Position, int Length) : AstNode(Position, Length);
    private sealed record BinaryNode(BinaryOperator Operator, AstNode Left, AstNode Right, int Position, int Length) : AstNode(Position, Length);
    private sealed record ComparisonNode(
        string Key,
        int KeyPosition,
        int KeyLength,
        bool IsEquals,
        ContextValue Expected,
        int Position,
        int Length) : AstNode(Position, Length);

    private enum TokenKind
    {
        EndOfInput,
        Identifier,
        StringLiteral,
        NumberLiteral,
        Not,
        And,
        Or,
        Equals,
        NotEquals,
        LeftParen,
        RightParen,
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Position, int Length, double NumberValue = 0);

    private sealed class Lexer(string text)
    {
        private int index;

        public bool Tokenize(out List<Token> tokens, out CommandDiagnostic? error)
        {
            tokens = [];
            error = null;

            while (index < text.Length)
            {
                if (tokens.Count >= MaxTokens)
                {
                    error = Error($"When expression exceeds maximum token limit ({MaxTokens}).", index, 1);
                    return false;
                }

                var ch = text[index];
                if (char.IsWhiteSpace(ch))
                {
                    index++;
                    continue;
                }

                if (ch == '(')
                {
                    tokens.Add(new Token(TokenKind.LeftParen, "(", index, 1));
                    index++;
                    continue;
                }

                if (ch == ')')
                {
                    tokens.Add(new Token(TokenKind.RightParen, ")", index, 1));
                    index++;
                    continue;
                }

                if (ch == '&')
                {
                    if (index + 1 < text.Length && text[index + 1] == '&')
                    {
                        tokens.Add(new Token(TokenKind.And, "&&", index, 2));
                        index += 2;
                        continue;
                    }
                    error = Error("Unexpected token '&'. Use '&&' for logical AND.", index, 1);
                    return false;
                }

                if (ch == '|')
                {
                    if (index + 1 < text.Length && text[index + 1] == '|')
                    {
                        tokens.Add(new Token(TokenKind.Or, "||", index, 2));
                        index += 2;
                        continue;
                    }
                    error = Error("Unexpected token '|'. Use '||' for logical OR.", index, 1);
                    return false;
                }

                if (ch == '=')
                {
                    if (index + 1 < text.Length && text[index + 1] == '=')
                    {
                        if (index + 2 < text.Length && text[index + 2] == '=')
                        {
                            error = Error("Unsupported operator '==='. Use '=='.", index, 3);
                            return false;
                        }
                        tokens.Add(new Token(TokenKind.Equals, "==", index, 2));
                        index += 2;
                        continue;
                    }

                    if (index + 1 < text.Length && text[index + 1] == '~')
                    {
                        error = Error("Unsupported regex operator '=~'.", index, 2);
                        return false;
                    }

                    error = Error("Unexpected token '='. Use '==' for equality.", index, 1);
                    return false;
                }

                if (ch == '!')
                {
                    if (index + 1 < text.Length && text[index + 1] == '=')
                    {
                        if (index + 2 < text.Length && text[index + 2] == '=')
                        {
                            error = Error("Unsupported operator '!=='. Use '!='.", index, 3);
                            return false;
                        }
                        tokens.Add(new Token(TokenKind.NotEquals, "!=", index, 2));
                        index += 2;
                        continue;
                    }

                    tokens.Add(new Token(TokenKind.Not, "!", index, 1));
                    index++;
                    continue;
                }

                if (ch == '\'' || ch == '"')
                {
                    if (!ReadString(ch, out var strToken, out error))
                        return false;
                    tokens.Add(strToken);
                    continue;
                }

                if (char.IsDigit(ch) || (ch == '-' && index + 1 < text.Length && char.IsDigit(text[index + 1])))
                {
                    if (!ReadNumber(out var numToken, out error))
                        return false;
                    tokens.Add(numToken);
                    continue;
                }

                if (IsIdentifierStart(ch, tokens))
                {
                    var start = index;
                    index++;
                    while (index < text.Length && IsIdentifierPart(text[index]))
                        index++;

                    var ident = text[start..index];
                    // Reject unsupported word operators such as 'in' or 'not' used between operands
                    if (tokens.Count > 0 &&
                        tokens[^1].Kind is TokenKind.Identifier or TokenKind.RightParen &&
                        (string.Equals(ident, "in", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(ident, "not", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(ident, "and", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(ident, "or", StringComparison.OrdinalIgnoreCase)))
                    {
                        error = Error($"Unsupported operator '{ident}'.", start, ident.Length);
                        return false;
                    }

                    tokens.Add(new Token(TokenKind.Identifier, ident, start, ident.Length));
                    continue;
                }

                error = Error($"Unexpected character '{ch}' in when expression.", index, 1);
                return false;
            }

            tokens.Add(new Token(TokenKind.EndOfInput, string.Empty, text.Length, 0));
            return true;
        }

        private bool ReadString(char quote, out Token token, out CommandDiagnostic? error)
        {
            var start = index;
            index++; // opening quote
            var sb = new StringBuilder();
            while (index < text.Length)
            {
                var ch = text[index++];
                if (ch == '\\')
                {
                    if (index >= text.Length)
                    {
                        token = default;
                        error = Error("Unterminated escape sequence in string literal.", start, text.Length - start);
                        return false;
                    }
                    var escaped = text[index++];
                    sb.Append(escaped switch
                    {
                        '\\' => '\\',
                        '\'' => '\'',
                        '"' => '"',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => escaped,
                    });
                    continue;
                }

                if (ch == quote)
                {
                    token = new Token(TokenKind.StringLiteral, sb.ToString(), start, index - start);
                    error = null;
                    return true;
                }

                sb.Append(ch);
            }

            token = default;
            error = Error("Unterminated string literal in when expression.", start, text.Length - start);
            return false;
        }

        private bool ReadNumber(out Token token, out CommandDiagnostic? error)
        {
            var start = index;
            if (text[index] == '-')
                index++;

            while (index < text.Length && char.IsDigit(text[index]))
                index++;

            if (index < text.Length && text[index] == '.')
            {
                index++;
                if (index >= text.Length || !char.IsDigit(text[index]))
                {
                    token = default;
                    error = Error("Malformed numeric literal in when expression.", start, index - start);
                    return false;
                }
                while (index < text.Length && char.IsDigit(text[index]))
                    index++;
            }

            // Ensure number is not immediately glued to identifier characters (e.g., 12abc)
            if (index < text.Length && (char.IsLetter(text[index]) || text[index] == '_'))
            {
                while (index < text.Length && IsIdentifierPart(text[index]))
                    index++;
                token = default;
                error = Error($"Invalid numeric token '{text[start..index]}'.", start, index - start);
                return false;
            }

            var raw = text[start..index];
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
                double.IsNaN(parsed) || double.IsInfinity(parsed))
            {
                token = default;
                error = Error($"Invalid number '{raw}' in when expression.", start, raw.Length);
                return false;
            }

            token = new Token(TokenKind.NumberLiteral, raw, start, raw.Length, parsed);
            error = null;
            return true;
        }

        private static bool IsIdentifierStart(char ch, List<Token> tokens)
        {
            if (char.IsLetter(ch) || ch == '_')
                return true;

            // Allow leading '.' or '/' on RHS of == / != for values like resourceExtname == .cs
            if ((ch == '.' || ch == '/') &&
                tokens.Count > 0 &&
                tokens[^1].Kind is TokenKind.Equals or TokenKind.NotEquals)
            {
                return true;
            }

            return false;
        }

        private static bool IsIdentifierPart(char ch)
            => char.IsLetterOrDigit(ch) || ch is '_' or '.' or '-' or ':' or '/';

        private static CommandDiagnostic Error(string message, int pos, int len)
            => new(CommandDiagnosticCode.InvalidWhenExpression, CommandDiagnosticSeverity.Error, message, pos, len);
    }

    private sealed class Parser(List<Token> tokens)
    {
        private int position;
        private int depth;

        private Token Current => tokens[position];

        public AstNode? ParseRoot(out CommandDiagnostic? error)
        {
            error = null;
            var expr = ParseOr(out error);
            if (error is not null)
                return null;

            if (Current.Kind != TokenKind.EndOfInput)
            {
                error = Error($"Unexpected token '{Current.Text}' in when expression.", Current.Position, Math.Max(1, Current.Length));
                return null;
            }

            return expr;
        }

        private AstNode? ParseOr(out CommandDiagnostic? error)
        {
            var left = ParseAnd(out error);
            if (error is not null || left is null)
                return null;

            while (Current.Kind == TokenKind.Or)
            {
                Advance();
                var right = ParseAnd(out error);
                if (error is not null || right is null)
                    return null;

                var start = left.Position;
                var end = right.Position + right.Length;
                left = new BinaryNode(BinaryOperator.Or, left, right, start, end - start);
            }

            return left;
        }

        private AstNode? ParseAnd(out CommandDiagnostic? error)
        {
            var left = ParseUnary(out error);
            if (error is not null || left is null)
                return null;

            while (Current.Kind == TokenKind.And)
            {
                Advance();
                var right = ParseUnary(out error);
                if (error is not null || right is null)
                    return null;

                var start = left.Position;
                var end = right.Position + right.Length;
                left = new BinaryNode(BinaryOperator.And, left, right, start, end - start);
            }

            return left;
        }

        private AstNode? ParseUnary(out CommandDiagnostic? error)
        {
            if (Current.Kind == TokenKind.Not)
            {
                var bang = Advance();
                if (++depth > MaxDepth)
                {
                    error = Error($"When expression exceeds maximum nesting depth ({MaxDepth}).", bang.Position, bang.Length);
                    return null;
                }

                var operand = ParseUnary(out error);
                depth--;
                if (error is not null || operand is null)
                    return null;

                var end = operand.Position + operand.Length;
                return new NotNode(operand, bang.Position, end - bang.Position);
            }

            return ParsePrimary(out error);
        }

        private AstNode? ParsePrimary(out CommandDiagnostic? error)
        {
            error = null;

            if (Current.Kind == TokenKind.LeftParen)
            {
                var open = Advance();
                if (++depth > MaxDepth)
                {
                    error = Error($"When expression exceeds maximum nesting depth ({MaxDepth}).", open.Position, open.Length);
                    return null;
                }

                if (Current.Kind == TokenKind.RightParen)
                {
                    error = Error("Empty parentheses '()' are not valid in a when expression.", open.Position, 2);
                    return null;
                }

                var inner = ParseOr(out error);
                depth--;
                if (error is not null || inner is null)
                    return null;

                if (Current.Kind != TokenKind.RightParen)
                {
                    error = Error("Missing closing parenthesis ')'.", Current.Position, Math.Max(1, Current.Length));
                    return null;
                }

                Advance();
                return inner;
            }

            if (Current.Kind == TokenKind.Identifier)
            {
                var ident = Advance();

                // Reject function-call-like syntax foo(...)
                if (Current.Kind == TokenKind.LeftParen)
                {
                    error = Error($"Function call syntax '{ident.Text}(...)' is not allowed in when expressions.", ident.Position, ident.Length + 1);
                    return null;
                }

                if (Current.Kind is TokenKind.Equals or TokenKind.NotEquals)
                {
                    if (IsBooleanLiteral(ident.Text, out _))
                    {
                        error = Error($"Left side of comparison cannot be literal '{ident.Text}'.", ident.Position, ident.Length);
                        return null;
                    }

                    var op = Advance();
                    var isEquals = op.Kind == TokenKind.Equals;

                    if (!TryParseLiteralValue(out var expected, out var rhsEnd, out error))
                        return null;

                    if (Current.Kind is TokenKind.Equals or TokenKind.NotEquals)
                    {
                        error = Error("Chained equality comparisons are not allowed.", Current.Position, Current.Length);
                        return null;
                    }

                    return new ComparisonNode(
                        Key: ident.Text,
                        KeyPosition: ident.Position,
                        KeyLength: ident.Length,
                        IsEquals: isEquals,
                        Expected: expected,
                        Position: ident.Position,
                        Length: rhsEnd - ident.Position);
                }

                if (IsBooleanLiteral(ident.Text, out var boolVal))
                    return new BoolLiteralNode(boolVal, ident.Position, ident.Length);

                return new KeyExistsNode(ident.Text, ident.Position, ident.Length);
            }

            error = Error(
                Current.Kind == TokenKind.EndOfInput
                    ? "Unexpected end of when expression."
                    : $"Unexpected token '{Current.Text}' in when expression.",
                Current.Position,
                Math.Max(1, Current.Length));
            return null;
        }

        private bool TryParseLiteralValue(out ContextValue value, out int rhsEnd, out CommandDiagnostic? error)
        {
            error = null;
            var tok = Current;
            switch (tok.Kind)
            {
                case TokenKind.StringLiteral:
                    Advance();
                    value = ContextValue.FromString(tok.Text);
                    rhsEnd = tok.Position + tok.Length;
                    return true;

                case TokenKind.NumberLiteral:
                    Advance();
                    value = ContextValue.FromNumber(tok.NumberValue);
                    rhsEnd = tok.Position + tok.Length;
                    return true;

                case TokenKind.Identifier:
                    Advance();
                    if (IsBooleanLiteral(tok.Text, out var boolVal))
                        value = ContextValue.FromBoolean(boolVal);
                    else
                        value = ContextValue.FromString(tok.Text);
                    rhsEnd = tok.Position + tok.Length;
                    return true;

                default:
                    value = ContextValue.Unset;
                    rhsEnd = tok.Position;
                    error = Error(
                        tok.Kind == TokenKind.EndOfInput
                            ? "Expected value after comparison operator."
                            : $"Expected comparison value, found '{tok.Text}'.",
                        tok.Position,
                        Math.Max(1, tok.Length));
                    return false;
            }
        }

        private static bool IsBooleanLiteral(string text, out bool value)
        {
            if (string.Equals(text, "true", StringComparison.Ordinal))
            {
                value = true;
                return true;
            }
            if (string.Equals(text, "false", StringComparison.Ordinal))
            {
                value = false;
                return true;
            }
            value = false;
            return false;
        }

        private Token Advance() => tokens[position++];

        private static CommandDiagnostic Error(string message, int pos, int len)
            => new(CommandDiagnosticCode.InvalidWhenExpression, CommandDiagnosticSeverity.Error, message, pos, len);
    }
}
