using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
        if (lineCount <= 0 || maxUniqueWords <= 0) return [];

        int clampedCursorLine = Math.Clamp(cursorLineNumber, 1, lineCount);
        int startLine = Math.Max(1, clampedCursorLine - maxLinesRadius);
        int endLine = Math.Min(lineCount, clampedCursorLine + maxLinesRadius);

        int excludeStartOffset = Math.Max(0, cursorWordStartColumn - 1);
        int excludeEndOffset = Math.Max(excludeStartOffset, cursorColumn - 1);

        var stats = new Dictionary<string, (int MinDist, int Count)>(Math.Min(maxUniqueWords, 256), StringComparer.Ordinal);
        var lookup = stats.GetAlternateLookup<ReadOnlySpan<char>>();

        for (int lineNum = startLine; lineNum <= endLine; lineNum++)
        {
            var line = getLine(lineNum);
            if (string.IsNullOrEmpty(line)) continue;

            ReadOnlySpan<char> lineSpan = line.AsSpan(0, Math.Min(line.Length, DefaultMaxLineScanLength));
            int scanLimit = lineSpan.Length;
            int dist = Math.Abs(lineNum - clampedCursorLine);
            bool isCursorLine = lineNum == clampedCursorLine && excludeEndOffset > excludeStartOffset;
            int i = 0;

            while (i < scanLimit)
            {
                char first = lineSpan[i];
                if (!IsWordStart(first, allowHyphen))
                {
                    i++;
                    continue;
                }

                int tokenStart = i;
                bool hasLetter = first != '_' && first != '@';
                i++;
                while (i < scanLimit)
                {
                    char c = lineSpan[i];
                    if (!IsWordPart(c, allowHyphen))
                        break;
                    if (!hasLetter && IsLetterFast(c))
                        hasLetter = true;
                    i++;
                }

                int tokenEnd = i;
                int len = tokenEnd - tokenStart;
                if (!hasLetter || len < DefaultMinWordLength || len > 128)
                    continue;

                // Skip the exact token span currently under the caret so a partial typo is not suggested as a word
                // unless it actually appears elsewhere in the document.
                if (isCursorLine && tokenStart <= excludeEndOffset && tokenEnd >= excludeStartOffset)
                    continue;

                var span = lineSpan.Slice(tokenStart, len);
                if (stats.Count < maxUniqueWords)
                {
                    ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(lookup, span, out bool exists);
                    if (exists)
                    {
                        if (dist < entry.MinDist)
                            entry.MinDist = dist;
                        entry.Count++;
                    }
                    else
                    {
                        entry = (dist, 1);
                    }
                }
                else
                {
                    ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef(lookup, span);
                    if (!Unsafe.IsNullRef(ref entry))
                    {
                        if (dist < entry.MinDist)
                            entry.MinDist = dist;
                        entry.Count++;
                    }
                }
            }
        }

        if (stats.Count == 0) return [];

        List<DocumentWordEntry> result = [with(capacity: stats.Count)];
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLetterFast(char ch) =>
        ch <= 0x7F ? char.IsAsciiLetter(ch) : char.IsLetter(ch);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWordStart(char ch, bool allowHyphen) =>
        ch <= 0x7F
            ? char.IsAsciiLetter(ch) || ch == '_' || (allowHyphen && ch == '@')
            : char.IsLetter(ch);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWordPart(char ch, bool allowHyphen) =>
        ch <= 0x7F
            ? char.IsAsciiLetterOrDigit(ch) || ch == '_' || (allowHyphen && ch == '-')
            : char.IsLetterOrDigit(ch);
}
