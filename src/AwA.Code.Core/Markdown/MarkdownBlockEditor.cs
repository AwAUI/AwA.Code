using System.Text;

namespace AwA.Code.Core.Markdown;

/// <summary>
/// Extracted 1-based inclusive source line slice for inline block-level Markdown editing.
/// </summary>
public readonly record struct MarkdownEditableRegion(
    int StartLine,
    int EndLine,
    string SourceSlice,
    string Eol);

/// <summary>
/// Exact 1-based line/column replacement operation suitable for <c>EditorDocumentEdit</c>.
/// </summary>
public readonly record struct MarkdownBlockEditReplacement(
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn,
    string ReplacementText,
    bool HasChange,
    int NewEndLine);

/// <summary>
/// Pure, reflection-free, AOT-safe source line slicing and replacement helpers for
/// block-level Live Markdown editing (expanding only the selected minimal region to raw Markdown).
/// </summary>
public static class MarkdownBlockEditor
{
    public static string DetectEol(string? documentText) =>
        !string.IsNullOrEmpty(documentText) && documentText.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : "\n";

    public static int CountLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 1;

        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                lines++;
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
            }
            else if (c == '\n')
            {
                lines++;
            }
        }
        return lines;
    }

    public static MarkdownEditableRegion ExtractRegion(string? documentText, int startLine, int endLine)
    {
        var text = documentText ?? string.Empty;
        var eol = DetectEol(text);
        var lines = SplitLines(text);
        int lineCount = Math.Max(1, lines.Count);
        int clampedStart = Math.Clamp(startLine, 1, lineCount);
        int clampedEnd = Math.Clamp(Math.Max(clampedStart, endLine), clampedStart, lineCount);

        var sb = new StringBuilder();
        for (int i = clampedStart - 1; i <= clampedEnd - 1; i++)
        {
            if (i > clampedStart - 1)
                sb.Append('\n');
            sb.Append(lines[i]);
        }

        return new MarkdownEditableRegion(clampedStart, clampedEnd, sb.ToString(), eol);
    }

    public static MarkdownBlockEditReplacement ComputeLineRangeReplacement(
        string? documentText,
        int startLine,
        int endLine,
        string? editedSlice)
    {
        var text = documentText ?? string.Empty;
        var eol = DetectEol(text);
        var lines = SplitLines(text);
        int lineCount = Math.Max(1, lines.Count);
        int clampedStart = Math.Clamp(startLine, 1, lineCount);
        int clampedEnd = Math.Clamp(Math.Max(clampedStart, endLine), clampedStart, lineCount);

        var lfEdited = NormalizeToLf(editedSlice ?? string.Empty);
        var targetText = eol == "\r\n"
            ? lfEdited.Replace("\n", "\r\n", StringComparison.Ordinal)
            : lfEdited;

        var currentSb = new StringBuilder();
        for (int i = clampedStart - 1; i <= clampedEnd - 1; i++)
        {
            if (i > clampedStart - 1)
                currentSb.Append(eol);
            currentSb.Append(lines[i]);
        }

        int endCol = lines[clampedEnd - 1].Length + 1;
        int newLineCount = CountLines(lfEdited);
        int newEndLine = clampedStart + newLineCount - 1;
        bool hasChange = !string.Equals(currentSb.ToString(), targetText, StringComparison.Ordinal);

        return new MarkdownBlockEditReplacement(
            StartLine: clampedStart,
            StartColumn: 1,
            EndLine: clampedEnd,
            EndColumn: endCol,
            ReplacementText: targetText,
            HasChange: hasChange,
            NewEndLine: newEndLine);
    }

    public static MarkdownBlockEditReplacement ComputeTaskCheckboxToggle(string? documentText, int lineNumber)
    {
        var text = documentText ?? string.Empty;
        var lines = SplitLines(text);
        if (lineNumber < 1 || lineNumber > lines.Count)
            return new MarkdownBlockEditReplacement(1, 1, 1, 1, string.Empty, HasChange: false, NewEndLine: 1);

        var line = lines[lineNumber - 1];
        int i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t' || line[i] == '>'))
            i++;

        // Match unordered marker (`-`, `*`, `+`) or ordered marker (`1.`, `1)`).
        if (i < line.Length && (line[i] is '-' or '*' or '+'))
        {
            i++;
        }
        else if (i < line.Length && char.IsAsciiDigit(line[i]))
        {
            while (i < line.Length && char.IsAsciiDigit(line[i]))
                i++;
            if (i < line.Length && (line[i] is '.' or ')'))
                i++;
            else
                return new MarkdownBlockEditReplacement(lineNumber, 1, lineNumber, 1, string.Empty, HasChange: false, NewEndLine: lineNumber);
        }
        else
        {
            return new MarkdownBlockEditReplacement(lineNumber, 1, lineNumber, 1, string.Empty, HasChange: false, NewEndLine: lineNumber);
        }

        if (i >= line.Length || (line[i] != ' ' && line[i] != '\t'))
            return new MarkdownBlockEditReplacement(lineNumber, 1, lineNumber, 1, string.Empty, HasChange: false, NewEndLine: lineNumber);

        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
            i++;

        if (i + 2 >= line.Length || line[i] != '[' || line[i + 2] != ']')
            return new MarkdownBlockEditReplacement(lineNumber, 1, lineNumber, 1, string.Empty, HasChange: false, NewEndLine: lineNumber);

        char stateChar = line[i + 1];
        string replacement;
        if (stateChar == ' ')
            replacement = "x";
        else if (stateChar is 'x' or 'X')
            replacement = " ";
        else
            return new MarkdownBlockEditReplacement(lineNumber, 1, lineNumber, 1, string.Empty, HasChange: false, NewEndLine: lineNumber);

        int col = i + 2; // 1-based column of the character inside `[ ]`
        return new MarkdownBlockEditReplacement(
            StartLine: lineNumber,
            StartColumn: col,
            EndLine: lineNumber,
            EndColumn: col + 1,
            ReplacementText: replacement,
            HasChange: true,
            NewEndLine: lineNumber);
    }

    public static (MarkdownBlockEditReplacement Replacement, int NewBlockStartLine, int NewBlockEndLine) ComputeAppendBlock(
        string? documentText,
        string initialBlockText = "")
    {
        var text = documentText ?? string.Empty;
        var eol = DetectEol(text);
        var lfBlock = NormalizeToLf(initialBlockText ?? string.Empty);
        var blockText = eol == "\r\n"
            ? lfBlock.Replace("\n", "\r\n", StringComparison.Ordinal)
            : lfBlock;

        if (text.Length == 0)
        {
            int newLines = CountLines(lfBlock);
            var rep = new MarkdownBlockEditReplacement(1, 1, 1, 1, blockText, HasChange: blockText.Length > 0, NewEndLine: newLines);
            return (rep, 1, newLines);
        }

        var lines = SplitLines(text);
        int lastLine = lines.Count;
        int lastCol = lines[lastLine - 1].Length + 1;

        string prefix;
        int addedLeadingLines;
        if (lines[lastLine - 1].Length == 0)
        {
            if (lastLine >= 2 && lines[lastLine - 2].Length == 0)
            {
                prefix = string.Empty;
                addedLeadingLines = 0;
            }
            else
            {
                prefix = eol;
                addedLeadingLines = 1;
            }
        }
        else
        {
            prefix = eol + eol;
            addedLeadingLines = 2;
        }

        int blockStart = lastLine + addedLeadingLines;
        int blockEnd = blockStart + CountLines(lfBlock) - 1;
        var fullReplacement = prefix + blockText;
        var edit = new MarkdownBlockEditReplacement(
            StartLine: lastLine,
            StartColumn: lastCol,
            EndLine: lastLine,
            EndColumn: lastCol,
            ReplacementText: fullReplacement,
            HasChange: fullReplacement.Length > 0,
            NewEndLine: blockEnd);
        return (edit, blockStart, blockEnd);
    }

    public static string ApplyReplacement(string? documentText, MarkdownBlockEditReplacement replacement)
    {
        var text = documentText ?? string.Empty;
        if (!replacement.HasChange)
            return text;

        int startOffset = GetOffset(text, replacement.StartLine, replacement.StartColumn);
        int endOffset = GetOffset(text, replacement.EndLine, replacement.EndColumn);
        if (endOffset < startOffset)
            endOffset = startOffset;

        return string.Concat(text.AsSpan(0, startOffset), replacement.ReplacementText, text.AsSpan(endOffset));
    }

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                lines.Add(text.Substring(start, i - start));
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                start = i + 1;
            }
            else if (c == '\n')
            {
                lines.Add(text.Substring(start, i - start));
                start = i + 1;
            }
        }
        lines.Add(text.Substring(start));
        return lines;
    }

    private static string NormalizeToLf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static int GetOffset(string text, int lineNumber, int column)
    {
        int currentLine = 1;
        int lineStart = 0;
        int i = 0;
        while (i < text.Length && currentLine < lineNumber)
        {
            char c = text[i++];
            if (c == '\r')
            {
                if (i < text.Length && text[i] == '\n')
                    i++;
                currentLine++;
                lineStart = i;
            }
            else if (c == '\n')
            {
                currentLine++;
                lineStart = i;
            }
        }

        int lineEnd = lineStart;
        while (lineEnd < text.Length && text[lineEnd] != '\r' && text[lineEnd] != '\n')
            lineEnd++;

        int colOffset = Math.Clamp(column - 1, 0, lineEnd - lineStart);
        return lineStart + colOffset;
    }
}
