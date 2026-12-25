using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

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
/// Supports existence, <c>!</c>, <c>&amp;&amp;</c>, <c>||</c>, parentheses <c>()</c>, <c>==</c>, <c>!=</c>,
/// timeout-bounded regex matching <c>=~ /pattern/flags</c>, and membership <c>in</c> / <c>not in</c>.
/// Unknown syntax, unsupported operators, type mismatches, or undeclared capabilities invalidate the whole rule (fail-closed)
/// with source-span diagnostics.
/// </summary>
public sealed class WhenExpression
{
    private const int MaxTokens = 512;
    private const int MaxDepth = 64;
    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(50);

    private static readonly FrozenSet<string> EmptyKeys = FrozenSet<string>.Empty;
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

        int estimatedKeyCapacity = Math.Max(1, tokens.Count / 2);
        HashSet<string> keys = [with(capacity: estimatedKeyCapacity, comparer: StringComparer.Ordinal)];
        List<KeyReferenceSpan> spans = [with(capacity: estimatedKeyCapacity)];
        _ = CollectKeys(node, keys, spans);

        var compiledKeys = keys.Count == 0
            ? EmptyKeys
            : keys.ToFrozenSet(StringComparer.Ordinal);

        return new WhenExpression(
            source: expression,
            root: node,
            referencedKeys: compiledKeys,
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
        antecedents: foreach (var dClause in antecedentDnf)
        {
            foreach (var rClause in consequentDnf)
            {
                if (ClauseEntails(dClause, rClause))
                    continue antecedents;
            }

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

    private static int CollectKeys(AstNode node, HashSet<string> keys, List<KeyReferenceSpan> spans) =>
        node switch
        {
            BoolLiteralNode => 0,
            KeyExistsNode exists => AddKeySpan(exists.Key, exists.Position, exists.Length, keys, spans),
            ComparisonNode cmp => AddKeySpan(cmp.Key, cmp.KeyPosition, cmp.KeyLength, keys, spans),
            RegexMatchNode rx => AddKeySpan(rx.Key, rx.KeyPosition, rx.KeyLength, keys, spans),
            InNode membership => AddKeySpan(membership.Key, membership.KeyPosition, membership.KeyLength, keys, spans) +
                                 AddKeySpan(membership.CollectionKey, membership.CollectionKeyPosition, membership.CollectionKeyLength, keys, spans),
            NotNode not => CollectKeys(not.Operand, keys, spans),
            BinaryNode bin => CollectKeys(bin.Left, keys, spans) + CollectKeys(bin.Right, keys, spans),
        };

    private static int AddKeySpan(string key, int position, int length, HashSet<string> keys, List<KeyReferenceSpan> spans)
    {
        keys.Add(key);
        spans.Add(new KeyReferenceSpan(key, position, length));
        return 1;
    }

    private static bool EvaluateNode(AstNode node, IContextKeyLookup context, ref List<CommandDiagnostic>? diagnostics) =>
        node switch
        {
            BoolLiteralNode lit => lit.Value,
            KeyExistsNode exists => context.TryGetValue(exists.Key, out var value) && value.EvaluateTruthiness(),
            NotNode not => EvaluateNot(not, context, ref diagnostics),
            BinaryNode bin => EvaluateBinary(bin, context, ref diagnostics),
            ComparisonNode cmp => EvaluateComparison(cmp, context, ref diagnostics),
            RegexMatchNode rx => EvaluateRegexMatch(rx, context, ref diagnostics),
            InNode membership => EvaluateIn(membership, context),
        };

    private static bool EvaluateNot(NotNode not, IContextKeyLookup context, ref List<CommandDiagnostic>? diagnostics)
    {
        var operand = EvaluateNode(not.Operand, context, ref diagnostics);
        return diagnostics is null && !operand;
    }

    private static bool EvaluateBinary(BinaryNode bin, IContextKeyLookup context, ref List<CommandDiagnostic>? diagnostics)
    {
        // Evaluate both sides so a runtime type error on the right side is never masked into true.
        var left = EvaluateNode(bin.Left, context, ref diagnostics);
        var right = EvaluateNode(bin.Right, context, ref diagnostics);
        if (diagnostics is not null)
            return false;

        return bin.Operator == BinaryOperator.And ? left && right : left || right;
    }

    private static bool EvaluateComparison(ComparisonNode cmp, IContextKeyLookup context, ref List<CommandDiagnostic>? diagnostics)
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

    private static bool EvaluateRegexMatch(RegexMatchNode rx, IContextKeyLookup context, ref List<CommandDiagnostic>? diagnostics)
    {
        if (!context.TryGetValue(rx.Key, out var actual) || !actual.HasValue)
            return false;

        if (!actual.TryGetValue(out string text))
        {
            diagnostics ??= [];
            diagnostics.Add(new CommandDiagnostic(
                CommandDiagnosticCode.WhenTypeError,
                CommandDiagnosticSeverity.Error,
                $"Type error evaluating '{rx.Key} =~ /{rx.Pattern}/': expected String, got {actual.Kind}.",
                rx.Position,
                rx.Length));
            return false;
        }

        try
        {
            return rx.Regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool EvaluateIn(InNode membership, IContextKeyLookup context)
    {
        bool contained = false;
        if (context.TryGetValue(membership.Key, out var item) && item.HasValue &&
            context.TryGetValue(membership.CollectionKey, out var collection) && collection.HasValue)
        {
            contained = collection.ContainsItem(item);
        }

        return membership.IsNegated ? !contained : contained;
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
        var built = TryBuildDnfCore(node, negated);
        if (built is null)
        {
            clauses = [];
            return false;
        }

        clauses = built;
        return true;
    }

    private static List<HashSet<NormalizedLiteral>>? TryBuildDnfCore(AstNode node, bool negated) =>
        node switch
        {
            BoolLiteralNode lit => (negated ? !lit.Value : lit.Value) ? [[]] : [],
            KeyExistsNode exists => [[new NormalizedLiteral(
                negated ? NormalizedLiteralKind.NotExists : NormalizedLiteralKind.Exists,
                exists.Key)]],
            ComparisonNode cmp => [[new NormalizedLiteral(
                (negated ? !cmp.IsEquals : cmp.IsEquals) ? NormalizedLiteralKind.Equals : NormalizedLiteralKind.NotEquals,
                cmp.Key,
                cmp.Expected)]],
            RegexMatchNode => null,
            InNode => null,
            NotNode not => TryBuildDnfCore(not.Operand, !negated),
            BinaryNode bin => TryBuildBinaryDnf(bin, negated),
        };

    private static List<HashSet<NormalizedLiteral>>? TryBuildBinaryDnf(BinaryNode bin, bool negated)
    {
        var effectiveOp = negated
            ? (bin.Operator == BinaryOperator.And ? BinaryOperator.Or : BinaryOperator.And)
            : bin.Operator;

        var leftClauses = TryBuildDnfCore(bin.Left, negated);
        var rightClauses = leftClauses is not null ? TryBuildDnfCore(bin.Right, negated) : null;
        if (leftClauses is null || rightClauses is null)
            return null;

        if (effectiveOp == BinaryOperator.Or)
        {
            int combinedCount = leftClauses.Count + rightClauses.Count;
            if (combinedCount > MaxDnfClauses)
                return null;

            return [with(capacity: combinedCount), .. leftClauses, .. rightClauses];
        }

        // Conjunction: distribute over disjunctions.
        int estimatedCapacity = Math.Min(MaxDnfClauses, leftClauses.Count * rightClauses.Count);
        List<HashSet<NormalizedLiteral>> clauses = [with(capacity: estimatedCapacity)];
        foreach (var lc in leftClauses)
        {
            foreach (var rc in rightClauses)
            {
                HashSet<NormalizedLiteral> merged = [with(capacity: lc.Count + rc.Count), .. lc, .. rc];
                if (IsContradictoryClause(merged))
                    continue;

                if (clauses.Count >= MaxDnfClauses)
                    return null;

                clauses.Add(merged);
            }
        }

        return clauses;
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
        consequents: foreach (var required in consequent)
        {
            if (antecedent.Contains(required))
                continue;

            // Basic sound semantic entailment: key == truthyLiteral implies key; key == false implies !key.
            if (required.Kind == NormalizedLiteralKind.Exists)
            {
                foreach (var lit in antecedent)
                {
                    if (lit.Kind == NormalizedLiteralKind.Equals &&
                        string.Equals(lit.Key, required.Key, StringComparison.Ordinal) &&
                        lit.Value.EvaluateTruthiness())
                    {
                        continue consequents;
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
                        continue consequents;
                    }
                }
            }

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

    private closed record class AstNode(int Position, int Length);
    private sealed record class BoolLiteralNode(bool Value, int Position, int Length) : AstNode(Position, Length);
    private sealed record class KeyExistsNode(string Key, int Position, int Length) : AstNode(Position, Length);
    private sealed record class NotNode(AstNode Operand, int Position, int Length) : AstNode(Position, Length);
    private sealed record class BinaryNode(BinaryOperator Operator, AstNode Left, AstNode Right, int Position, int Length) : AstNode(Position, Length);
    private sealed record class ComparisonNode(
        string Key,
        int KeyPosition,
        int KeyLength,
        bool IsEquals,
        ContextValue Expected,
        int Position,
        int Length) : AstNode(Position, Length);
    private sealed record class RegexMatchNode(
        string Key,
        int KeyPosition,
        int KeyLength,
        Regex Regex,
        string Pattern,
        int Position,
        int Length) : AstNode(Position, Length);
    private sealed record class InNode(
        string Key,
        int KeyPosition,
        int KeyLength,
        string CollectionKey,
        int CollectionKeyPosition,
        int CollectionKeyLength,
        bool IsNegated,
        int Position,
        int Length) : AstNode(Position, Length);

    private enum TokenKind
    {
        EndOfInput,
        Identifier,
        StringLiteral,
        NumberLiteral,
        RegexLiteral,
        Not,
        And,
        Or,
        Equals,
        NotEquals,
        RegexMatch,
        In,
        NotIn,
        LeftParen,
        RightParen,
    }

    private readonly record struct Token(
        TokenKind Kind,
        string Text,
        int Position,
        int Length,
        double NumberValue = 0,
        RegexOptions RegexOptions = RegexOptions.None);

    private sealed class Lexer(string text)
    {
        private int index;

        public bool Tokenize(out List<Token> tokens, out CommandDiagnostic? error)
        {
            int initialCapacity = Math.Clamp((text.Length / 4) + 2, 4, MaxTokens + 1);
            tokens = [with(capacity: initialCapacity)];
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
                        tokens.Add(new Token(TokenKind.RegexMatch, "=~", index, 2));
                        index += 2;
                        while (index < text.Length && char.IsWhiteSpace(text[index]))
                            index++;
                        if (index >= text.Length || text[index] != '/')
                        {
                            error = Error("Expected '/pattern/flags' regex literal after '=~'.", index, index < text.Length ? 1 : 0);
                            return false;
                        }
                        if (!ReadRegexLiteral(out var regexToken, out error))
                            return false;
                        tokens.Add(regexToken);
                        continue;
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
                    // Recognize VS Code 'in' / 'not in' membership operators; reject unsupported word operators.
                    if (tokens.Count > 0 &&
                        tokens[^1].Kind is TokenKind.Identifier or TokenKind.RightParen)
                    {
                        if (string.Equals(ident, "in", StringComparison.OrdinalIgnoreCase))
                        {
                            tokens.Add(new Token(TokenKind.In, ident, start, ident.Length));
                            continue;
                        }

                        if (string.Equals(ident, "not", StringComparison.OrdinalIgnoreCase))
                        {
                            int lookahead = index;
                            while (lookahead < text.Length && char.IsWhiteSpace(text[lookahead]))
                                lookahead++;
                            int wordStart = lookahead;
                            while (lookahead < text.Length && IsIdentifierPart(text[lookahead]))
                                lookahead++;
                            if (lookahead - wordStart == 2 &&
                                text.AsSpan(wordStart, 2).Equals("in", StringComparison.OrdinalIgnoreCase))
                            {
                                index = lookahead;
                                tokens.Add(new Token(TokenKind.NotIn, text[start..index], start, index - start));
                                continue;
                            }

                            error = Error($"Unsupported operator '{ident}'.", start, ident.Length);
                            return false;
                        }

                        if (string.Equals(ident, "and", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(ident, "or", StringComparison.OrdinalIgnoreCase))
                        {
                            error = Error($"Unsupported operator '{ident}'.", start, ident.Length);
                            return false;
                        }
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

        private bool ReadRegexLiteral(out Token token, out CommandDiagnostic? error)
        {
            var start = index;
            index++; // opening '/'
            var sb = new StringBuilder();
            bool inCharClass = false;
            while (index < text.Length)
            {
                var ch = text[index++];
                if (ch == '\\')
                {
                    if (index >= text.Length)
                    {
                        token = default;
                        error = Error("Unterminated escape sequence in regex literal.", start, text.Length - start);
                        return false;
                    }
                    var escaped = text[index++];
                    if (escaped == '/')
                    {
                        sb.Append('/');
                    }
                    else
                    {
                        sb.Append('\\');
                        sb.Append(escaped);
                    }
                    continue;
                }

                if (ch == '[')
                {
                    inCharClass = true;
                    sb.Append(ch);
                    continue;
                }

                if (ch == ']')
                {
                    inCharClass = false;
                    sb.Append(ch);
                    continue;
                }

                if (ch == '/' && !inCharClass)
                {
                    var options = RegexOptions.CultureInvariant;
                    while (index < text.Length && char.IsLetter(text[index]))
                    {
                        var flagPos = index;
                        var flag = text[index++];
                        switch (flag)
                        {
                            case 'i':
                                options |= RegexOptions.IgnoreCase;
                                break;
                            case 'm':
                                options |= RegexOptions.Multiline;
                                break;
                            case 's':
                                options |= RegexOptions.Singleline;
                                break;
                            case 'g':
                            case 'u':
                                // Accepted for VS Code JS regex literal compatibility.
                                break;
                            default:
                                token = default;
                                error = Error($"Unsupported regex flag '{flag}' in when expression.", flagPos, 1);
                                return false;
                        }
                    }

                    token = new Token(TokenKind.RegexLiteral, sb.ToString(), start, index - start, RegexOptions: options);
                    error = null;
                    return true;
                }

                sb.Append(ch);
            }

            token = default;
            error = Error("Unterminated regex literal in when expression.", start, text.Length - start);
            return false;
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

                    if (Current.Kind is TokenKind.Equals or TokenKind.NotEquals or TokenKind.RegexMatch or TokenKind.In or TokenKind.NotIn)
                    {
                        error = Error("Chained comparisons are not allowed.", Current.Position, Current.Length);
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

                if (Current.Kind == TokenKind.RegexMatch)
                {
                    if (IsBooleanLiteral(ident.Text, out _))
                    {
                        error = Error($"Left side of regex match cannot be literal '{ident.Text}'.", ident.Position, ident.Length);
                        return null;
                    }

                    Advance();
                    if (Current.Kind != TokenKind.RegexLiteral)
                    {
                        error = Error("Expected '/pattern/flags' regex literal after '=~'.", Current.Position, Math.Max(1, Current.Length));
                        return null;
                    }

                    var regexTok = Advance();
                    Regex compiled;
                    try
                    {
                        compiled = new Regex(regexTok.Text, regexTok.RegexOptions, RegexMatchTimeout);
                    }
                    catch (ArgumentException ex)
                    {
                        error = Error($"Invalid regex pattern '/{regexTok.Text}/': {ex.Message}", regexTok.Position, Math.Max(1, regexTok.Length));
                        return null;
                    }

                    if (Current.Kind is TokenKind.Equals or TokenKind.NotEquals or TokenKind.RegexMatch or TokenKind.In or TokenKind.NotIn)
                    {
                        error = Error("Chained comparisons are not allowed.", Current.Position, Current.Length);
                        return null;
                    }

                    return new RegexMatchNode(
                        Key: ident.Text,
                        KeyPosition: ident.Position,
                        KeyLength: ident.Length,
                        Regex: compiled,
                        Pattern: regexTok.Text,
                        Position: ident.Position,
                        Length: (regexTok.Position + regexTok.Length) - ident.Position);
                }

                if (Current.Kind is TokenKind.In or TokenKind.NotIn)
                {
                    if (IsBooleanLiteral(ident.Text, out _))
                    {
                        error = Error($"Left side of membership check cannot be literal '{ident.Text}'.", ident.Position, ident.Length);
                        return null;
                    }

                    var isNegated = Advance().Kind == TokenKind.NotIn;
                    if (Current.Kind != TokenKind.Identifier || IsBooleanLiteral(Current.Text, out _))
                    {
                        error = Error(
                            Current.Kind == TokenKind.EndOfInput
                                ? "Expected collection context key after 'in'."
                                : $"Expected collection context key, found '{Current.Text}'.",
                            Current.Position,
                            Math.Max(1, Current.Length));
                        return null;
                    }

                    var collectionIdent = Advance();
                    if (Current.Kind is TokenKind.Equals or TokenKind.NotEquals or TokenKind.RegexMatch or TokenKind.In or TokenKind.NotIn)
                    {
                        error = Error("Chained comparisons are not allowed.", Current.Position, Current.Length);
                        return null;
                    }

                    return new InNode(
                        Key: ident.Text,
                        KeyPosition: ident.Position,
                        KeyLength: ident.Length,
                        CollectionKey: collectionIdent.Text,
                        CollectionKeyPosition: collectionIdent.Position,
                        CollectionKeyLength: collectionIdent.Length,
                        IsNegated: isNegated,
                        Position: ident.Position,
                        Length: (collectionIdent.Position + collectionIdent.Length) - ident.Position);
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
