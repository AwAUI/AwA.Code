using System.Buffers;
using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace AwA.Code.Core.Fonts;

/// <summary>Family name and pitch of one face inside a TrueType/OpenType font file.</summary>
public readonly record struct SfntFaceFamily(string Family, bool IsMonospace);

/// <summary>
/// Minimal, read-only sfnt (TrueType / OpenType / collection) reader that extracts only what the font picker needs:
/// the family name (<c>name</c> IDs 16 then 1, English preferred, mirroring how AwAUI indexes system fonts) and
/// whether the face is monospaced (<c>post.isFixedPitch</c>, an <c>OS/2</c> PANOSE "monospaced" proportion, or a
/// uniform advance width across the first horizontal metrics, which catches older fonts such as Monaco and Courier
/// that set neither flag).
/// <para>
/// It reads the header, table directory and three small tables with positional reads through a pooled buffer, so
/// enumerating hundreds of system fonts never maps or parses glyph data. Malformed files yield no faces.
/// </para>
/// </summary>
public static class SfntFamilyReader
{
    private const uint TrueTypeVersion = 0x00010000;
    private const uint TrueTag = 0x74727565;   // 'true'
    private const uint OttoTag = 0x4F54544F;   // 'OTTO'
    private const uint TtcfTag = 0x74746366;   // 'ttcf'
    private const uint NameTag = 0x6E616D65;   // 'name'
    private const uint PostTag = 0x706F7374;   // 'post'
    private const uint Os2Tag = 0x4F532F32;    // 'OS/2'
    private const uint HheaTag = 0x68686561;   // 'hhea'
    private const uint HmtxTag = 0x686D7478;   // 'hmtx'

    /// <summary>Horizontal metrics sampled for the uniform-advance check (4 bytes each, so at most 1 KiB is read).</summary>
    private const int MaxSampledMetrics = 256;
    private const int MinSampledAdvances = 16;

    private const int MaxTables = 1024;
    private const int MaxFaces = 4096;
    private const int MaxNameTableBytes = 4 * 1024 * 1024;

    private const int NameIdFamily = 1;
    private const int NameIdTypographicFamily = 16;

    /// <summary>
    /// Reads every face of <paramref name="path"/>. Returns an empty list when the file cannot be read or parsed.
    /// </summary>
    public static IReadOnlyList<SfntFaceFamily> ReadFaces(string path)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = RandomAccess.GetLength(handle);
            if (length < 12)
                return [];

            ReadExactly(handle, buffer, 0, 12);
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(buffer);
            if (tag != TtcfTag)
                return TryReadFace(handle, length, 0, ref buffer) is { } single ? [single] : [];

            uint count = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8));
            if (count == 0 || count > MaxFaces || 12L + count * 4L > length)
                return [];

            Ensure(ref buffer, (int)count * 4);
            ReadExactly(handle, buffer, 12, (int)count * 4);
            var offsets = new uint[count];
            for (int i = 0; i < offsets.Length; i++)
                offsets[i] = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(i * 4));

            List<SfntFaceFamily> faces = [with(capacity: offsets.Length)];
            for (int i = 0; i < offsets.Length; i++)
            {
                if (TryReadFace(handle, length, offsets[i], ref buffer) is { } face)
                    faces.Add(face);
            }
            return faces;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or NotSupportedException)
        {
            return [];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Picks the family name from a raw <c>name</c> table: typographic family (ID 16) first, then the legacy family
    /// (ID 1). Windows Unicode English records win over other Windows, Unicode and Macintosh Roman records.
    /// </summary>
    public static string? ReadFamilyName(ReadOnlySpan<byte> nameTable)
    {
        var name = ReadName(nameTable, NameIdTypographicFamily) ?? ReadName(nameTable, NameIdFamily);
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    /// <summary>
    /// Monospace detection: <c>post.isFixedPitch</c> (offset 12) is non-zero, or <c>OS/2</c> PANOSE declares
    /// a Latin text family (<c>bFamilyType == 2</c>) with monospaced proportion (<c>bProportion == 9</c>).
    /// </summary>
    public static bool IsMonospace(ReadOnlySpan<byte> postTable, ReadOnlySpan<byte> os2Table)
    {
        if (postTable.Length >= 16 && BinaryPrimitives.ReadUInt32BigEndian(postTable[12..]) != 0)
            return true;
        // OS/2: version(2) xAvgCharWidth(2) weight(2) width(2) fsType(2) 10 x int16 subscript/superscript/strikeout
        // fields (20) sFamilyClass(2) => panose starts at offset 32; bFamilyType = [32], bProportion = [35].
        return os2Table.Length >= 42 && os2Table[32] == 2 && os2Table[35] == 9;
    }

    /// <summary>
    /// Fallback pitch check on raw <c>hmtx</c> records: the most common non-zero advance width covers at least 90% of
    /// the sampled glyphs. Proportional Latin fonts score far lower (Helvetica, Arial, Times about 25%), while
    /// monospaced fonts that lack the flags score 95-100%.
    /// </summary>
    public static bool HasUniformAdvance(ReadOnlySpan<byte> hmtx)
    {
        int count = Math.Min(hmtx.Length / 4, MaxSampledMetrics);
        Span<ushort> advances = stackalloc ushort[MaxSampledMetrics];
        int n = 0;
        for (int i = 0; i < count; i++)
        {
            ushort advance = BinaryPrimitives.ReadUInt16BigEndian(hmtx[(i * 4)..]);
            if (advance != 0)
                advances[n++] = advance;
        }
        if (n < MinSampledAdvances)
            return false;

        var sample = advances[..n];
        sample.Sort();
        int best = 1, run = 1;
        for (int i = 1; i < sample.Length; i++)
        {
            run = sample[i] == sample[i - 1] ? run + 1 : 1;
            if (run > best)
                best = run;
        }
        return best * 10 >= n * 9;
    }

    private static SfntFaceFamily? TryReadFace(SafeFileHandle handle, long fileLength, long offset, ref byte[] buffer)
    {
        if (offset < 0 || offset + 12 > fileLength)
            return null;

        ReadExactly(handle, buffer, offset, 12);
        uint version = BinaryPrimitives.ReadUInt32BigEndian(buffer);
        if (version is not (TrueTypeVersion or TrueTag or OttoTag))
            return null;

        int numTables = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(4));
        if (numTables <= 0 || numTables > MaxTables || offset + 12L + numTables * 16L > fileLength)
            return null;

        Ensure(ref buffer, numTables * 16);
        ReadExactly(handle, buffer, offset + 12, numTables * 16);

        (long Offset, int Length) name = default, post = default, os2 = default, hhea = default, hmtx = default;
        for (int i = 0; i < numTables; i++)
        {
            var rec = buffer.AsSpan(i * 16, 16);
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(rec);
            long tableOffset = BinaryPrimitives.ReadUInt32BigEndian(rec[8..]);
            long tableLength = BinaryPrimitives.ReadUInt32BigEndian(rec[12..]);
            if (tableLength <= 0 || tableOffset + tableLength > fileLength)
                continue;

            switch (tag)
            {
                case NameTag when tableLength <= MaxNameTableBytes:
                    name = (tableOffset, (int)tableLength);
                    break;
                case PostTag:
                    post = (tableOffset, (int)Math.Min(tableLength, 16));
                    break;
                case Os2Tag:
                    os2 = (tableOffset, (int)Math.Min(tableLength, 42));
                    break;
                case HheaTag:
                    hhea = (tableOffset, (int)Math.Min(tableLength, 36));
                    break;
                case HmtxTag:
                    hmtx = (tableOffset, (int)Math.Min(tableLength, MaxSampledMetrics * 4));
                    break;
            }
        }

        if (name.Length == 0)
            return null;

        Span<byte> post16 = stackalloc byte[16];
        Span<byte> os242 = stackalloc byte[42];
        var postSpan = ReadSmall(handle, post, post16);
        var os2Span = ReadSmall(handle, os2, os242);
        bool monospace = IsMonospace(postSpan, os2Span);
        if (!monospace && hmtx.Length > 0)
        {
            Span<byte> hhea36 = stackalloc byte[36];
            var hheaSpan = ReadSmall(handle, hhea, hhea36);
            if (hheaSpan.Length >= 36)
            {
                int metrics = BinaryPrimitives.ReadUInt16BigEndian(hheaSpan[34..]);
                int sampleBytes = Math.Min(hmtx.Length, Math.Min(metrics, MaxSampledMetrics) * 4);
                Span<byte> hmtxBytes = stackalloc byte[MaxSampledMetrics * 4];
                monospace = HasUniformAdvance(ReadSmall(handle, (hmtx.Offset, sampleBytes), hmtxBytes));
            }
        }

        Ensure(ref buffer, name.Length);
        ReadExactly(handle, buffer, name.Offset, name.Length);
        var family = ReadFamilyName(buffer.AsSpan(0, name.Length));
        return family is null ? null : new SfntFaceFamily(family, monospace);
    }

    private static ReadOnlySpan<byte> ReadSmall(SafeFileHandle handle, (long Offset, int Length) table, Span<byte> destination)
    {
        if (table.Length <= 0)
            return [];
        var target = destination[..table.Length];
        int read = 0;
        while (read < target.Length)
        {
            int n = RandomAccess.Read(handle, target[read..], table.Offset + read);
            if (n <= 0)
                return [];
            read += n;
        }
        return target;
    }

    private static string? ReadName(ReadOnlySpan<byte> table, int nameId)
    {
        if (table.Length < 6)
            return null;

        int count = BinaryPrimitives.ReadUInt16BigEndian(table[2..]);
        int storage = BinaryPrimitives.ReadUInt16BigEndian(table[4..]);
        int bestScore = -1, bestOffset = 0, bestLength = 0;
        bool bestUtf16 = false;
        for (int i = 0; i < count; i++)
        {
            int rec = 6 + i * 12;
            if (rec + 12 > table.Length)
                break;
            if (BinaryPrimitives.ReadUInt16BigEndian(table[(rec + 6)..]) != nameId)
                continue;

            int platform = BinaryPrimitives.ReadUInt16BigEndian(table[rec..]);
            int encoding = BinaryPrimitives.ReadUInt16BigEndian(table[(rec + 2)..]);
            int language = BinaryPrimitives.ReadUInt16BigEndian(table[(rec + 4)..]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(table[(rec + 8)..]);
            int offset = storage + BinaryPrimitives.ReadUInt16BigEndian(table[(rec + 10)..]);
            if (length == 0 || offset + length > table.Length)
                continue;

            int score;
            bool utf16;
            if (platform == 3 && encoding is 0 or 1 or 10)
            {
                score = language == 0x0409 ? 40 : 30;
                utf16 = true;
            }
            else if (platform == 0)
            {
                score = 20;
                utf16 = true;
            }
            else if (platform == 1 && encoding == 0)
            {
                score = language == 0 ? 10 : 5;
                utf16 = false;
            }
            else
            {
                continue;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestOffset = offset;
                bestLength = length;
                bestUtf16 = utf16;
            }
        }

        if (bestScore < 0)
            return null;

        var bytes = table.Slice(bestOffset, bestLength);
        return bestUtf16 ? DecodeUtf16BigEndian(bytes) : DecodeLatin1(bytes);
    }

    private static string DecodeUtf16BigEndian(ReadOnlySpan<byte> bytes) =>
        System.Text.Encoding.BigEndianUnicode.GetString(bytes[..(bytes.Length & ~1)]);

    // Mac Roman family names are ASCII in practice; Latin-1 keeps the ASCII range exact without a codepage table.
    private static string DecodeLatin1(ReadOnlySpan<byte> bytes) => System.Text.Encoding.Latin1.GetString(bytes);

    private static void Ensure(ref byte[] buffer, int size)
    {
        if (buffer.Length >= size)
            return;
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = ArrayPool<byte>.Shared.Rent(size);
    }

    private static void ReadExactly(SafeFileHandle handle, byte[] buffer, long fileOffset, int count)
    {
        int bufferOffset = 0;
        while (count > 0)
        {
            int read = RandomAccess.Read(handle, buffer.AsSpan(bufferOffset, count), fileOffset);
            if (read <= 0)
                throw new EndOfStreamException();
            bufferOffset += read;
            fileOffset += read;
            count -= read;
        }
    }
}
