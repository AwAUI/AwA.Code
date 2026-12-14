namespace AwA.Code.Core.Languages;

/// <summary>A unique identifier extracted from the current document along with proximity and frequency stats.</summary>
public readonly record struct DocumentWordEntry(string Word, int MinLineDistance, int Occurrences);

/// <summary>
/// Bounded, fast identifier scanner for offline document-word completion.
/// Excludes pure numbers and excludes the single incomplete token currently being typed at the cursor.
/// </summary>
public static class DocumentWordScanner
{
    public const int DefaultMaxLinesRadius = 1500;
    public const int DefaultMaxLineScanLength = 4096;
    public const int DefaultMaxUniqueWords = 600;
    public const int DefaultMinWordLength = 2;

    public static IReadOnlyList<DocumentWordEntry> CollectWords(
        int lineCount,
        Func<int, string> getLine,
        int cursorLineNumber,
        int cursorWordStartColumn,
        int cursorColumn,
        bool allowHyphen = false,
        int maxLinesRadius = DefaultMaxLinesRadius,
        int maxUniqueWords = DefaultMaxUniqueWords)
    {
        ArgumentNullException.ThrowIfNull(getLine);
        if (lineCount <= 0) return [];

        int clampedCursorLine = Math.Clamp(cursorLineNumber, 1, lineCount);
        int startLine = Math.Max(1, clampedCursorLine - maxLinesRadius);
        int endLine = Math.Min(lineCount, clampedCursorLine + maxLinesRadius);

        int excludeStartOffset = Math.Max(0, cursorWordStartColumn - 1);
        int excludeEndOffset = Math.Max(excludeStartOffset, cursorColumn - 1);

        var stats = new Dictionary<string, (int MinDist, int Count)>(StringComparer.Ordinal);

        for (int lineNum = startLine; lineNum <= endLine; lineNum++)
        {
            var line = getLine(lineNum);
            if (string.IsNullOrEmpty(line)) continue;

            int scanLimit = Math.Min(line.Length, DefaultMaxLineScanLength);
            int dist = Math.Abs(lineNum - clampedCursorLine);
            int i = 0;

            while (i < scanLimit)
            {
                if (!IsWordStart(line[i], allowHyphen))
                {
                    i++;
                    continue;
                }

                int tokenStart = i;
                i++;
                while (i < scanLimit && IsWordPart(line[i], allowHyphen))
                {
                    i++;
                }

                int tokenEnd = i;
                int len = tokenEnd - tokenStart;
                if (len < DefaultMinWordLength || len > 128)
                    continue;

                // Skip the exact token span currently under the caret so a partial typo is not suggested as a word
                // unless it actually appears elsewhere in the document.
                if (lineNum == clampedCursorLine && tokenStart <= excludeEndOffset && tokenEnd >= excludeStartOffset && excludeEndOffset > excludeStartOffset)
                    continue;

                var span = line.AsSpan(tokenStart, len);
                if (!ContainsLetter(span))
                    continue;

                var word = line.Substring(tokenStart, len);
                if (stats.TryGetValue(word, out var prev))
                {
                    stats[word] = (Math.Min(prev.MinDist, dist), prev.Count + 1);
                }
                else if (stats.Count < maxUniqueWords)
                {
                    stats[word] = (dist, 1);
                }
            }
        }

        if (stats.Count == 0) return [];

        var result = new List<DocumentWordEntry>(stats.Count);
        foreach (var (word, (minDist, count)) in stats)
        {
            result.Add(new DocumentWordEntry(word, minDist, count));
        }

        result.Sort(static (a, b) =>
        {
            int distCmp = a.MinLineDistance.CompareTo(b.MinLineDistance);
            if (distCmp != 0) return distCmp;
            int countCmp = b.Occurrences.CompareTo(a.Occurrences);
            if (countCmp != 0) return countCmp;
            return string.Compare(a.Word, b.Word, StringComparison.OrdinalIgnoreCase);
        });

        return result;
    }

    private static bool IsWordStart(char ch, bool allowHyphen) =>
        char.IsLetter(ch) || ch == '_' || (allowHyphen && ch == '@');

    private static bool IsWordPart(char ch, bool allowHyphen) =>
        char.IsLetterOrDigit(ch) || ch == '_' || (allowHyphen && ch == '-');

    private static bool ContainsLetter(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (char.IsLetter(span[i])) return true;
        }
        return false;
    }
}
