namespace AwA.Code.Core.Editing;

/// <summary>VS Code public API 0-based position (line >= 0, UTF-16 character >= 0).</summary>
public readonly record struct ZeroBasedPosition(int Line, int Character);

/// <summary>VS Code public API 0-based range preserving raw start/end without auto-swapping.</summary>
public readonly record struct ZeroBasedRange(ZeroBasedPosition Start, ZeroBasedPosition End)
{
    public bool IsOrdered => Start.Line < End.Line || (Start.Line == End.Line && Start.Character <= End.Character);
}

/// <summary>Protocol IPosition / Arc TextPosition 1-based position (line >= 1, UTF-16 column >= 1).</summary>
public readonly record struct OneBasedPosition(int LineNumber, int Column) : IComparable<OneBasedPosition>
{
    public int CompareTo(OneBasedPosition other) =>
        LineNumber == other.LineNumber ? Column.CompareTo(other.Column) : LineNumber.CompareTo(other.LineNumber);

    public static bool operator <(OneBasedPosition left, OneBasedPosition right) => left.CompareTo(right) < 0;
    public static bool operator >(OneBasedPosition left, OneBasedPosition right) => left.CompareTo(right) > 0;
    public static bool operator <=(OneBasedPosition left, OneBasedPosition right) => left.CompareTo(right) <= 0;
    public static bool operator >=(OneBasedPosition left, OneBasedPosition right) => left.CompareTo(right) >= 0;
}

/// <summary>Protocol IRange / Arc TextRange 1-based range preserving raw start/end without auto-swapping.</summary>
public readonly record struct OneBasedRange(
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn)
{
    public OneBasedRange(OneBasedPosition start, OneBasedPosition end)
        : this(start.LineNumber, start.Column, end.LineNumber, end.Column)
    {
    }

    public OneBasedPosition Start => new(StartLineNumber, StartColumn);
    public OneBasedPosition End => new(EndLineNumber, EndColumn);
    public bool IsOrdered => StartLineNumber < EndLineNumber || (StartLineNumber == EndLineNumber && StartColumn <= EndColumn);
    public bool IsEmpty => StartLineNumber == EndLineNumber && StartColumn == EndColumn;
}

public enum TextCoordinateError
{
    None = 0,
    NegativeCoordinate = 1,
    OutOfRange = 2,
    InvertedRange = 3,
    SurrogatePairBoundary = 4,
    InsideCrLf = 5,
}

/// <summary>
/// Single explicit conversion boundary between 0-based VS Code API coordinates,
/// 1-based protocol/Arc coordinates, and 0-based UTF-16 code unit offsets.
/// </summary>
public static class TextCoordinateConverter
{
    public static bool TryToOneBased(ZeroBasedPosition position, out OneBasedPosition oneBased)
    {
        if (position.Line < 0 || position.Character < 0)
        {
            oneBased = default;
            return false;
        }

        oneBased = new OneBasedPosition(checked(position.Line + 1), checked(position.Character + 1));
        return true;
    }

    public static OneBasedPosition ToOneBased(ZeroBasedPosition position) =>
        TryToOneBased(position, out var result)
            ? result
            : throw new ArgumentOutOfRangeException(nameof(position), position, "Zero-based coordinates cannot be negative.");

    public static bool TryToOneBased(ZeroBasedRange range, out OneBasedRange oneBased)
    {
        if (!TryToOneBased(range.Start, out var start) || !TryToOneBased(range.End, out var end))
        {
            oneBased = default;
            return false;
        }

        oneBased = new OneBasedRange(start, end);
        return true;
    }

    public static OneBasedRange ToOneBased(ZeroBasedRange range) =>
        TryToOneBased(range, out var result)
            ? result
            : throw new ArgumentOutOfRangeException(nameof(range), range, "Zero-based range coordinates cannot be negative.");

    public static bool TryToZeroBased(OneBasedPosition position, out ZeroBasedPosition zeroBased)
    {
        if (position.LineNumber < 1 || position.Column < 1)
        {
            zeroBased = default;
            return false;
        }

        zeroBased = new ZeroBasedPosition(position.LineNumber - 1, position.Column - 1);
        return true;
    }

    public static ZeroBasedPosition ToZeroBased(OneBasedPosition position) =>
        TryToZeroBased(position, out var result)
            ? result
            : throw new ArgumentOutOfRangeException(nameof(position), position, "One-based coordinates must be >= 1.");

    public static bool TryToZeroBased(OneBasedRange range, out ZeroBasedRange zeroBased)
    {
        if (!TryToZeroBased(range.Start, out var start) || !TryToZeroBased(range.End, out var end))
        {
            zeroBased = default;
            return false;
        }

        zeroBased = new ZeroBasedRange(start, end);
        return true;
    }

    public static ZeroBasedRange ToZeroBased(OneBasedRange range) =>
        TryToZeroBased(range, out var result)
            ? result
            : throw new ArgumentOutOfRangeException(nameof(range), range, "One-based range coordinates must be >= 1.");

    public static bool TryGetUtf16Offset(string text, ZeroBasedPosition position, out int offset, out TextCoordinateError error)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!TryToOneBased(position, out var oneBased))
        {
            offset = -1;
            error = TextCoordinateError.NegativeCoordinate;
            return false;
        }

        return TryGetUtf16Offset(text, oneBased, out offset, out error);
    }

    public static bool TryGetUtf16Offset(string text, OneBasedPosition position, out int offset, out TextCoordinateError error)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (position.LineNumber < 1 || position.Column < 1)
        {
            offset = -1;
            error = TextCoordinateError.OutOfRange;
            return false;
        }

        int currentLine = 1;
        int lineStart = 0;
        int i = 0;
        while (currentLine < position.LineNumber && i < text.Length)
        {
            char c = text[i];
            if (c == '\r')
            {
                i += (i + 1 < text.Length && text[i + 1] == '\n') ? 2 : 1;
                currentLine++;
                lineStart = i;
            }
            else if (c == '\n')
            {
                i++;
                currentLine++;
                lineStart = i;
            }
            else
            {
                i++;
            }
        }

        if (currentLine != position.LineNumber)
        {
            offset = -1;
            error = TextCoordinateError.OutOfRange;
            return false;
        }

        int lineEnd = lineStart;
        while (lineEnd < text.Length && text[lineEnd] != '\n' && text[lineEnd] != '\r')
        {
            lineEnd++;
        }

        int lineLength = lineEnd - lineStart;
        int columnIndex = position.Column - 1;
        if (columnIndex > lineLength)
        {
            offset = -1;
            error = TextCoordinateError.OutOfRange;
            return false;
        }

        int candidate = lineStart + columnIndex;
        if (columnIndex > 0 && columnIndex < lineLength
            && char.IsHighSurrogate(text[candidate - 1])
            && char.IsLowSurrogate(text[candidate]))
        {
            offset = -1;
            error = TextCoordinateError.SurrogatePairBoundary;
            return false;
        }

        offset = candidate;
        error = TextCoordinateError.None;
        return true;
    }

    public static bool TryGetOneBasedPosition(string text, int utf16Offset, out OneBasedPosition position, out TextCoordinateError error)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (utf16Offset < 0 || utf16Offset > text.Length)
        {
            position = default;
            error = TextCoordinateError.OutOfRange;
            return false;
        }

        if (utf16Offset > 0 && utf16Offset < text.Length)
        {
            if (text[utf16Offset - 1] == '\r' && text[utf16Offset] == '\n')
            {
                position = default;
                error = TextCoordinateError.InsideCrLf;
                return false;
            }

            if (char.IsHighSurrogate(text[utf16Offset - 1]) && char.IsLowSurrogate(text[utf16Offset]))
            {
                position = default;
                error = TextCoordinateError.SurrogatePairBoundary;
                return false;
            }
        }

        int line = 1;
        int column = 1;
        for (int i = 0; i < utf16Offset; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < utf16Offset && text[i + 1] == '\n')
                {
                    i++;
                }
                line++;
                column = 1;
            }
            else if (c == '\n')
            {
                line++;
                column = 1;
            }
            else
            {
                column++;
            }
        }

        position = new OneBasedPosition(line, column);
        error = TextCoordinateError.None;
        return true;
    }

    public static bool TryGetZeroBasedPosition(string text, int utf16Offset, out ZeroBasedPosition position, out TextCoordinateError error)
    {
        if (!TryGetOneBasedPosition(text, utf16Offset, out var oneBased, out error))
        {
            position = default;
            return false;
        }

        position = ToZeroBased(oneBased);
        return true;
    }

    public static bool HasUnpairedSurrogate(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return true;
                }
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Aligns with WorkingCopy / LocalTextFiles policy: rejects lone CR and mixed CRLF/LF in the same text.
    /// Uniform LF or uniform CRLF is allowed.
    /// </summary>
    public static bool HasInvalidOrMixedEndOfLine(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        bool hasLf = false;
        bool hasCrLf = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    hasCrLf = true;
                    i++;
                }
                else
                {
                    // Lone CR is unsupported.
                    return true;
                }
            }
            else if (c == '\n')
            {
                hasLf = true;
            }

            if (hasLf && hasCrLf)
            {
                return true;
            }
        }

        return false;
    }
}
