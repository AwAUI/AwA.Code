using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core;

public sealed record SupportedTextEncoding(string Id, string Label, string Description, Encoding Encoding);

public static class TextFileEncodings
{
    public static Encoding Utf8 { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    public static Encoding Utf8Bom { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    public static Encoding Utf16Le { get; } = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
    public static Encoding Utf16Be { get; } = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);

    internal static Encoding? Gb18030 => CodePagesHolder.Gb18030;
    internal static Encoding? Gb18030Strict => CodePagesHolder.Gb18030Strict;
    internal static Encoding? Windows1252 => CodePagesHolder.Windows1252;
    internal static Encoding Iso88591 => CodePagesHolder.Iso88591;

    public static IReadOnlyList<SupportedTextEncoding> All => CodePagesHolder.All;

    private static class CodePagesHolder
    {
        internal static readonly Encoding? Gb18030;
        internal static readonly Encoding? Gb18030Strict;
        internal static readonly Encoding? Windows1252;
        internal static readonly Encoding Iso88591;
        internal static readonly IReadOnlyList<SupportedTextEncoding> All;
        internal static readonly FrozenDictionary<string, SupportedTextEncoding> ById;
        internal static readonly FrozenDictionary<string, SupportedTextEncoding>.AlternateLookup<ReadOnlySpan<char>> ByIdLookup;

        static CodePagesHolder()
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            }
            catch
            {
                // Minimal runtime without code-page tables: continue with built-in Unicode/Latin-1 encodings.
            }

            List<SupportedTextEncoding> entries =
            [
                with(capacity: 10),
                new("utf8", "UTF-8", "UTF-8", Utf8),
                new("utf8bom", "UTF-8 BOM", "UTF-8 with BOM", Utf8Bom),
                new("utf16le", "UTF-16 LE", "UTF-16 Little Endian", Utf16Le),
                new("utf16be", "UTF-16 BE", "UTF-16 Big Endian", Utf16Be),
            ];

            Gb18030 = TryRegisterEncoding(54936);
            Gb18030Strict = TryRegisterStrictEncoding(54936);
            if (Gb18030 is not null)
                entries.Add(new("gb18030", "GB18030", "Simplified Chinese (GB18030)", Gb18030));

            if (TryRegisterEncoding(936) is { } gbk)
                entries.Add(new("gbk", "GBK", "Simplified Chinese (GBK)", gbk));

            if (TryRegisterEncoding(950) is { } big5)
                entries.Add(new("big5", "Big5", "Traditional Chinese (Big5)", big5));

            if (TryRegisterEncoding(932) is { } shiftJis)
                entries.Add(new("shiftjis", "Shift JIS", "Japanese (Shift JIS)", shiftJis));

            Windows1252 = TryRegisterEncoding(1252);
            if (Windows1252 is not null)
                entries.Add(new("windows1252", "Windows-1252", "Western (Windows-1252)", Windows1252));

            Iso88591 = TryRegisterEncoding(28591) ?? Encoding.Latin1;
            entries.Add(new("iso88591", "ISO 8859-1", "Western (ISO 8859-1)", Iso88591));

            All = entries;

            Dictionary<string, SupportedTextEncoding> map = [with(capacity: 26, comparer: StringComparer.OrdinalIgnoreCase)];
            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                map[item.Id] = item;
            }

            // Common aliases for ergonomic lookup while keeping All canonical.
            RegisterAlias(map, "utf-8", "utf8");
            RegisterAlias(map, "utf-8-bom", "utf8bom");
            RegisterAlias(map, "utf8-bom", "utf8bom");
            RegisterAlias(map, "utf-16le", "utf16le");
            RegisterAlias(map, "utf16-le", "utf16le");
            RegisterAlias(map, "utf-16be", "utf16be");
            RegisterAlias(map, "utf16-be", "utf16be");
            RegisterAlias(map, "cp936", "gbk");
            RegisterAlias(map, "shift-jis", "shiftjis");
            RegisterAlias(map, "shift_jis", "shiftjis");
            RegisterAlias(map, "sjis", "shiftjis");
            RegisterAlias(map, "windows-1252", "windows1252");
            RegisterAlias(map, "cp1252", "windows1252");
            RegisterAlias(map, "iso-8859-1", "iso88591");
            RegisterAlias(map, "latin1", "iso88591");

            ById = map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
            ByIdLookup = ById.GetAlternateLookup<ReadOnlySpan<char>>();
        }
    }

    public static bool TryGetById(ReadOnlySpan<char> id, out SupportedTextEncoding? encoding)
    {
        var trimmed = id.Trim();
        if (trimmed.IsEmpty)
        {
            encoding = null;
            return false;
        }

        return CodePagesHolder.ByIdLookup.TryGetValue(trimmed, out encoding);
    }

    public static bool TryGetById(string? id, out SupportedTextEncoding? encoding)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            encoding = null;
            return false;
        }

        return TryGetById(id.AsSpan(), out encoding);
    }

    public static string GetLabel(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        return encoding.CodePage switch
        {
            65001 => encoding.Preamble.IsEmpty ? "UTF-8" : "UTF-8 BOM",
            1200 => "UTF-16 LE",
            1201 => "UTF-16 BE",
            54936 => "GB18030",
            936 => "GBK",
            950 => "Big5",
            932 => "Shift JIS",
            1252 => "Windows-1252",
            28591 => "ISO 8859-1",
            _ => !string.IsNullOrWhiteSpace(encoding.WebName)
                ? encoding.WebName.ToUpperInvariant()
                : $"CP{encoding.CodePage}",
        };
    }

    private static Encoding? TryRegisterEncoding(int codePage)
    {
        try
        {
            return Encoding.GetEncoding(codePage);
        }
        catch
        {
            return null;
        }
    }

    private static Encoding? TryRegisterStrictEncoding(int codePage)
    {
        try
        {
            return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch
        {
            return null;
        }
    }

    private static void RegisterAlias(Dictionary<string, SupportedTextEncoding> map, string alias, string canonicalId)
    {
        if (map.TryGetValue(canonicalId, out var target))
            map.TryAdd(alias, target);
    }
}

public sealed record TextFile(string Text, Encoding Encoding, string Eol, string Fingerprint)
{
    public string EncodingLabel => TextFileEncodings.GetLabel(Encoding);
}

public closed record class FileOpenPayload;

public sealed record class TextPayload(
    TextFile File,
    bool IsLargeFileReadOnly,
    string? Notice = null,
    LargeFileWindow? Window = null) : FileOpenPayload;

public sealed record class ImagePayload(
    string Path,
    long ByteLength,
    string FormatLabel,
    bool IsSvg,
    string? SvgSourceText) : FileOpenPayload;

public enum BinaryPayloadKind
{
    Binary,
    Oversize,
}

public sealed record class BinaryPayload(
    string Path,
    long ByteLength,
    string Reason,
    BinaryPayloadKind Kind = BinaryPayloadKind.Binary) : FileOpenPayload;

public interface ITextFiles
{
    Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default);
    Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default);
}

public sealed class FileConflictException(string path, TextFile disk, string? message = null)
    : IOException(message ?? $"{Path.GetFileName(path)} changed on disk; the file was not overwritten.")
{
    public TextFile Disk { get; } = disk;
}

public sealed class LocalTextFiles : ITextFiles
{
    // Current Arc public notifications materialize the entire buffer on each edit.
    public const int MaxBytes = 4 * 1024 * 1024;
    public const int MaxLargeReadOnlyBytes = 32 * 1024 * 1024;

    private const int BinaryProbeBytes = 8 * 1024;
    private const int StreamingWriteBufferBytes = 64 * 1024;
    // Cap ArrayPool<byte>.Shared rentals to 256 KiB so multi-MiB reads (e.g. 5 MiB -> 8 MiB bucket)
    // do not pin multi-MiB LOH arrays indefinitely inside SharedArrayPool.
    private const int MaxPooledReadBufferBytes = 256 * 1024;

    private static byte[] RentOrAllocateReadBuffer(int length, out bool pooled)
    {
        if (length <= MaxPooledReadBufferBytes)
        {
            pooled = true;
            return ArrayPool<byte>.Shared.Rent(length);
        }

        pooled = false;
        return GC.AllocateUninitializedArray<byte>(length);
    }
    // English fallbacks for user-facing payload text; the injected UI catalog supplies the localized form.
    private const string OversizePreviewReason = "The file exceeds 32 MiB and cannot be previewed directly.";
    private const string BinaryFileReason = "This file is binary and cannot be displayed in the text editor.";
    private const string LargeFileReadOnlyNotice = "Large-file read-only mode (over 4 MiB); syntax highlighting, minimap, and auto save are disabled for responsiveness.";
    private const string LargeFileChunkedReadOnlyNotice = "Large-file windowed read-only mode (over 32 MiB); viewing bounded chunks with syntax highlighting, LSP, minimap, word wrap, and auto save disabled.";

    private readonly UiLocalizer? localizer;

    /// <param name="localizer">
    /// UI catalog used for user-facing exception messages and payload notices. Without one (tests, headless
    /// callers) or when the catalog lacks a key, the built-in English text is used.
    /// </param>
    public LocalTextFiles(UiLocalizer? localizer = null) => this.localizer = localizer;

    private static ReadOnlySpan<byte> Utf32BePreamble => [0x00, 0x00, 0xFE, 0xFF];
    private static readonly SearchValues<byte> NulByteSearch = SearchValues.Create([(byte)0]);
    private static readonly SearchValues<char> LineBreakChars = SearchValues.Create(['\r', '\n']);

    private static readonly FrozenSet<string> ImageExtensions = FrozenSet.ToFrozenSet(
        [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".svg"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> ImageFormatLabels =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "PNG",
            [".jpg"] = "JPEG",
            [".jpeg"] = "JPEG",
            [".gif"] = "GIF",
            [".webp"] = "WebP",
            [".bmp"] = "BMP",
            [".ico"] = "ICO",
            [".svg"] = "SVG",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool IsImageExtension(ReadOnlySpan<char> path)
    {
        if (path.IsEmpty)
            return false;

        ReadOnlySpan<char> ext = Path.GetExtension(path);
        return !ext.IsEmpty && ImageExtensions.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext);
    }

    public static bool IsImageExtension(string? path) =>
        !string.IsNullOrEmpty(path) && IsImageExtension(path.AsSpan());

    public async Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default)
    {
        EnsureNotReparsePoint(path);

        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        CheckLength(input.Length);

        int length = (int)input.Length;
        bool pooled = false;
        byte[]? rented = length > 0 ? RentOrAllocateReadBuffer(length, out pooled) : null;
        try
        {
            if (rented is not null)
                await input.ReadExactlyAsync(rented.AsMemory(0, length), cancellation).ConfigureAwait(false);
            if (input.Length != length)
                throw new IOException(ChangedDuringReadMessage());

            ReadOnlySpan<byte> data = rented is null ? ReadOnlySpan<byte>.Empty : rented.AsSpan(0, length);
            return DecodeStrictUtf(data);
        }
        finally
        {
            if (pooled && rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public async Task<FileOpenPayload> InspectAndReadAsync(
        string path,
        Encoding? explicitEncoding = null,
        CancellationToken cancellation = default)
    {
        EnsureNotReparsePoint(path);

        ReadOnlySpan<char> ext = Path.GetExtension(path.AsSpan());
        bool isImage = !ext.IsEmpty && ImageExtensions.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext);
        bool isSvg = isImage && ext.Equals(".svg", StringComparison.OrdinalIgnoreCase);
        string? imageFormatLabel = isImage && ImageFormatLabels.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(ext, out var label)
            ? label
            : null;

        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long fileLength = input.Length;

        if (isImage && !isSvg)
            return new ImagePayload(path, fileLength, imageFormatLabel ?? "IMAGE", IsSvg: false, SvgSourceText: null);

        if (isSvg)
        {
            if (fileLength == 0)
                return new ImagePayload(path, 0, "SVG", IsSvg: true, SvgSourceText: string.Empty);

            if (fileLength > MaxBytes)
                return new ImagePayload(path, fileLength, "SVG", IsSvg: true, SvgSourceText: null);

            int svgLength = (int)fileLength;
            byte[] svgRented = RentOrAllocateReadBuffer(svgLength, out bool svgPooled);
            try
            {
                await input.ReadExactlyAsync(svgRented.AsMemory(0, svgLength), cancellation).ConfigureAwait(false);
                if (input.Length != svgLength)
                    throw new IOException(ChangedDuringReadMessage());

                ReadOnlySpan<byte> svgData = svgRented.AsSpan(0, svgLength);
                string? svgSource = TryDecodeTextPayload(svgData, explicitEncoding, out var decoded)
                    ? decoded.Text
                    : null;
                return new ImagePayload(path, svgLength, "SVG", IsSvg: true, SvgSourceText: svgSource);
            }
            finally
            {
                if (svgPooled)
                    ArrayPool<byte>.Shared.Return(svgRented);
            }
        }

        if (fileLength > MaxLargeReadOnlyBytes)
        {
            // Fast binary probe on the first 8 KiB BEFORE classifying > 32 MiB files:
            // truly binary huge files still show the binary placeholder; valid huge text files
            // open in bounded windowed read-only mode without loading the full file into memory.
            int hugeProbeLen = (int)Math.Min(fileLength, BinaryProbeBytes);
            byte[] hugeProbe = ArrayPool<byte>.Shared.Rent(hugeProbeLen);
            try
            {
                int probeRead = 0;
                while (probeRead < hugeProbeLen)
                {
                    int n = await input.ReadAsync(hugeProbe.AsMemory(probeRead, hugeProbeLen - probeRead), cancellation)
                        .ConfigureAwait(false);
                    if (n == 0)
                        break;
                    probeRead += n;
                }

                ReadOnlySpan<byte> probeSpan = hugeProbe.AsSpan(0, probeRead);
                if (IsUnsupportedUtf32(probeSpan, explicitEncoding) || HasBinaryNul(probeSpan, explicitEncoding))
                    return new BinaryPayload(path, fileLength, Message("file.binaryPreview", BinaryFileReason), BinaryPayloadKind.Binary);

                Encoding detectedEncoding;
                int dataStartOffset;
                if (explicitEncoding is not null)
                {
                    detectedEncoding = explicitEncoding;
                    ReadOnlySpan<byte> preamble = explicitEncoding.Preamble;
                    dataStartOffset = !preamble.IsEmpty && probeSpan.StartsWith(preamble) ? preamble.Length : 0;
                }
                else
                {
                    (detectedEncoding, dataStartOffset) = LargeFileWindowReader.DetectEncodingFromProbe(
                        probeSpan,
                        isTruncated: fileLength > probeRead);
                }

                var window = await LargeFileWindowReader.ReadFirstWindowFromOpenStreamAsync(
                    input,
                    path,
                    fileLength,
                    hugeProbe.AsMemory(0, probeRead),
                    detectedEncoding,
                    dataStartOffset,
                    LargeFileWindowReader.DefaultWindowBytes,
                    cancellation).ConfigureAwait(false);

                var windowedFile = new TextFile(window.Text, window.Encoding, window.Eol, Fingerprint: string.Empty);
                return new TextPayload(
                    windowedFile,
                    IsLargeFileReadOnly: true,
                    Notice: Message("file.largeChunkedReadOnly", LargeFileChunkedReadOnlyNotice),
                    Window: window);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(hugeProbe);
            }
        }

        int length = (int)fileLength;
        if (length == 0)
        {
            var encoding = explicitEncoding ?? TextFileEncodings.Utf8;
            var emptyFile = new TextFile(string.Empty, encoding, "\n", Fingerprint(ReadOnlySpan<byte>.Empty));
            return new TextPayload(emptyFile, IsLargeFileReadOnly: false, Notice: null);
        }

        // Fast-path binary probe for larger files: inspect the initial 8 KiB before renting a multi-MiB buffer.
        int probeLength = Math.Min(length, BinaryProbeBytes);
        byte[]? rented = null;
        bool rentedPooled = false;
        byte[]? probeRented = null;
        try
        {
            ReadOnlySpan<byte> data;
            if (length <= BinaryProbeBytes)
            {
                rented = RentOrAllocateReadBuffer(length, out rentedPooled);
                await input.ReadExactlyAsync(rented.AsMemory(0, length), cancellation).ConfigureAwait(false);
                if (input.Length != length)
                    throw new IOException(ChangedDuringReadMessage());

                data = rented.AsSpan(0, length);
            }
            else
            {
                probeRented = ArrayPool<byte>.Shared.Rent(probeLength);
                await input.ReadExactlyAsync(probeRented.AsMemory(0, probeLength), cancellation).ConfigureAwait(false);
                ReadOnlySpan<byte> probeSpan = probeRented.AsSpan(0, probeLength);

                if (IsUnsupportedUtf32(probeSpan, explicitEncoding) || HasBinaryNul(probeSpan, explicitEncoding))
                    return new BinaryPayload(path, length, Message("file.binaryPreview", BinaryFileReason));

                rented = RentOrAllocateReadBuffer(length, out rentedPooled);
                probeSpan.CopyTo(rented);
                ArrayPool<byte>.Shared.Return(probeRented);
                probeRented = null;

                await input.ReadExactlyAsync(rented.AsMemory(probeLength, length - probeLength), cancellation).ConfigureAwait(false);
                if (input.Length != length)
                    throw new IOException(ChangedDuringReadMessage());

                data = rented.AsSpan(0, length);
            }

            if (IsUnsupportedUtf32(data, explicitEncoding) || HasBinaryNul(data, explicitEncoding))
                return new BinaryPayload(path, length, Message("file.binaryPreview", BinaryFileReason));

            TextFile textFile;
            if (explicitEncoding is not null)
            {
                textFile = DecodeWithExplicitEncoding(data, explicitEncoding);
            }
            else
            {
                if (!TryDecodeTextPayload(data, explicitEncoding: null, out textFile))
                    return new BinaryPayload(path, length, Message("file.binaryPreview", BinaryFileReason));
            }

            bool isLargeReadOnly = length > MaxBytes;
            return new TextPayload(
                textFile,
                IsLargeFileReadOnly: isLargeReadOnly,
                Notice: isLargeReadOnly ? Message("file.largeReadOnly", LargeFileReadOnlyNotice) : null);
        }
        finally
        {
            if (probeRented is not null)
                ArrayPool<byte>.Shared.Return(probeRented);
            if (rentedPooled && rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public async Task<TextFile> ReadWithEncodingAsync(
        string path,
        Encoding encoding,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        EnsureNotReparsePoint(path);

        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length > MaxLargeReadOnlyBytes)
            throw new InvalidDataException(EncodingSizeLimitMessage());

        int length = (int)input.Length;
        bool pooled = false;
        byte[]? rented = length > 0 ? RentOrAllocateReadBuffer(length, out pooled) : null;
        try
        {
            if (rented is not null)
                await input.ReadExactlyAsync(rented.AsMemory(0, length), cancellation).ConfigureAwait(false);
            if (input.Length != length)
                throw new IOException(ChangedDuringReadMessage());

            ReadOnlySpan<byte> data = rented is null ? ReadOnlySpan<byte>.Empty : rented.AsSpan(0, length);
            return DecodeWithExplicitEncoding(data, encoding);
        }
        finally
        {
            if (pooled && rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default) =>
        Task.Run(() => ReplaceAsync(path, baseline, text, cancellation), cancellation);

    public Task<TextFile> WriteNewFileAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default) =>
        Task.Run(() => WriteNewFileCoreAsync(path, baseline, text, cancellation), cancellation);

    private TextFile DecodeStrictUtf(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(Encoding.UTF32.Preamble) || data.StartsWith(Utf32BePreamble))
            throw new InvalidDataException(Message("file.utf32Unsupported", "UTF-32 files are not supported yet."));

        var encoding = data.StartsWith(TextFileEncodings.Utf8Bom.Preamble) ? TextFileEncodings.Utf8Bom
            : data.StartsWith(TextFileEncodings.Utf16Le.Preamble) ? TextFileEncodings.Utf16Le
            : data.StartsWith(TextFileEncodings.Utf16Be.Preamble) ? TextFileEncodings.Utf16Be
            : TextFileEncodings.Utf8;

        ReadOnlySpan<byte> payload = data[encoding.Preamble.Length..];
        bool isUtf16 = encoding.CodePage is 1200 or 1201;

        if (!isUtf16 && payload.IndexOfAny(NulByteSearch) >= 0)
            throw new InvalidDataException(BinaryNotEditableMessage());
        if (isUtf16 && ContainsUtf16Nul(payload))
            throw new InvalidDataException(BinaryNotEditableMessage());

        string text;
        try
        {
            text = encoding.GetString(payload);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException(
                Message("file.utfDecodeFailed", "The file could not be decoded as UTF-8 or as UTF-16 with a BOM."), ex);
        }

        if (text.AsSpan().IndexOf('\0') >= 0)
            throw new InvalidDataException(BinaryNotEditableMessage());

        // Match VS Code: open mixed-EOL (CRLF + LF) and CR-only files cleanly by normalizing
        // line breaks to LF in the editor buffer while selecting the predominant EOL (never modifying disk on open).
        var (lf, eol) = NormalizeLineEndings(text);
        return new TextFile(lf, encoding, eol, Fingerprint(data));
    }

    private TextFile DecodeWithExplicitEncoding(ReadOnlySpan<byte> data, Encoding encoding)
    {
        ReadOnlySpan<byte> preamble = encoding.Preamble;
        ReadOnlySpan<byte> payload = !preamble.IsEmpty && data.StartsWith(preamble)
            ? data[preamble.Length..]
            : data;

        bool isUtf16 = encoding.CodePage is 1200 or 1201;
        if (!isUtf16 && payload.IndexOfAny(NulByteSearch) >= 0)
            throw new InvalidDataException(BinaryNotEditableMessage());
        if (isUtf16 && ContainsUtf16Nul(payload))
            throw new InvalidDataException(BinaryNotEditableMessage());

        string text;
        try
        {
            text = encoding.GetString(payload);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException(
                Message("file.encodingDecodeFailed", "Could not decode the file using {0}.", TextFileEncodings.GetLabel(encoding)), ex);
        }

        if (text.AsSpan().IndexOf('\0') >= 0)
            throw new InvalidDataException(BinaryNotEditableMessage());

        var (lf, eol) = NormalizeLineEndings(text);
        return new TextFile(lf, encoding, eol, Fingerprint(data));
    }

    private bool TryDecodeTextPayload(ReadOnlySpan<byte> data, Encoding? explicitEncoding, out TextFile textFile)
    {
        textFile = default!;
        if (IsUnsupportedUtf32(data, explicitEncoding) || HasBinaryNul(data, explicitEncoding))
            return false;

        if (explicitEncoding is not null)
        {
            try
            {
                textFile = DecodeWithExplicitEncoding(data, explicitEncoding);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        Encoding chosenEncoding;
        string decoded;

        if (data.StartsWith(TextFileEncodings.Utf16Le.Preamble))
        {
            try
            {
                chosenEncoding = TextFileEncodings.Utf16Le;
                decoded = chosenEncoding.GetString(data[chosenEncoding.Preamble.Length..]);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }
        else if (data.StartsWith(TextFileEncodings.Utf16Be.Preamble))
        {
            try
            {
                chosenEncoding = TextFileEncodings.Utf16Be;
                decoded = chosenEncoding.GetString(data[chosenEncoding.Preamble.Length..]);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }
        else if (data.StartsWith(TextFileEncodings.Utf8Bom.Preamble))
        {
            ReadOnlySpan<byte> afterBom = data[TextFileEncodings.Utf8Bom.Preamble.Length..];
            try
            {
                chosenEncoding = TextFileEncodings.Utf8Bom;
                decoded = chosenEncoding.GetString(afterBom);
            }
            catch (DecoderFallbackException)
            {
                if (!TryDecodeHeuristicFallback(data, out chosenEncoding, out decoded))
                    return false;
            }
        }
        else
        {
            try
            {
                chosenEncoding = TextFileEncodings.Utf8;
                decoded = chosenEncoding.GetString(data);
            }
            catch (DecoderFallbackException)
            {
                if (!TryDecodeHeuristicFallback(data, out chosenEncoding, out decoded))
                    return false;
            }
        }

        if (decoded.AsSpan().IndexOf('\0') >= 0)
            return false;

        var (lf, eol) = NormalizeLineEndings(decoded);
        textFile = new TextFile(lf, chosenEncoding, eol, Fingerprint(data));
        return true;
    }

    private static bool TryDecodeHeuristicFallback(ReadOnlySpan<byte> data, out Encoding encoding, out string decoded)
    {
        if (TextFileEncodings.Gb18030 is { } gb18030 &&
            TextFileEncodings.Gb18030Strict is { } gb18030Strict &&
            LooksLikeGb18030(data))
        {
            try
            {
                string candidate = gb18030Strict.GetString(data);
                if (candidate.AsSpan().IndexOf('\0') < 0)
                {
                    encoding = gb18030;
                    decoded = candidate;
                    return true;
                }
            }
            catch (DecoderFallbackException)
            {
                // Fall through to Western single-byte encoding.
            }
        }

        encoding = TextFileEncodings.Windows1252 ?? TextFileEncodings.Iso88591;
        decoded = encoding.GetString(data);
        return true;
    }

    /// <summary>
    /// Zero-allocation byte-level validator and CJK classifier for GB18030 / GBK sequences.
    /// Rejects invalid lead/trail bytes and Western Windows-1252 accented + ASCII pairs (e.g. "naïve").
    /// </summary>
    internal static bool LooksLikeGb18030(ReadOnlySpan<byte> data)
    {
        int gb2312Pairs = 0;
        int gbkHighTrailPairs = 0;
        int gbkAsciiTrailPairs = 0;
        int fourByteSeqs = 0;

        int i = 0;
        while ((uint)i < (uint)data.Length)
        {
            byte b0 = data[i];
            if (b0 < 0x80)
            {
                i++;
                continue;
            }

            if (b0 < 0x81 || b0 > 0xFE || i + 1 >= data.Length)
                return false;

            byte b1 = data[i + 1];
            if (b1 >= 0x40 && b1 <= 0xFE && b1 != 0x7F)
            {
                if (b0 >= 0xA1 && b0 <= 0xF7 && b1 >= 0xA1)
                    gb2312Pairs++;
                else if (b1 >= 0x80)
                    gbkHighTrailPairs++;
                else
                    gbkAsciiTrailPairs++;

                i += 2;
                continue;
            }

            if (b1 >= 0x30 && b1 <= 0x39)
            {
                if (i + 3 >= data.Length)
                    return false;

                byte b2 = data[i + 2];
                byte b3 = data[i + 3];
                if (b2 < 0x81 || b2 > 0xFE || b3 < 0x30 || b3 > 0x39)
                    return false;

                fourByteSeqs++;
                i += 4;
                continue;
            }

            return false;
        }

        if (fourByteSeqs > 0)
            return true;

        if (gb2312Pairs > 0 && (gb2312Pairs + gbkHighTrailPairs) >= gbkAsciiTrailPairs)
            return true;

        return gbkHighTrailPairs > 0 && gbkAsciiTrailPairs == 0;
    }

    private static bool IsUnsupportedUtf32(ReadOnlySpan<byte> data, Encoding? explicitEncoding) =>
        explicitEncoding is null &&
        (data.StartsWith(Encoding.UTF32.Preamble) || data.StartsWith(Utf32BePreamble));

    private static bool HasBinaryNul(ReadOnlySpan<byte> data, Encoding? explicitEncoding)
    {
        if (explicitEncoding is not null)
        {
            ReadOnlySpan<byte> preamble = explicitEncoding.Preamble;
            ReadOnlySpan<byte> payload = !preamble.IsEmpty && data.StartsWith(preamble)
                ? data[preamble.Length..]
                : data;

            return explicitEncoding.CodePage is 1200 or 1201
                ? ContainsUtf16Nul(payload)
                : payload.IndexOfAny(NulByteSearch) >= 0;
        }

        if (data.StartsWith(TextFileEncodings.Utf16Le.Preamble))
            return ContainsUtf16Nul(data[TextFileEncodings.Utf16Le.Preamble.Length..]);

        if (data.StartsWith(TextFileEncodings.Utf16Be.Preamble))
            return ContainsUtf16Nul(data[TextFileEncodings.Utf16Be.Preamble.Length..]);

        return data.IndexOfAny(NulByteSearch) >= 0;
    }

    private static bool ContainsUtf16Nul(ReadOnlySpan<byte> utf16Bytes)
    {
        int evenLength = utf16Bytes.Length & ~1;
        if (evenLength == 0)
            return false;

        return MemoryMarshal.Cast<byte, ushort>(utf16Bytes[..evenLength]).IndexOf((ushort)0) >= 0;
    }

    internal static (string NormalizedLf, string PredominantEol) NormalizeLineEndings(string text)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        int firstBreak = span.IndexOfAny(LineBreakChars);
        if (firstBreak < 0)
            return (text, "\n");

        int crlfCount = 0;
        int lfCount = 0;
        int crCount = 0;
        int pos = firstBreak;

        while ((uint)pos < (uint)span.Length)
        {
            char c = span[pos];
            if (c == '\r')
            {
                if ((uint)(pos + 1) < (uint)span.Length && span[pos + 1] == '\n')
                {
                    crlfCount++;
                    pos += 2;
                }
                else
                {
                    crCount++;
                    pos++;
                }
            }
            else
            {
                lfCount++;
                pos++;
            }

            if ((uint)pos >= (uint)span.Length)
                break;

            int nextOffset = span[pos..].IndexOfAny(LineBreakChars);
            if (nextOffset < 0)
                break;

            pos += nextOffset;
        }

        // Zero-copy fast path when already pure LF.
        if (crlfCount == 0 && crCount == 0)
            return (text, "\n");

        // Single-pass allocation: each "\r\n" reduces length by 1; lone '\r' maps 1:1 to '\n'.
        int targetLength = text.Length - crlfCount;
        string normalized = string.Create(targetLength, text, static (dst, src) =>
        {
            ReadOnlySpan<char> remaining = src.AsSpan();
            int dstPos = 0;

            while (!remaining.IsEmpty)
            {
                int crIdx = remaining.IndexOf('\r');
                if (crIdx < 0)
                {
                    remaining.CopyTo(dst[dstPos..]);
                    break;
                }

                if (crIdx > 0)
                {
                    remaining[..crIdx].CopyTo(dst[dstPos..]);
                    dstPos += crIdx;
                }

                dst[dstPos++] = '\n';

                if ((uint)(crIdx + 1) < (uint)remaining.Length && remaining[crIdx + 1] == '\n')
                    remaining = remaining[(crIdx + 2)..];
                else
                    remaining = remaining[(crIdx + 1)..];
            }
        });

        string predominantEol = crlfCount > 0 && crlfCount >= lfCount ? "\r\n" : "\n";
        return (normalized, predominantEol);
    }

    private async Task<TextFile> ReplaceAsync(string path, TextFile baseline, string text, CancellationToken cancellation)
    {
        if (text.AsSpan().IndexOf('\0') >= 0)
            throw new InvalidDataException(NullCharsMessage());

        Encoding encoding = baseline.Encoding;
        string eol = baseline.Eol;
        long totalSize = ComputeEncodedByteCount(encoding, text, eol);
        CheckLength(totalSize);

        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".awacode-{Guid.NewGuid():N}.tmp");
        string fingerprint = await WriteEncodedTempFileAsync(temp, encoding, eol, text, cancellation).ConfigureAwait(false);
        bool created = true;

        try
        {
            // Revalidate immediately before replacement via streaming SHA-256 so unchanged files
            // avoid allocating a full-file read buffer and decoding UTF-16 strings.
            // Fall back to full ReadAsync / ReadWithEncodingAsync only when a real conflict exists.
            string diskFingerprint = await ComputeDiskFingerprintAsync(path, encoding, cancellation).ConfigureAwait(false);
            if (!string.Equals(diskFingerprint, baseline.Fingerprint, StringComparison.Ordinal))
            {
                TextFile disk = encoding.CodePage is 65001 or 1200 or 1201
                    ? await ReadAsync(path, cancellation).ConfigureAwait(false)
                    : await ReadWithEncodingAsync(path, encoding, cancellation).ConfigureAwait(false);
                if (!string.Equals(disk.Fingerprint, baseline.Fingerprint, StringComparison.Ordinal))
                    throw new FileConflictException(path, disk,
                        Message("file.diskChanged", "{0} changed on disk; the file was not overwritten.", Path.GetFileName(path)));
            }

            if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                throw new UnauthorizedAccessException(ReadOnlyFileMessage());
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            cancellation.ThrowIfCancellationRequested();
            File.Replace(temp, path, null);
            created = false;
            return baseline with { Text = text, Fingerprint = fingerprint };
        }
        finally
        {
            if (created)
                TryDeleteFile(temp);
        }
    }

    private async Task<TextFile> WriteNewFileCoreAsync(string path, TextFile baseline, string text, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(text);

        if (text.AsSpan().IndexOf('\0') >= 0)
            throw new InvalidDataException(NullCharsMessage());

        string fullPath = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(fullPath)
            ?? throw new IOException(Message("file.targetDirectoryUnknown", "Could not determine the target directory."));
        Directory.CreateDirectory(dir);

        Encoding encoding = baseline.Encoding;
        string eol = baseline.Eol;
        long totalSize = ComputeEncodedByteCount(encoding, text, eol);
        CheckLength(totalSize);

        string temp = Path.Combine(dir, $".awacode-{Guid.NewGuid():N}.tmp");
        string fingerprint = await WriteEncodedTempFileAsync(temp, encoding, eol, text, cancellation).ConfigureAwait(false);
        bool created = true;

        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (File.Exists(fullPath))
            {
                FileAttributes attrs = File.GetAttributes(fullPath);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new IOException(OpenLinkTargetMessage());
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    throw new UnauthorizedAccessException(ReadOnlyFileMessage());
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temp, File.GetUnixFileMode(fullPath));

                File.Replace(temp, fullPath, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temp, fullPath, overwrite: true);
            }

            created = false;
            return baseline with { Text = text, Fingerprint = fingerprint };
        }
        finally
        {
            if (created)
                TryDeleteFile(temp);
        }
    }

    private async Task<string> ComputeDiskFingerprintAsync(
        string path,
        Encoding baselineEncoding,
        CancellationToken cancellation)
    {
        EnsureNotReparsePoint(path);

        await using var input = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (baselineEncoding.CodePage is 65001 or 1200 or 1201)
            CheckLength(input.Length);
        else if (input.Length > MaxLargeReadOnlyBytes)
            throw new InvalidDataException(EncodingSizeLimitMessage());

        byte[] hash = await SHA256.HashDataAsync(input, cancellation).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static long ComputeEncodedByteCount(Encoding encoding, string text, string eol)
    {
        long total = encoding.Preamble.Length;
        if (text.Length == 0)
            return total;

        ReadOnlySpan<char> span = text.AsSpan();
        if (string.Equals(eol, "\n", StringComparison.Ordinal) || span.IndexOf('\n') < 0)
            return checked(total + encoding.GetByteCount(span));

        ReadOnlySpan<char> eolSpan = eol.AsSpan();
        Encoder encoder = encoding.GetEncoder();
        int pos = 0;
        while (pos < span.Length)
        {
            int rel = span.Slice(pos).IndexOf('\n');
            if (rel < 0)
                return checked(total + encoder.GetByteCount(span.Slice(pos), flush: true));

            if (rel > 0)
                total = checked(total + encoder.GetByteCount(span.Slice(pos, rel), flush: false));

            bool isLast = pos + rel + 1 == span.Length;
            total = checked(total + encoder.GetByteCount(eolSpan, flush: isLast));
            pos += rel + 1;
        }

        return total;
    }

    private static async Task<string> WriteEncodedTempFileAsync(
        string tempPath,
        Encoding encoding,
        string eol,
        string text,
        CancellationToken cancellation)
    {
        var options = CreateTempFileStreamOptions();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingWriteBufferBytes);
        bool created = false;
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var stream = new FileStream(tempPath, options))
            {
                created = true;
                int buffered = 0;

                int preambleLen = CopyPreambleToBuffer(encoding, buffer);
                if (preambleLen > 0)
                    buffered = preambleLen;

                if (text.Length > 0)
                {
                    Encoder encoder = encoding.GetEncoder();
                    bool replaceEol = !string.Equals(eol, "\n", StringComparison.Ordinal) &&
                                      text.IndexOf('\n') >= 0;

                    if (!replaceEol)
                    {
                        int offset = 0;
                        while (true)
                        {
                            bool done = EncodeIntoBuffer(
                                encoder, text, ref offset, text.Length, flushAtEnd: true,
                                buffer, StreamingWriteBufferBytes, ref buffered);

                            if (done)
                                break;

                            if (buffered > 0)
                            {
                                hasher.AppendData(buffer, 0, buffered);
                                await stream.WriteAsync(buffer.AsMemory(0, buffered), cancellation).ConfigureAwait(false);
                                buffered = 0;
                            }
                        }
                    }
                    else
                    {
                        int pos = 0;
                        while (pos < text.Length)
                        {
                            int nextLf = text.IndexOf('\n', pos);
                            if (nextLf < 0)
                            {
                                int segOffset = pos;
                                while (true)
                                {
                                    bool done = EncodeIntoBuffer(
                                        encoder, text, ref segOffset, text.Length, flushAtEnd: true,
                                        buffer, StreamingWriteBufferBytes, ref buffered);
                                    if (done)
                                        break;
                                    if (buffered > 0)
                                    {
                                        hasher.AppendData(buffer, 0, buffered);
                                        await stream.WriteAsync(buffer.AsMemory(0, buffered), cancellation).ConfigureAwait(false);
                                        buffered = 0;
                                    }
                                }
                                break;
                            }

                            if (nextLf > pos)
                            {
                                int segOffset = pos;
                                while (true)
                                {
                                    bool done = EncodeIntoBuffer(
                                        encoder, text, ref segOffset, nextLf, flushAtEnd: false,
                                        buffer, StreamingWriteBufferBytes, ref buffered);
                                    if (done)
                                        break;
                                    if (buffered > 0)
                                    {
                                        hasher.AppendData(buffer, 0, buffered);
                                        await stream.WriteAsync(buffer.AsMemory(0, buffered), cancellation).ConfigureAwait(false);
                                        buffered = 0;
                                    }
                                }
                            }

                            bool isLast = nextLf + 1 == text.Length;
                            int eolOffset = 0;
                            while (true)
                            {
                                bool done = EncodeIntoBuffer(
                                    encoder, eol, ref eolOffset, eol.Length, flushAtEnd: isLast,
                                    buffer, StreamingWriteBufferBytes, ref buffered);
                                if (done)
                                    break;
                                if (buffered > 0)
                                {
                                    hasher.AppendData(buffer, 0, buffered);
                                    await stream.WriteAsync(buffer.AsMemory(0, buffered), cancellation).ConfigureAwait(false);
                                    buffered = 0;
                                }
                            }

                            if (buffered >= StreamingWriteBufferBytes - 32)
                            {
                                hasher.AppendData(buffer, 0, buffered);
                                await stream.WriteAsync(buffer.AsMemory(0, buffered), cancellation).ConfigureAwait(false);
                                buffered = 0;
                            }

                            pos = nextLf + 1;
                        }
                    }
                }

                if (buffered > 0)
                {
                    hasher.AppendData(buffer, 0, buffered);
                    await stream.WriteAsync(buffer.AsMemory(0, buffered), cancellation).ConfigureAwait(false);
                }

                stream.Flush(flushToDisk: true);
            }

            return FinalizeUppercaseHex(hasher);
        }
        catch
        {
            if (created)
                TryDeleteFile(tempPath);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        static int CopyPreambleToBuffer(Encoding enc, byte[] dst)
        {
            ReadOnlySpan<byte> p = enc.Preamble;
            if (p.IsEmpty)
                return 0;
            p.CopyTo(dst);
            return p.Length;
        }

        static bool EncodeIntoBuffer(
            Encoder enc,
            string source,
            ref int charOffset,
            int charEnd,
            bool flushAtEnd,
            byte[] dst,
            int dstCapacity,
            ref int buffered)
        {
            ReadOnlySpan<char> remaining = source.AsSpan(charOffset, charEnd - charOffset);
            enc.Convert(
                remaining,
                dst.AsSpan(buffered, dstCapacity - buffered),
                flushAtEnd,
                out int charsUsed,
                out int bytesUsed,
                out bool completed);
            charOffset += charsUsed;
            buffered += bytesUsed;
            return completed && charOffset >= charEnd;
        }

        static string FinalizeUppercaseHex(IncrementalHash hasher)
        {
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            hasher.GetHashAndReset(hash);
            return Convert.ToHexString(hash);
        }
    }

    private static FileStreamOptions CreateTempFileStreamOptions()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    private string Message(string key, string english) => localizer.Text(key, english);

    private string Message(string key, string englishFormat, params ReadOnlySpan<object?> args) =>
        localizer.Text(key, englishFormat, args);

    private string ChangedDuringReadMessage() =>
        Message("file.changedDuringRead", "The file changed while it was being read. Try again.");

    private string BinaryNotEditableMessage() =>
        Message("file.binaryNotEditable", "Binary files cannot be edited as text.");

    private string NullCharsMessage() =>
        Message("encoding.nullChars", "Text contains null characters and was not written.");

    private string ReadOnlyFileMessage() => Message("encoding.fileReadOnly", "The file is read-only.");

    private string OpenLinkTargetMessage() =>
        Message("file.openLinkTarget", "Open the file the link points to directly.");

    private string EncodingSizeLimitMessage() =>
        Message("file.encodingTooLarge", "Only text files up to 32 MiB are currently supported.");

    private void EnsureNotReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException(OpenLinkTargetMessage());
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private void CheckLength(long size)
    {
        if (size > MaxBytes)
            throw new InvalidDataException(Message("encoding.tooLarge", "Only text files up to 4 MiB are currently supported."));
    }

    private static string Fingerprint(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash);
    }
}
