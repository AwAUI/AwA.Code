using System.Globalization;

namespace AwA.Code.Core.Git;

/// <summary>
/// Pure, reflection-free parser for unified diff <c>-U0</c> hunk headers
/// (<c>@@ -oldStart[,oldCount] +newStart[,newCount] @@</c>) into 1-based editor gutter line changes.
/// </summary>
public static class GitDiffHunkParser
{
    /// <summary>
    /// Parses unified diff text (typically produced by <c>git diff -U0 --no-color --no-ext-diff</c>)
    /// into ordered 1-based inclusive <see cref="GitLineChange"/> entries.
    /// </summary>
    public static IReadOnlyList<GitLineChange> ParseUnifiedDiff(string unifiedDiffText)
    {
        if (string.IsNullOrEmpty(unifiedDiffText))
            return Array.Empty<GitLineChange>();

        var changes = new List<GitLineChange>();
        var span = unifiedDiffText.AsSpan();
        int pos = 0;

        while (pos < span.Length)
        {
            int lineEnd = span[pos..].IndexOfAny('\r', '\n');
            ReadOnlySpan<char> line;
            if (lineEnd < 0)
            {
                line = span[pos..];
                pos = span.Length;
            }
            else
            {
                line = span.Slice(pos, lineEnd);
                pos += lineEnd;
                if (pos < span.Length && span[pos] == '\r')
                    pos++;
                if (pos < span.Length && span[pos] == '\n')
                    pos++;
            }

            if (TryParseHunkHeader(line, out var change))
                changes.Add(change);
        }

        return changes;
    }

    /// <summary>
    /// Parses a single unified diff hunk header line (<c>@@ -oldStart[,oldCount] +newStart[,newCount] @@</c>).
    /// </summary>
    public static bool TryParseHunkHeader(ReadOnlySpan<char> line, out GitLineChange change)
    {
        change = default!;
        if (!line.StartsWith("@@ -", StringComparison.Ordinal))
            return false;

        int closing = line[4..].IndexOf(" @@", StringComparison.Ordinal);
        if (closing < 0)
            return false;

        var rangeSegment = line.Slice(4, closing).Trim();
        int spaceIndex = rangeSegment.IndexOf(' ');
        if (spaceIndex <= 0 || spaceIndex + 2 >= rangeSegment.Length)
            return false;

        var oldPart = rangeSegment[..spaceIndex];
        var newPart = rangeSegment[(spaceIndex + 1)..].TrimStart();
        if (!newPart.StartsWith("+", StringComparison.Ordinal))
            return false;

        if (!TryParseRange(oldPart, out _, out int oldCount))
            return false;
        if (!TryParseRange(newPart[1..], out int newStart, out int newCount))
            return false;

        if (oldCount == 0 && newCount > 0)
        {
            int start = Math.Max(1, newStart);
            change = new GitLineChange(start, start + newCount - 1, GitLineChangeKind.Added);
            return true;
        }

        if (oldCount > 0 && newCount == 0)
        {
            int anchor = Math.Max(1, newStart);
            change = new GitLineChange(anchor, anchor, GitLineChangeKind.Deleted);
            return true;
        }

        if (oldCount > 0 && newCount > 0)
        {
            int start = Math.Max(1, newStart);
            change = new GitLineChange(start, start + newCount - 1, GitLineChangeKind.Modified);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Counts logical text lines in <paramref name="text"/> matching Git's unified-diff line count
    /// (empty text yields 0; trailing newline does not add an extra blank line).
    /// </summary>
    public static int CountTextLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        int lines = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                lines++;
        }

        if (text[^1] != '\n')
            lines++;

        return lines;
    }

    /// <summary>
    /// Builds a single <see cref="GitLineChangeKind.Added"/> gutter range covering lines <c>1..lineCount</c>
    /// (or an empty list when <paramref name="lineCount"/> is 0 or negative).
    /// </summary>
    public static IReadOnlyList<GitLineChange> CreateAddedRange(int lineCount)
    {
        if (lineCount <= 0)
            return Array.Empty<GitLineChange>();

        return [new GitLineChange(1, lineCount, GitLineChangeKind.Added)];
    }

    private static bool TryParseRange(ReadOnlySpan<char> part, out int start, out int count)
    {
        start = 0;
        count = 1;

        int comma = part.IndexOf(',');
        if (comma < 0)
        {
            return int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) && start >= 0;
        }

        var startSpan = part[..comma];
        var countSpan = part[(comma + 1)..];
        return int.TryParse(startSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) &&
               start >= 0 &&
               int.TryParse(countSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out count) &&
               count >= 0;
    }
}
