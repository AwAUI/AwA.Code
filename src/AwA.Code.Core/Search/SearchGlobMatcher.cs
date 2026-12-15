using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;

namespace AwA.Code.Core.Search;

/// <summary>
/// VS Code-compatible comma-separated multi-glob filter supporting <c>*</c>, <c>**</c>, <c>?</c>,
/// <c>{a,b}</c>, <c>[abc]</c>, negation (<c>!pattern</c>), and default excluded directory overrides.
/// </summary>
internal sealed class SearchGlobFilter
{
    private static readonly TimeSpan GlobRegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly SearchValues<char> GlobMetaChars = SearchValues.Create("*?[]{}");
    private static readonly SearchValues<char> GlobWildcardChars = SearchValues.Create("*?[{");
    private static readonly SearchValues<char> RegexEscapeChars = SearchValues.Create(@"\.*+?|^$()[]{}#");

    public static IReadOnlyList<string> DefaultExcludedDirectories { get; } =
    [
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        "dist",
    ];

    private readonly List<CompiledGlobRule> includePositive;
    private readonly List<CompiledGlobRule> excludeRules;
    private readonly bool hasExcludeNegation;
    private readonly FrozenSet<string>? fastExcludeDirSegments;
    private readonly FrozenSet<string>? fastExcludeBasenames;
    private readonly FrozenSet<string>? fastExcludeExtensions;
    private readonly CompiledGlobRule[] remainingExcludeRules;
    private readonly CompiledGlobRule[] remainingDirExcludeRules;

    internal bool HasExcludeNegation => hasExcludeNegation;
    internal int CompiledRegexCount { get; }

    private SearchGlobFilter(
        string? includeGlob,
        string? excludeGlob,
        bool useDefaultExcludes)
    {
        var includeRawPatterns = SplitGlobList(includeGlob);
        var excludeRawPatterns = SplitGlobList(excludeGlob);

        includePositive = [with(capacity: includeRawPatterns.Count)];
        excludeRules = [with(capacity: (useDefaultExcludes ? DefaultExcludedDirectories.Count : 0) + excludeRawPatterns.Count)];

        // Identify any default-excluded directories explicitly referenced in positive include patterns
        // (e.g. IncludeGlob = "dist/**/*.js" overrides the implicit default exclude for "dist/").
        HashSet<string> explicitlyIncludedSegments = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var raw in includeRawPatterns)
        {
            if (raw.StartsWith('!'))
                continue;
            CollectExplicitDirectorySegments(raw, explicitlyIncludedSegments);
        }

        if (useDefaultExcludes)
        {
            foreach (var dir in DefaultExcludedDirectories)
            {
                if (explicitlyIncludedSegments.Contains(dir))
                    continue;
                excludeRules.Add(CompileRule(dir + "/", isNegated: false));
            }
        }

        foreach (var raw in includeRawPatterns)
        {
            if (raw.StartsWith('!'))
            {
                var body = raw[1..].Trim();
                if (body.Length > 0)
                    excludeRules.Add(CompileRule(body, isNegated: false));
            }
            else
            {
                includePositive.Add(CompileRule(raw, isNegated: false));
            }
        }

        bool sawNegation = false;
        foreach (var raw in excludeRawPatterns)
        {
            if (raw.StartsWith('!'))
            {
                var body = raw[1..].Trim();
                if (body.Length > 0)
                {
                    sawNegation = true;
                    excludeRules.Add(CompileRule(body, isNegated: true));
                }
            }
            else
            {
                excludeRules.Add(CompileRule(raw, isNegated: false));
            }
        }

        hasExcludeNegation = sawNegation;

        int regexCount = 0;
        for (int i = 0; i < includePositive.Count; i++)
        {
            if (includePositive[i].UsesRegex)
                regexCount++;
        }
        for (int i = 0; i < excludeRules.Count; i++)
        {
            if (excludeRules[i].UsesRegex)
                regexCount++;
        }
        CompiledRegexCount = regexCount;

        if (!hasExcludeNegation && excludeRules.Count > 0)
        {
            HashSet<string>? dirSegSet = null;
            HashSet<string>? basenameSet = null;
            HashSet<string>? extSet = null;
            List<CompiledGlobRule>? remainingFile = null;
            List<CompiledGlobRule>? remainingDir = null;

            for (int i = 0; i < excludeRules.Count; i++)
            {
                var rule = excludeRules[i];
                switch (rule.Kind)
                {
                    case GlobRuleKind.ExactSegmentDir:
                        dirSegSet ??= [with(StringComparer.OrdinalIgnoreCase)];
                        dirSegSet.Add(rule.FastLiteral!);
                        break;

                    case GlobRuleKind.ExactSegmentAny:
                        dirSegSet ??= [with(StringComparer.OrdinalIgnoreCase)];
                        dirSegSet.Add(rule.FastLiteral!);
                        basenameSet ??= [with(StringComparer.OrdinalIgnoreCase)];
                        basenameSet.Add(rule.FastLiteral!);
                        break;

                    case GlobRuleKind.ExactFileName:
                        basenameSet ??= [with(StringComparer.OrdinalIgnoreCase)];
                        basenameSet.Add(rule.FastLiteral!);
                        break;

                    case GlobRuleKind.BasenameSuffix when IsSingleDotExtension(rule.FastLiteral!):
                        extSet ??= [with(StringComparer.OrdinalIgnoreCase)];
                        extSet.Add(rule.FastLiteral!);
                        break;

                    default:
                        remainingFile ??= [with(capacity: 4)];
                        remainingFile.Add(rule);
                        if (rule.CanMatchDirectories)
                        {
                            remainingDir ??= [with(capacity: 4)];
                            remainingDir.Add(rule);
                        }
                        break;
                }
            }

            fastExcludeDirSegments = dirSegSet is { Count: > 0 } ? dirSegSet.ToFrozenSet(StringComparer.OrdinalIgnoreCase) : null;
            fastExcludeBasenames = basenameSet is { Count: > 0 } ? basenameSet.ToFrozenSet(StringComparer.OrdinalIgnoreCase) : null;
            fastExcludeExtensions = extSet is { Count: > 0 } ? extSet.ToFrozenSet(StringComparer.OrdinalIgnoreCase) : null;
            remainingExcludeRules = remainingFile is { Count: > 0 } ? [.. remainingFile] : [];
            remainingDirExcludeRules = remainingDir is { Count: > 0 } ? [.. remainingDir] : [];
        }
        else
        {
            remainingExcludeRules = [];
            remainingDirExcludeRules = [];
        }
    }

    public static SearchGlobFilter Create(
        string? includeGlob,
        string? excludeGlob,
        bool useDefaultExcludes = true) =>
        new(includeGlob, excludeGlob, useDefaultExcludes);

    /// <summary>
    /// Returns true when a directory (relative path with forward slashes, no leading/trailing slash)
    /// can be safely pruned without descending into it.
    /// </summary>
    public bool ShouldSkipDirectory(string relativeDirectoryPath)
    {
        var normalized = NormalizeRelativePath(relativeDirectoryPath);
        if (normalized.Length == 0)
            return false;

        if (!hasExcludeNegation)
        {
            if (fastExcludeDirSegments is not null && AnySegmentInSet(normalized.AsSpan(), fastExcludeDirSegments))
                return true;

            var rem = remainingDirExcludeRules;
            for (int i = 0; i < rem.Length; i++)
            {
                if (rem[i].MatchesDirectory(normalized))
                    return true;
            }

            return false;
        }

        bool excluded = false;
        for (int i = 0; i < excludeRules.Count; i++)
        {
            var rule = excludeRules[i];
            if (!rule.IsNegated)
            {
                if (!excluded && rule.MatchesDirectory(normalized))
                    excluded = true;
            }
            else if (excluded)
            {
                // A negation rule can un-exclude either this exact directory or descendants inside it.
                if (rule.MatchesDirectory(normalized) || rule.CouldMatchInsideDirectory(normalized))
                    excluded = false;
            }
        }

        return excluded;
    }

    /// <summary>
    /// Returns true when a file (relative path with forward slashes) passes both include and exclude filters.
    /// </summary>
    public bool MatchesFile(string relativeFilePath)
    {
        var normalized = NormalizeRelativePath(relativeFilePath);
        if (normalized.Length == 0)
            return false;

        if (IsFileExcluded(normalized))
            return false;

        if (includePositive.Count == 0)
            return true;

        for (int i = 0; i < includePositive.Count; i++)
        {
            if (includePositive[i].MatchesFile(normalized))
                return true;
        }

        return false;
    }

    private bool IsFileExcluded(string normalizedFilePath)
    {
        if (!hasExcludeNegation)
        {
            ReadOnlySpan<char> pathSpan = normalizedFilePath.AsSpan();
            int lastSlash = pathSpan.LastIndexOf('/');

            if (lastSlash > 0 && fastExcludeDirSegments is not null &&
                AnySegmentInSet(pathSpan.Slice(0, lastSlash), fastExcludeDirSegments))
            {
                return true;
            }

            ReadOnlySpan<char> basename = lastSlash >= 0 ? pathSpan.Slice(lastSlash + 1) : pathSpan;

            if (fastExcludeBasenames is not null &&
                fastExcludeBasenames.GetAlternateLookup<ReadOnlySpan<char>>().Contains(basename))
            {
                return true;
            }

            if (fastExcludeExtensions is not null)
            {
                int lastDot = basename.LastIndexOf('.');
                if (lastDot >= 0 &&
                    fastExcludeExtensions.GetAlternateLookup<ReadOnlySpan<char>>().Contains(basename.Slice(lastDot)))
                {
                    return true;
                }
            }

            var rem = remainingExcludeRules;
            for (int i = 0; i < rem.Length; i++)
            {
                if (rem[i].MatchesFile(normalizedFilePath))
                    return true;
            }

            return false;
        }

        bool excluded = false;
        for (int i = 0; i < excludeRules.Count; i++)
        {
            var rule = excludeRules[i];
            if (rule.IsNegated)
            {
                if (excluded && rule.MatchesFile(normalizedFilePath))
                    excluded = false;
            }
            else if (!excluded && rule.MatchesFile(normalizedFilePath))
            {
                excluded = true;
            }
        }

        return excluded;
    }

    public static string NormalizeRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;

        // Zero-allocation fast path when path is already slash-normalized and trimmed.
        if (!char.IsWhiteSpace(path[0]) &&
            !char.IsWhiteSpace(path[^1]) &&
            path[0] != '/' &&
            path[^1] != '/' &&
            !path.Contains('\\') &&
            !path.StartsWith("./", StringComparison.Ordinal))
        {
            return path;
        }

        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        return normalized.Trim('/');
    }

    /// <summary>
    /// Splits a comma-separated glob string while keeping commas inside <c>{...}</c> brace groups intact.
    /// </summary>
    internal static List<string> SplitGlobList(string? rawGlobs)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(rawGlobs))
            return result;

        int braceDepth = 0;
        int start = 0;
        for (int i = 0; i <= rawGlobs.Length; i++)
        {
            if (i < rawGlobs.Length)
            {
                char c = rawGlobs[i];
                if (c == '{')
                {
                    braceDepth++;
                    continue;
                }
                if (c == '}' && braceDepth > 0)
                {
                    braceDepth--;
                    continue;
                }
                if (c != ',' || braceDepth > 0)
                    continue;
            }

            var segment = rawGlobs.AsSpan(start, i - start).Trim();
            if (segment.Length > 0)
                result.Add(segment.ToString());
            start = i + 1;
        }

        return result;
    }

    private static void CollectExplicitDirectorySegments(string rawPattern, HashSet<string> segments)
    {
        var normalized = rawPattern.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        normalized = normalized.TrimStart('/');

        bool hasSlash = normalized.Contains('/');
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            // When pattern has no slash (e.g. "dist" or "*.cs"), only plain non-wildcard names count.
            var part = parts[i];
            if (part.AsSpan().IndexOfAny(GlobMetaChars) >= 0)
                continue;
            if (hasSlash || i < parts.Length - 1 || normalized.EndsWith('/'))
                segments.Add(part);
            else if (!part.Contains('.') || part.StartsWith('.'))
                segments.Add(part);
        }
    }

    private static CompiledGlobRule CompileRule(string rawPattern, bool isNegated)
    {
        var pattern = rawPattern.Replace('\\', '/').Trim();
        while (pattern.StartsWith("./", StringComparison.Ordinal))
            pattern = pattern[2..];

        bool anchoredAtRoot = pattern.StartsWith('/');
        if (anchoredAtRoot)
            pattern = pattern.TrimStart('/');

        bool directoryOnly = pattern.EndsWith('/');
        if (directoryOnly)
            pattern = pattern.TrimEnd('/');

        if (pattern.Length == 0)
        {
            return new CompiledGlobRule(
                pattern,
                isNegated,
                directoryOnly: false,
                isPathPattern: false,
                GlobRuleKind.MatchAll,
                fastLiteral: null,
                fileRegex: null,
                dirRegex: null,
                literalPrefix: null);
        }

        bool isPathPattern = anchoredAtRoot || pattern.Contains('/');
        string? literalPrefix = ExtractLiteralPathPrefix(pattern, isPathPattern);

        if (TryClassifyFastRule(pattern, anchoredAtRoot, directoryOnly, isPathPattern, out var fastKind, out var fastLiteral))
        {
            return new CompiledGlobRule(
                pattern,
                isNegated,
                directoryOnly,
                isPathPattern,
                fastKind,
                fastLiteral,
                fileRegex: null,
                dirRegex: null,
                literalPrefix);
        }

        bool hasWildcard = pattern.AsSpan().IndexOfAny(GlobWildcardChars) >= 0;

        // Build file-matching regex.
        string filePattern = BuildFileRegexPattern(pattern, isPathPattern, directoryOnly, hasWildcard);
        var fileRegex = CompileSafeGlobRegex(filePattern, pattern);

        // Build directory-matching regex (used for pruning directories during walk).
        string? dirPattern = BuildDirectoryRegexPattern(pattern, isPathPattern, directoryOnly, hasWildcard);
        var dirRegex = dirPattern is not null ? CompileSafeGlobRegex(dirPattern, pattern) : null;

        return new CompiledGlobRule(
            pattern,
            isNegated,
            directoryOnly,
            isPathPattern,
            GlobRuleKind.RegexFallback,
            fastLiteral: null,
            fileRegex,
            dirRegex,
            literalPrefix);
    }

    private static bool TryClassifyFastRule(
        string pattern,
        bool anchoredAtRoot,
        bool directoryOnly,
        bool isPathPattern,
        out GlobRuleKind kind,
        out string? fastLiteral)
    {
        ReadOnlySpan<char> span = pattern.AsSpan();
        bool hasMeta = span.IndexOfAny(GlobMetaChars) >= 0;

        if (!hasMeta)
        {
            fastLiteral = pattern;
            if (!isPathPattern)
            {
                kind = directoryOnly ? GlobRuleKind.ExactSegmentDir : GlobRuleKind.ExactSegmentAny;
                return true;
            }

            kind = directoryOnly ? GlobRuleKind.RootedDirPrefix : GlobRuleKind.RootedPathPrefix;
            return true;
        }

        if (!directoryOnly)
        {
            if (!anchoredAtRoot && span.StartsWith("**/"))
            {
                ReadOnlySpan<char> rest = span.Slice(3);
                if (rest.EndsWith("/**"))
                {
                    ReadOnlySpan<char> inner = rest.Slice(0, rest.Length - 3);
                    if (inner.Length > 0 && inner.IndexOf('/') < 0 && inner.IndexOfAny(GlobMetaChars) < 0)
                    {
                        kind = GlobRuleKind.ExactSegmentDir;
                        fastLiteral = inner.ToString();
                        return true;
                    }
                }
                else if (rest.Length > 0 && rest.IndexOf('/') < 0)
                {
                    if (rest.IndexOfAny(GlobMetaChars) < 0)
                    {
                        kind = GlobRuleKind.ExactFileName;
                        fastLiteral = rest.ToString();
                        return true;
                    }

                    if (rest[0] == '*' && rest.Length > 1 && rest.Slice(1).IndexOfAny(GlobMetaChars) < 0)
                    {
                        kind = GlobRuleKind.BasenameSuffix;
                        fastLiteral = rest.Slice(1).ToString();
                        return true;
                    }

                    if (rest[^1] == '*' && rest.Length > 1 && rest.Slice(0, rest.Length - 1).IndexOfAny(GlobMetaChars) < 0)
                    {
                        kind = GlobRuleKind.BasenamePrefix;
                        fastLiteral = rest.Slice(0, rest.Length - 1).ToString();
                        return true;
                    }
                }
            }

            if (span.EndsWith("/**"))
            {
                ReadOnlySpan<char> baseDir = span.Slice(0, span.Length - 3);
                if (baseDir.Length > 0 && baseDir.IndexOfAny(GlobMetaChars) < 0)
                {
                    kind = GlobRuleKind.RootedDirPrefix;
                    fastLiteral = baseDir.ToString();
                    return true;
                }
            }

            if (!isPathPattern)
            {
                if (span[0] == '*' && span.Length > 1 && span.Slice(1).IndexOfAny(GlobMetaChars) < 0)
                {
                    kind = GlobRuleKind.BasenameSuffix;
                    fastLiteral = pattern[1..];
                    return true;
                }

                if (span[^1] == '*' && span.Length > 1 && span.Slice(0, span.Length - 1).IndexOfAny(GlobMetaChars) < 0)
                {
                    kind = GlobRuleKind.BasenamePrefix;
                    fastLiteral = pattern[..^1];
                    return true;
                }
            }
        }

        kind = GlobRuleKind.RegexFallback;
        fastLiteral = null;
        return false;
    }

    private static bool IsSingleDotExtension(string suffix) =>
        suffix.Length >= 1 &&
        suffix[0] == '.' &&
        suffix.AsSpan(1).IndexOf('.') < 0;

    private static bool AnySegmentInSet(ReadOnlySpan<char> path, FrozenSet<string> set)
    {
        var lookup = set.GetAlternateLookup<ReadOnlySpan<char>>();
        int start = 0;
        while (start <= path.Length)
        {
            int rel = path.Slice(start).IndexOf('/');
            ReadOnlySpan<char> segment = rel < 0 ? path.Slice(start) : path.Slice(start, rel);
            if (segment.Length > 0 && lookup.Contains(segment))
                return true;
            if (rel < 0)
                break;
            start += rel + 1;
        }

        return false;
    }

    private static bool AnySegmentEquals(ReadOnlySpan<char> path, string target)
    {
        ReadOnlySpan<char> targetSpan = target.AsSpan();
        int start = 0;
        while (start <= path.Length)
        {
            int rel = path.Slice(start).IndexOf('/');
            ReadOnlySpan<char> segment = rel < 0 ? path.Slice(start) : path.Slice(start, rel);
            if (segment.Equals(targetSpan, StringComparison.OrdinalIgnoreCase))
                return true;
            if (rel < 0)
                break;
            start += rel + 1;
        }

        return false;
    }

    private static Regex CompileSafeGlobRegex(string regexPattern, string fallbackLiteral)
    {
        try
        {
            return new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, GlobRegexTimeout);
        }
        catch (ArgumentException)
        {
            // Fallback for malformed character ranges like "[z-a]" so glob input never crashes search.
            var escaped = Regex.Escape(fallbackLiteral);
            return new Regex("^(?:.+/)?" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, GlobRegexTimeout);
        }
    }

    private static string BuildFileRegexPattern(string pattern, bool isPathPattern, bool directoryOnly, bool hasWildcard)
    {
        var body = ConvertGlobBodyToRegex(pattern);

        if (directoryOnly)
        {
            // "node_modules/" -> matches any file inside any segment named "node_modules".
            // "src/gen/" -> matches any file inside "src/gen/...".
            return isPathPattern
                ? "^" + body + "/.+$"
                : "^(?:.+/)?" + body + "/.+$";
        }

        if (!isPathPattern)
        {
            // Single-segment pattern without trailing slash:
            // - "*.ts" matches any file whose basename matches "*.ts" (or any file inside a directory matching if no extension/wildcard).
            // - "generated" (no wildcard) matches either a file named "generated" or any file under "generated/...".
            return hasWildcard
                ? "^(?:.+/)?" + body + "$"
                : "^(?:.+/)?" + body + "(?:/.*)?$";
        }

        // Multi-segment pattern (e.g. "src/**/*.cs", "src/gen", "src/**"):
        // If no wildcard and no trailing slash (e.g. "src/gen"), match both exact file and subtree "src/gen/...".
        if (!hasWildcard)
            return "^" + body + "(?:/.*)?$";

        return "^" + body + "$";
    }

    private static string? BuildDirectoryRegexPattern(string pattern, bool isPathPattern, bool directoryOnly, bool hasWildcard)
    {
        var body = ConvertGlobBodyToRegex(pattern);

        if (directoryOnly)
        {
            return isPathPattern
                ? "^" + body + "(?:/.*)?$"
                : "^(?:.+/)?" + body + "(?:/.*)?$";
        }

        // Pattern ending in "/**" (e.g. "dist/**" or "**/bin/**") matches that directory and all nested ones.
        if (pattern.EndsWith("/**", StringComparison.Ordinal))
        {
            var baseDir = pattern[..^3];
            var baseBody = ConvertGlobBodyToRegex(baseDir);
            return "^" + baseBody + "(?:/.*)?$";
        }

        if (!hasWildcard)
        {
            return isPathPattern
                ? "^" + body + "(?:/.*)?$"
                : "^(?:.+/)?" + body + "(?:/.*)?$";
        }

        // Wildcard file patterns like "*.min.js" should NOT prune directories during traversal.
        return null;
    }

    private static string? ExtractLiteralPathPrefix(string pattern, bool isPathPattern)
    {
        if (!isPathPattern)
            return null;

        var parts = pattern.Split('/');
        List<string> literal = [with(capacity: parts.Length)];
        foreach (var part in parts)
        {
            if (part.AsSpan().IndexOfAny(GlobMetaChars) >= 0)
                break;
            literal.Add(part);
        }

        return literal.Count > 0 ? string.Join('/', literal) : null;
    }

    private static string ConvertGlobBodyToRegex(string pattern)
    {
        var sb = new StringBuilder(pattern.Length * 2 + 16);
        int i = 0;
        while (i < pattern.Length)
        {
            char c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    // Collapse consecutive '*' beyond '**'
                    int end = i + 2;
                    while (end < pattern.Length && pattern[end] == '*')
                        end++;

                    bool precededBySlashOrStart = i == 0 || pattern[i - 1] == '/';
                    bool followedBySlash = end < pattern.Length && pattern[end] == '/';

                    if (precededBySlashOrStart && followedBySlash)
                    {
                        // "**/": zero or more path segments.
                        sb.Append("(?:.*/)?");
                        i = end + 1;
                    }
                    else if (precededBySlashOrStart && end == pattern.Length)
                    {
                        // Trailing "**": anything (including empty or nested segments).
                        sb.Append(".*");
                        i = end;
                    }
                    else
                    {
                        sb.Append(".*");
                        i = end;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                    i++;
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
                i++;
            }
            else if (c == '{')
            {
                int close = FindMatchingBrace(pattern, i);
                if (close > i)
                {
                    var inside = pattern.Substring(i + 1, close - i - 1);
                    var alternatives = SplitBraceAlternatives(inside);
                    sb.Append("(?:");
                    for (int a = 0; a < alternatives.Count; a++)
                    {
                        if (a > 0) sb.Append('|');
                        sb.Append(ConvertGlobBodyToRegex(alternatives[a]));
                    }
                    sb.Append(')');
                    i = close + 1;
                }
                else
                {
                    sb.Append(Regex.Escape("{"));
                    i++;
                }
            }
            else if (c == '[')
            {
                int close = pattern.IndexOf(']', i + 1);
                if (close > i + 1)
                {
                    var content = pattern.Substring(i + 1, close - i - 1);
                    sb.Append('[');
                    int idx = 0;
                    if (content[0] is '!' or '^')
                    {
                        sb.Append('^');
                        idx = 1;
                    }
                    for (; idx < content.Length; idx++)
                    {
                        char ch = content[idx];
                        if (ch == '\\')
                            sb.Append(@"\\");
                        else
                            sb.Append(ch);
                    }
                    sb.Append(']');
                    i = close + 1;
                }
                else
                {
                    sb.Append(Regex.Escape("["));
                    i++;
                }
            }
            else
            {
                if (!RegexEscapeChars.Contains(c) && !char.IsWhiteSpace(c))
                    sb.Append(c);
                else
                    sb.Append(Regex.Escape(c.ToString()));
                i++;
            }
        }

        return sb.ToString();
    }

    private static int FindMatchingBrace(string text, int openIndex)
    {
        int depth = 0;
        for (int i = openIndex; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static List<string> SplitBraceAlternatives(string inside)
    {
        var list = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i <= inside.Length; i++)
        {
            if (i < inside.Length)
            {
                if (inside[i] == '{') { depth++; continue; }
                if (inside[i] == '}' && depth > 0) { depth--; continue; }
                if (inside[i] != ',' || depth > 0) continue;
            }
            list.Add(inside[start..i]);
            start = i + 1;
        }
        return list;
    }

    private enum GlobRuleKind : byte
    {
        RegexFallback = 0,
        MatchAll = 1,
        ExactSegmentDir = 2,
        ExactSegmentAny = 3,
        ExactFileName = 4,
        BasenameSuffix = 5,
        BasenamePrefix = 6,
        RootedDirPrefix = 7,
        RootedPathPrefix = 8,
    }

    private sealed class CompiledGlobRule(
        string pattern,
        bool isNegated,
        bool directoryOnly,
        bool isPathPattern,
        GlobRuleKind kind,
        string? fastLiteral,
        Regex? fileRegex,
        Regex? dirRegex,
        string? literalPrefix)
    {
        public string Pattern { get; } = pattern;
        public bool IsNegated { get; } = isNegated;
        public bool DirectoryOnly { get; } = directoryOnly;
        public bool IsPathPattern { get; } = isPathPattern;
        public GlobRuleKind Kind { get; } = kind;
        public string? FastLiteral { get; } = fastLiteral;
        public bool UsesRegex => Kind == GlobRuleKind.RegexFallback;

        public bool CanMatchDirectories => Kind switch
        {
            GlobRuleKind.MatchAll
                or GlobRuleKind.ExactSegmentDir
                or GlobRuleKind.ExactSegmentAny
                or GlobRuleKind.RootedDirPrefix
                or GlobRuleKind.RootedPathPrefix => true,
            GlobRuleKind.RegexFallback => dirRegex is not null,
            _ => false,
        };

        public bool MatchesFile(string normalizedPath)
        {
            switch (Kind)
            {
                case GlobRuleKind.MatchAll:
                    return true;

                case GlobRuleKind.ExactSegmentDir:
                {
                    int lastSlash = normalizedPath.LastIndexOf('/');
                    return lastSlash > 0 && AnySegmentEquals(normalizedPath.AsSpan(0, lastSlash), FastLiteral!);
                }

                case GlobRuleKind.ExactSegmentAny:
                    return AnySegmentEquals(normalizedPath.AsSpan(), FastLiteral!);

                case GlobRuleKind.ExactFileName:
                {
                    int lastSlash = normalizedPath.LastIndexOf('/');
                    ReadOnlySpan<char> basename = lastSlash >= 0
                        ? normalizedPath.AsSpan(lastSlash + 1)
                        : normalizedPath.AsSpan();
                    return basename.Equals(FastLiteral.AsSpan(), StringComparison.OrdinalIgnoreCase);
                }

                case GlobRuleKind.BasenameSuffix:
                {
                    int lastSlash = normalizedPath.LastIndexOf('/');
                    ReadOnlySpan<char> basename = lastSlash >= 0
                        ? normalizedPath.AsSpan(lastSlash + 1)
                        : normalizedPath.AsSpan();
                    return basename.EndsWith(FastLiteral.AsSpan(), StringComparison.OrdinalIgnoreCase);
                }

                case GlobRuleKind.BasenamePrefix:
                {
                    int lastSlash = normalizedPath.LastIndexOf('/');
                    ReadOnlySpan<char> basename = lastSlash >= 0
                        ? normalizedPath.AsSpan(lastSlash + 1)
                        : normalizedPath.AsSpan();
                    return basename.StartsWith(FastLiteral.AsSpan(), StringComparison.OrdinalIgnoreCase);
                }

                case GlobRuleKind.RootedDirPrefix:
                    return IsPathPrefix(normalizedPath, FastLiteral!);

                case GlobRuleKind.RootedPathPrefix:
                    return normalizedPath.Equals(FastLiteral, StringComparison.OrdinalIgnoreCase) ||
                           IsPathPrefix(normalizedPath, FastLiteral!);

                default:
                    return fileRegex!.IsMatch(normalizedPath);
            }
        }

        public bool MatchesDirectory(string normalizedDirPath)
        {
            switch (Kind)
            {
                case GlobRuleKind.MatchAll:
                    return true;

                case GlobRuleKind.ExactSegmentDir:
                case GlobRuleKind.ExactSegmentAny:
                    return AnySegmentEquals(normalizedDirPath.AsSpan(), FastLiteral!);

                case GlobRuleKind.RootedDirPrefix:
                case GlobRuleKind.RootedPathPrefix:
                    return normalizedDirPath.Equals(FastLiteral, StringComparison.OrdinalIgnoreCase) ||
                           IsPathPrefix(normalizedDirPath, FastLiteral!);

                case GlobRuleKind.RegexFallback:
                    return dirRegex?.IsMatch(normalizedDirPath) ?? false;

                default:
                    return false;
            }
        }

        /// <summary>
        /// Conservatively determines whether a negated exclude pattern could match a file inside
        /// <paramref name="normalizedDirPath"/> so traversal does not prematurely prune that directory.
        /// </summary>
        public bool CouldMatchInsideDirectory(string normalizedDirPath)
        {
            if (!IsPathPattern)
            {
                // Single-segment pattern like "!*.cs" or "!dist" can match inside any directory unless directory-only mismatch.
                return !DirectoryOnly || MatchesDirectory(normalizedDirPath);
            }

            if (literalPrefix is null)
                return true;

            // Prefix matches if the directory is an ancestor of literalPrefix OR inside literalPrefix.
            if (normalizedDirPath.Equals(literalPrefix, StringComparison.OrdinalIgnoreCase))
                return true;
            if (IsPathPrefix(literalPrefix, normalizedDirPath))
                return true;
            if (IsPathPrefix(normalizedDirPath, literalPrefix))
                return true;

            return false;
        }

        private static bool IsPathPrefix(string path, string prefix) =>
            path.Length > prefix.Length &&
            path[prefix.Length] == '/' &&
            path.AsSpan(0, prefix.Length).Equals(prefix.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }
}
