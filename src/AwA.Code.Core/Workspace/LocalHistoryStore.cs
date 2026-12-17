using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AwA.Code.Core.Git;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Workspace;

/// <summary>
/// Immutable metadata for a single VS Code-style Local File History snapshot persisted on disk.
/// </summary>
public sealed record LocalHistoryEntry(
    string Id,
    string FilePath,
    string FileName,
    string SnapshotPath,
    DateTimeOffset TimestampUtc,
    string Source,
    string ContentSha256,
    long ByteLength,
    string? Label = null);

/// <summary>
/// Discriminator for unified Timeline entries merging Git commit history and Local File History.
/// </summary>
public enum UnifiedTimelineEntryKind
{
    GitCommit = 0,
    LocalHistory = 1,
}

/// <summary>
/// Unified chronologically merged Timeline entry representing either a Git commit or a Local File History snapshot.
/// </summary>
public sealed record UnifiedTimelineEntry(
    UnifiedTimelineEntryKind Kind,
    string Id,
    string Title,
    string Subtitle,
    DateTimeOffset TimestampUtc,
    string? CommitHash = null,
    LocalHistoryEntry? LocalHistory = null);

/// <summary>
/// Reflection-free, thread-safe, atomic VS Code-style Local File History snapshot store.
/// Persists per-file metadata and immutable UTF-8 content snapshots under
/// <c>&lt;rootDirectory&gt;/&lt;fileHash16&gt;/entries.json</c> (schemaVersion 1) and
/// <c>&lt;rootDirectory&gt;/&lt;fileHash16&gt;/&lt;entryId&gt;.snap</c>.
/// </summary>
public sealed class LocalHistoryStore : IDisposable
{
    public const int CurrentSchemaVersion = 1;
    public const string EntriesFileName = "entries.json";
    public const int DefaultMaxEntriesPerFile = 50;
    public const long DefaultMaxFileSizeBytes = 256 * 1024;
    private const int MaxIndexFileBytes = 4 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 32,
    };

    private static readonly JsonWriterOptions WriteOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SemaphoreSlim ioLock = new(1, 1);
    private int disposed;

    public LocalHistoryStore(
        string rootDirectory,
        int maxEntriesPerFile = DefaultMaxEntriesPerFile,
        long maxFileSizeBytes = DefaultMaxFileSizeBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxEntriesPerFile, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxFileSizeBytes, 0);

        RootDirectory = Path.GetFullPath(rootDirectory.Trim());
        MaxEntriesPerFile = maxEntriesPerFile;
        MaxFileSizeBytes = maxFileSizeBytes;
    }

    public string RootDirectory { get; }
    public int MaxEntriesPerFile { get; }
    public long MaxFileSizeBytes { get; }

    /// <summary>
    /// Computes the deterministic <c>&lt;rootDirectory&gt;/&lt;fileHash16&gt;</c> storage directory
    /// for <paramref name="filePath"/> using symlink-safe canonicalization.
    /// </summary>
    public string GetFileHistoryDirectory(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var canonical = CodeWorkspaceFile.CanonicalizePath(filePath);
        return GetBucketDirectoryForCanonicalPath(canonical);
    }

    /// <summary>
    /// Records a local history snapshot for <paramref name="filePath"/>.
    /// Returns <see langword="null"/> when UTF-8 content exceeds <see cref="MaxFileSizeBytes"/>.
    /// Deduplicates consecutive saves whose SHA-256 hash matches the latest surviving snapshot
    /// without writing a duplicate <c>.snap</c> file, enforces <see cref="MaxEntriesPerFile"/>
    /// retention with orphaned <c>.snap</c> cleanup, and recovers cleanly from corrupt <c>entries.json</c>.
    /// </summary>
    public async Task<LocalHistoryEntry?> RecordSnapshotAsync(
        string filePath,
        string content,
        string source = "save",
        string? label = null,
        DateTimeOffset? timestampUtc = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(content);
        ct.ThrowIfCancellationRequested();

        // Reject oversized content BEFORE allocating or encoding UTF-8 bytes.
        // Every UTF-16 char encodes to >= 1 UTF-8 byte, so char length > MaxFileSizeBytes is guaranteed oversized.
        if (content.Length > MaxFileSizeBytes)
            return null;

        int byteCount = Utf8NoBom.GetByteCount(content);
        if (byteCount > MaxFileSizeBytes)
            return null;

        byte[]? rentedBytes = byteCount > 0 ? ArrayPool<byte>.Shared.Rent(byteCount) : null;
        try
        {
            if (rentedBytes is not null)
                Utf8NoBom.GetBytes(content.AsSpan(), rentedBytes.AsSpan(0, byteCount));

            var contentSha256 = ComputeSha256HexLower(
                rentedBytes is not null ? rentedBytes.AsSpan(0, byteCount) : ReadOnlySpan<byte>.Empty);
            var canonicalPath = CodeWorkspaceFile.CanonicalizePath(filePath);
            var fileName = Path.GetFileName(canonicalPath);
            if (string.IsNullOrEmpty(fileName))
                fileName = canonicalPath;

            var normalizedSource = string.IsNullOrWhiteSpace(source) ? "save" : source.Trim();
            var normalizedLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
            var effectiveTimestamp = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
            var bucketDir = GetBucketDirectoryForCanonicalPath(canonicalPath);
            var indexPath = Path.Combine(bucketDir, EntriesFileName);

            await ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();

                var existing = await ReadEntriesSafeAsync(bucketDir, indexPath, canonicalPath, ct).ConfigureAwait(false);
                var surviving = FilterExistingSnapshotsAndSortNewestFirst(existing);

                // Deduplicate consecutive identical content against the latest surviving snapshot.
                if (surviving.Count > 0 &&
                    string.Equals(surviving[0].ContentSha256, contentSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return surviving[0];
                }

                Directory.CreateDirectory(bucketDir);

                var entryId = GenerateEntryId(effectiveTimestamp);
                var snapshotPath = Path.Combine(bucketDir, $"{entryId}.snap");
                ReadOnlyMemory<byte> payloadMemory = rentedBytes is not null
                    ? rentedBytes.AsMemory(0, byteCount)
                    : ReadOnlyMemory<byte>.Empty;
                await WriteBytesAtomicallyAsync(snapshotPath, payloadMemory, ct).ConfigureAwait(false);

                var created = new LocalHistoryEntry(
                    Id: entryId,
                    FilePath: canonicalPath,
                    FileName: fileName,
                    SnapshotPath: snapshotPath,
                    TimestampUtc: effectiveTimestamp,
                    Source: normalizedSource,
                    ContentSha256: contentSha256,
                    ByteLength: byteCount,
                    Label: normalizedLabel);

                var updated = new List<LocalHistoryEntry>(surviving.Count + 1) { created };
                updated.AddRange(surviving);
                SortNewestFirstInPlace(updated);

                List<LocalHistoryEntry>? evicted = null;
                if (updated.Count > MaxEntriesPerFile)
                {
                    evicted = updated.GetRange(MaxEntriesPerFile, updated.Count - MaxEntriesPerFile);
                    updated.RemoveRange(MaxEntriesPerFile, updated.Count - MaxEntriesPerFile);
                }

                var indexPayload = SerializeIndexUtf8(canonicalPath, updated);
                await WriteBytesAtomicallyAsync(indexPath, indexPayload, ct).ConfigureAwait(false);

                if (evicted is not null)
                {
                    for (int i = 0; i < evicted.Count; i++)
                        TryDeleteFileQuietly(evicted[i].SnapshotPath);
                }

                CleanupOrphanedSnapshots(bucketDir, updated);
                return created;
            }
            finally
            {
                ioLock.Release();
            }
        }
        finally
        {
            if (rentedBytes is not null)
                ArrayPool<byte>.Shared.Return(rentedBytes);
        }
    }

    /// <summary>
    /// Lists all surviving local history snapshots for <paramref name="filePath"/> ordered newest-first,
    /// filtering out entries whose <c>.snap</c> file no longer exists on disk and recovering gracefully
    /// from missing or corrupt <c>entries.json</c>.
    /// </summary>
    public async Task<IReadOnlyList<LocalHistoryEntry>> ListEntriesAsync(
        string filePath,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ct.ThrowIfCancellationRequested();

        var canonicalPath = CodeWorkspaceFile.CanonicalizePath(filePath);
        var bucketDir = GetBucketDirectoryForCanonicalPath(canonicalPath);
        var indexPath = Path.Combine(bucketDir, EntriesFileName);

        await ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            var entries = await ReadEntriesSafeAsync(bucketDir, indexPath, canonicalPath, ct).ConfigureAwait(false);
            if (entries.Count == 0)
                return Array.Empty<LocalHistoryEntry>();

            var surviving = FilterExistingSnapshotsAndSortNewestFirst(entries);
            return surviving.Count == 0 ? Array.Empty<LocalHistoryEntry>() : surviving;
        }
        finally
        {
            ioLock.Release();
        }
    }

    /// <summary>
    /// Reads the UTF-8 text content of a recorded snapshot, returning <see langword="null"/> if the
    /// underlying <c>.snap</c> file is missing on disk.
    /// </summary>
    public async Task<string?> ReadSnapshotTextAsync(
        LocalHistoryEntry entry,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(entry);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(entry.SnapshotPath) || !File.Exists(entry.SnapshotPath))
            return null;

        try
        {
            return await File.ReadAllTextAsync(entry.SnapshotPath, Utf8NoBom, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes a single local history entry and its <c>.snap</c> file atomically.
    /// Returns <see langword="true"/> if the entry existed and was deleted.
    /// </summary>
    public async Task<bool> DeleteEntryAsync(
        string filePath,
        string entryId,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(entryId))
            return false;

        var canonicalPath = CodeWorkspaceFile.CanonicalizePath(filePath);
        var bucketDir = GetBucketDirectoryForCanonicalPath(canonicalPath);
        var indexPath = Path.Combine(bucketDir, EntriesFileName);

        await ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            var entries = await ReadEntriesSafeAsync(bucketDir, indexPath, canonicalPath, ct).ConfigureAwait(false);
            if (entries.Count == 0)
                return false;

            LocalHistoryEntry? removed = null;
            var remaining = new List<LocalHistoryEntry>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                if (removed is null && string.Equals(item.Id, entryId, StringComparison.Ordinal))
                {
                    removed = item;
                    continue;
                }
                remaining.Add(item);
            }

            if (removed is null)
                return false;

            SortNewestFirstInPlace(remaining);
            var payload = SerializeIndexUtf8(canonicalPath, remaining);
            await WriteBytesAtomicallyAsync(indexPath, payload, ct).ConfigureAwait(false);
            TryDeleteFileQuietly(removed.SnapshotPath);
            return true;
        }
        finally
        {
            ioLock.Release();
        }
    }

    /// <summary>
    /// Deletes all local history snapshots and metadata recorded for <paramref name="filePath"/>.
    /// </summary>
    public async Task ClearFileHistoryAsync(string filePath, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ct.ThrowIfCancellationRequested();

        var canonicalPath = CodeWorkspaceFile.CanonicalizePath(filePath);
        var bucketDir = GetBucketDirectoryForCanonicalPath(canonicalPath);

        await ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!Directory.Exists(bucketDir))
                return;

            try
            {
                Directory.Delete(bucketDir, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (IOException)
            {
                foreach (var file in Directory.EnumerateFiles(bucketDir))
                    TryDeleteFileQuietly(file);
            }
        }
        finally
        {
            ioLock.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
            ioLock.Dispose();
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    private static string ComputeSha256HexLower(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    private string GetBucketDirectoryForCanonicalPath(string canonicalPath)
    {
        var hashInput = OperatingSystem.IsLinux()
            ? canonicalPath
            : canonicalPath.ToLowerInvariant();
        int maxUtf8Bytes = Utf8NoBom.GetMaxByteCount(hashInput.Length);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        if (maxUtf8Bytes <= 512)
        {
            Span<byte> stackBuf = stackalloc byte[maxUtf8Bytes];
            int written = Utf8NoBom.GetBytes(hashInput.AsSpan(), stackBuf);
            SHA256.HashData(stackBuf.Slice(0, written), hash);
        }
        else
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(maxUtf8Bytes);
            try
            {
                int written = Utf8NoBom.GetBytes(hashInput.AsSpan(), rented);
                SHA256.HashData(rented.AsSpan(0, written), hash);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        // First 8 bytes of SHA-256 = 16 lowercase hex chars.
        string hashHex16 = Convert.ToHexStringLower(hash.Slice(0, 8));
        return Path.Combine(RootDirectory, hashHex16);
    }

    private static string GenerateEntryId(DateTimeOffset utc)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return string.Create(CultureInfo.InvariantCulture, $"{utc:yyyyMMddHHmmssfff}-{suffix}");
    }

    private static async Task<List<LocalHistoryEntry>> ReadEntriesSafeAsync(
        string bucketDir,
        string indexPath,
        string fallbackFilePath,
        CancellationToken ct)
    {
        try
        {
            if (!File.Exists(indexPath))
                return [];

            var info = new FileInfo(indexPath);
            if (info.Length == 0 || info.Length > MaxIndexFileBytes)
                return [];

            var bytes = await File.ReadAllBytesAsync(indexPath, ct).ConfigureAwait(false);
            return ParseIndexUtf8(bytes, bucketDir, fallbackFilePath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private static List<LocalHistoryEntry> ParseIndexUtf8(
        byte[] utf8Bytes,
        string bucketDir,
        string fallbackFilePath)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Bytes, ReadOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return [];

            if (root.TryGetProperty("schemaVersion", out var versionProp) &&
                (versionProp.ValueKind != JsonValueKind.Number || !versionProp.TryGetInt32(out int version) || version <= 0))
            {
                return [];
            }

            if (!root.TryGetProperty("entries", out var entriesProp) || entriesProp.ValueKind != JsonValueKind.Array)
                return [];

            var parsed = new List<LocalHistoryEntry>(entriesProp.GetArrayLength());
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var item in entriesProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                if (!item.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String)
                    continue;

                var id = idProp.GetString()?.Trim();
                if (string.IsNullOrEmpty(id) || !seenIds.Add(id))
                    continue;

                var entryFilePath = item.TryGetProperty("filePath", out var fpProp) &&
                    fpProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(fpProp.GetString())
                    ? fpProp.GetString()!
                    : fallbackFilePath;

                var fileName = item.TryGetProperty("fileName", out var fnProp) &&
                    fnProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(fnProp.GetString())
                    ? fnProp.GetString()!
                    : Path.GetFileName(entryFilePath);

                string snapshotFileName;
                if (item.TryGetProperty("snapshotFile", out var sfProp) &&
                    sfProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(sfProp.GetString()))
                {
                    snapshotFileName = Path.GetFileName(sfProp.GetString()!.Trim());
                }
                else
                {
                    snapshotFileName = $"{Path.GetFileName(id)}.snap";
                }

                if (string.IsNullOrEmpty(snapshotFileName))
                    continue;

                var snapshotPath = Path.Combine(bucketDir, snapshotFileName);

                var timestampUtc = DateTimeOffset.UnixEpoch;
                if (item.TryGetProperty("timestampUtc", out var tsProp) &&
                    tsProp.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(
                        tsProp.GetString(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out var parsedTs))
                {
                    timestampUtc = parsedTs.ToUniversalTime();
                }

                var source = item.TryGetProperty("source", out var srcProp) &&
                    srcProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(srcProp.GetString())
                    ? srcProp.GetString()!.Trim()
                    : "save";

                var contentSha256 = item.TryGetProperty("contentSha256", out var shaProp) &&
                    shaProp.ValueKind == JsonValueKind.String
                    ? shaProp.GetString() ?? string.Empty
                    : string.Empty;

                long byteLength = 0;
                if (item.TryGetProperty("byteLength", out var lenProp) &&
                    lenProp.ValueKind == JsonValueKind.Number &&
                    lenProp.TryGetInt64(out var parsedLen) &&
                    parsedLen >= 0)
                {
                    byteLength = parsedLen;
                }

                string? label = item.TryGetProperty("label", out var labelProp) &&
                    labelProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(labelProp.GetString())
                    ? labelProp.GetString()!.Trim()
                    : null;

                parsed.Add(new LocalHistoryEntry(
                    Id: id,
                    FilePath: entryFilePath,
                    FileName: fileName,
                    SnapshotPath: snapshotPath,
                    TimestampUtc: timestampUtc,
                    Source: source,
                    ContentSha256: contentSha256,
                    ByteLength: byteLength,
                    Label: label));
            }

            return parsed;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static byte[] SerializeIndexUtf8(string canonicalFilePath, IReadOnlyList<LocalHistoryEntry> entries)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, WriteOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
            writer.WriteString("filePath", canonicalFilePath);
            writer.WriteStartArray("entries");

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                writer.WriteStartObject();
                writer.WriteString("id", entry.Id);
                writer.WriteString("filePath", entry.FilePath);
                writer.WriteString("fileName", entry.FileName);
                writer.WriteString("snapshotFile", Path.GetFileName(entry.SnapshotPath));
                writer.WriteString("timestampUtc", entry.TimestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                writer.WriteString("source", entry.Source);
                writer.WriteString("contentSha256", entry.ContentSha256);
                writer.WriteNumber("byteLength", entry.ByteLength);
                if (!string.IsNullOrWhiteSpace(entry.Label))
                    writer.WriteString("label", entry.Label);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static List<LocalHistoryEntry> FilterExistingSnapshotsAndSortNewestFirst(List<LocalHistoryEntry> entries)
    {
        var surviving = new List<LocalHistoryEntry>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!string.IsNullOrWhiteSpace(entry.SnapshotPath) && File.Exists(entry.SnapshotPath))
                surviving.Add(entry);
        }

        SortNewestFirstInPlace(surviving);
        return surviving;
    }

    private static void SortNewestFirstInPlace(List<LocalHistoryEntry> entries)
    {
        if (entries.Count <= 1)
            return;

        // Stable descending sort by TimestampUtc so newly prepended entries win ties.
        var indexed = new (LocalHistoryEntry Entry, int Index)[entries.Count];
        for (int i = 0; i < entries.Count; i++)
            indexed[i] = (entries[i], i);

        Array.Sort(indexed, static (a, b) =>
        {
            int cmp = b.Entry.TimestampUtc.CompareTo(a.Entry.TimestampUtc);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        for (int i = 0; i < indexed.Length; i++)
            entries[i] = indexed[i].Entry;
    }

    private static void CleanupOrphanedSnapshots(string bucketDir, IReadOnlyList<LocalHistoryEntry> keptEntries)
    {
        try
        {
            if (!Directory.Exists(bucketDir))
                return;

            var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var keptFileNames = new HashSet<string>(keptEntries.Count, pathComparer);
            for (int i = 0; i < keptEntries.Count; i++)
            {
                var name = Path.GetFileName(keptEntries[i].SnapshotPath);
                if (!string.IsNullOrEmpty(name))
                    keptFileNames.Add(name);
            }

            foreach (var file in Directory.EnumerateFiles(bucketDir, "*.snap"))
            {
                var fileName = Path.GetFileName(file);
                if (!keptFileNames.Contains(fileName))
                    TryDeleteFileQuietly(file);
            }
        }
        catch
        {
        }
    }

    private static async Task WriteBytesAtomicallyAsync(string destinationPath, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempFileName = $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp";
        var tempPath = string.IsNullOrEmpty(directory)
            ? tempFileName
            : Path.Combine(directory, tempFileName);

        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16384,
                FileOptions.Asynchronous))
            {
                await fs.WriteAsync(payload, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            TryDeleteFileQuietly(tempPath);
            throw;
        }
    }

    private static void TryDeleteFileQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}

/// <summary>
/// Merges Git file commit history (<see cref="GitCommitSummary"/>) and VS Code-style Local File History
/// (<see cref="LocalHistoryEntry"/>) into a single chronologically ordered (newest-first) Timeline stream.
/// </summary>
public static class UnifiedTimelineMerger
{
    public static IReadOnlyList<UnifiedTimelineEntry> Merge(
        IReadOnlyList<GitCommitSummary>? gitCommits,
        IReadOnlyList<LocalHistoryEntry>? localEntries,
        UiLocalizer? localizer = null)
    {
        int gitCount = gitCommits?.Count ?? 0;
        int localCount = localEntries?.Count ?? 0;
        if (gitCount == 0 && localCount == 0)
            return Array.Empty<UnifiedTimelineEntry>();

        var merged = new List<(UnifiedTimelineEntry Entry, int Order)>(gitCount + localCount);
        int order = 0;

        if (localEntries is not null)
        {
            for (int i = 0; i < localEntries.Count; i++)
            {
                var local = localEntries[i];
                if (local is null)
                    continue;

                var sourceLabel = FormatLocalHistorySourceLabel(local.Source, localizer);
                var title = !string.IsNullOrWhiteSpace(local.Label) &&
                    !string.Equals(local.Label.Trim(), sourceLabel, StringComparison.Ordinal)
                    ? $"{sourceLabel} · {local.Label.Trim()}"
                    : sourceLabel;

                var subtitle = localizer.Text("core.workspace.timeline.localHistorySubtitle", "Local History · {0}", FormatByteSize(local.ByteLength));
                merged.Add((new UnifiedTimelineEntry(
                    Kind: UnifiedTimelineEntryKind.LocalHistory,
                    Id: $"local:{local.Id}",
                    Title: title,
                    Subtitle: subtitle,
                    TimestampUtc: local.TimestampUtc.ToUniversalTime(),
                    CommitHash: null,
                    LocalHistory: local), order++));
            }
        }

        if (gitCommits is not null)
        {
            for (int i = 0; i < gitCommits.Count; i++)
            {
                var commit = gitCommits[i];
                if (commit is null)
                    continue;

                var shortHash = !string.IsNullOrWhiteSpace(commit.ShortOid)
                    ? commit.ShortOid.Trim()
                    : (commit.Oid.Length > 7 ? commit.Oid[..7] : commit.Oid);
                var subject = string.IsNullOrWhiteSpace(commit.Subject)
                    ? localizer.Text("core.workspace.timeline.noCommitMessage", "(no commit message)")
                    : commit.Subject.Trim();
                var title = string.IsNullOrEmpty(shortHash)
                    ? subject
                    : $"{shortHash} · {subject}";

                var subtitle = !string.IsNullOrWhiteSpace(commit.AuthorName)
                    ? localizer.Text("core.workspace.timeline.gitCommitByAuthor", "Git Commit · {0}", commit.AuthorName.Trim())
                    : localizer.Text("core.workspace.timeline.gitCommit", "Git Commit");

                var commitId = !string.IsNullOrWhiteSpace(commit.Oid) ? commit.Oid : shortHash;
                merged.Add((new UnifiedTimelineEntry(
                    Kind: UnifiedTimelineEntryKind.GitCommit,
                    Id: $"git:{commitId}",
                    Title: title,
                    Subtitle: subtitle,
                    TimestampUtc: commit.AuthoredAt.ToUniversalTime(),
                    CommitHash: commitId,
                    LocalHistory: null), order++));
            }
        }

        merged.Sort(static (a, b) =>
        {
            int cmp = b.Entry.TimestampUtc.CompareTo(a.Entry.TimestampUtc);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        var result = new UnifiedTimelineEntry[merged.Count];
        for (int i = 0; i < merged.Count; i++)
            result[i] = merged[i].Entry;

        return result;
    }

    internal static string FormatLocalHistorySourceLabel(string? source, UiLocalizer? localizer = null)
    {
        if (string.IsNullOrWhiteSpace(source))
            return localizer.Text("core.workspace.timeline.source.saved", "Saved");

        return source.Trim().ToLowerInvariant() switch
        {
            "save" or "saved" => localizer.Text("core.workspace.timeline.source.saved", "Saved"),
            "rename" or "renamed" or "move" or "moved" => localizer.Text("core.workspace.timeline.source.renamed", "Renamed"),
            "restore" or "restored" or "revert" or "reverted" => localizer.Text("core.workspace.timeline.source.restored", "Restored"),
            "delete" or "deleted" => localizer.Text("core.workspace.timeline.source.deleted", "Deleted"),
            "create" or "created" => localizer.Text("core.workspace.timeline.source.created", "Created"),
            "refactor" or "refactored" => localizer.Text("core.workspace.timeline.source.refactored", "Refactored"),
            "format" or "formatted" => localizer.Text("core.workspace.timeline.source.formatted", "Formatted"),
            _ => source.Trim(),
        };
    }

    private static string FormatByteSize(long bytes)
    {
        if (bytes < 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        if (bytes < 1024 * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.##} MB");
    }
}
