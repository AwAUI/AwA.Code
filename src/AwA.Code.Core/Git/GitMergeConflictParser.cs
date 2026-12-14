using System.Text;

namespace AwA.Code.Core.Git;

/// <summary>
/// Pure, reflection-free parser and resolver for standard 2-way
/// (<c>&lt;&lt;&lt;&lt;&lt;&lt;&lt;</c>/<c>=======</c>/<c>&gt;&gt;&gt;&gt;&gt;&gt;&gt;</c>)
/// and 3-way diff3 (<c>|||||||</c>) Git merge conflict markers.
/// Preserves exact line endings (<c>\n</c> or <c>\r\n</c>) and trailing-newline presence with zero line corruption.
/// </summary>
public static class GitMergeConflictParser
{
    private const string StartMarker = "<<<<<<<";
    private const string BaseMarker = "|||||||";
    private const string SeparatorMarker = "=======";
    private const string EndMarker = ">>>>>>>";

    private readonly record struct LineSegment(string Content, string LineEnding);

    private readonly record struct ParsedConflictInternal(
        GitMergeConflictBlock Block,
        int StartIndex,
        int? BaseSeparatorIndex,
        int SeparatorIndex,
        int EndIndex);

    /// <summary>
    /// Parses all complete 2-way and 3-way (diff3) conflict blocks from <paramref name="text"/>
    /// with 1-based line numbers.
    /// </summary>
    public static IReadOnlyList<GitMergeConflictBlock> ParseConflicts(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || !text.Contains(StartMarker, StringComparison.Ordinal))
            return Array.Empty<GitMergeConflictBlock>();

        var lines = SplitLinesPreservingEndings(text);
        var parsed = ParseInternal(lines);
        if (parsed.Count == 0)
            return Array.Empty<GitMergeConflictBlock>();

        var result = new GitMergeConflictBlock[parsed.Count];
        for (int i = 0; i < parsed.Count; i++)
            result[i] = parsed[i].Block;

        return result;
    }

    /// <summary>
    /// Resolves a single conflict block identified by 0-based <paramref name="conflictIndex"/>
    /// without altering other conflicts or surrounding lines.
    /// </summary>
    public static string ResolveConflict(
        string text,
        int conflictIndex,
        GitConflictResolutionKind resolution)
    {
        ArgumentNullException.ThrowIfNull(text);

        var lines = SplitLinesPreservingEndings(text);
        var parsed = ParseInternal(lines);
        if (conflictIndex < 0 || conflictIndex >= parsed.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(conflictIndex),
                conflictIndex,
                $"Conflict index {conflictIndex} is out of range (found {parsed.Count} conflict blocks).");
        }

        return ApplyResolutions(lines, [parsed[conflictIndex]], resolution);
    }

    /// <summary>
    /// Resolves every conflict block in <paramref name="text"/> using <paramref name="resolution"/>.
    /// Returns <paramref name="text"/> unchanged when no conflict blocks exist.
    /// </summary>
    public static string ResolveAllConflicts(
        string text,
        GitConflictResolutionKind resolution)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || !text.Contains(StartMarker, StringComparison.Ordinal))
            return text;

        var lines = SplitLinesPreservingEndings(text);
        var parsed = ParseInternal(lines);
        if (parsed.Count == 0)
            return text;

        return ApplyResolutions(lines, parsed, resolution);
    }

    private static List<LineSegment> SplitLinesPreservingEndings(string text)
    {
        var lines = new List<LineSegment>();
        int pos = 0;
        while (pos < text.Length)
        {
            int newlineIdx = text.IndexOfAny(['\r', '\n'], pos);
            if (newlineIdx < 0)
            {
                lines.Add(new LineSegment(text[pos..], string.Empty));
                break;
            }

            string content = text.Substring(pos, newlineIdx - pos);
            string ending;
            if (text[newlineIdx] == '\r' && newlineIdx + 1 < text.Length && text[newlineIdx + 1] == '\n')
            {
                ending = "\r\n";
                pos = newlineIdx + 2;
            }
            else if (text[newlineIdx] == '\r')
            {
                ending = "\r";
                pos = newlineIdx + 1;
            }
            else
            {
                ending = "\n";
                pos = newlineIdx + 1;
            }

            lines.Add(new LineSegment(content, ending));
        }

        return lines;
    }

    private static List<ParsedConflictInternal> ParseInternal(List<LineSegment> lines)
    {
        var blocks = new List<ParsedConflictInternal>();

        int state = 0; // 0 = outside, 1 = in current, 2 = in base, 3 = in incoming
        int startIndex = -1;
        int? baseIndex = null;
        int separatorIndex = -1;
        string currentLabel = string.Empty;

        for (int i = 0; i < lines.Count; i++)
        {
            var content = lines[i].Content;

            if (IsStartMarker(content, out var parsedCurrentLabel))
            {
                startIndex = i;
                baseIndex = null;
                separatorIndex = -1;
                currentLabel = parsedCurrentLabel;
                state = 1;
                continue;
            }

            if (state == 1)
            {
                if (IsBaseMarker(content))
                {
                    baseIndex = i;
                    state = 2;
                    continue;
                }

                if (IsSeparatorMarker(content))
                {
                    separatorIndex = i;
                    state = 3;
                    continue;
                }
            }
            else if (state == 2)
            {
                if (IsSeparatorMarker(content))
                {
                    separatorIndex = i;
                    state = 3;
                    continue;
                }
            }
            else if (state == 3)
            {
                if (IsEndMarker(content, out var incomingLabel))
                {
                    int currentEndExclusive = baseIndex ?? separatorIndex;
                    string currentContent = JoinSectionContent(lines, startIndex + 1, currentEndExclusive - 1);
                    string? baseContent = baseIndex.HasValue
                        ? JoinSectionContent(lines, baseIndex.Value + 1, separatorIndex - 1)
                        : null;
                    string incomingContent = JoinSectionContent(lines, separatorIndex + 1, i - 1);

                    var block = new GitMergeConflictBlock(
                        Index: blocks.Count,
                        StartLine: startIndex + 1,
                        SeparatorLine: separatorIndex + 1,
                        EndLine: i + 1,
                        BaseSeparatorLine: baseIndex.HasValue ? baseIndex.Value + 1 : null,
                        CurrentLabel: currentLabel,
                        IncomingLabel: incomingLabel,
                        CurrentContent: currentContent,
                        IncomingContent: incomingContent,
                        BaseContent: baseContent);

                    blocks.Add(new ParsedConflictInternal(
                        Block: block,
                        StartIndex: startIndex,
                        BaseSeparatorIndex: baseIndex,
                        SeparatorIndex: separatorIndex,
                        EndIndex: i));

                    state = 0;
                    startIndex = -1;
                    baseIndex = null;
                    separatorIndex = -1;
                    currentLabel = string.Empty;
                }
            }
        }

        return blocks;
    }

    private static string ApplyResolutions(
        List<LineSegment> lines,
        IReadOnlyList<ParsedConflictInternal> targets,
        GitConflictResolutionKind resolution)
    {
        var sb = new StringBuilder();
        int cursor = 0;

        for (int t = 0; t < targets.Count; t++)
        {
            var target = targets[t];

            for (int i = cursor; i < target.StartIndex; i++)
            {
                sb.Append(lines[i].Content);
                sb.Append(lines[i].LineEnding);
            }

            AppendResolvedSection(sb, lines, target, resolution);
            cursor = target.EndIndex + 1;
        }

        for (int i = cursor; i < lines.Count; i++)
        {
            sb.Append(lines[i].Content);
            sb.Append(lines[i].LineEnding);
        }

        return sb.ToString();
    }

    private static void AppendResolvedSection(
        StringBuilder sb,
        List<LineSegment> lines,
        ParsedConflictInternal target,
        GitConflictResolutionKind resolution)
    {
        int currentStart = target.StartIndex + 1;
        int currentEnd = (target.BaseSeparatorIndex ?? target.SeparatorIndex) - 1;
        int incomingStart = target.SeparatorIndex + 1;
        int incomingEnd = target.EndIndex - 1;
        string endLineEnding = lines[target.EndIndex].LineEnding;

        var kept = new List<LineSegment>();

        switch (resolution)
        {
            case GitConflictResolutionKind.AcceptCurrent:
                for (int i = currentStart; i <= currentEnd; i++)
                    kept.Add(lines[i]);
                break;

            case GitConflictResolutionKind.AcceptIncoming:
                for (int i = incomingStart; i <= incomingEnd; i++)
                    kept.Add(lines[i]);
                break;

            case GitConflictResolutionKind.AcceptBoth:
                for (int i = currentStart; i <= currentEnd; i++)
                    kept.Add(lines[i]);
                for (int i = incomingStart; i <= incomingEnd; i++)
                    kept.Add(lines[i]);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(resolution), resolution, "Unsupported merge conflict resolution kind.");
        }

        if (kept.Count == 0)
            return;

        for (int i = 0; i < kept.Count - 1; i++)
        {
            sb.Append(kept[i].Content);
            sb.Append(kept[i].LineEnding);
        }

        // Preserve the exact line ending of the closing `>>>>>>>` marker to avoid trailing-newline drift.
        sb.Append(kept[^1].Content);
        sb.Append(endLineEnding);
    }

    private static string JoinSectionContent(List<LineSegment> lines, int startInclusive, int endInclusive)
    {
        if (startInclusive > endInclusive)
            return string.Empty;

        if (startInclusive == endInclusive)
            return lines[startInclusive].Content;

        var sb = new StringBuilder();
        for (int i = startInclusive; i < endInclusive; i++)
        {
            sb.Append(lines[i].Content);
            sb.Append(lines[i].LineEnding);
        }
        sb.Append(lines[endInclusive].Content);
        return sb.ToString();
    }

    private static bool IsStartMarker(string content, out string label)
    {
        if (content.StartsWith(StartMarker, StringComparison.Ordinal) &&
            (content.Length == StartMarker.Length || content[StartMarker.Length] == ' '))
        {
            label = content.Length > StartMarker.Length ? content[StartMarker.Length..].Trim() : string.Empty;
            return true;
        }

        label = string.Empty;
        return false;
    }

    private static bool IsBaseMarker(string content) =>
        content.StartsWith(BaseMarker, StringComparison.Ordinal) &&
        (content.Length == BaseMarker.Length || content[BaseMarker.Length] == ' ');

    private static bool IsSeparatorMarker(string content)
    {
        if (!content.StartsWith(SeparatorMarker, StringComparison.Ordinal))
            return false;

        for (int i = SeparatorMarker.Length; i < content.Length; i++)
        {
            if (!char.IsWhiteSpace(content[i]))
                return false;
        }

        return true;
    }

    private static bool IsEndMarker(string content, out string label)
    {
        if (content.StartsWith(EndMarker, StringComparison.Ordinal) &&
            (content.Length == EndMarker.Length || content[EndMarker.Length] == ' '))
        {
            label = content.Length > EndMarker.Length ? content[EndMarker.Length..].Trim() : string.Empty;
            return true;
        }

        label = string.Empty;
        return false;
    }
}
