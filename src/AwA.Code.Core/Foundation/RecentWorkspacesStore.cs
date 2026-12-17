using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AwA.Code.Core.Foundation;

/// <summary>
/// Kind of entry persisted in <see cref="RecentWorkspacesStore"/>.
/// </summary>
public enum RecentEntryKind
{
    Folder = 0,
    WorkspaceFile = 1,
    File = 2,
}

/// <summary>
/// Immutable persisted recent workspace, workspace-file, or file entry for Welcome Page and Open Recent menus.
/// </summary>
public sealed record RecentWorkspaceEntry(
    string Path,
    string DisplayName,
    string ParentDisplayPath,
    RecentEntryKind Kind,
    DateTimeOffset LastOpenedUtc,
    bool IsPinned = false);

/// <summary>
/// Reflection-free, thread-safe, atomic JSON persistence store for recently opened folders,
/// workspace files, and standalone files under <c>&lt;ProfileDirectory&gt;/recent-workspaces.json</c>.
/// </summary>
public sealed class RecentWorkspacesStore : IDisposable
{
    public const string FileName = "recent-workspaces.json";
    public const int DefaultMaxEntries = 30;
    public const int CurrentSchemaVersion = 1;
    private const int MaxFileBytes = 2 * 1024 * 1024;

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 32,
    };

    private static readonly JsonWriterOptions WriteOptions = new()
    {
        Indented = true,
    };

    private readonly Lock stateLock = new();
    private readonly SemaphoreSlim ioLock = new(1, 1);
    private readonly TimeProvider timeProvider;
    private readonly string? homeDirectory;
    private List<RecentWorkspaceEntry> entries = [];
    private RecentWorkspaceEntry[] cachedSnapshot = [];
    private bool disposed;

    public RecentWorkspacesStore(
        string profileDirectory,
        int maxEntries = DefaultMaxEntries,
        TimeProvider? timeProvider = null,
        string? homeDirectoryOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxEntries, 0);

        ProfileDirectory = System.IO.Path.GetFullPath(profileDirectory.Trim());
        StoragePath = System.IO.Path.Combine(ProfileDirectory, FileName);
        MaxEntries = maxEntries;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        homeDirectory = NormalizeHomeDirectory(homeDirectoryOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        var initial = ReadEntriesFromDiskSafe();
        lock (stateLock)
        {
            entries = initial;
            cachedSnapshot = [.. initial];
        }
    }

    public string ProfileDirectory { get; }
    public string StoragePath { get; }
    public int MaxEntries { get; }

    public event Action<IReadOnlyList<RecentWorkspaceEntry>>? Changed;

    /// <summary>
    /// Returns the currently hydrated immutable snapshot immediately without performing disk I/O.
    /// </summary>
    public IReadOnlyList<RecentWorkspaceEntry> LoadSnapshot()
    {
        lock (stateLock)
            return cachedSnapshot;
    }

    /// <summary>
    /// Reloads recent entries from <see cref="StoragePath"/> cleanly (falling back to an empty list
    /// when missing or corrupt) and refreshes the in-memory snapshot.
    /// </summary>
    public async Task<IReadOnlyList<RecentWorkspaceEntry>> ReloadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await ioLock.WaitAsync(ct).ConfigureAwait(false);
        RecentWorkspaceEntry[] snapshot;
        try
        {
            var loaded = await ReadEntriesFromDiskSafeAsync(ct).ConfigureAwait(false);
            lock (stateLock)
            {
                entries = loaded;
                cachedSnapshot = [.. loaded];
                snapshot = cachedSnapshot;
            }
        }
        finally
        {
            ioLock.Release();
        }

        NotifyChanged(snapshot);
        return snapshot;
    }

    /// <summary>
    /// Records that <paramref name="path"/> was opened, moving it to the top of its tier while
    /// preserving any existing pinned state, trimming oldest unpinned entries to <see cref="MaxEntries"/>,
    /// and persisting atomically to disk.
    /// </summary>
    public async Task<RecentWorkspaceEntry> RecordOpenedAsync(
        string path,
        RecentEntryKind kind,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ct.ThrowIfCancellationRequested();

        var canonical = NormalizePath(path);
        var displayName = ComputeDisplayName(canonical);
        var parentDisplay = FormatDisplayParentPath(canonical, homeDirectory);

        await ioLock.WaitAsync(ct).ConfigureAwait(false);
        RecentWorkspaceEntry updatedEntry;
        RecentWorkspaceEntry[] snapshot;
        try
        {
            var now = timeProvider.GetUtcNow();
            List<RecentWorkspaceEntry> next;
            lock (stateLock)
            {
                next = new List<RecentWorkspaceEntry>(entries.Count + 1);
                bool wasPinned = false;
                for (int i = 0; i < entries.Count; i++)
                {
                    var existing = entries[i];
                    if (Documents.PathComparer.Equals(existing.Path, canonical))
                    {
                        wasPinned = existing.IsPinned;
                        continue;
                    }
                    next.Add(existing);
                }

                updatedEntry = new RecentWorkspaceEntry(
                    Path: canonical,
                    DisplayName: displayName,
                    ParentDisplayPath: parentDisplay,
                    Kind: kind,
                    LastOpenedUtc: now,
                    IsPinned: wasPinned);

                next.Add(updatedEntry);
                SortAndTrimInPlace(next, MaxEntries);
            }

            await WriteEntriesAtomicallyAsync(next, ct).ConfigureAwait(false);

            lock (stateLock)
            {
                entries = next;
                cachedSnapshot = [.. next];
                snapshot = cachedSnapshot;
            }
        }
        finally
        {
            ioLock.Release();
        }

        NotifyChanged(snapshot);
        return updatedEntry;
    }

    /// <summary>
    /// Removes the entry matching <paramref name="path"/> (if present) and persists atomically.
    /// </summary>
    public async Task<bool> RemoveAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        ct.ThrowIfCancellationRequested();
        var canonical = NormalizePath(path);

        await ioLock.WaitAsync(ct).ConfigureAwait(false);
        RecentWorkspaceEntry[]? snapshot = null;
        bool removed = false;
        try
        {
            List<RecentWorkspaceEntry>? next = null;
            lock (stateLock)
            {
                int idx = FindIndexLocked(canonical);
                if (idx >= 0)
                {
                    next = new List<RecentWorkspaceEntry>(entries.Count - 1);
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (i != idx)
                            next.Add(entries[i]);
                    }
                    removed = true;
                }
            }

            if (removed && next is not null)
            {
                await WriteEntriesAtomicallyAsync(next, ct).ConfigureAwait(false);
                lock (stateLock)
                {
                    entries = next;
                    cachedSnapshot = [.. next];
                    snapshot = cachedSnapshot;
                }
            }
        }
        finally
        {
            ioLock.Release();
        }

        if (snapshot is not null)
            NotifyChanged(snapshot);

        return removed;
    }

    /// <summary>
    /// Sets or clears the pinned flag on the entry matching <paramref name="path"/> and persists atomically.
    /// </summary>
    public async Task<bool> SetPinnedAsync(string path, bool pinned, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        ct.ThrowIfCancellationRequested();
        var canonical = NormalizePath(path);

        await ioLock.WaitAsync(ct).ConfigureAwait(false);
        RecentWorkspaceEntry[]? snapshot = null;
        bool found = false;
        try
        {
            List<RecentWorkspaceEntry>? next = null;
            bool changed = false;
            lock (stateLock)
            {
                int idx = FindIndexLocked(canonical);
                if (idx >= 0)
                {
                    found = true;
                    if (entries[idx].IsPinned != pinned)
                    {
                        next = [.. entries];
                        next[idx] = next[idx] with { IsPinned = pinned };
                        SortAndTrimInPlace(next, MaxEntries);
                        changed = true;
                    }
                }
            }

            if (changed && next is not null)
            {
                await WriteEntriesAtomicallyAsync(next, ct).ConfigureAwait(false);
                lock (stateLock)
                {
                    entries = next;
                    cachedSnapshot = [.. next];
                    snapshot = cachedSnapshot;
                }
            }
        }
        finally
        {
            ioLock.Release();
        }

        if (snapshot is not null)
            NotifyChanged(snapshot);

        return found;
    }

    /// <summary>
    /// Clears recent entries, optionally keeping pinned entries, and persists atomically.
    /// </summary>
    public async Task ClearAsync(bool keepPinned = true, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await ioLock.WaitAsync(ct).ConfigureAwait(false);
        RecentWorkspaceEntry[] snapshot;
        try
        {
            List<RecentWorkspaceEntry> next;
            lock (stateLock)
            {
                next = keepPinned
                    ? entries.Where(static e => e.IsPinned).ToList()
                    : [];
                SortInPlace(next);
            }

            await WriteEntriesAtomicallyAsync(next, ct).ConfigureAwait(false);

            lock (stateLock)
            {
                entries = next;
                cachedSnapshot = [.. next];
                snapshot = cachedSnapshot;
            }
        }
        finally
        {
            ioLock.Release();
        }

        NotifyChanged(snapshot);
    }

    /// <summary>
    /// Returns recent entries ordered with pinned items first (by <see cref="RecentWorkspaceEntry.LastOpenedUtc"/> descending),
    /// followed by unpinned items (by <see cref="RecentWorkspaceEntry.LastOpenedUtc"/> descending).
    /// </summary>
    public IReadOnlyList<RecentWorkspaceEntry> GetEntries(
        bool existingOnly = false,
        RecentEntryKind? kindFilter = null)
    {
        RecentWorkspaceEntry[] snapshot;
        lock (stateLock)
            snapshot = cachedSnapshot;

        if (!existingOnly && !kindFilter.HasValue)
            return snapshot;

        var filtered = new List<RecentWorkspaceEntry>(snapshot.Length);
        for (int i = 0; i < snapshot.Length; i++)
        {
            var entry = snapshot[i];
            if (kindFilter.HasValue && entry.Kind != kindFilter.Value)
                continue;
            if (existingOnly && !EntryExistsOnDisk(entry))
                continue;
            filtered.Add(entry);
        }

        return filtered.AsReadOnly();
    }

    /// <summary>
    /// Formats the parent directory of <paramref name="path"/> for clean VS Code-style display
    /// (for example replacing the user home directory prefix with <c>~</c>, such as <c>~/code/AwA.Code</c>).
    /// </summary>
    public static string FormatDisplayParentPath(string path) =>
        FormatDisplayParentPath(path, homeDirectory: null);

    /// <summary>
    /// Formats the parent directory of <paramref name="path"/> using an explicit home directory override when supplied.
    /// </summary>
    public static string FormatDisplayParentPath(string path, string? homeDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        string normalized;
        try
        {
            normalized = NormalizePath(path);
        }
        catch
        {
            normalized = path.Trim();
        }

        var parent = System.IO.Path.GetDirectoryName(normalized);
        if (string.IsNullOrEmpty(parent))
            return string.Empty;

        return FormatDisplayPath(parent, homeDirectory);
    }

    /// <summary>
    /// Replaces a matching user home directory prefix with <c>~</c> without corrupting sibling directories
    /// that merely share a string prefix (e.g. <c>/Users/alice2</c> is never rewritten for <c>/Users/alice</c>).
    /// </summary>
    public static string FormatDisplayPath(string path, string? homeDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var normalized = NormalizePathSafe(path);
        var effectiveHome = NormalizeHomeDirectory(homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (string.IsNullOrEmpty(effectiveHome))
            return normalized;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(normalized, effectiveHome, comparison))
            return "~";

        if (normalized.Length > effectiveHome.Length &&
            normalized.StartsWith(effectiveHome, comparison))
        {
            char boundary = normalized[effectiveHome.Length];
            if (boundary == System.IO.Path.DirectorySeparatorChar || boundary == System.IO.Path.AltDirectorySeparatorChar)
                return "~" + normalized[effectiveHome.Length..];
        }

        return normalized;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        ioLock.Dispose();
    }

    private int FindIndexLocked(string canonicalPath)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            if (Documents.PathComparer.Equals(entries[i].Path, canonicalPath))
                return i;
        }
        return -1;
    }

    private static bool EntryExistsOnDisk(RecentWorkspaceEntry entry)
    {
        try
        {
            return entry.Kind == RecentEntryKind.Folder
                ? Directory.Exists(entry.Path)
                : File.Exists(entry.Path);
        }
        catch
        {
            return false;
        }
    }

    private List<RecentWorkspaceEntry> ReadEntriesFromDiskSafe()
    {
        try
        {
            if (!File.Exists(StoragePath))
                return [];

            var info = new FileInfo(StoragePath);
            if (info.Length == 0 || info.Length > MaxFileBytes)
                return [];

            var bytes = File.ReadAllBytes(StoragePath);
            return ParseEntriesJson(bytes);
        }
        catch
        {
            return [];
        }
    }

    private async Task<List<RecentWorkspaceEntry>> ReadEntriesFromDiskSafeAsync(CancellationToken ct)
    {
        try
        {
            if (!File.Exists(StoragePath))
                return [];

            var info = new FileInfo(StoragePath);
            if (info.Length == 0 || info.Length > MaxFileBytes)
                return [];

            var bytes = await File.ReadAllBytesAsync(StoragePath, ct).ConfigureAwait(false);
            return ParseEntriesJson(bytes);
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

    private List<RecentWorkspaceEntry> ParseEntriesJson(byte[] utf8Bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Bytes, ReadOptions);
            JsonElement arrayElement;
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (!doc.RootElement.TryGetProperty("entries", out arrayElement) ||
                    arrayElement.ValueKind != JsonValueKind.Array)
                {
                    return [];
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                arrayElement = doc.RootElement;
            }
            else
            {
                return [];
            }

            var parsed = new List<RecentWorkspaceEntry>(arrayElement.GetArrayLength());
            var seen = new HashSet<string>(Documents.PathComparer);

            foreach (var item in arrayElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                if (!item.TryGetProperty("path", out var pathProp) || pathProp.ValueKind != JsonValueKind.String)
                    continue;

                var rawPath = pathProp.GetString();
                if (string.IsNullOrWhiteSpace(rawPath))
                    continue;

                string canonical;
                try
                {
                    canonical = NormalizePath(rawPath);
                }
                catch
                {
                    continue;
                }

                if (!seen.Add(canonical))
                    continue;

                var kind = ParseKind(item);
                var lastOpened = ParseTimestamp(item, timeProvider.GetUtcNow());
                bool isPinned = item.TryGetProperty("isPinned", out var pinnedProp) &&
                    pinnedProp.ValueKind == JsonValueKind.True;

                string displayName = item.TryGetProperty("displayName", out var nameProp) &&
                    nameProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(nameProp.GetString())
                    ? nameProp.GetString()!
                    : ComputeDisplayName(canonical);

                string parentDisplay = item.TryGetProperty("parentDisplayPath", out var parentProp) &&
                    parentProp.ValueKind == JsonValueKind.String
                    ? parentProp.GetString()!
                    : FormatDisplayParentPath(canonical, homeDirectory);

                parsed.Add(new RecentWorkspaceEntry(
                    Path: canonical,
                    DisplayName: displayName,
                    ParentDisplayPath: parentDisplay,
                    Kind: kind,
                    LastOpenedUtc: lastOpened,
                    IsPinned: isPinned));
            }

            SortAndTrimInPlace(parsed, MaxEntries);
            return parsed;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static RecentEntryKind ParseKind(JsonElement obj)
    {
        if (!obj.TryGetProperty("kind", out var kindProp))
            return RecentEntryKind.Folder;

        if (kindProp.ValueKind == JsonValueKind.Number && kindProp.TryGetInt32(out int num))
        {
            return num switch
            {
                (int)RecentEntryKind.WorkspaceFile => RecentEntryKind.WorkspaceFile,
                (int)RecentEntryKind.File => RecentEntryKind.File,
                _ => RecentEntryKind.Folder,
            };
        }

        if (kindProp.ValueKind == JsonValueKind.String)
        {
            return kindProp.GetString()?.Trim().ToLowerInvariant() switch
            {
                "workspacefile" or "workspace_file" or "workspace" => RecentEntryKind.WorkspaceFile,
                "file" => RecentEntryKind.File,
                _ => RecentEntryKind.Folder,
            };
        }

        return RecentEntryKind.Folder;
    }

    private static DateTimeOffset ParseTimestamp(JsonElement obj, DateTimeOffset fallback)
    {
        if (obj.TryGetProperty("lastOpenedUtc", out var tsProp) &&
            tsProp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(
                tsProp.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return parsed.ToUniversalTime();
        }

        return fallback;
    }

    private async Task WriteEntriesAtomicallyAsync(IReadOnlyList<RecentWorkspaceEntry> items, CancellationToken ct)
    {
        Directory.CreateDirectory(ProfileDirectory);
        var tempPath = System.IO.Path.Combine(ProfileDirectory, $".{FileName}.{Guid.NewGuid():N}.tmp");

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
                await using (var writer = new Utf8JsonWriter(fs, WriteOptions))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", CurrentSchemaVersion);
                    writer.WritePropertyName("entries");
                    writer.WriteStartArray();

                    for (int i = 0; i < items.Count; i++)
                    {
                        var entry = items[i];
                        writer.WriteStartObject();
                        writer.WriteString("path", entry.Path);
                        writer.WriteString("displayName", entry.DisplayName);
                        writer.WriteString("parentDisplayPath", entry.ParentDisplayPath);
                        writer.WriteString("kind", FormatKind(entry.Kind));
                        writer.WriteString("lastOpenedUtc", entry.LastOpenedUtc.ToUniversalTime().ToString("O"));
                        writer.WriteBoolean("isPinned", entry.IsPinned);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                }

                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, StoragePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
    }

    private static string FormatKind(RecentEntryKind kind) => kind switch
    {
        RecentEntryKind.WorkspaceFile => "workspaceFile",
        RecentEntryKind.File => "file",
        _ => "folder",
    };

    private static void SortAndTrimInPlace(List<RecentWorkspaceEntry> list, int maxEntries)
    {
        SortInPlace(list);

        if (list.Count <= maxEntries)
            return;

        // Pinned items are always preserved; trim oldest unpinned entries beyond maxEntries.
        int pinnedCount = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].IsPinned)
                pinnedCount++;
            else
                break;
        }

        int targetCount = Math.Max(pinnedCount, maxEntries);
        if (list.Count > targetCount)
            list.RemoveRange(targetCount, list.Count - targetCount);
    }

    private static void SortInPlace(List<RecentWorkspaceEntry> list)
    {
        list.Sort(static (a, b) =>
        {
            int pinCmp = b.IsPinned.CompareTo(a.IsPinned);
            if (pinCmp != 0)
                return pinCmp;

            int timeCmp = b.LastOpenedUtc.CompareTo(a.LastOpenedUtc);
            if (timeCmp != 0)
                return timeCmp;

            return Documents.PathComparer.Compare(a.Path, b.Path);
        });
    }

    private static string NormalizePath(string rawPath)
    {
        var full = System.IO.Path.GetFullPath(rawPath.Trim());
        var root = System.IO.Path.GetPathRoot(full);
        if (root is not null && Documents.PathComparer.Equals(full, root))
            return full;
        return full.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
    }

    private static string NormalizePathSafe(string rawPath)
    {
        try
        {
            return NormalizePath(rawPath);
        }
        catch
        {
            return rawPath.Trim().TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }
    }

    private static string? NormalizeHomeDirectory(string? rawHome)
    {
        if (string.IsNullOrWhiteSpace(rawHome))
            return null;

        var normalized = NormalizePathSafe(rawHome);
        var root = System.IO.Path.GetPathRoot(normalized);
        if (root is not null && Documents.PathComparer.Equals(normalized, root))
            return null;
        return normalized;
    }

    private static string ComputeDisplayName(string canonicalPath)
    {
        var name = System.IO.Path.GetFileName(canonicalPath);
        return string.IsNullOrEmpty(name) ? canonicalPath : name;
    }

    private void NotifyChanged(RecentWorkspaceEntry[] snapshot)
    {
        var handlers = Changed;
        if (handlers is null)
            return;

        foreach (Action<IReadOnlyList<RecentWorkspaceEntry>> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(snapshot);
            }
            catch
            {
                // Subscriber exceptions must not roll back persisted recent-workspaces state.
            }
        }
    }
}
