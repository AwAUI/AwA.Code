using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace AwA.Code.Core;

/// <summary>
/// Immutable bounded text slice loaded from a large file (&gt; 32 MiB) for memory-safe windowed viewing.
/// </summary>
public sealed record LargeFileWindow(
    string FilePath,
    long TotalBytes,
    long DataStartOffset,
    long StartOffset,
    long EndOffset,
    int WindowBytes,
    Encoding Encoding,
    string Text,
    string Eol,
    int LineCount)
{
    public long ByteLength => Math.Max(0L, EndOffset - StartOffset);
    public bool HasPrevious => StartOffset > DataStartOffset;
    public bool HasNext => EndOffset < TotalBytes;
    public string EncodingLabel => TextFileEncodings.GetLabel(Encoding);

    public double StartPercent => TotalBytes <= DataStartOffset
        ? 0.0
        : Math.Clamp((double)(StartOffset - DataStartOffset) * 100.0 / (TotalBytes - DataStartOffset), 0.0, 100.0);

    public double EndPercent => TotalBytes <= DataStartOffset
        ? 100.0
        : Math.Clamp((double)(EndOffset - DataStartOffset) * 100.0 / (TotalBytes - DataStartOffset), 0.0, 100.0);
}

/// <summary>
/// Random-access, UTF-8 / UTF-16 character-boundary-aligned windowed reader for huge text files
/// (e.g. 50 MiB – 1+ GiB <c>.jsonl</c>, <c>.log</c>, <c>.json</c>, <c>.txt</c>) with strictly bounded
/// memory usage and zero LOH array-pool pinning.
/// </summary>
public static class LargeFileWindowReader
{
    public const int DefaultWindowBytes = 1 * 1024 * 1024;
    public const int MinWindowBytes = 4 * 1024;
    public const int MaxWindowBytes = 4 * 1024 * 1024;

    private const int ProbeBytes = 8 * 1024;
    private const int NewlineSnapWindowBytes = 64 * 1024;
    private const int MaxPooledBufferBytes = 256 * 1024;

    private static readonly Encoding NonThrowingUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly Encoding NonThrowingUtf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false);
    private static readonly Encoding NonThrowingUtf16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: false);

    public static int ClampWindowBytes(int windowBytes) =>
        Math.Clamp(windowBytes, MinWindowBytes, MaxWindowBytes);

    /// <summary>
    /// Reads a bounded character-boundary-aligned window starting at or near <paramref name="requestedOffset"/>.
    /// </summary>
    public static async Task<LargeFileWindow> ReadWindowFromOffsetAsync(
        string path,
        long requestedOffset,
        int windowBytes = DefaultWindowBytes,
        Encoding? explicitEncoding = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        int clampedWindow = ClampWindowBytes(windowBytes);

        await using var input = OpenRandomAccessStream(path);
        long totalBytes = input.Length;
        var (encoding, dataStartOffset) = await DetectEncodingAndDataStartAsync(
            input, totalBytes, explicitEncoding, cancellation).ConfigureAwait(false);

        return await ReadWindowFromOffsetCoreAsync(
            input, path, totalBytes, encoding, dataStartOffset, requestedOffset, clampedWindow, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a bounded character-boundary-aligned window ending at <paramref name="requestedEndOffset"/>
    /// (used for Previous page and Jump-to-End navigation with zero dropped or duplicated characters).
    /// </summary>
    public static async Task<LargeFileWindow> ReadWindowEndingAtAsync(
        string path,
        long requestedEndOffset,
        int windowBytes = DefaultWindowBytes,
        Encoding? explicitEncoding = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        int clampedWindow = ClampWindowBytes(windowBytes);

        await using var input = OpenRandomAccessStream(path);
        long totalBytes = input.Length;
        var (encoding, dataStartOffset) = await DetectEncodingAndDataStartAsync(
            input, totalBytes, explicitEncoding, cancellation).ConfigureAwait(false);

        return await ReadWindowEndingAtCoreAsync(
            input, path, totalBytes, encoding, dataStartOffset, requestedEndOffset, clampedWindow, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the initial window starting at <paramref name="dataStartOffset"/> from an already-opened stream
    /// whose initial <paramref name="probeBytes"/> have already been read and validated as text.
    /// </summary>
    internal static async Task<LargeFileWindow> ReadFirstWindowFromOpenStreamAsync(
        FileStream input,
        string path,
        long totalBytes,
        ReadOnlyMemory<byte> probePrefix,
        Encoding encoding,
        int dataStartOffset,
        int windowBytes = DefaultWindowBytes,
        CancellationToken cancellation = default)
    {
        int clampedWindow = ClampWindowBytes(windowBytes);
        long available = Math.Max(0L, totalBytes - dataStartOffset);
        if (available == 0)
        {
            return new LargeFileWindow(
                FilePath: path,
                TotalBytes: totalBytes,
                DataStartOffset: dataStartOffset,
                StartOffset: dataStartOffset,
                EndOffset: dataStartOffset,
                WindowBytes: clampedWindow,
                Encoding: encoding,
                Text: string.Empty,
                Eol: "\n",
                LineCount: 1);
        }

        int readLen = (int)Math.Min(clampedWindow, available);
        byte[] buffer = RentOrAllocateBuffer(readLen, out bool pooled);
        try
        {
            int copiedFromProbe = 0;
            if (probePrefix.Length > dataStartOffset)
            {
                copiedFromProbe = Math.Min(readLen, probePrefix.Length - dataStartOffset);
                probePrefix.Span.Slice(dataStartOffset, copiedFromProbe).CopyTo(buffer);
            }

            int remaining = readLen - copiedFromProbe;
            int actualRead = copiedFromProbe;
            if (remaining > 0)
            {
                long seekPos = dataStartOffset + copiedFromProbe;
                if (input.Position != seekPos)
                    input.Seek(seekPos, SeekOrigin.Begin);

                actualRead += await ReadUpToAsync(input, buffer.AsMemory(copiedFromProbe, remaining), cancellation).ConfigureAwait(false);
            }

            bool hasMoreAfter = dataStartOffset + actualRead < totalBytes;
            int validLen = AlignForwardEnd(buffer.AsSpan(0, actualRead), hasMoreAfter, encoding);
            return BuildWindow(
                path,
                totalBytes,
                dataStartOffset,
                startOffset: dataStartOffset,
                endOffset: dataStartOffset + validLen,
                windowBytes: clampedWindow,
                encoding: encoding,
                slice: buffer.AsSpan(0, validLen));
        }
        finally
        {
            if (pooled)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Parses a user jump input such as <c>"50%"</c>, <c>"12.5%"</c>, <c>"100MB"</c>, <c>"1.5 GiB"</c>,
    /// <c>"512KB"</c>, <c>"1048576"</c>, <c>"start"</c>, or <c>"end"</c>.
    /// </summary>
    public static bool TryParseJumpTarget(
        ReadOnlySpan<char> input,
        long totalBytes,
        long dataStartOffset,
        out long targetOffset,
        out bool jumpToEnd)
    {
        targetOffset = dataStartOffset;
        jumpToEnd = false;

        ReadOnlySpan<char> trimmed = input.Trim();
        if (trimmed.IsEmpty)
            return false;

        if (trimmed.Equals("start", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("begin", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("top", StringComparison.OrdinalIgnoreCase))
        {
            targetOffset = Math.Min(dataStartOffset, totalBytes);
            return true;
        }

        if (trimmed.Equals("end", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("eof", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("tail", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("bottom", StringComparison.OrdinalIgnoreCase))
        {
            targetOffset = totalBytes;
            jumpToEnd = true;
            return true;
        }

        if (trimmed[^1] == '%')
        {
            ReadOnlySpan<char> numSpan = trimmed[..^1].Trim();
            if (!double.TryParse(numSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) ||
                !double.IsFinite(pct) ||
                pct < 0.0 ||
                pct > 100.0)
            {
                return false;
            }

            if (pct >= 100.0)
            {
                targetOffset = totalBytes;
                jumpToEnd = true;
                return true;
            }

            long spanBytes = Math.Max(0L, totalBytes - dataStartOffset);
            targetOffset = dataStartOffset + (long)(spanBytes * (pct / 100.0));
            targetOffset = Math.Clamp(targetOffset, dataStartOffset, totalBytes);
            return true;
        }

        // Split numeric prefix and optional unit suffix (e.g. "100MB", "1.5 GiB", "512 KiB", "2048").
        int unitStart = 0;
        while (unitStart < trimmed.Length)
        {
            char c = trimmed[unitStart];
            if ((c >= '0' && c <= '9') || c == '.' || c == '_' || c == ',')
                unitStart++;
            else
                break;
        }

        if (unitStart == 0)
            return false;

        ReadOnlySpan<char> numberPart = trimmed[..unitStart];
        ReadOnlySpan<char> unitPart = trimmed[unitStart..].Trim();

        double multiplier;
        if (unitPart.IsEmpty ||
            unitPart.Equals("b", StringComparison.OrdinalIgnoreCase) ||
            unitPart.Equals("byte", StringComparison.OrdinalIgnoreCase) ||
            unitPart.Equals("bytes", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1.0;
        }
        else if (unitPart.Equals("k", StringComparison.OrdinalIgnoreCase) ||
                 unitPart.Equals("kb", StringComparison.OrdinalIgnoreCase) ||
                 unitPart.Equals("kib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024.0;
        }
        else if (unitPart.Equals("m", StringComparison.OrdinalIgnoreCase) ||
                 unitPart.Equals("mb", StringComparison.OrdinalIgnoreCase) ||
                 unitPart.Equals("mib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024.0 * 1024.0;
        }
        else if (unitPart.Equals("g", StringComparison.OrdinalIgnoreCase) ||
                 unitPart.Equals("gb", StringComparison.OrdinalIgnoreCase) ||
                 unitPart.Equals("gib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024.0 * 1024.0 * 1024.0;
        }
        else
        {
            return false;
        }

        // Strip optional thousands separators '_' or ',' before parsing.
        Span<char> cleanNumber = numberPart.Length <= 64 ? stackalloc char[numberPart.Length] : new char[numberPart.Length];
        int cleanLen = 0;
        for (int i = 0; i < numberPart.Length; i++)
        {
            char c = numberPart[i];
            if (c != '_' && c != ',')
                cleanNumber[cleanLen++] = c;
        }

        if (!double.TryParse(cleanNumber[..cleanLen], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            !double.IsFinite(value) ||
            value < 0.0)
        {
            return false;
        }

        double scaled = value * multiplier;
        if (!double.IsFinite(scaled) || scaled >= totalBytes)
        {
            targetOffset = totalBytes;
            jumpToEnd = totalBytes > dataStartOffset;
            return true;
        }

        targetOffset = Math.Clamp((long)scaled, dataStartOffset, totalBytes);
        return true;
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 0)
            bytes = 0;

        if (bytes < 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");

        double kib = bytes / 1024.0;
        if (kib < 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{kib:0.##} KiB");

        double mib = kib / 1024.0;
        if (mib < 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{mib:0.##} MiB");

        double gib = mib / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{gib:0.##} GiB");
    }

    private static FileStream OpenRandomAccessStream(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536, FileOptions.Asynchronous | FileOptions.RandomAccess);

    private static async Task<(Encoding Encoding, int DataStartOffset)> DetectEncodingAndDataStartAsync(
        FileStream input,
        long totalBytes,
        Encoding? explicitEncoding,
        CancellationToken cancellation)
    {
        if (totalBytes == 0)
            return (explicitEncoding ?? TextFileEncodings.Utf8, 0);

        int probeLen = (int)Math.Min(ProbeBytes, totalBytes);
        byte[] probeBuffer = ArrayPool<byte>.Shared.Rent(probeLen);
        try
        {
            input.Seek(0, SeekOrigin.Begin);
            int read = await ReadUpToAsync(input, probeBuffer.AsMemory(0, probeLen), cancellation).ConfigureAwait(false);
            ReadOnlySpan<byte> header = probeBuffer.AsSpan(0, read);

            if (explicitEncoding is not null)
            {
                ReadOnlySpan<byte> preamble = explicitEncoding.Preamble;
                int dataStart = !preamble.IsEmpty && header.StartsWith(preamble) ? preamble.Length : 0;
                return (explicitEncoding, dataStart);
            }

            return DetectEncodingFromProbe(header, isTruncated: totalBytes > read);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(probeBuffer);
        }
    }

    internal static (Encoding Encoding, int DataStartOffset) DetectEncodingFromProbe(
        ReadOnlySpan<byte> header,
        bool isTruncated)
    {
        if (header.StartsWith(TextFileEncodings.Utf16Le.Preamble))
            return (TextFileEncodings.Utf16Le, TextFileEncodings.Utf16Le.Preamble.Length);

        if (header.StartsWith(TextFileEncodings.Utf16Be.Preamble))
            return (TextFileEncodings.Utf16Be, TextFileEncodings.Utf16Be.Preamble.Length);

        if (header.StartsWith(TextFileEncodings.Utf8Bom.Preamble))
        {
            int bomLen = TextFileEncodings.Utf8Bom.Preamble.Length;
            ReadOnlySpan<byte> body = header[bomLen..];
            ReadOnlySpan<byte> candidate = isTruncated ? TrimIncompleteTrailingUtf8(body) : body;
            if (Utf8.IsValid(candidate))
                return (TextFileEncodings.Utf8Bom, bomLen);
        }
        else
        {
            ReadOnlySpan<byte> candidate = isTruncated ? TrimIncompleteTrailingUtf8(header) : header;
            if (Utf8.IsValid(candidate))
                return (TextFileEncodings.Utf8, 0);
        }

        if (TextFileEncodings.Gb18030 is { } gb18030 &&
            LocalTextFiles.LooksLikeGb18030(TrimTrailingNonAsciiForProbe(header, isTruncated)))
        {
            return (gb18030, 0);
        }

        return (TextFileEncodings.Windows1252 ?? TextFileEncodings.Iso88591, 0);
    }

    private static async Task<LargeFileWindow> ReadWindowFromOffsetCoreAsync(
        FileStream input,
        string path,
        long totalBytes,
        Encoding encoding,
        int dataStartOffset,
        long requestedOffset,
        int windowBytes,
        CancellationToken cancellation)
    {
        if (totalBytes <= dataStartOffset)
        {
            return new LargeFileWindow(
                FilePath: path,
                TotalBytes: totalBytes,
                DataStartOffset: dataStartOffset,
                StartOffset: dataStartOffset,
                EndOffset: dataStartOffset,
                WindowBytes: windowBytes,
                Encoding: encoding,
                Text: string.Empty,
                Eol: "\n",
                LineCount: 1);
        }

        long clamped = Math.Clamp(requestedOffset, dataStartOffset, totalBytes);
        if (clamped >= totalBytes)
        {
            return await ReadWindowEndingAtCoreAsync(
                input, path, totalBytes, encoding, dataStartOffset, totalBytes, windowBytes, cancellation).ConfigureAwait(false);
        }

        long alignedStart = await AlignForwardStartOffsetAsync(
            input, clamped, dataStartOffset, totalBytes, encoding, cancellation).ConfigureAwait(false);

        if (alignedStart >= totalBytes)
        {
            return await ReadWindowEndingAtCoreAsync(
                input, path, totalBytes, encoding, dataStartOffset, totalBytes, windowBytes, cancellation).ConfigureAwait(false);
        }

        int readLen = (int)Math.Min(windowBytes, totalBytes - alignedStart);
        byte[] buffer = RentOrAllocateBuffer(readLen, out bool pooled);
        try
        {
            input.Seek(alignedStart, SeekOrigin.Begin);
            int actualRead = await ReadUpToAsync(input, buffer.AsMemory(0, readLen), cancellation).ConfigureAwait(false);
            bool hasMoreAfter = alignedStart + actualRead < totalBytes;
            int validLen = AlignForwardEnd(buffer.AsSpan(0, actualRead), hasMoreAfter, encoding);

            return BuildWindow(
                path,
                totalBytes,
                dataStartOffset,
                startOffset: alignedStart,
                endOffset: alignedStart + validLen,
                windowBytes: windowBytes,
                encoding: encoding,
                slice: buffer.AsSpan(0, validLen));
        }
        finally
        {
            if (pooled)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<LargeFileWindow> ReadWindowEndingAtCoreAsync(
        FileStream input,
        string path,
        long totalBytes,
        Encoding encoding,
        int dataStartOffset,
        long requestedEndOffset,
        int windowBytes,
        CancellationToken cancellation)
    {
        if (totalBytes <= dataStartOffset)
        {
            return new LargeFileWindow(
                FilePath: path,
                TotalBytes: totalBytes,
                DataStartOffset: dataStartOffset,
                StartOffset: dataStartOffset,
                EndOffset: dataStartOffset,
                WindowBytes: windowBytes,
                Encoding: encoding,
                Text: string.Empty,
                Eol: "\n",
                LineCount: 1);
        }

        long clampedEnd = Math.Clamp(requestedEndOffset, dataStartOffset, totalBytes);
        if (clampedEnd <= dataStartOffset)
        {
            return await ReadWindowFromOffsetCoreAsync(
                input, path, totalBytes, encoding, dataStartOffset, dataStartOffset, windowBytes, cancellation).ConfigureAwait(false);
        }

        if (encoding.CodePage is 1200 or 1201)
            clampedEnd = dataStartOffset + ((clampedEnd - dataStartOffset) & ~1L);

        long rawStart = Math.Max(dataStartOffset, clampedEnd - windowBytes);
        if (encoding.CodePage is 1200 or 1201)
            rawStart = dataStartOffset + ((rawStart - dataStartOffset) & ~1L);

        int readLen = (int)Math.Min(windowBytes, clampedEnd - rawStart);
        if (readLen <= 0)
        {
            return await ReadWindowFromOffsetCoreAsync(
                input, path, totalBytes, encoding, dataStartOffset, dataStartOffset, windowBytes, cancellation).ConfigureAwait(false);
        }

        byte[] buffer = RentOrAllocateBuffer(readLen, out bool pooled);
        try
        {
            input.Seek(rawStart, SeekOrigin.Begin);
            int actualRead = await ReadUpToAsync(input, buffer.AsMemory(0, readLen), cancellation).ConfigureAwait(false);
            ReadOnlySpan<byte> rawSpan = buffer.AsSpan(0, actualRead);

            bool hasMoreBefore = rawStart > dataStartOffset;
            bool hasMoreAfter = rawStart + actualRead < totalBytes;

            int trimStart = AlignBackwardStart(rawSpan, hasMoreBefore, encoding);
            int validEnd = actualRead;
            if (hasMoreAfter)
            {
                // Keep caller's exact end boundary if it is already character-aligned; only trim
                // a broken trailing code unit if the caller supplied an unaligned end offset.
                int alignedEnd = TrimTrailingIncompleteCharacter(rawSpan[trimStart..], encoding);
                validEnd = trimStart + alignedEnd;
            }

            if (validEnd <= trimStart)
            {
                trimStart = 0;
                validEnd = actualRead;
            }

            return BuildWindow(
                path,
                totalBytes,
                dataStartOffset,
                startOffset: rawStart + trimStart,
                endOffset: rawStart + validEnd,
                windowBytes: windowBytes,
                encoding: encoding,
                slice: rawSpan[trimStart..validEnd]);
        }
        finally
        {
            if (pooled)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<long> AlignForwardStartOffsetAsync(
        FileStream input,
        long offset,
        int dataStartOffset,
        long totalBytes,
        Encoding encoding,
        CancellationToken cancellation)
    {
        if (offset <= dataStartOffset)
            return dataStartOffset;

        if (encoding.CodePage is 1200 or 1201)
        {
            long evenOffset = dataStartOffset + ((offset - dataStartOffset) & ~1L);
            if (evenOffset <= dataStartOffset || evenOffset + 2 > totalBytes)
                return evenOffset;

            byte[] pairBuf = ArrayPool<byte>.Shared.Rent(4);
            try
            {
                long readFrom = Math.Max(dataStartOffset, evenOffset - 2);
                int toRead = (int)Math.Min(4, totalBytes - readFrom);
                input.Seek(readFrom, SeekOrigin.Begin);
                int got = await ReadUpToAsync(input, pairBuf.AsMemory(0, toRead), cancellation).ConfigureAwait(false);
                int rel = (int)(evenOffset - readFrom);
                if (rel + 2 <= got)
                {
                    ushort unit = ReadUtf16Unit(pairBuf.AsSpan(rel, 2), encoding.CodePage == 1201);
                    // If we landed on a UTF-16 low surrogate, back up 2 bytes to its high surrogate.
                    if (unit is >= 0xDC00 and <= 0xDFFF && rel >= 2)
                        return evenOffset - 2;
                }
                return evenOffset;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pairBuf);
            }
        }

        if (encoding.CodePage != 65001)
            return offset;

        // UTF-8 start alignment: inspect up to 3 bytes before and 4 bytes at/after offset.
        long probeStart = Math.Max(dataStartOffset, offset - 3);
        int probeLen = (int)Math.Min(8, totalBytes - probeStart);
        if (probeLen <= 0)
            return offset;

        byte[] small = ArrayPool<byte>.Shared.Rent(8);
        try
        {
            input.Seek(probeStart, SeekOrigin.Begin);
            int got = await ReadUpToAsync(input, small.AsMemory(0, probeLen), cancellation).ConfigureAwait(false);
            int rel = (int)(offset - probeStart);
            if (rel >= got)
                return offset;

            ReadOnlySpan<byte> span = small.AsSpan(0, got);
            if ((span[rel] & 0b1100_0000) != 0b1000_0000)
                return offset;

            // Landed on a UTF-8 continuation byte: try backing up 1..3 bytes to the valid lead byte.
            for (int back = 1; back <= 3 && rel - back >= 0; back++)
            {
                int leadIdx = rel - back;
                byte lead = span[leadIdx];
                if ((lead & 0b1100_0000) == 0b1000_0000)
                    continue;

                int expectedLen = GetUtf8SequenceLength(lead);
                if (expectedLen >= 2 && back < expectedLen)
                    return probeStart + leadIdx;
                break;
            }

            // Orphaned continuation byte(s): advance forward at most 3 bytes to next lead/ASCII byte.
            int forward = rel;
            int steps = 0;
            while (forward < got && steps < 3 && (span[forward] & 0b1100_0000) == 0b1000_0000)
            {
                forward++;
                steps++;
            }
            return probeStart + forward;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(small);
        }
    }

    private static int AlignForwardEnd(ReadOnlySpan<byte> span, bool hasMoreAfter, Encoding encoding)
    {
        if (span.IsEmpty || !hasMoreAfter)
            return span.Length;

        int validLen = TrimTrailingIncompleteCharacter(span, encoding);

        // Avoid splitting a CRLF pair across windows.
        if (encoding.CodePage is 1200 or 1201)
        {
            bool bigEndian = encoding.CodePage == 1201;
            if (validLen >= 4 && ReadUtf16Unit(span.Slice(validLen - 2, 2), bigEndian) == '\r')
                validLen -= 2;

            // Snap to the last LF within the trailing 64 KiB if available.
            int searchBytes = Math.Min(NewlineSnapWindowBytes, validLen / 2) & ~1;
            if (searchBytes >= 2)
            {
                int minPos = validLen - searchBytes;
                for (int pos = validLen - 2; pos >= minPos; pos -= 2)
                {
                    if (ReadUtf16Unit(span.Slice(pos, 2), bigEndian) == '\n')
                    {
                        validLen = pos + 2;
                        break;
                    }
                }
            }

            return validLen > 0 ? validLen : span.Length;
        }

        if (validLen > 1 && span[validLen - 1] == (byte)'\r')
            validLen--;

        // For single-byte / UTF-8 / CJK encodings where 0x0A ('\n') is never a trail byte,
        // snap to the last '\n' within the trailing 64 KiB so normal lines stay intact.
        if (validLen > 64)
        {
            int searchLen = Math.Min(NewlineSnapWindowBytes, validLen / 2);
            int searchStart = validLen - searchLen;
            int relNl = span.Slice(searchStart, searchLen).LastIndexOf((byte)'\n');
            if (relNl >= 0)
                validLen = searchStart + relNl + 1;
        }

        return validLen > 0 ? validLen : span.Length;
    }

    private static int AlignBackwardStart(ReadOnlySpan<byte> span, bool hasMoreBefore, Encoding encoding)
    {
        if (span.IsEmpty || !hasMoreBefore)
            return 0;

        int trim = 0;
        if (encoding.CodePage == 65001)
        {
            // Skip up to 3 leading UTF-8 continuation bytes so we begin on a valid lead/ASCII byte.
            while (trim < span.Length && trim < 3 && (span[trim] & 0b1100_0000) == 0b1000_0000)
                trim++;
        }
        else if (encoding.CodePage is 1200 or 1201)
        {
            bool bigEndian = encoding.CodePage == 1201;
            if (span.Length >= 4 && ReadUtf16Unit(span[..2], bigEndian) is >= 0xDC00 and <= 0xDFFF)
                trim = 2;

            // Snap to after the first LF within the leading 64 KiB so we begin on a clean line.
            int remaining = (span.Length - trim) & ~1;
            int searchBytes = Math.Min(NewlineSnapWindowBytes, remaining / 2) & ~1;
            if (searchBytes >= 2)
            {
                int limit = trim + searchBytes;
                for (int pos = trim; pos + 2 <= limit; pos += 2)
                {
                    if (ReadUtf16Unit(span.Slice(pos, 2), bigEndian) == '\n' && pos + 2 < span.Length)
                    {
                        trim = pos + 2;
                        break;
                    }
                }
            }
            return trim;
        }

        // Snap to right after the first '\n' within the leading 64 KiB so backward navigation
        // lands on a clean line boundary without dropping bytes from the previous chunk.
        int remainingBytes = span.Length - trim;
        if (remainingBytes > 64)
        {
            int searchLen = Math.Min(NewlineSnapWindowBytes, remainingBytes / 2);
            int relNl = span.Slice(trim, searchLen).IndexOf((byte)'\n');
            if (relNl >= 0 && trim + relNl + 1 < span.Length)
                trim += relNl + 1;
        }
        else if (trim < span.Length - 1 && span[trim] == (byte)'\n')
        {
            trim++;
        }

        return trim;
    }

    private static int TrimTrailingIncompleteCharacter(ReadOnlySpan<byte> span, Encoding encoding)
    {
        if (span.IsEmpty)
            return 0;

        if (encoding.CodePage == 65001)
        {
            int trimmed = TrimIncompleteTrailingUtf8(span).Length;
            return trimmed > 0 ? trimmed : span.Length;
        }

        if (encoding.CodePage is 1200 or 1201)
        {
            int evenLen = span.Length & ~1;
            if (evenLen >= 4)
            {
                bool bigEndian = encoding.CodePage == 1201;
                ushort lastUnit = ReadUtf16Unit(span.Slice(evenLen - 2, 2), bigEndian);
                if (lastUnit is >= 0xD800 and <= 0xDBFF)
                    evenLen -= 2;
            }
            return evenLen > 0 ? evenLen : span.Length;
        }

        return span.Length;
    }

    internal static ReadOnlySpan<byte> TrimIncompleteTrailingUtf8(ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty)
            return span;

        int len = span.Length;
        int scan = len - 1;
        int continuations = 0;
        while (scan >= 0 && continuations < 3 && (span[scan] & 0b1100_0000) == 0b1000_0000)
        {
            scan--;
            continuations++;
        }

        if (scan < 0)
            return span;

        int expectedLen = GetUtf8SequenceLength(span[scan]);
        if (expectedLen == 0)
            return span;

        int actualLen = len - scan;
        return actualLen < expectedLen ? span[..scan] : span;
    }

    private static ReadOnlySpan<byte> TrimTrailingNonAsciiForProbe(ReadOnlySpan<byte> header, bool isTruncated)
    {
        if (!isTruncated || header.IsEmpty)
            return header;

        // Avoid splitting a trailing multi-byte GB18030 sequence at the 8 KiB probe cutoff.
        int end = header.Length;
        int trimmed = 0;
        while (end > 0 && trimmed < 4 && header[end - 1] >= 0x80)
        {
            end--;
            trimmed++;
        }
        return end > 0 ? header[..end] : header;
    }

    private static int GetUtf8SequenceLength(byte lead) =>
        (lead & 0b1000_0000) == 0 ? 1 :
        (lead & 0b1110_0000) == 0b1100_0000 ? 2 :
        (lead & 0b1111_0000) == 0b1110_0000 ? 3 :
        (lead & 0b1111_1000) == 0b1111_0000 ? 4 : 0;

    private static ushort ReadUtf16Unit(ReadOnlySpan<byte> bytes, bool bigEndian) =>
        bigEndian
            ? (ushort)((bytes[0] << 8) | bytes[1])
            : (ushort)(bytes[0] | (bytes[1] << 8));

    private static LargeFileWindow BuildWindow(
        string path,
        long totalBytes,
        int dataStartOffset,
        long startOffset,
        long endOffset,
        int windowBytes,
        Encoding encoding,
        ReadOnlySpan<byte> slice)
    {
        Encoding decoder = encoding.CodePage switch
        {
            65001 => NonThrowingUtf8,
            1200 => NonThrowingUtf16Le,
            1201 => NonThrowingUtf16Be,
            _ => encoding,
        };

        string decoded = slice.IsEmpty ? string.Empty : decoder.GetString(slice);
        var (normalized, eol) = LocalTextFiles.NormalizeLineEndings(decoded);
        int lineCount = normalized.Length == 0 ? 1 : normalized.AsSpan().Count('\n') + 1;

        return new LargeFileWindow(
            FilePath: path,
            TotalBytes: totalBytes,
            DataStartOffset: dataStartOffset,
            StartOffset: startOffset,
            EndOffset: endOffset,
            WindowBytes: windowBytes,
            Encoding: encoding,
            Text: normalized,
            Eol: eol,
            LineCount: lineCount);
    }

    private static async Task<int> ReadUpToAsync(
        FileStream input,
        Memory<byte> destination,
        CancellationToken cancellation)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int n = await input.ReadAsync(destination[totalRead..], cancellation).ConfigureAwait(false);
            if (n == 0)
                break;
            totalRead += n;
        }
        return totalRead;
    }

    private static byte[] RentOrAllocateBuffer(int length, out bool pooled)
    {
        if (length <= MaxPooledBufferBytes)
        {
            pooled = true;
            return ArrayPool<byte>.Shared.Rent(length);
        }

        pooled = false;
        return GC.AllocateUninitializedArray<byte>(length);
    }
}
