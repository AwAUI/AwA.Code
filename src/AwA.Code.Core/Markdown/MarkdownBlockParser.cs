using System.Text;

namespace AwA.Code.Core.Markdown;

/// <summary>
/// Column alignment parsed from a GFM pipe-table delimiter row.
/// </summary>
public enum MarkdownTableColumnAlignment
{
    None = 0,
    Left = 1,
    Center = 2,
    Right = 3,
}

/// <summary>
/// Closed immutable AST base node for Markdown inline content (C# 15 closed hierarchy).
/// </summary>
public closed record class MarkdownInline;

public sealed record class MarkdownTextInline(string Text) : MarkdownInline;

public sealed record class MarkdownCodeInline(string Code) : MarkdownInline;

public sealed record class MarkdownStrongInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record class MarkdownEmphasisInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record class MarkdownStrikethroughInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;

public sealed record class MarkdownLinkInline(IReadOnlyList<MarkdownInline> Label, string Url) : MarkdownInline;

public sealed record class MarkdownImageInline(string Alt, string Url) : MarkdownInline;

/// <summary>
/// A single unordered, ordered, or GFM task list item with optional nested sublists.
/// </summary>
public sealed record MarkdownListItem(
    IReadOnlyList<MarkdownInline> Inlines,
    bool? TaskChecked,
    int SourceLine)
{
    public IReadOnlyList<MarkdownListBlock> Children { get; init; } = [];
}

/// <summary>
/// Closed immutable AST base node for Markdown block content with 1-based source line coordinates
/// (C# 15 closed hierarchy).
/// </summary>
public closed record class MarkdownBlock(int SourceStartLine, int SourceEndLine);

public sealed record class MarkdownHeadingBlock(
    int Level,
    string PlainText,
    string Slug,
    IReadOnlyList<MarkdownInline> Inlines,
    int SourceStartLine,
    int SourceEndLine) : MarkdownBlock(SourceStartLine, SourceEndLine);

public sealed record class MarkdownParagraphBlock(
    IReadOnlyList<MarkdownInline> Inlines,
    int SourceStartLine,
    int SourceEndLine) : MarkdownBlock(SourceStartLine, SourceEndLine);

public sealed record class MarkdownCodeBlock(
    string Language,
    string Code,
    int SourceStartLine,
    int SourceEndLine) : MarkdownBlock(SourceStartLine, SourceEndLine);

public sealed record class MarkdownQuoteBlock(
    string? AlertKind,
    IReadOnlyList<MarkdownBlock> Children,
    int SourceStartLine,
    int SourceEndLine) : MarkdownBlock(SourceStartLine, SourceEndLine);

public sealed record class MarkdownListBlock(
    bool Ordered,
    int StartNumber,
    IReadOnlyList<MarkdownListItem> Items,
    int SourceStartLine,
    int SourceEndLine) : MarkdownBlock(SourceStartLine, SourceEndLine);

public sealed record class MarkdownTableBlock(
    IReadOnlyList<MarkdownTableColumnAlignment> Alignments,
    IReadOnlyList<IReadOnlyList<MarkdownInline>> Headers,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MarkdownInline>>> Rows,
    int SourceStartLine,
    int SourceEndLine) : MarkdownBlock(SourceStartLine, SourceEndLine);

public sealed record class MarkdownHorizontalRuleBlock(
    int SourceStartLine,
    int SourceEndLine) : MarkdownBlock(SourceStartLine, SourceEndLine);

/// <summary>
/// Immutable root AST returned by <see cref="MarkdownBlockParser.Parse"/>.
/// </summary>
public sealed record MarkdownDocumentAst(
    IReadOnlyList<MarkdownBlock> Blocks,
    IReadOnlyList<MarkdownHeadingBlock> Headings)
{
    public static readonly MarkdownDocumentAst Empty = new([], []);
}

/// <summary>
/// Reflection-free, AOT-safe, linear-time CommonMark + GFM block and inline Markdown parser.
/// Never throws on malformed or unclosed Markdown syntax and tracks 1-based source lines on every block.
/// </summary>
public static class MarkdownBlockParser
{
    private const int MaxBlockRecursionDepth = 16;
    private const int MaxInlineRecursionDepth = 8;

    private readonly record struct SourceLine(string Text, int LineNumber);

    private struct InlineScanHints
    {
        public int NoBacktickAfter;
        public int NoTripleStarAfter;
        public int NoTripleUnderscoreAfter;
        public int NoDoubleStarAfter;
        public int NoDoubleUnderscoreAfter;
        public int NoDoubleTildeAfter;
        public int NoSingleStarAfter;
        public int NoSingleUnderscoreAfter;
        public int NoBracketCloseAfter;

        public static InlineScanHints Create() => new()
        {
            NoBacktickAfter = int.MaxValue,
            NoTripleStarAfter = int.MaxValue,
            NoTripleUnderscoreAfter = int.MaxValue,
            NoDoubleStarAfter = int.MaxValue,
            NoDoubleUnderscoreAfter = int.MaxValue,
            NoDoubleTildeAfter = int.MaxValue,
            NoSingleStarAfter = int.MaxValue,
            NoSingleUnderscoreAfter = int.MaxValue,
            NoBracketCloseAfter = int.MaxValue,
        };
    }

    public static MarkdownDocumentAst Parse(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
            return MarkdownDocumentAst.Empty;

        var rawLines = SplitLines(markdown);
        if (rawLines.Count == 0)
            return MarkdownDocumentAst.Empty;

        int startIndex = SkipYamlFrontmatter(rawLines);
        var headings = new List<MarkdownHeadingBlock>();
        var usedSlugs = new HashSet<string>(StringComparer.Ordinal);
        var blocks = ParseBlocks(rawLines, startIndex, rawLines.Count, headings, usedSlugs, depth: 0);
        return new MarkdownDocumentAst(blocks, headings);
    }

    public static IReadOnlyList<MarkdownInline> ParseInlines(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var hints = InlineScanHints.Create();
        return ParseInlinesCore(text, 0, text.Length, allowLinks: true, depth: 0, ref hints);
    }

    public static string ExtractPlainText(IReadOnlyList<MarkdownInline> inlines)
    {
        if (inlines is null || inlines.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        AppendPlainText(inlines, sb);
        return sb.ToString();
    }

    public static string CreateSlug(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "section";

        var lower = text.Trim().ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        bool prevDash = false;

        for (int i = 0; i < lower.Length; i++)
        {
            char c = lower[i];
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(c);
                prevDash = false;
            }
            else if (char.IsWhiteSpace(c) || c == '-')
            {
                if (sb.Length > 0 && !prevDash)
                {
                    sb.Append('-');
                    prevDash = true;
                }
            }
        }

        while (sb.Length > 0 && sb[^1] == '-')
            sb.Length--;

        return sb.Length > 0 ? sb.ToString() : "section";
    }

    private static List<SourceLine> SplitLines(string markdown)
    {
        var result = new List<SourceLine>();
        int lineNumber = 1;
        int start = 0;
        int len = markdown.Length;

        for (int i = 0; i < len; i++)
        {
            char c = markdown[i];
            if (c == '\r' || c == '\n')
            {
                result.Add(new SourceLine(markdown.Substring(start, i - start), lineNumber++));
                if (c == '\r' && i + 1 < len && markdown[i + 1] == '\n')
                    i++;
                start = i + 1;
            }
        }

        if (start <= len)
        {
            if (start < len || result.Count == 0)
                result.Add(new SourceLine(markdown[start..], lineNumber));
        }

        if (result.Count > 0 && result[0].Text.Length > 0 && result[0].Text[0] == '\uFEFF')
            result[0] = result[0] with { Text = result[0].Text[1..] };

        return result;
    }

    private static int SkipYamlFrontmatter(List<SourceLine> lines)
    {
        if (lines.Count < 2)
            return 0;

        var first = lines[0].Text.TrimEnd(' ', '\t');
        if (!string.Equals(first, "---", StringComparison.Ordinal))
            return 0;

        bool sawYamlLikeLine = false;
        for (int i = 1; i < lines.Count; i++)
        {
            var raw = lines[i].Text;
            var trimmedEnd = raw.TrimEnd(' ', '\t');

            if (string.Equals(trimmedEnd, "---", StringComparison.Ordinal) ||
                string.Equals(trimmedEnd, "...", StringComparison.Ordinal))
            {
                if (i == 1 || sawYamlLikeLine)
                    return i + 1;
                return 0;
            }

            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                // Avoid misclassifying `---\n\n# Heading\n---` as YAML frontmatter.
                if (!sawYamlLikeLine)
                    return 0;
                continue;
            }

            if (trimmed.StartsWith("# ", StringComparison.Ordinal) ||
                trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                if (!sawYamlLikeLine)
                    return 0;
            }

            if (LooksLikeYamlLine(trimmed))
                sawYamlLikeLine = true;
        }

        return 0;
    }

    private static bool LooksLikeYamlLine(string trimmed)
    {
        if (trimmed.StartsWith('#') || trimmed.StartsWith("- ", StringComparison.Ordinal))
            return true;

        int colonIdx = trimmed.IndexOf(':');
        if (colonIdx <= 0)
            return false;

        for (int i = 0; i < colonIdx; i++)
        {
            char c = trimmed[i];
            if (!(char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ' '))
                return false;
        }

        return colonIdx + 1 == trimmed.Length || char.IsWhiteSpace(trimmed[colonIdx + 1]);
    }

    private static List<MarkdownBlock> ParseBlocks(
        List<SourceLine> lines,
        int startIndex,
        int endIndex,
        List<MarkdownHeadingBlock> headings,
        HashSet<string> usedSlugs,
        int depth)
    {
        var blocks = new List<MarkdownBlock>();
        int i = startIndex;

        while (i < endIndex)
        {
            var line = lines[i];
            if (IsBlank(line.Text))
            {
                i++;
                continue;
            }

            // 1. Fenced code block (``` or ~~~)
            if (TryMatchFenceOpen(line.Text, out char fenceChar, out int fenceLen, out int fenceIndent, out string language))
            {
                int blockStartLine = line.LineNumber;
                int blockEndLine = line.LineNumber;
                var codeSb = new StringBuilder();
                i++;
                bool hasCodeLines = false;

                while (i < endIndex)
                {
                    blockEndLine = lines[i].LineNumber;
                    if (IsMatchingFenceClose(lines[i].Text, fenceChar, fenceLen))
                    {
                        i++;
                        break;
                    }

                    if (hasCodeLines)
                        codeSb.Append('\n');
                    codeSb.Append(StripLeadingIndent(lines[i].Text, fenceIndent));
                    hasCodeLines = true;
                    i++;
                }

                blocks.Add(new MarkdownCodeBlock(language, codeSb.ToString(), blockStartLine, blockEndLine));
                continue;
            }

            // 2. ATX Heading (# .. ######)
            if (TryMatchAtxHeading(line.Text, out int level, out string headingRaw))
            {
                var inlines = ParseInlines(headingRaw);
                var plainText = ExtractPlainText(inlines).Trim();
                var slug = AllocateUniqueSlug(plainText, usedSlugs);
                var heading = new MarkdownHeadingBlock(level, plainText, slug, inlines, line.LineNumber, line.LineNumber);
                blocks.Add(heading);
                headings.Add(heading);
                i++;
                continue;
            }

            // 3. Horizontal Rule (---, ***, ___)
            if (IsHorizontalRule(line.Text))
            {
                blocks.Add(new MarkdownHorizontalRuleBlock(line.LineNumber, line.LineNumber));
                i++;
                continue;
            }

            // 4. Blockquote & GitHub Callout Alerts
            if (TryStripBlockquotePrefix(line.Text, out _))
            {
                var quote = ParseBlockquote(lines, ref i, endIndex, headings, usedSlugs, depth);
                blocks.Add(quote);
                continue;
            }

            // 5. GFM Pipe Table
            if (i + 1 < endIndex && TryParseTable(lines, ref i, endIndex, out var tableBlock))
            {
                blocks.Add(tableBlock);
                continue;
            }

            // 6. Unordered / Ordered / Task List
            if (TryMatchListMarker(line.Text, out _, out _, out _, out _, out _))
            {
                var listBlock = ParseList(lines, ref i, endIndex, baseIndent: null, depth: depth);
                blocks.Add(listBlock);
                continue;
            }

            // 7. Paragraph (coalesce contiguous lines until another block starts)
            int paraStartLine = line.LineNumber;
            int paraEndLine = line.LineNumber;
            var paraSb = new StringBuilder();
            paraSb.Append(line.Text.Trim());
            i++;

            while (i < endIndex)
            {
                var next = lines[i];
                if (IsBlank(next.Text) || StartsAnotherBlock(lines, i, endIndex))
                    break;

                paraSb.Append(' ');
                paraSb.Append(next.Text.Trim());
                paraEndLine = next.LineNumber;
                i++;
            }

            blocks.Add(new MarkdownParagraphBlock(ParseInlines(paraSb.ToString()), paraStartLine, paraEndLine));
        }

        return blocks;
    }

    private static bool StartsAnotherBlock(List<SourceLine> lines, int index, int endIndex)
    {
        var text = lines[index].Text;
        if (TryMatchFenceOpen(text, out _, out _, out _, out _)) return true;
        if (TryMatchAtxHeading(text, out _, out _)) return true;
        if (IsHorizontalRule(text)) return true;
        if (TryStripBlockquotePrefix(text, out _)) return true;
        if (TryMatchListMarker(text, out _, out _, out _, out _, out _)) return true;
        if (index + 1 < endIndex && LooksLikeTableHeaderAndDelimiter(lines[index].Text, lines[index + 1].Text)) return true;
        return false;
    }

    private static MarkdownQuoteBlock ParseBlockquote(
        List<SourceLine> lines,
        ref int index,
        int endIndex,
        List<MarkdownHeadingBlock> headings,
        HashSet<string> usedSlugs,
        int depth)
    {
        int startLine = lines[index].LineNumber;
        int endLine = startLine;
        var innerLines = new List<SourceLine>();

        while (index < endIndex && TryStripBlockquotePrefix(lines[index].Text, out string stripped))
        {
            endLine = lines[index].LineNumber;
            innerLines.Add(new SourceLine(stripped, lines[index].LineNumber));
            index++;
        }

        string? alertKind = null;
        int innerStart = 0;

        if (innerLines.Count > 0 && TryMatchGitHubAlert(innerLines[0].Text, out var detectedKind, out var trailingText))
        {
            alertKind = detectedKind;
            if (!string.IsNullOrWhiteSpace(trailingText))
                innerLines[0] = innerLines[0] with { Text = trailingText };
            else
                innerStart = 1;
        }

        IReadOnlyList<MarkdownBlock> children;
        if (depth >= MaxBlockRecursionDepth)
        {
            var fallback = new List<MarkdownBlock>();
            var sb = new StringBuilder();
            for (int k = innerStart; k < innerLines.Count; k++)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(innerLines[k].Text.Trim());
            }
            if (sb.Length > 0)
                fallback.Add(new MarkdownParagraphBlock(ParseInlines(sb.ToString()), startLine, endLine));
            children = fallback;
        }
        else
        {
            children = ParseBlocks(innerLines, innerStart, innerLines.Count, headings, usedSlugs, depth + 1);
        }

        return new MarkdownQuoteBlock(alertKind, children, startLine, endLine);
    }

    private static bool TryMatchGitHubAlert(string lineText, out string alertKind, out string trailingText)
    {
        alertKind = string.Empty;
        trailingText = string.Empty;

        var trimmed = lineText.Trim();
        if (trimmed.Length < 6 || trimmed[0] != '[' || trimmed[1] != '!')
            return false;

        int close = trimmed.IndexOf(']', 2);
        if (close <= 2)
            return false;

        var token = trimmed[2..close].Trim();
        var normalized = token.ToUpperInvariant() switch
        {
            "NOTE" => "NOTE",
            "TIP" => "TIP",
            "IMPORTANT" => "IMPORTANT",
            "WARNING" => "WARNING",
            "CAUTION" => "CAUTION",
            _ => null,
        };

        if (normalized is null)
            return false;

        alertKind = normalized;
        trailingText = close + 1 < trimmed.Length ? trimmed[(close + 1)..].Trim() : string.Empty;
        return true;
    }

    private static MarkdownListBlock ParseList(
        List<SourceLine> lines,
        ref int index,
        int endIndex,
        int? baseIndent,
        int depth)
    {
        TryMatchListMarker(
            lines[index].Text,
            out int firstIndent,
            out bool isOrdered,
            out int startNumber,
            out bool? firstTask,
            out string firstContent);

        int effectiveIndent = baseIndent ?? firstIndent;
        int listStartLine = lines[index].LineNumber;
        int listEndLine = listStartLine;
        var items = new List<MarkdownListItem>();

        while (index < endIndex)
        {
            int savedIndex = index;
            while (index < endIndex && IsBlank(lines[index].Text))
                index++;

            if (index >= endIndex)
            {
                index = savedIndex;
                break;
            }

            if (IsHorizontalRule(lines[index].Text) ||
                !TryMatchListMarker(
                    lines[index].Text,
                    out int itemIndent,
                    out bool itemOrdered,
                    out _,
                    out bool? taskChecked,
                    out string itemContent))
            {
                index = savedIndex;
                break;
            }

            // A less-indented marker closes this nested list; a deeper marker belongs to the parent item's sublist loop.
            if (itemIndent < effectiveIndent)
            {
                index = savedIndex;
                break;
            }

            // Different list kind at the same indent starts a separate list block.
            if (itemIndent == effectiveIndent && itemOrdered != isOrdered && items.Count > 0)
            {
                index = savedIndex;
                break;
            }

            int itemStartLine = lines[index].LineNumber;
            listEndLine = itemStartLine;
            var contentSb = new StringBuilder(itemContent.Trim());
            var nestedLists = new List<MarkdownListBlock>();
            index++;

            while (index < endIndex)
            {
                int lookahead = index;
                bool crossedBlank = false;
                while (lookahead < endIndex && IsBlank(lines[lookahead].Text))
                {
                    crossedBlank = true;
                    lookahead++;
                }

                if (lookahead >= endIndex)
                    break;

                var candidate = lines[lookahead].Text;
                int candidateIndent = MeasureIndent(candidate);

                // Nested sublist indented deeper than this item
                if (candidateIndent > effectiveIndent &&
                    !IsHorizontalRule(candidate) &&
                    TryMatchListMarker(candidate, out _, out _, out _, out _, out _))
                {
                    index = lookahead;
                    if (depth < MaxBlockRecursionDepth)
                    {
                        var subList = ParseList(lines, ref index, endIndex, candidateIndent, depth + 1);
                        nestedLists.Add(subList);
                        listEndLine = Math.Max(listEndLine, subList.SourceEndLine);
                    }
                    else
                    {
                        if (contentSb.Length > 0) contentSb.Append(' ');
                        contentSb.Append(candidate.Trim());
                        listEndLine = Math.Max(listEndLine, lines[index].LineNumber);
                        index++;
                    }
                    continue;
                }

                // Continuation prose line for the current list item (without crossing a blank line)
                if (!crossedBlank &&
                    !TryMatchListMarker(candidate, out _, out _, out _, out _, out _) &&
                    !TryMatchFenceOpen(candidate, out _, out _, out _, out _) &&
                    !TryMatchAtxHeading(candidate, out _, out _) &&
                    !IsHorizontalRule(candidate) &&
                    !TryStripBlockquotePrefix(candidate, out _))
                {
                    if (candidateIndent >= effectiveIndent + 2 || (candidateIndent > 0 && nestedLists.Count == 0))
                    {
                        if (contentSb.Length > 0) contentSb.Append(' ');
                        contentSb.Append(candidate.Trim());
                        listEndLine = Math.Max(listEndLine, lines[lookahead].LineNumber);
                        index = lookahead + 1;
                        continue;
                    }
                }

                break;
            }

            var item = new MarkdownListItem(
                ParseInlines(contentSb.ToString()),
                taskChecked,
                itemStartLine)
            {
                Children = nestedLists,
            };
            items.Add(item);
        }

        if (items.Count == 0)
        {
            items.Add(new MarkdownListItem(ParseInlines(firstContent.Trim()), firstTask, listStartLine));
            index = Math.Min(endIndex, index + 1);
        }

        return new MarkdownListBlock(isOrdered, isOrdered ? startNumber : 1, items, listStartLine, listEndLine);
    }

    private static bool TryParseTable(
        List<SourceLine> lines,
        ref int index,
        int endIndex,
        out MarkdownTableBlock tableBlock)
    {
        tableBlock = null!;
        if (index + 1 >= endIndex)
            return false;

        var headerLine = lines[index].Text;
        var delimiterLine = lines[index + 1].Text;
        if (!TryParseTableHeaderAndDelimiter(headerLine, delimiterLine, out var rawHeaders, out var alignments))
            return false;

        int startLine = lines[index].LineNumber;
        int endLine = lines[index + 1].LineNumber;
        int colCount = alignments.Count;

        var headers = new List<IReadOnlyList<MarkdownInline>>(colCount);
        for (int c = 0; c < colCount; c++)
            headers.Add(ParseInlines(rawHeaders[c]));

        var rows = new List<IReadOnlyList<IReadOnlyList<MarkdownInline>>>();
        int i = index + 2;

        while (i < endIndex)
        {
            var text = lines[i].Text;
            if (IsBlank(text) ||
                TryMatchFenceOpen(text, out _, out _, out _, out _) ||
                TryMatchAtxHeading(text, out _, out _) ||
                IsHorizontalRule(text) ||
                TryStripBlockquotePrefix(text, out _) ||
                !text.Contains('|'))
            {
                break;
            }

            var rawCells = SplitTableRowCells(text);
            if (rawCells.Count == 0)
                break;

            var row = new List<IReadOnlyList<MarkdownInline>>(colCount);
            for (int c = 0; c < colCount; c++)
            {
                var cellText = c < rawCells.Count ? rawCells[c] : string.Empty;
                row.Add(ParseInlines(cellText));
            }

            rows.Add(row);
            endLine = lines[i].LineNumber;
            i++;
        }

        index = i;
        tableBlock = new MarkdownTableBlock(alignments, headers, rows, startLine, endLine);
        return true;
    }

    private static bool LooksLikeTableHeaderAndDelimiter(string headerLine, string delimiterLine) =>
        TryParseTableHeaderAndDelimiter(headerLine, delimiterLine, out _, out _);

    private static bool TryParseTableHeaderAndDelimiter(
        string headerLine,
        string delimiterLine,
        out List<string> headers,
        out List<MarkdownTableColumnAlignment> alignments)
    {
        headers = [];
        alignments = [];

        if (!headerLine.Contains('|') || !delimiterLine.Contains('|'))
            return false;

        var rawDelims = SplitTableRowCells(delimiterLine);
        if (rawDelims.Count == 0)
            return false;

        var parsedAlignments = new List<MarkdownTableColumnAlignment>(rawDelims.Count);
        for (int i = 0; i < rawDelims.Count; i++)
        {
            if (!TryParseTableAlignmentCell(rawDelims[i], out var alignment))
                return false;
            parsedAlignments.Add(alignment);
        }

        var rawHeaders = SplitTableRowCells(headerLine);
        if (rawHeaders.Count != parsedAlignments.Count)
            return false;

        headers = rawHeaders;
        alignments = parsedAlignments;
        return true;
    }

    private static bool TryParseTableAlignmentCell(string cell, out MarkdownTableColumnAlignment alignment)
    {
        alignment = MarkdownTableColumnAlignment.None;
        var s = cell.Trim();
        if (s.Length == 0)
            return false;

        bool leftColon = s[0] == ':';
        bool rightColon = s.Length > 1 && s[^1] == ':';
        int dashStart = leftColon ? 1 : 0;
        int dashEnd = rightColon ? s.Length - 1 : s.Length;
        if (dashEnd <= dashStart)
            return false;

        for (int i = dashStart; i < dashEnd; i++)
        {
            if (s[i] != '-')
                return false;
        }

        alignment = (leftColon, rightColon) switch
        {
            (true, true) => MarkdownTableColumnAlignment.Center,
            (true, false) => MarkdownTableColumnAlignment.Left,
            (false, true) => MarkdownTableColumnAlignment.Right,
            _ => MarkdownTableColumnAlignment.None,
        };
        return true;
    }

    private static List<string> SplitTableRowCells(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0)
            return [];

        int start = 0;
        int end = trimmed.Length;
        if (trimmed[start] == '|')
            start++;
        if (end > start && trimmed[end - 1] == '|' && !IsEscaped(trimmed, end - 1))
            end--;

        var cells = new List<string>();
        var current = new StringBuilder();
        int inBackticks = 0;

        for (int i = start; i < end; i++)
        {
            char c = trimmed[i];
            if (c == '\\' && i + 1 < end && trimmed[i + 1] == '|' && inBackticks == 0)
            {
                current.Append('|');
                i++;
                continue;
            }

            if (c == '`')
            {
                int tickStart = i;
                while (i < end && trimmed[i] == '`')
                    i++;
                int tickLen = i - tickStart;
                current.Append(trimmed, tickStart, tickLen);
                if (inBackticks == 0)
                    inBackticks = tickLen;
                else if (inBackticks == tickLen)
                    inBackticks = 0;
                i--;
                continue;
            }

            if (c == '|' && inBackticks == 0)
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static bool TryMatchFenceOpen(
        string line,
        out char fenceChar,
        out int fenceLength,
        out int leadingIndent,
        out string language)
    {
        fenceChar = default;
        fenceLength = 0;
        leadingIndent = 0;
        language = string.Empty;

        int pos = SkipUpToThreeSpaces(line, out int spaces);
        if (pos >= line.Length)
            return false;

        char ch = line[pos];
        if (ch != '`' && ch != '~')
            return false;

        int runStart = pos;
        while (pos < line.Length && line[pos] == ch)
            pos++;

        int runLen = pos - runStart;
        if (runLen < 3)
            return false;

        var info = line[pos..].Trim();
        if (ch == '`' && info.Contains('`'))
            return false;

        fenceChar = ch;
        fenceLength = runLen;
        leadingIndent = spaces;
        if (info.Length > 0)
        {
            int ws = 0;
            while (ws < info.Length && !char.IsWhiteSpace(info[ws]))
                ws++;
            language = info[..ws];
        }
        return true;
    }

    private static bool IsMatchingFenceClose(string line, char fenceChar, int minLength)
    {
        int pos = SkipUpToThreeSpaces(line, out _);
        if (pos >= line.Length || line[pos] != fenceChar)
            return false;

        int runStart = pos;
        while (pos < line.Length && line[pos] == fenceChar)
            pos++;

        if (pos - runStart < minLength)
            return false;

        while (pos < line.Length)
        {
            if (line[pos] != ' ' && line[pos] != '\t')
                return false;
            pos++;
        }

        return true;
    }

    private static bool TryMatchAtxHeading(string line, out int level, out string content)
    {
        level = 0;
        content = string.Empty;

        int pos = SkipUpToThreeSpaces(line, out _);
        if (pos >= line.Length || line[pos] != '#')
            return false;

        int hashStart = pos;
        while (pos < line.Length && line[pos] == '#' && pos - hashStart < 7)
            pos++;

        int count = pos - hashStart;
        if (count is < 1 or > 6)
            return false;

        if (pos < line.Length && line[pos] != ' ' && line[pos] != '\t')
            return false;

        var rest = line[pos..].Trim();
        // Strip optional CommonMark closing `#` sequence preceded by whitespace.
        int end = rest.Length;
        while (end > 0 && rest[end - 1] == '#')
            end--;
        if (end < rest.Length && (end == 0 || rest[end - 1] == ' ' || rest[end - 1] == '\t'))
            rest = rest[..end].TrimEnd();

        level = count;
        content = rest;
        return true;
    }

    private static bool IsHorizontalRule(string line)
    {
        int pos = SkipUpToThreeSpaces(line, out _);
        if (pos >= line.Length)
            return false;

        char marker = line[pos];
        if (marker is not ('-' or '*' or '_'))
            return false;

        int count = 0;
        for (int i = pos; i < line.Length; i++)
        {
            char c = line[i];
            if (c == marker)
                count++;
            else if (c is not (' ' or '\t'))
                return false;
        }

        return count >= 3;
    }

    private static bool TryStripBlockquotePrefix(string line, out string stripped)
    {
        stripped = string.Empty;
        int pos = SkipUpToThreeSpaces(line, out _);
        if (pos >= line.Length || line[pos] != '>')
            return false;

        pos++;
        if (pos < line.Length && (line[pos] == ' ' || line[pos] == '\t'))
            pos++;

        stripped = line[pos..];
        return true;
    }

    private static bool TryMatchListMarker(
        string line,
        out int indent,
        out bool ordered,
        out int startNumber,
        out bool? taskChecked,
        out string content)
    {
        indent = 0;
        ordered = false;
        startNumber = 1;
        taskChecked = null;
        content = string.Empty;

        int pos = 0;
        while (pos < line.Length)
        {
            if (line[pos] == ' ')
            {
                indent++;
                pos++;
            }
            else if (line[pos] == '\t')
            {
                indent += 4;
                pos++;
            }
            else
            {
                break;
            }
        }

        if (pos >= line.Length)
            return false;

        char ch = line[pos];
        if (ch is '-' or '*' or '+')
        {
            if (pos + 1 < line.Length && line[pos + 1] is not (' ' or '\t'))
                return false;

            ordered = false;
            int contentStart = pos + 1;
            if (contentStart < line.Length && line[contentStart] is ' ' or '\t')
                contentStart++;

            var rest = line[contentStart..];
            ExtractTaskCheckbox(rest, out taskChecked, out content);
            return true;
        }

        if (char.IsAsciiDigit(ch))
        {
            int digitStart = pos;
            while (pos < line.Length && char.IsAsciiDigit(line[pos]) && pos - digitStart < 9)
                pos++;

            if (pos >= line.Length || (line[pos] != '.' && line[pos] != ')'))
                return false;

            int delimPos = pos;
            if (delimPos + 1 < line.Length && line[delimPos + 1] is not (' ' or '\t'))
                return false;

            if (!int.TryParse(line.AsSpan(digitStart, delimPos - digitStart), out int parsedNum) || parsedNum < 0)
                parsedNum = 1;

            ordered = true;
            startNumber = parsedNum;
            int contentStart = delimPos + 1;
            if (contentStart < line.Length && line[contentStart] is ' ' or '\t')
                contentStart++;

            var rest = line[contentStart..];
            ExtractTaskCheckbox(rest, out taskChecked, out content);
            return true;
        }

        return false;
    }

    private static void ExtractTaskCheckbox(string rawContent, out bool? taskChecked, out string remaining)
    {
        taskChecked = null;
        remaining = rawContent;

        int offset = 0;
        while (offset < rawContent.Length && (rawContent[offset] == ' ' || rawContent[offset] == '\t'))
            offset++;

        if (offset + 3 <= rawContent.Length &&
            rawContent[offset] == '[' &&
            rawContent[offset + 2] == ']' &&
            (offset + 3 == rawContent.Length || rawContent[offset + 3] is ' ' or '\t'))
        {
            char state = rawContent[offset + 1];
            if (state == ' ')
            {
                taskChecked = false;
                remaining = offset + 3 < rawContent.Length ? rawContent[(offset + 4)..] : string.Empty;
            }
            else if (state is 'x' or 'X')
            {
                taskChecked = true;
                remaining = offset + 3 < rawContent.Length ? rawContent[(offset + 4)..] : string.Empty;
            }
        }
    }

    private static List<MarkdownInline> ParseInlinesCore(
        string text,
        int start,
        int end,
        bool allowLinks,
        int depth,
        ref InlineScanHints hints)
    {
        var result = new List<MarkdownInline>();
        if (start >= end)
            return result;

        if (depth >= MaxInlineRecursionDepth)
        {
            result.Add(new MarkdownTextInline(text[start..end]));
            return result;
        }

        var plain = new StringBuilder();
        int i = start;

        void FlushPlain()
        {
            if (plain.Length == 0)
                return;
            result.Add(new MarkdownTextInline(plain.ToString()));
            plain.Clear();
        }

        while (i < end)
        {
            char c = text[i];

            // 1. Backslash escape
            if (c == '\\' && i + 1 < end && IsEscapableAsciiPunctuation(text[i + 1]))
            {
                plain.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // 2. Inline code span (`...` or ``...``)
            if (c == '`')
            {
                int tickStart = i;
                while (i < end && text[i] == '`')
                    i++;
                int tickLen = i - tickStart;

                if (i < hints.NoBacktickAfter &&
                    TryFindClosingBackticks(text, i, end, tickLen, out int closeStart, out int closeEnd))
                {
                    FlushPlain();
                    var code = text[i..closeStart];
                    if (code.Length >= 2 && code[0] == ' ' && code[^1] == ' ' && !IsAllSpaces(code))
                        code = code[1..^1];
                    result.Add(new MarkdownCodeInline(code));
                    i = closeEnd;
                    continue;
                }

                if (tickLen == 1)
                    hints.NoBacktickAfter = Math.Min(hints.NoBacktickAfter, i);

                plain.Append(text, tickStart, tickLen);
                continue;
            }

            // 3. Image ![alt](url)
            if (c == '!' && i + 1 < end && text[i + 1] == '[')
            {
                if (i + 1 < hints.NoBracketCloseAfter &&
                    TryParseLinkOrImage(text, i + 1, end, out int labelStart, out int labelEnd, out string url, out int afterLink))
                {
                    FlushPlain();
                    var alt = text[labelStart..labelEnd].Trim();
                    result.Add(new MarkdownImageInline(alt, url));
                    i = afterLink;
                    continue;
                }

                plain.Append('!');
                i++;
                continue;
            }

            // 4. Link [label](url)
            if (c == '[' && allowLinks)
            {
                if (i < hints.NoBracketCloseAfter &&
                    TryParseLinkOrImage(text, i, end, out int labelStart, out int labelEnd, out string url, out int afterLink))
                {
                    FlushPlain();
                    var childHints = InlineScanHints.Create();
                    var labelInlines = ParseInlinesCore(text, labelStart, labelEnd, allowLinks: false, depth + 1, ref childHints);
                    result.Add(new MarkdownLinkInline(labelInlines, url));
                    i = afterLink;
                    continue;
                }

                if (text.IndexOf(']', i + 1, end - (i + 1)) < 0)
                    hints.NoBracketCloseAfter = Math.Min(hints.NoBracketCloseAfter, i);

                plain.Append('[');
                i++;
                continue;
            }

            // 5. Triple emphasis+strong (***...*** or ___...___)
            if ((c == '*' || c == '_') && i + 2 < end && text[i + 1] == c && text[i + 2] == c)
            {
                bool validOpen = c == '*' || IsValidUnderscoreOpen(text, i, start);
                int noClose = c == '*' ? hints.NoTripleStarAfter : hints.NoTripleUnderscoreAfter;

                if (validOpen && i + 3 < noClose &&
                    TryFindClosingTripleDelimiter(text, i + 3, end, c, out int closeIdx))
                {
                    if (closeIdx > i + 3)
                    {
                        FlushPlain();
                        var childHints = InlineScanHints.Create();
                        var inner = ParseInlinesCore(text, i + 3, closeIdx, allowLinks, depth + 1, ref childHints);
                        result.Add(new MarkdownStrongInline([new MarkdownEmphasisInline(inner)]));
                        i = closeIdx + 3;
                        continue;
                    }
                }
                else if (validOpen && i + 3 < noClose)
                {
                    if (c == '*') hints.NoTripleStarAfter = Math.Min(hints.NoTripleStarAfter, i + 3);
                    else hints.NoTripleUnderscoreAfter = Math.Min(hints.NoTripleUnderscoreAfter, i + 3);
                }
            }

            // 6. Strong (**...** or __...__)
            if ((c == '*' || c == '_') && i + 1 < end && text[i + 1] == c)
            {
                bool validOpen = c == '*' || IsValidUnderscoreOpen(text, i, start);
                int noClose = c == '*' ? hints.NoDoubleStarAfter : hints.NoDoubleUnderscoreAfter;

                if (validOpen && i + 2 < noClose &&
                    TryFindClosingDoubleDelimiter(text, i + 2, end, c, out int closeIdx))
                {
                    if (closeIdx > i + 2)
                    {
                        FlushPlain();
                        var childHints = InlineScanHints.Create();
                        var inner = ParseInlinesCore(text, i + 2, closeIdx, allowLinks, depth + 1, ref childHints);
                        result.Add(new MarkdownStrongInline(inner));
                        i = closeIdx + 2;
                        continue;
                    }
                }
                else if (validOpen && i + 2 < noClose)
                {
                    if (c == '*') hints.NoDoubleStarAfter = Math.Min(hints.NoDoubleStarAfter, i + 2);
                    else hints.NoDoubleUnderscoreAfter = Math.Min(hints.NoDoubleUnderscoreAfter, i + 2);
                }

                plain.Append(c);
                plain.Append(c);
                i += 2;
                continue;
            }

            // 7. Strikethrough (~~...~~)
            if (c == '~' && i + 1 < end && text[i + 1] == '~')
            {
                if (i + 2 < hints.NoDoubleTildeAfter &&
                    TryFindClosingDoubleDelimiter(text, i + 2, end, '~', out int closeIdx))
                {
                    if (closeIdx > i + 2)
                    {
                        FlushPlain();
                        var childHints = InlineScanHints.Create();
                        var inner = ParseInlinesCore(text, i + 2, closeIdx, allowLinks, depth + 1, ref childHints);
                        result.Add(new MarkdownStrikethroughInline(inner));
                        i = closeIdx + 2;
                        continue;
                    }
                }
                else if (i + 2 < hints.NoDoubleTildeAfter)
                {
                    hints.NoDoubleTildeAfter = Math.Min(hints.NoDoubleTildeAfter, i + 2);
                }

                plain.Append("~~");
                i += 2;
                continue;
            }

            // 8. Emphasis (*...* or _..._)
            if (c == '*' || c == '_')
            {
                bool validOpen = (c == '*' || IsValidUnderscoreOpen(text, i, start)) &&
                                 i + 1 < end && !char.IsWhiteSpace(text[i + 1]);
                int noClose = c == '*' ? hints.NoSingleStarAfter : hints.NoSingleUnderscoreAfter;

                if (validOpen && i + 1 < noClose &&
                    TryFindClosingSingleDelimiter(text, i + 1, end, c, out int closeIdx))
                {
                    if (closeIdx > i + 1)
                    {
                        FlushPlain();
                        var childHints = InlineScanHints.Create();
                        var inner = ParseInlinesCore(text, i + 1, closeIdx, allowLinks, depth + 1, ref childHints);
                        result.Add(new MarkdownEmphasisInline(inner));
                        i = closeIdx + 1;
                        continue;
                    }
                }
                else if (validOpen && i + 1 < noClose)
                {
                    if (c == '*') hints.NoSingleStarAfter = Math.Min(hints.NoSingleStarAfter, i + 1);
                    else hints.NoSingleUnderscoreAfter = Math.Min(hints.NoSingleUnderscoreAfter, i + 1);
                }
            }

            plain.Append(c);
            i++;
        }

        FlushPlain();
        return result;
    }

    private static bool TryFindClosingBackticks(
        string text,
        int searchStart,
        int end,
        int expectedLen,
        out int closeStart,
        out int closeEnd)
    {
        closeStart = -1;
        closeEnd = -1;
        int i = searchStart;

        while (i < end)
        {
            if (text[i] == '`')
            {
                int runStart = i;
                while (i < end && text[i] == '`')
                    i++;
                if (i - runStart == expectedLen)
                {
                    closeStart = runStart;
                    closeEnd = i;
                    return true;
                }
                continue;
            }
            i++;
        }

        return false;
    }

    private static bool TryParseLinkOrImage(
        string text,
        int openBracketIndex,
        int end,
        out int labelStart,
        out int labelEnd,
        out string url,
        out int afterIndex)
    {
        labelStart = openBracketIndex + 1;
        labelEnd = -1;
        url = string.Empty;
        afterIndex = -1;

        int depth = 1;
        int i = openBracketIndex + 1;
        while (i < end)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < end)
            {
                i += 2;
                continue;
            }

            if (c == '`')
            {
                int tickStart = i;
                while (i < end && text[i] == '`') i++;
                int tickLen = i - tickStart;
                if (TryFindClosingBackticks(text, i, end, tickLen, out _, out int tickCloseEnd))
                    i = tickCloseEnd;
                continue;
            }

            if (c == '[')
            {
                depth++;
            }
            else if (c == ']')
            {
                depth--;
                if (depth == 0)
                {
                    labelEnd = i;
                    break;
                }
            }

            i++;
        }

        if (labelEnd < 0 || labelEnd + 1 >= end || text[labelEnd + 1] != '(')
            return false;

        int urlStart = labelEnd + 2;
        int parenDepth = 1;
        int j = urlStart;
        bool inAngleUrl = j < end && text[j] == '<';
        if (inAngleUrl)
            j++;

        while (j < end)
        {
            char c = text[j];
            if (c == '\\' && j + 1 < end)
            {
                j += 2;
                continue;
            }

            if (inAngleUrl)
            {
                if (c == '>')
                    inAngleUrl = false;
                j++;
                continue;
            }

            if (c == '(')
            {
                parenDepth++;
            }
            else if (c == ')')
            {
                parenDepth--;
                if (parenDepth == 0)
                {
                    var rawDest = text[urlStart..j].Trim();
                    url = ExtractDestinationUrl(rawDest);
                    afterIndex = j + 1;
                    return true;
                }
            }

            j++;
        }

        return false;
    }

    private static string ExtractDestinationUrl(string rawDestination)
    {
        if (rawDestination.Length == 0)
            return string.Empty;

        if (rawDestination[0] == '<')
        {
            int gt = rawDestination.IndexOf('>');
            if (gt > 0)
                return rawDestination[1..gt].Trim();
        }

        // Strip optional title after whitespace (e.g. `./arch.md "Architecture"`).
        int ws = -1;
        for (int i = 0; i < rawDestination.Length; i++)
        {
            if (char.IsWhiteSpace(rawDestination[i]))
            {
                ws = i;
                break;
            }
        }

        return ws >= 0 ? rawDestination[..ws].Trim() : rawDestination;
    }

    private static bool TryFindClosingTripleDelimiter(string text, int searchStart, int end, char marker, out int closeIndex)
    {
        closeIndex = -1;
        int i = searchStart;

        while (i + 2 < end)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < end)
            {
                i += 2;
                continue;
            }

            if (c == '`')
            {
                int tickStart = i;
                while (i < end && text[i] == '`') i++;
                int tickLen = i - tickStart;
                if (TryFindClosingBackticks(text, i, end, tickLen, out _, out int tickCloseEnd))
                    i = tickCloseEnd;
                continue;
            }

            if (c == marker && text[i + 1] == marker && text[i + 2] == marker)
            {
                if (marker == '*' || IsValidUnderscoreClose(text, i + 2, end))
                {
                    closeIndex = i;
                    return true;
                }
            }

            i++;
        }

        return false;
    }

    private static bool TryFindClosingDoubleDelimiter(string text, int searchStart, int end, char marker, out int closeIndex)
    {
        closeIndex = -1;
        int i = searchStart;

        while (i + 1 < end)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < end)
            {
                i += 2;
                continue;
            }

            if (c == '`')
            {
                int tickStart = i;
                while (i < end && text[i] == '`') i++;
                int tickLen = i - tickStart;
                if (TryFindClosingBackticks(text, i, end, tickLen, out _, out int tickCloseEnd))
                    i = tickCloseEnd;
                continue;
            }

            if (c == marker && text[i + 1] == marker)
            {
                // Prefer aligning closing `**` to the end of a `***` run so `**bold *italic***` parses cleanly.
                if (i + 2 < end && text[i + 2] == marker)
                {
                    i++;
                    continue;
                }

                if (marker != '_' || IsValidUnderscoreClose(text, i + 1, end))
                {
                    closeIndex = i;
                    return true;
                }
            }

            i++;
        }

        return false;
    }

    private static bool TryFindClosingSingleDelimiter(string text, int searchStart, int end, char marker, out int closeIndex)
    {
        closeIndex = -1;
        int i = searchStart;

        while (i < end)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < end)
            {
                i += 2;
                continue;
            }

            if (c == '`')
            {
                int tickStart = i;
                while (i < end && text[i] == '`') i++;
                int tickLen = i - tickStart;
                if (TryFindClosingBackticks(text, i, end, tickLen, out _, out int tickCloseEnd))
                    i = tickCloseEnd;
                continue;
            }

            // Skip double delimiter runs (e.g. `**` inside `*...**bold**...*`).
            if (c == marker && i + 1 < end && text[i + 1] == marker)
            {
                i += 2;
                continue;
            }

            if (c == marker && i > searchStart && !char.IsWhiteSpace(text[i - 1]))
            {
                if (marker != '_' || IsValidUnderscoreClose(text, i, end))
                {
                    closeIndex = i;
                    return true;
                }
            }

            i++;
        }

        return false;
    }

    private static bool IsValidUnderscoreOpen(string text, int index, int start) =>
        index <= start || !char.IsLetterOrDigit(text[index - 1]);

    private static bool IsValidUnderscoreClose(string text, int lastMarkerIndex, int end) =>
        lastMarkerIndex + 1 >= end || !char.IsLetterOrDigit(text[lastMarkerIndex + 1]);

    private static string AllocateUniqueSlug(string plainText, HashSet<string> usedSlugs)
    {
        var baseSlug = CreateSlug(plainText);
        if (usedSlugs.Add(baseSlug))
            return baseSlug;

        int suffix = 1;
        while (true)
        {
            var candidate = $"{baseSlug}-{suffix}";
            if (usedSlugs.Add(candidate))
                return candidate;
            suffix++;
        }
    }

    private static void AppendPlainText(IReadOnlyList<MarkdownInline> inlines, StringBuilder sb)
    {
        for (int i = 0; i < inlines.Count; i++)
        {
            switch (inlines[i])
            {
                case MarkdownTextInline t:
                    sb.Append(t.Text);
                    break;
                case MarkdownCodeInline c:
                    sb.Append(c.Code);
                    break;
                case MarkdownStrongInline s:
                    AppendPlainText(s.Children, sb);
                    break;
                case MarkdownEmphasisInline e:
                    AppendPlainText(e.Children, sb);
                    break;
                case MarkdownStrikethroughInline st:
                    AppendPlainText(st.Children, sb);
                    break;
                case MarkdownLinkInline link:
                    AppendPlainText(link.Label, sb);
                    break;
                case MarkdownImageInline img:
                    sb.Append(img.Alt);
                    break;
            }
        }
    }

    private static bool IsBlank(string line)
    {
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] is not (' ' or '\t'))
                return false;
        }
        return true;
    }

    private static bool IsAllSpaces(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != ' ')
                return false;
        }
        return true;
    }

    private static int SkipUpToThreeSpaces(string line, out int spaces)
    {
        spaces = 0;
        int i = 0;
        while (i < line.Length && i < 3 && line[i] == ' ')
        {
            spaces++;
            i++;
        }
        return i;
    }

    private static int MeasureIndent(string line)
    {
        int indent = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == ' ') indent++;
            else if (line[i] == '\t') indent += 4;
            else break;
        }
        return indent;
    }

    private static string StripLeadingIndent(string line, int maxSpaces)
    {
        if (maxSpaces <= 0 || line.Length == 0)
            return line;

        int i = 0;
        while (i < line.Length && i < maxSpaces && line[i] == ' ')
            i++;
        return i == 0 ? line : line[i..];
    }

    private static bool IsEscaped(string text, int index)
    {
        int backslashes = 0;
        for (int i = index - 1; i >= 0 && text[i] == '\\'; i--)
            backslashes++;
        return (backslashes & 1) == 1;
    }

    private static bool IsEscapableAsciiPunctuation(char c) =>
        c is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or '#' or '+' or '-' or '.' or '!' or '|' or '~';
}
