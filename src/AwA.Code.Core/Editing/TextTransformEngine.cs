using System.Buffers;
using System.Text;

namespace AwA.Code.Core.Editing;

/// <summary>Built-in text and line transformation operations matching VS Code editor actions.</summary>
public enum TextTransformKind
{
    SortLinesAscending,
    SortLinesDescending,
    DeleteDuplicateLines,
    ReverseLines,
    JoinLines,
    TrimTrailingWhitespace,
    TransformToUppercase,
    TransformToLowercase,
    TransformToTitleCase,
    TransformToSnakeCase,
    TransformToCamelCase,
}

/// <summary>Result of applying a <see cref="TextTransformKind"/> transformation.</summary>
public readonly record struct TextTransformResult(string Text, bool Changed);

/// <summary>
/// Pure, zero-reflection, span-based text and line transformation engine supporting selections,
/// whole documents, and 1-based line ranges.
/// </summary>
public static class TextTransformEngine
{
    private static readonly SearchValues<char> s_lineBreakChars = SearchValues.Create('\r', '\n');
    private static readonly SearchValues<char> s_horizontalWhitespace = SearchValues.Create(' ', '\t');

    private readonly record struct LineSegment(int Start, int Length, int EolLength);

    /// <summary>
    /// Applies <paramref name="kind"/> to <paramref name="input"/> (either a selection or an entire document),
    /// preserving original EOL style and trailing newline presence for line-oriented transforms.
    /// </summary>
    public static TextTransformResult TransformText(string input, TextTransformKind kind)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.Length == 0)
        {
            return new TextTransformResult(input, false);
        }

        return kind switch
        {
            TextTransformKind.SortLinesAscending => SortLines(input, descending: false),
            TextTransformKind.SortLinesDescending => SortLines(input, descending: true),
            TextTransformKind.DeleteDuplicateLines => DeleteDuplicateLines(input),
            TextTransformKind.ReverseLines => ReverseLines(input),
            TextTransformKind.JoinLines => JoinLines(input),
            TextTransformKind.TrimTrailingWhitespace => TrimTrailingWhitespace(input),
            TextTransformKind.TransformToUppercase => TransformCase(input, upper: true),
            TextTransformKind.TransformToLowercase => TransformCase(input, upper: false),
            TextTransformKind.TransformToTitleCase => TransformToTitleCase(input),
            TextTransformKind.TransformToSnakeCase => TransformIdentifierCase(input, toSnakeCase: true),
            TextTransformKind.TransformToCamelCase => TransformIdentifierCase(input, toSnakeCase: false),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported text transform kind."),
        };
    }

    /// <summary>
    /// Applies <paramref name="kind"/> to the inclusive 1-based line range [<paramref name="startLine1Based"/>, <paramref name="endLine1Based"/>]
    /// of <paramref name="fullDocumentText"/> and returns the updated full document text.
    /// </summary>
    public static TextTransformResult TransformLineRange(
        string fullDocumentText,
        int startLine1Based,
        int endLine1Based,
        TextTransformKind kind)
    {
        ArgumentNullException.ThrowIfNull(fullDocumentText);

        if (fullDocumentText.Length == 0)
        {
            return new TextTransformResult(fullDocumentText, false);
        }

        var segments = SplitAllDocumentLines(fullDocumentText);
        if (segments.Count == 0)
        {
            return new TextTransformResult(fullDocumentText, false);
        }

        if (startLine1Based > endLine1Based)
        {
            (startLine1Based, endLine1Based) = (endLine1Based, startLine1Based);
        }

        var startIndex = Math.Clamp(startLine1Based, 1, segments.Count) - 1;
        var endIndex = Math.Clamp(endLine1Based, 1, segments.Count) - 1;

        var sliceStart = segments[startIndex].Start;
        var endSegment = segments[endIndex];

        // When the requested range reaches the phantom trailing empty line caused by EOF newline,
        // include the preceding line's EOL so TransformText preserves the trailing newline rather
        // than sorting an empty line to the top.
        var sliceEnd = endSegment.Start + endSegment.Length;
        var sliceLength = sliceEnd - sliceStart;
        if (sliceLength <= 0)
        {
            return new TextTransformResult(fullDocumentText, false);
        }

        var slice = fullDocumentText.Substring(sliceStart, sliceLength);
        var transformed = TransformText(slice, kind);
        if (!transformed.Changed)
        {
            return new TextTransformResult(fullDocumentText, false);
        }

        var result = string.Create(
            sliceStart + transformed.Text.Length + (fullDocumentText.Length - sliceEnd),
            (fullDocumentText, sliceStart, sliceEnd, replacement: transformed.Text),
            static (dest, state) =>
            {
                state.fullDocumentText.AsSpan(0, state.sliceStart).CopyTo(dest);
                state.replacement.AsSpan().CopyTo(dest[state.sliceStart..]);
                state.fullDocumentText.AsSpan(state.sliceEnd).CopyTo(dest[(state.sliceStart + state.replacement.Length)..]);
            });

        return new TextTransformResult(result, true);
    }

    private static TextTransformResult SortLines(string input, bool descending)
    {
        var (lines, eol, hadTrailingNewline) = SplitLogicalLines(input);
        if (lines.Count <= 1)
        {
            return new TextTransformResult(input, false);
        }

        var sorted = new List<string>(lines);
        sorted.Sort(descending ? CompareLinesDescending : CompareLinesAscending);

        var anyMoved = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!string.Equals(lines[i], sorted[i], StringComparison.Ordinal))
            {
                anyMoved = true;
                break;
            }
        }

        if (!anyMoved)
        {
            return new TextTransformResult(input, false);
        }

        var output = JoinLogicalLines(sorted, eol, hadTrailingNewline, input.Length);
        return new TextTransformResult(output, !string.Equals(output, input, StringComparison.Ordinal));
    }

    private static int CompareLinesAscending(string x, string y)
    {
        var cmp = StringComparer.OrdinalIgnoreCase.Compare(x, y);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(x, y);
    }

    private static int CompareLinesDescending(string x, string y) => CompareLinesAscending(y, x);

    private static TextTransformResult DeleteDuplicateLines(string input)
    {
        var span = input.AsSpan();
        var eol = DetectPrimaryEol(span);
        var segments = SplitLogicalLineSegments(span, out var hadTrailingNewline);
        if (segments.Count <= 1)
        {
            return new TextTransformResult(input, false);
        }

        HashSet<string> seen = [with(StringComparer.Ordinal)];
        var lookup = seen.GetAlternateLookup<ReadOnlySpan<char>>();
        List<LineSegment> kept = [with(capacity: segments.Count)];
        var removedAny = false;

        foreach (var seg in segments)
        {
            var lineSpan = span.Slice(seg.Start, seg.Length);
            if (lookup.Add(lineSpan))
            {
                kept.Add(seg);
            }
            else
            {
                removedAny = true;
            }
        }

        if (!removedAny)
        {
            return new TextTransformResult(input, false);
        }

        var sb = new StringBuilder(input.Length);
        for (var i = 0; i < kept.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(eol);
            }

            var seg = kept[i];
            sb.Append(span.Slice(seg.Start, seg.Length));
        }

        if (hadTrailingNewline)
        {
            sb.Append(eol);
        }

        var output = sb.ToString();
        return new TextTransformResult(output, !string.Equals(output, input, StringComparison.Ordinal));
    }

    private static TextTransformResult ReverseLines(string input)
    {
        var span = input.AsSpan();
        var eol = DetectPrimaryEol(span);
        var segments = SplitLogicalLineSegments(span, out var hadTrailingNewline);
        if (segments.Count <= 1)
        {
            return new TextTransformResult(input, false);
        }

        var sb = new StringBuilder(input.Length);
        for (var i = segments.Count - 1; i >= 0; i--)
        {
            if (i < segments.Count - 1)
            {
                sb.Append(eol);
            }

            var seg = segments[i];
            sb.Append(span.Slice(seg.Start, seg.Length));
        }

        if (hadTrailingNewline)
        {
            sb.Append(eol);
        }

        var output = sb.ToString();
        return string.Equals(output, input, StringComparison.Ordinal)
            ? new TextTransformResult(input, false)
            : new TextTransformResult(output, true);
    }

    private static TextTransformResult JoinLines(string input)
    {
        var span = input.AsSpan();
        var eol = DetectPrimaryEol(span);
        var segments = SplitLogicalLineSegments(span, out var hadTrailingNewline);
        if (segments.Count <= 1)
        {
            return new TextTransformResult(input, false);
        }

        var sb = new StringBuilder(input.Length);
        var hasContent = false;

        for (var i = 0; i < segments.Count; i++)
        {
            var line = span.Slice(segments[i].Start, segments[i].Length);

            if (!hasContent)
            {
                // Preserve leading whitespace only on the first line (i == 0);
                // continuation lines always trim leading horizontal whitespace.
                var segment = i == 0 ? TrimTrailingHorizontal(line) : TrimHorizontal(line);
                if (segment.Length > 0)
                {
                    sb.Append(segment);
                    hasContent = true;
                }
                continue;
            }

            var trimmed = TrimHorizontal(line);
            if (trimmed.Length == 0)
            {
                continue;
            }

            sb.Append(' ');
            sb.Append(trimmed);
        }

        if (hadTrailingNewline)
        {
            sb.Append(eol);
        }

        var output = sb.ToString();
        return string.Equals(output, input, StringComparison.Ordinal)
            ? new TextTransformResult(input, false)
            : new TextTransformResult(output, true);
    }

    private static TextTransformResult TrimTrailingWhitespace(string input)
    {
        var span = input.AsSpan();
        var segments = SplitExactLineSegments(span);

        var needsChange = false;
        foreach (var seg in segments)
        {
            if (seg.Length > 0 && IsHorizontalWhitespace(span[seg.Start + seg.Length - 1]))
            {
                needsChange = true;
                break;
            }
        }

        if (!needsChange)
        {
            return new TextTransformResult(input, false);
        }

        var sb = new StringBuilder(input.Length);
        foreach (var seg in segments)
        {
            var trimmed = TrimTrailingHorizontal(span.Slice(seg.Start, seg.Length));
            sb.Append(trimmed);
            if (seg.EolLength > 0)
            {
                sb.Append(span.Slice(seg.Start + seg.Length, seg.EolLength));
            }
        }

        var output = sb.ToString();
        return new TextTransformResult(output, !string.Equals(output, input, StringComparison.Ordinal));
    }

    private static TextTransformResult TransformCase(string input, bool upper)
    {
        var span = input.AsSpan();
        var allAsciiNoChange = true;

        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (c >= 128 || (upper ? (c is >= 'a' and <= 'z') : (c is >= 'A' and <= 'Z')))
            {
                allAsciiNoChange = false;
                break;
            }
        }

        if (allAsciiNoChange)
        {
            return new TextTransformResult(input, false);
        }

        var transformed = upper ? input.ToUpperInvariant() : input.ToLowerInvariant();
        return string.Equals(transformed, input, StringComparison.Ordinal)
            ? new TextTransformResult(input, false)
            : new TextTransformResult(transformed, true);
    }

    private static TextTransformResult TransformToTitleCase(string input)
    {
        var span = input.AsSpan();
        var sb = new StringBuilder(span.Length);
        var inWord = false;
        var changed = false;

        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (char.IsLetterOrDigit(c))
            {
                var next = inWord ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c);
                if (next != c)
                {
                    changed = true;
                }

                sb.Append(next);
                inWord = true;
            }
            else
            {
                sb.Append(c);
                inWord = false;
            }
        }

        return changed
            ? new TextTransformResult(sb.ToString(), true)
            : new TextTransformResult(input, false);
    }

    private static TextTransformResult TransformIdentifierCase(string input, bool toSnakeCase)
    {
        var span = input.AsSpan();
        var sb = new StringBuilder(span.Length + 16);
        var i = 0;

        while (i < span.Length)
        {
            if (!char.IsLetterOrDigit(span[i]))
            {
                sb.Append(span[i]);
                i++;
                continue;
            }

            // Capture a maximal identifier run consisting of alphanumeric characters joined by
            // internal '_' or '-' delimiters (only when followed by an alphanumeric character,
            // preserving surrounding punctuation such as "a - b", "-flag", or "_private").
            var tokenStart = i;
            var tokenEnd = i;
            while (tokenEnd < span.Length)
            {
                if (char.IsLetterOrDigit(span[tokenEnd]))
                {
                    tokenEnd++;
                    continue;
                }

                if (span[tokenEnd] is '_' or '-')
                {
                    var sepEnd = tokenEnd;
                    while (sepEnd < span.Length && span[sepEnd] is '_' or '-')
                    {
                        sepEnd++;
                    }

                    if (sepEnd < span.Length && char.IsLetterOrDigit(span[sepEnd]))
                    {
                        tokenEnd = sepEnd;
                        continue;
                    }
                }

                break;
            }

            var token = span[tokenStart..tokenEnd];
            AppendTransformedIdentifier(sb, token, toSnakeCase);
            i = tokenEnd;
        }

        var output = sb.ToString();
        return string.Equals(output, input, StringComparison.Ordinal)
            ? new TextTransformResult(input, false)
            : new TextTransformResult(output, true);
    }

    private static void AppendTransformedIdentifier(StringBuilder sb, ReadOnlySpan<char> token, bool toSnakeCase)
    {
        var wordIndex = 0;
        var idx = 0;

        while (idx < token.Length)
        {
            // Skip internal '_' and '-' delimiters.
            while (idx < token.Length && token[idx] is '_' or '-')
            {
                idx++;
            }

            if (idx >= token.Length)
            {
                break;
            }

            // Find the end of the current alphanumeric segment before the next '_' / '-'.
            var segStart = idx;
            while (idx < token.Length && char.IsLetterOrDigit(token[idx]))
            {
                idx++;
            }

            var segment = token[segStart..idx];
            var wordStart = 0;

            for (var pos = 0; pos < segment.Length; pos++)
            {
                var isBoundary = false;
                if (pos > wordStart)
                {
                    var prev = segment[pos - 1];
                    var curr = segment[pos];
                    var hasNext = pos + 1 < segment.Length;
                    var next = hasNext ? segment[pos + 1] : '\0';

                    // Boundary 1: lowercase or digit followed by uppercase (parse|HTML, v2|Api).
                    if (char.IsUpper(curr) && (char.IsLower(prev) || char.IsDigit(prev)))
                    {
                        isBoundary = true;
                    }
                    // Boundary 2: acronym followed by TitleCase word (HTML|Document, XML|Http).
                    else if (char.IsUpper(curr) && char.IsUpper(prev) && hasNext && char.IsLower(next))
                    {
                        isBoundary = true;
                    }
                }

                if (isBoundary)
                {
                    AppendWord(sb, segment[wordStart..pos], wordIndex, toSnakeCase);
                    wordIndex++;
                    wordStart = pos;
                }
            }

            if (wordStart < segment.Length)
            {
                AppendWord(sb, segment[wordStart..], wordIndex, toSnakeCase);
                wordIndex++;
            }
        }
    }

    private static void AppendWord(StringBuilder sb, ReadOnlySpan<char> word, int wordIndex, bool toSnakeCase)
    {
        if (word.Length == 0)
        {
            return;
        }

        if (toSnakeCase)
        {
            if (wordIndex > 0)
            {
                sb.Append('_');
            }

            for (var i = 0; i < word.Length; i++)
            {
                sb.Append(char.ToLowerInvariant(word[i]));
            }

            return;
        }

        // camelCase
        if (wordIndex == 0)
        {
            for (var i = 0; i < word.Length; i++)
            {
                sb.Append(char.ToLowerInvariant(word[i]));
            }
        }
        else
        {
            sb.Append(char.ToUpperInvariant(word[0]));
            for (var i = 1; i < word.Length; i++)
            {
                sb.Append(char.ToLowerInvariant(word[i]));
            }
        }
    }

    private static (List<string> Lines, string Eol, bool HadTrailingNewline) SplitLogicalLines(string input)
    {
        var span = input.AsSpan();
        var eol = DetectPrimaryEol(span);
        var segments = SplitLogicalLineSegments(span, out var hadTrailingNewline);
        List<string> lines = [with(capacity: segments.Count)];
        foreach (var seg in segments)
        {
            lines.Add(input.Substring(seg.Start, seg.Length));
        }

        return (lines, eol, hadTrailingNewline);
    }

    private static string JoinLogicalLines(List<string> lines, string eol, bool hadTrailingNewline, int capacityHint)
    {
        var sb = new StringBuilder(capacityHint);
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(eol);
            }

            sb.Append(lines[i]);
        }

        if (hadTrailingNewline)
        {
            sb.Append(eol);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Splits <paramref name="span"/> into logical lines without a phantom trailing empty line when the text ends with an EOL.
    /// </summary>
    private static List<LineSegment> SplitLogicalLineSegments(ReadOnlySpan<char> span, out bool hadTrailingNewline)
    {
        List<LineSegment> segments = [];
        hadTrailingNewline = false;
        var pos = 0;

        while (pos < span.Length)
        {
            var relBreak = span[pos..].IndexOfAny(s_lineBreakChars);
            if (relBreak < 0)
            {
                segments.Add(new LineSegment(pos, span.Length - pos, 0));
                pos = span.Length;
                break;
            }

            var breakIdx = pos + relBreak;
            var eolLen = span[breakIdx] == '\r' && breakIdx + 1 < span.Length && span[breakIdx + 1] == '\n' ? 2 : 1;
            segments.Add(new LineSegment(pos, relBreak, eolLen));
            pos = breakIdx + eolLen;

            if (pos == span.Length)
            {
                hadTrailingNewline = true;
            }
        }

        return segments;
    }

    /// <summary>
    /// Splits <paramref name="span"/> into exact physical lines including each line's original EOL length.
    /// </summary>
    private static List<LineSegment> SplitExactLineSegments(ReadOnlySpan<char> span)
    {
        List<LineSegment> segments = [];
        var pos = 0;

        while (pos < span.Length)
        {
            var relBreak = span[pos..].IndexOfAny(s_lineBreakChars);
            if (relBreak < 0)
            {
                segments.Add(new LineSegment(pos, span.Length - pos, 0));
                break;
            }

            var breakIdx = pos + relBreak;
            var eolLen = span[breakIdx] == '\r' && breakIdx + 1 < span.Length && span[breakIdx + 1] == '\n' ? 2 : 1;
            segments.Add(new LineSegment(pos, relBreak, eolLen));
            pos = breakIdx + eolLen;
        }

        return segments;
    }

    /// <summary>
    /// Splits <paramref name="text"/> into 1-based editor lines (including a final empty line when the text ends with a newline).
    /// </summary>
    private static List<LineSegment> SplitAllDocumentLines(string text)
    {
        var span = text.AsSpan();
        var segments = SplitExactLineSegments(span);
        if (segments.Count > 0 && segments[^1].EolLength > 0)
        {
            segments.Add(new LineSegment(text.Length, 0, 0));
        }

        return segments;
    }

    private static string DetectPrimaryEol(ReadOnlySpan<char> span)
    {
        var idx = span.IndexOfAny(s_lineBreakChars);
        if (idx < 0)
        {
            return "\n";
        }

        if (span[idx] == '\r')
        {
            return idx + 1 < span.Length && span[idx + 1] == '\n' ? "\r\n" : "\r";
        }

        return "\n";
    }

    private static bool IsHorizontalWhitespace(char c) => c is ' ' or '\t';

    private static ReadOnlySpan<char> TrimTrailingHorizontal(ReadOnlySpan<char> span)
    {
        var end = span.Length;
        while (end > 0 && s_horizontalWhitespace.Contains(span[end - 1]))
        {
            end--;
        }

        return span[..end];
    }

    private static ReadOnlySpan<char> TrimHorizontal(ReadOnlySpan<char> span)
    {
        var start = 0;
        while (start < span.Length && s_horizontalWhitespace.Contains(span[start]))
        {
            start++;
        }

        var end = span.Length;
        while (end > start && s_horizontalWhitespace.Contains(span[end - 1]))
        {
            end--;
        }

        return span[start..end];
    }
}
