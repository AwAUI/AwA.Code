using System.Security.Cryptography;
using System.Text;

namespace AwA.Code.Core;

public sealed record TextFile(string Text, Encoding Encoding, string Eol, string Fingerprint)
{
    public string EncodingLabel => Encoding.CodePage switch
    {
        1200 => "UTF-16 LE",
        1201 => "UTF-16 BE",
        _ => Encoding.Preamble.IsEmpty ? "UTF-8" : "UTF-8 BOM",
    };
}

public interface ITextFiles
{
    Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default);
    Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default);
}

public sealed class FileConflictException(string path, TextFile disk)
    : IOException($"磁盘上的 {Path.GetFileName(path)} 已更改，未覆盖文件。")
{
    public TextFile Disk { get; } = disk;
}

public sealed class LocalTextFiles : ITextFiles
{
    // Current Arc public notifications materialize the entire buffer on each edit.
    public const int MaxBytes = 4 * 1024 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf8Bom = new UTF8Encoding(true, true);
    private static readonly Encoding Utf16Le = new UnicodeEncoding(false, true, true);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(true, true, true);

    public async Task<TextFile> ReadAsync(string path, CancellationToken cancellation = default)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("请直接打开链接指向的原文件。");

        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        CheckLength(input.Length);
        byte[] bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
        if (input.Length != bytes.Length) throw new IOException("读取时文件发生变化，请重试。");
        return Decode(bytes);
    }

    private static TextFile Decode(byte[] bytes)
    {
        ReadOnlySpan<byte> data = bytes;
        if (data.StartsWith(Encoding.UTF32.Preamble) || data.StartsWith(new byte[] { 0, 0, 0xfe, 0xff }))
            throw new InvalidDataException("暂不支持 UTF-32 文件。");
        var encoding = data.StartsWith(Utf8Bom.Preamble) ? Utf8Bom
            : data.StartsWith(Utf16Le.Preamble) ? Utf16Le
            : data.StartsWith(Utf16Be.Preamble) ? Utf16Be : Utf8;
        string text;
        try { text = encoding.GetString(data[encoding.Preamble.Length..]); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("无法按 UTF-8 或带 BOM 的 UTF-16 解码。", ex); }
        if (text.Contains('\0')) throw new InvalidDataException("不能以文本方式编辑二进制文件。");

        // Match VS Code: open mixed-EOL (CRLF + LF) and CR-only files cleanly by normalizing
        // line breaks to LF in the editor buffer while selecting the predominant EOL (never modifying disk on open).
        var (lf, eol) = NormalizeLineEndings(text);
        return new TextFile(lf, encoding, eol, Fingerprint(bytes));
    }

    private static (string NormalizedLf, string PredominantEol) NormalizeLineEndings(string text)
    {
        var span = text.AsSpan();
        int crlfCount = 0;
        int lfCount = 0;
        int crCount = 0;

        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c == '\r')
            {
                if (i + 1 < span.Length && span[i + 1] == '\n')
                {
                    crlfCount++;
                    i++;
                }
                else
                {
                    crCount++;
                }
            }
            else if (c == '\n')
            {
                lfCount++;
            }
        }

        if (crlfCount == 0 && crCount == 0)
            return (text, "\n");

        string normalized = crlfCount > 0 ? text.Replace("\r\n", "\n") : text;
        if (crCount > 0)
            normalized = normalized.Replace('\r', '\n');

        string predominantEol = crlfCount > 0 && crlfCount >= lfCount ? "\r\n" : "\n";
        return (normalized, predominantEol);
    }

    public Task<TextFile> WriteAsync(string path, TextFile baseline, string text, CancellationToken cancellation = default) =>
        Task.Run(() => ReplaceAsync(path, baseline, text, cancellation), cancellation);

    private async Task<TextFile> ReplaceAsync(string path, TextFile baseline, string text, CancellationToken cancellation)
    {
        if (text.Contains('\0')) throw new InvalidDataException("文本含有空字符，未写入文件。");
        var output = baseline.Eol == "\n" ? text : text.Replace("\n", baseline.Eol);
        var encoding = baseline.Encoding;
        int size = checked(encoding.Preamble.Length + encoding.GetByteCount(output));
        CheckLength(size);
        var bytes = new byte[size];
        encoding.Preamble.CopyTo(bytes);
        encoding.GetBytes(output, bytes.AsSpan(encoding.Preamble.Length));

        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".awacode-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        bool created = false;
        try
        {
            await using (var stream = new FileStream(temp, options))
            {
                created = true;
                await stream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            // Revalidate immediately before replacement. A portable filesystem has no atomic CAS.
            var disk = await ReadAsync(path, cancellation).ConfigureAwait(false);
            if (disk.Fingerprint != baseline.Fingerprint) throw new FileConflictException(path, disk);
            if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                throw new UnauthorizedAccessException("文件是只读的。");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            cancellation.ThrowIfCancellationRequested();
            File.Replace(temp, path, null);
            created = false;
            return baseline with { Text = text, Fingerprint = Fingerprint(bytes) };
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }

    private static void CheckLength(long size)
    {
        if (size > MaxBytes) throw new InvalidDataException("当前仅支持不超过 4 MiB 的文本文件。");
    }

    private static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
