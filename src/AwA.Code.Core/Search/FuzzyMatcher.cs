using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace AwA.Code.Core.Search;

/// <summary>
/// Result of a fuzzy subsequence match including ranking score and exact 0-based highlight indices.
/// </summary>
public sealed record FuzzyMatchResult(
    bool IsMatch,
    int Score,
    IReadOnlyList<int> MatchedIndices)
{
    public static FuzzyMatchResult NoMatch { get; } = new(false, int.MinValue, []);
    public static FuzzyMatchResult EmptyMatch { get; } = new(true, 0, []);
}

/// <summary>
/// An item paired with its fuzzy match score and highlight indices.
/// </summary>
public sealed record FuzzyRankedItem<T>(T Item, FuzzyMatchResult Match);

/// <summary>
/// VS Code-style dynamic programming fuzzy subsequence matcher and scorer for
/// file paths (Quick Open), document symbols (<c>@</c>), and command titles (<c>&gt;</c>).
/// </summary>
public static class FuzzyMatcher
{
    private const int MaxDpPatternLength = 128;
    private const int MaxDpTargetLength = 1024;
    private const int StackAllocMaxTargetLength = 256;
    private const int StackAllocMaxBacktrackLength = 2048;
    private const int NegInf = int.MinValue / 4;

    private static readonly SearchValues<char> PathSeparatorChars = SearchValues.Create("/\\");

    // Scoring weights calibrated so:
    // - Exact & prefix matches rank highest
    // - Basename matches dominate directory-only matches
    // - CamelCase / path-segment / word-separator boundaries beat mid-word runs
    // - Consecutive runs beat scattered initials for whole-word queries
    // - Shorter paths break ties cleanly in favor of shallower files
    private const int CharBase = 16;
    private const int ExactCaseBonus = 4;
    private const int StartOfTargetOrBasenameBonus = 80;
    private const int StartOfDirectoryBonus = 68;
    private const int AfterPathSeparatorBonus = 65;
    private const int AfterWordSeparatorBonus = 52;
    private const int CamelCaseBoundaryBonus = 50;
    private const int BasenameCharBonus = 24;
    private const int FullBasenameBonus = 80;
    private const int ConsecutiveBonus = 55;
    private const int GapOpenPenalty = 6;
    private const int GapExtendPenalty = 1;
    private const int LeadingSkipPerCharPenalty = 2;
    private const int MaxLeadingSkipChars = 10;
    private const int ExactTargetBonus = 150;
    private const int ExactTargetCaseBonus = 20;
    private const int ExactBasenameBonus = 100;
    private const int ExactBasenameStemBonus = 70;

    /// <summary>
    /// Fuzzy-matches <paramref name="pattern"/> against a general label (symbol name, command title, etc.).
    /// </summary>
    public static FuzzyMatchResult Match(string? pattern, string? target) =>
        MatchCore(pattern, target, isPath: false);

    /// <summary>
    /// Fuzzy-matches <paramref name="pattern"/> against a file path, rewarding basename hits,
    /// path segment initials, camelCase/separator boundaries, and shorter paths.
    /// </summary>
    public static FuzzyMatchResult MatchPath(string? pattern, string? path) =>
        MatchCore(pattern, path, isPath: true);

    /// <summary>
    /// Fuzzy-matches <paramref name="pattern"/> against a document symbol name.
    /// </summary>
    public static FuzzyMatchResult MatchSymbol(string? pattern, string? symbolName) =>
        MatchCore(pattern, symbolName, isPath: false);

    /// <summary>
    /// Fuzzy-matches <paramref name="pattern"/> against a command title with an optional category prefix
    /// (formatted as <c>"Category: Title"</c>).
    /// </summary>
    public static FuzzyMatchResult MatchCommand(string? pattern, string? commandTitle, string? category = null)
    {
        var title = commandTitle ?? string.Empty;
        if (string.IsNullOrWhiteSpace(category))
            return MatchCore(pattern, title, isPath: false);

        var trimmedCategory = category.Trim();
        var fullLabel = title.StartsWith(trimmedCategory + ":", StringComparison.OrdinalIgnoreCase)
            ? title
            : $"{trimmedCategory}: {title}";
        return MatchCore(pattern, fullLabel, isPath: false);
    }

    /// <summary>
    /// Filters and ranks candidate items in descending VS Code-style fuzzy relevance order.
    /// </summary>
    public static IReadOnlyList<FuzzyRankedItem<T>> Rank<T>(
        string? pattern,
        IEnumerable<T> items,
        Func<T, string> textSelector,
        bool isPath = false,
        int maxResults = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(textSelector);

        if (maxResults <= 0)
            return [];

        int initialCapacity = items.TryGetNonEnumeratedCount(out int knownCount) && knownCount > 0
            ? Math.Min(knownCount, 4096)
            : 0;
        List<(T Item, string Text, FuzzyMatchResult Match)> scored =
            initialCapacity > 0 ? [with(capacity: initialCapacity)] : [];
        foreach (var item in items)
        {
            var text = textSelector(item) ?? string.Empty;
            var match = MatchCore(pattern, text, isPath);
            if (match.IsMatch)
                scored.Add((item, text, match));
        }

        scored.Sort(static (a, b) =>
        {
            int scoreCmp = b.Match.Score.CompareTo(a.Match.Score);
            if (scoreCmp != 0) return scoreCmp;

            int lenCmp = a.Text.Length.CompareTo(b.Text.Length);
            if (lenCmp != 0) return lenCmp;

            int ciCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Text, b.Text);
            return ciCmp != 0 ? ciCmp : StringComparer.Ordinal.Compare(a.Text, b.Text);
        });

        int count = Math.Min(scored.Count, maxResults);
        var result = new FuzzyRankedItem<T>[count];
        for (int i = 0; i < count; i++)
            result[i] = new FuzzyRankedItem<T>(scored[i].Item, scored[i].Match);
        return result;
    }

    private static FuzzyMatchResult MatchCore(string? pattern, string? target, bool isPath)
    {
        if (string.IsNullOrEmpty(pattern))
            return FuzzyMatchResult.EmptyMatch;

        if (string.IsNullOrEmpty(target) || pattern.Length > target.Length)
            return FuzzyMatchResult.NoMatch;

        int m = pattern.Length;
        int n = target.Length;

        // O(n) zero-allocation SIMD ASCII / Unicode subsequence pre-filter.
        if (!IsSubsequenceIgnoreCase(pattern.AsSpan(), target.AsSpan()))
            return FuzzyMatchResult.NoMatch;

        int basenameStart = isPath ? FindBasenameStart(target.AsSpan()) : 0;

        if (m > MaxDpPatternLength || n > MaxDpTargetLength)
            return ScoreGreedyFallback(pattern.AsSpan(), target.AsSpan(), isPath, basenameStart);

        return ScoreOptimalDp(pattern.AsSpan(), target.AsSpan(), isPath, basenameStart);
    }

    private static bool IsSubsequenceIgnoreCase(ReadOnlySpan<char> pattern, ReadOnlySpan<char> target)
    {
        int m = pattern.Length;
        int n = target.Length;

        if (Ascii.IsValid(pattern) && Ascii.IsValid(target))
        {
            int ti = 0;
            for (int pi = 0; pi < m; pi++)
            {
                char p = pattern[pi];
                char lower = (uint)(p - 'A') <= ('Z' - 'A') ? (char)(p | 0x20) : p;
                char upper = (uint)(lower - 'a') <= ('z' - 'a') ? (char)(lower & ~0x20) : lower;
                ReadOnlySpan<char> slice = target.Slice(ti);
                int found = lower == upper
                    ? slice.IndexOf(lower)
                    : slice.IndexOfAny(lower, upper);
                if (found < 0)
                    return false;

                ti += found + 1;
                if (n - ti < m - pi - 1)
                    return false;
            }

            return true;
        }

        int pos = 0;
        patternScan: for (int pi = 0; pi < m; pi++)
        {
            char p = pattern[pi];
            while (pos < n)
            {
                if (CharsEqualIgnoreCase(p, target[pos++]))
                {
                    if (n - pos < m - pi - 1)
                        return false;
                    continue patternScan;
                }
            }

            return false;
        }

        return true;
    }

    private static FuzzyMatchResult ScoreOptimalDp(
        ReadOnlySpan<char> pattern,
        ReadOnlySpan<char> target,
        bool isPath,
        int basenameStart)
    {
        int m = pattern.Length;
        int n = target.Length;
        int backtrackSize = m * n;

        if (n <= StackAllocMaxTargetLength && backtrackSize <= StackAllocMaxBacktrackLength)
        {
            Span<int> posBonus = stackalloc int[n];
            Span<int> prevRow = stackalloc int[n];
            Span<int> currRow = stackalloc int[n];
            Span<int> backtrack = stackalloc int[backtrackSize];
            return ScoreOptimalDpCore(pattern, target, isPath, basenameStart, posBonus, prevRow, currRow, backtrack);
        }

        int totalSize = (3 * n) + backtrackSize;
        int[] rented = ArrayPool<int>.Shared.Rent(totalSize);
        try
        {
            Span<int> buffer = rented.AsSpan(0, totalSize);
            Span<int> posBonus = buffer.Slice(0, n);
            Span<int> prevRow = buffer.Slice(n, n);
            Span<int> currRow = buffer.Slice(2 * n, n);
            Span<int> backtrack = buffer.Slice(3 * n, backtrackSize);
            return ScoreOptimalDpCore(pattern, target, isPath, basenameStart, posBonus, prevRow, currRow, backtrack);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static FuzzyMatchResult ScoreOptimalDpCore(
        ReadOnlySpan<char> pattern,
        ReadOnlySpan<char> target,
        bool isPath,
        int basenameStart,
        Span<int> posBonus,
        Span<int> prevRow,
        Span<int> currRow,
        Span<int> backtrack)
    {
        int m = pattern.Length;
        int n = target.Length;

        for (int j = 0; j < n; j++)
            posBonus[j] = ComputePositionBonus(target, j, isPath, basenameStart);

        currRow.Fill(NegInf);

        // Row 0: match pattern[0] at any valid starting index j <= n - m.
        int maxFirstJ = n - m;
        char firstPatternChar = pattern[0];
        for (int j = 0; j <= maxFirstJ; j++)
        {
            char targetChar = target[j];
            if (!CharsEqualIgnoreCase(firstPatternChar, targetChar))
                continue;

            int exactCase = firstPatternChar == targetChar ? ExactCaseBonus : 0;
            int leadDistance = (isPath && j >= basenameStart) ? (j - basenameStart) : j;
            int leadPenalty = Math.Min(leadDistance, MaxLeadingSkipChars) * LeadingSkipPerCharPenalty;
            currRow[j] = CharBase + posBonus[j] + exactCase - leadPenalty;
            backtrack[j] = -1;
        }

        Span<int> swapRow = prevRow;
        prevRow = currRow;
        currRow = swapRow;

        // Rows 1 .. m - 1: O(m * n) DP with O(1) tracked best non-consecutive gap predecessor.
        for (int i = 1; i < m; i++)
        {
            currRow.Fill(NegInf);

            int maxJ = n - (m - i);
            int rowOffset = i * n;
            int bestGapScore = NegInf;
            int bestGapIdx = -1;
            char patternChar = pattern[i];

            for (int j = i; j <= maxJ; j++)
            {
                // Advance the non-consecutive window (k <= j - 2).
                if (bestGapScore > NegInf)
                    bestGapScore -= GapExtendPenalty;

                int enterK = j - 2;
                if (enterK >= i - 1 && prevRow[enterK] > NegInf)
                {
                    int enterScore = prevRow[enterK] - GapExtendPenalty;
                    if (enterScore >= bestGapScore)
                    {
                        bestGapScore = enterScore;
                        bestGapIdx = enterK;
                    }
                }

                char targetChar = target[j];
                if (!CharsEqualIgnoreCase(patternChar, targetChar))
                    continue;

                int exactCase = patternChar == targetChar ? ExactCaseBonus : 0;
                int charGain = CharBase + posBonus[j] + exactCase;

                int bestScore = NegInf;
                int bestPred = -1;

                // Option 1: consecutive match from (i - 1, j - 1).
                if (prevRow[j - 1] > NegInf)
                {
                    bestScore = prevRow[j - 1] + charGain + ConsecutiveBonus;
                    bestPred = j - 1;
                }

                // Option 2: gapped match from best k <= j - 2.
                if (bestGapScore > NegInf)
                {
                    int gapCandidate = bestGapScore - GapOpenPenalty + charGain;
                    if (gapCandidate > bestScore)
                    {
                        bestScore = gapCandidate;
                        bestPred = bestGapIdx;
                    }
                }

                currRow[j] = bestScore;
                backtrack[rowOffset + j] = bestPred;
            }

            swapRow = prevRow;
            prevRow = currRow;
            currRow = swapRow;
        }

        // Select the optimal ending position in the final row (stored in prevRow after swap).
        int bestEndScore = NegInf;
        int bestEndJ = -1;
        for (int j = m - 1; j < n; j++)
        {
            if (prevRow[j] > bestEndScore)
            {
                bestEndScore = prevRow[j];
                bestEndJ = j;
            }
        }

        if (bestEndJ < 0 || bestEndScore <= NegInf)
            return FuzzyMatchResult.NoMatch;

        // Reconstruct matched indices.
        var matchedIndices = new int[m];
        int cursor = bestEndJ;
        for (int i = m - 1; i >= 0; i--)
        {
            matchedIndices[i] = cursor;
            cursor = backtrack[(i * n) + cursor];
        }

        int finalScore = ApplyPostBonuses(bestEndScore, pattern, target, isPath, basenameStart, matchedIndices);
        return new FuzzyMatchResult(true, finalScore, matchedIndices);
    }

    private static FuzzyMatchResult ScoreGreedyFallback(
        ReadOnlySpan<char> pattern,
        ReadOnlySpan<char> target,
        bool isPath,
        int basenameStart)
    {
        int m = pattern.Length;
        int n = target.Length;
        var indices = new int[m];
        int score = 0;
        int prevJ = -1;
        int ti = 0;

        for (int pi = 0; pi < m; pi++)
        {
            while (ti < n && !CharsEqualIgnoreCase(pattern[pi], target[ti]))
                ti++;

            if (ti >= n)
                return FuzzyMatchResult.NoMatch;

            indices[pi] = ti;
            int bonus = ComputePositionBonus(target, ti, isPath, basenameStart);
            int exactCase = pattern[pi] == target[ti] ? ExactCaseBonus : 0;
            score += CharBase + bonus + exactCase;

            if (prevJ >= 0)
            {
                if (ti == prevJ + 1)
                    score += ConsecutiveBonus;
                else
                    score -= GapOpenPenalty + Math.Min(ti - prevJ - 1, 32) * GapExtendPenalty;
            }

            prevJ = ti;
            ti++;
        }

        int finalScore = ApplyPostBonuses(score, pattern, target, isPath, basenameStart, indices);
        return new FuzzyMatchResult(true, finalScore, indices);
    }

    private static int ApplyPostBonuses(
        int baseScore,
        ReadOnlySpan<char> pattern,
        ReadOnlySpan<char> target,
        bool isPath,
        int basenameStart,
        int[] matchedIndices)
    {
        int score = baseScore;

        if (isPath && matchedIndices.Length > 0 && matchedIndices[0] >= basenameStart)
            score += FullBasenameBonus;

        if (target.Equals(pattern, StringComparison.OrdinalIgnoreCase))
        {
            score += ExactTargetBonus;
            if (target.Equals(pattern, StringComparison.Ordinal))
                score += ExactTargetCaseBonus;
        }
        else if (isPath)
        {
            // LastIndexOfAnyExcept avoids the per-call allocation the TrimEnd(['/', '\\']) collection-expression overload incurs.
            var basenameTail = target[basenameStart..];
            var basename = basenameTail[..(basenameTail.LastIndexOfAnyExcept('/', '\\') + 1)];
            if (basename.Equals(pattern, StringComparison.OrdinalIgnoreCase))
            {
                score += ExactBasenameBonus;
                if (basename.Equals(pattern, StringComparison.Ordinal))
                    score += ExactTargetCaseBonus;
            }
            else
            {
                int dot = basename.LastIndexOf('.');
                if (dot > 0 && basename[..dot].Equals(pattern, StringComparison.OrdinalIgnoreCase))
                    score += ExactBasenameStemBonus;
            }
        }

        // Gentle length penalty favors shorter paths and tighter labels.
        score -= target.Length;
        return score;
    }

    private static int ComputePositionBonus(ReadOnlySpan<char> target, int j, bool isPath, int basenameStart)
    {
        int bonus = 0;

        if (isPath)
        {
            if (j == basenameStart)
                bonus = StartOfTargetOrBasenameBonus;
            else if (j == 0)
                bonus = StartOfDirectoryBonus;
            else if (IsPathSeparator(target[j - 1]))
                bonus = AfterPathSeparatorBonus;
            else if (IsWordSeparator(target[j - 1]))
                bonus = AfterWordSeparatorBonus;
            else if (IsCamelCaseBoundary(target, j))
                bonus = CamelCaseBoundaryBonus;

            if (j >= basenameStart)
                bonus += BasenameCharBonus;
        }
        else
        {
            if (j == 0)
                bonus = StartOfTargetOrBasenameBonus;
            else if (IsPathSeparator(target[j - 1]))
                bonus = AfterPathSeparatorBonus;
            else if (IsWordSeparator(target[j - 1]))
                bonus = AfterWordSeparatorBonus;
            else if (IsCamelCaseBoundary(target, j))
                bonus = CamelCaseBoundaryBonus;
        }

        return bonus;
    }

    private static int FindBasenameStart(ReadOnlySpan<char> path)
    {
        int end = path.Length - 1;
        while (end > 0 && IsPathSeparator(path[end]))
            end--;

        int lastSep = path.Slice(0, end + 1).LastIndexOfAny(PathSeparatorChars);
        return lastSep >= 0 ? lastSep + 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPathSeparator(char c) => c is '/' or '\\';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWordSeparator(char c) => c is '_' or '-' or '.' or ' ' or ':';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCamelCaseBoundary(ReadOnlySpan<char> target, int j)
    {
        if (j <= 0 || !char.IsUpper(target[j]))
            return false;

        char prev = target[j - 1];
        if (char.IsLower(prev) || char.IsDigit(prev))
            return true;

        // Acronym end: e.g. 'P' in "XMLParser".
        return char.IsUpper(prev) && j + 1 < target.Length && char.IsLower(target[j + 1]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CharsEqualIgnoreCase(char a, char b)
    {
        if (a == b)
            return true;
        if ((a | b) <= 0x7F)
            return (uint)((a | 0x20) - 'a') <= ('z' - 'a') && (a | 0x20) == (b | 0x20);
        return char.ToLowerInvariant(a) == char.ToLowerInvariant(b);
    }
}

/// <summary>
/// Quick Open mode resolved from VS Code-compatible input prefixes.
/// </summary>
public enum QuickOpenMode
{
    File = 0,
    GoToLine = 1,
    DocumentSymbol = 2,
    CommandPalette = 3,
    WorkspaceSymbol = 4,
}

/// <summary>
/// Parsed representation of Quick Open input including mode, normalized query, optional line/column target,
/// and symbol grouping flag (<c>@:</c>).
/// </summary>
public sealed record QuickOpenParsedInput(
    QuickOpenMode Mode,
    string Query,
    string RawInput,
    int? LineNumber = null,
    int? Column = null,
    bool GroupSymbolsByKind = false);

/// <summary>
/// Unified VS Code Quick Open prefix and coordinate parser:
/// <list type="bullet">
///   <item>Empty / plain text → <see cref="QuickOpenMode.File"/> (with optional <c>file.cs:42</c> or <c>file.cs:42:10</c> target);</item>
///   <item><c>:</c> prefix → <see cref="QuickOpenMode.GoToLine"/> (<c>:line</c> or <c>:line:col</c>);</item>
///   <item><c>@</c> prefix → <see cref="QuickOpenMode.DocumentSymbol"/> (<c>@:</c> enables grouping by symbol kind);</item>
///   <item><c>&gt;</c> prefix → <see cref="QuickOpenMode.CommandPalette"/>.</item>
/// </list>
/// </summary>
public static class QuickOpenInputParser
{
    private static readonly SearchValues<char> LineColumnSeparatorChars = SearchValues.Create(":, \t");

    public static QuickOpenParsedInput Parse(string? rawInput)
    {
        var raw = rawInput ?? string.Empty;
        var trimmedStart = raw.TrimStart();
        if (trimmedStart.Length == 0)
            return new QuickOpenParsedInput(QuickOpenMode.File, string.Empty, raw);

        char prefix = trimmedStart[0];
        if (prefix == '>')
        {
            return new QuickOpenParsedInput(
                QuickOpenMode.CommandPalette,
                trimmedStart[1..].Trim(),
                raw);
        }

        if (prefix == '@')
        {
            var rest = trimmedStart[1..];
            bool groupByKind = rest.StartsWith(':');
            var query = (groupByKind ? rest[1..] : rest).Trim();
            return new QuickOpenParsedInput(
                QuickOpenMode.DocumentSymbol,
                query,
                raw,
                GroupSymbolsByKind: groupByKind);
        }

        if (prefix == '#')
        {
            return new QuickOpenParsedInput(
                QuickOpenMode.WorkspaceSymbol,
                trimmedStart[1..].Trim(),
                raw);
        }

        if (prefix == ':')
        {
            var rest = trimmedStart[1..].Trim();
            ParseLineColumnBody(rest, out int? line, out int? col);
            return new QuickOpenParsedInput(
                QuickOpenMode.GoToLine,
                rest,
                raw,
                LineNumber: line,
                Column: col);
        }

        var trimmed = trimmedStart.TrimEnd();
        ParseFileQueryAndLocation(trimmed, out var fileQuery, out int? targetLine, out int? targetColumn);
        return new QuickOpenParsedInput(
            QuickOpenMode.File,
            fileQuery,
            raw,
            LineNumber: targetLine,
            Column: targetColumn);
    }

    private static void ParseLineColumnBody(string body, out int? line, out int? column)
    {
        line = null;
        column = null;

        if (string.IsNullOrWhiteSpace(body))
            return;

        // Support ":42", ":42:10", ":42,10", ":42 10", and in-progress ":42:".
        int sepIdx = body.AsSpan().IndexOfAny(LineColumnSeparatorChars);
        if (sepIdx < 0)
        {
            if (TryParsePositiveInt(body, out int parsedLine))
                line = parsedLine;
            return;
        }

        var linePart = body.AsSpan(0, sepIdx).Trim();
        if (!TryParsePositiveInt(linePart, out int l))
            return;
        line = l;

        var colPart = body.AsSpan(sepIdx + 1).Trim();
        if (colPart.Length > 0 && TryParsePositiveInt(colPart, out int c))
            column = c;
    }

    private static void ParseFileQueryAndLocation(
        string trimmed,
        out string fileQuery,
        out int? lineNumber,
        out int? column)
    {
        fileQuery = trimmed;
        lineNumber = null;
        column = null;

        int lastColon = trimmed.LastIndexOf(':');
        if (lastColon <= 0)
            return;

        var tail = trimmed.AsSpan(lastColon + 1);

        // Case 1: trailing ":" (e.g. "file.cs:" or "file.cs:42:"), avoiding drive letters like "C:".
        if (tail.Length == 0)
        {
            if (lastColon == 1)
                return;

            var beforeLast = trimmed.AsSpan(0, lastColon);
            int prevColon = beforeLast.LastIndexOf(':');
            if (prevColon > 0)
            {
                var maybeLine = beforeLast[(prevColon + 1)..];
                if (IsAllAsciiDigits(maybeLine))
                {
                    if (TryParsePositiveInt(maybeLine, out int parsedLine))
                    {
                        fileQuery = beforeLast[..prevColon].TrimEnd().ToString();
                        lineNumber = parsedLine;
                    }
                    return;
                }
            }

            fileQuery = beforeLast.TrimEnd().ToString();
            return;
        }

        // Tail must be strictly ASCII digits to qualify as a :line or :col suffix.
        if (!IsAllAsciiDigits(tail))
            return;

        // Check for ":line:col" before falling back to ":line".
        var prefixBeforeLast = trimmed.AsSpan(0, lastColon);
        int secondLastColon = prefixBeforeLast.LastIndexOf(':');
        if (secondLastColon > 0)
        {
            var middle = prefixBeforeLast[(secondLastColon + 1)..];
            if (IsAllAsciiDigits(middle))
            {
                var candidatePath = prefixBeforeLast[..secondLastColon].TrimEnd();
                if (candidatePath.Length > 0 && TryParsePositiveInt(middle, out int parsedLine))
                {
                    fileQuery = candidatePath.ToString();
                    lineNumber = parsedLine;
                    if (TryParsePositiveInt(tail, out int parsedCol))
                        column = parsedCol;
                }
                return;
            }
        }

        // Single ":line" suffix.
        if (TryParsePositiveInt(tail, out int singleLine))
        {
            var candidatePath = prefixBeforeLast.TrimEnd();
            if (candidatePath.Length > 0)
            {
                fileQuery = candidatePath.ToString();
                lineNumber = singleLine;
            }
        }
    }

    private static bool IsAllAsciiDigits(ReadOnlySpan<char> span)
    {
        if (span.Length == 0)
            return false;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] is < '0' or > '9')
                return false;
        }
        return true;
    }

    private static bool TryParsePositiveInt(ReadOnlySpan<char> span, out int value) =>
        int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 1;
}
