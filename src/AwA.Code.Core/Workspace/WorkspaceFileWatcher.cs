using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("AwA.Code.Tests")]

namespace AwA.Code.Core.Workspace;

public sealed record WorkspaceFileRename(string OldPath, string NewPath);

public sealed record WorkspaceFileWatchBatch(
    bool StructureChanged,
    bool GitMetadataChanged,
    IReadOnlyList<string> CreatedPaths,
    IReadOnlyList<string> ModifiedPaths,
    IReadOnlyList<string> DeletedPaths,
    IReadOnlyList<WorkspaceFileRename> RenamedEntries,
    bool Overflowed);

/// <summary>
/// Debounced, overflow-bounded workspace <see cref="FileSystemWatcher"/> with zero-allocation
/// path filtering and Git metadata classification.
/// </summary>
public sealed class WorkspaceFileWatcher : IDisposable
{
    private const int DefaultWatcherBufferBytes = 64 * 1024;
    private static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(200);
    private static readonly SearchValues<char> PathSeparators = SearchValues.Create(['/', '\\']);

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly FrozenSet<string> IgnoredDirectorySegments = FrozenSet.ToFrozenSet(
        [
            "node_modules",
            "bin",
            "obj",
            ".next",
            ".nuxt",
            ".vs",
            ".idea",
            "__pycache__",
            "target",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> GitMetadataFiles = FrozenSet.ToFrozenSet(
        [
            "HEAD",
            "index",
            "MERGE_HEAD",
            "REBASE_HEAD",
            "packed-refs",
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly string workspaceRoot;
    private readonly TimeSpan debounceDelay;
    private readonly int maxTrackedPathsPerBatch;
    private readonly Lock sync = new();

    private readonly HashSet<string> createdPaths = [with(PathComparer)];
    private readonly HashSet<string> modifiedPaths = [with(PathComparer)];
    private readonly HashSet<string> deletedPaths = [with(PathComparer)];
    private readonly HashSet<WorkspaceFileRename> renamedEntries = [with(RenameComparer.Instance)];

    private FileSystemWatcher? watcher;
    private Timer? debounceTimer;
    private bool started;
    private bool disposed;
    private bool disposedFlag;
    private bool hasPending;
    private bool timerArmed;
    private bool structureChanged;
    private bool gitMetadataChanged;
    private bool overflowed;

    public WorkspaceFileWatcher(
        string workspaceRoot,
        TimeSpan? debounceDelay = null,
        int maxTrackedPathsPerBatch = 256)
    {
        this.workspaceRoot = TryNormalizeRoot(workspaceRoot);
        var delay = debounceDelay ?? DefaultDebounceDelay;
        this.debounceDelay = delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(1);
        this.maxTrackedPathsPerBatch = Math.Max(1, maxTrackedPathsPerBatch);
    }

    public event Action<WorkspaceFileWatchBatch>? BatchReady;

    public bool Start()
    {
        lock (sync)
        {
            if (disposed)
                return false;
            if (started)
                return true;
            if (string.IsNullOrEmpty(workspaceRoot))
                return false;

            try
            {
                if (!Directory.Exists(workspaceRoot))
                    return false;

                var fsw = new FileSystemWatcher(workspaceRoot)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = DefaultWatcherBufferBytes,
                    NotifyFilter = NotifyFilters.FileName
                        | NotifyFilters.DirectoryName
                        | NotifyFilters.LastWrite
                        | NotifyFilters.Size
                        | NotifyFilters.CreationTime,
                };

                fsw.Created += OnCreated;
                fsw.Changed += OnChanged;
                fsw.Deleted += OnDeleted;
                fsw.Renamed += OnRenamed;
                fsw.Error += OnError;

                var timer = new Timer(
                    static state => ((WorkspaceFileWatcher)state!).OnDebounceTimerElapsed(),
                    this,
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);

                try
                {
                    fsw.EnableRaisingEvents = true;
                }
                catch
                {
                    UnhookAndDisposeWatcher(fsw);
                    timer.Dispose();
                    return false;
                }

                watcher = fsw;
                debounceTimer = timer;
                started = true;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public void Dispose()
    {
        FileSystemWatcher? watcherToDispose;
        Timer? timerToDispose;

        lock (sync)
        {
            if (disposed)
                return;

            disposed = true;
            Volatile.Write(ref disposedFlag, true);
            started = false;
            watcherToDispose = watcher;
            watcher = null;
            timerToDispose = debounceTimer;
            debounceTimer = null;
            ClearPendingLocked();
            BatchReady = null;
        }

        if (timerToDispose is not null)
        {
            try { timerToDispose.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { }
            timerToDispose.Dispose();
        }

        if (watcherToDispose is not null)
            UnhookAndDisposeWatcher(watcherToDispose);
    }

    internal static bool ShouldIgnorePath(string workspaceRoot, string fullPath, out bool isGitMetadata)
    {
        isGitMetadata = false;
        if (string.IsNullOrWhiteSpace(fullPath))
            return true;

        ReadOnlySpan<char> pathSpan = TrimTrailingSeparators(fullPath.AsSpan());
        if (pathSpan.IsEmpty)
            return true;

        ReadOnlySpan<char> rootSpan = string.IsNullOrWhiteSpace(workspaceRoot)
            ? ReadOnlySpan<char>.Empty
            : TrimTrailingSeparators(workspaceRoot.AsSpan());

        ReadOnlySpan<char> remaining;
        if (!rootSpan.IsEmpty && TrySliceRelative(rootSpan, pathSpan, out var relative))
        {
            if (relative.IsEmpty)
                return true; // Event on the workspace root directory itself.
            remaining = relative;
        }
        else
        {
            remaining = TrimLeadingSeparators(pathSpan);
            if (remaining.IsEmpty)
                return true;
        }

        var ignoredLookup = IgnoredDirectorySegments.GetAlternateLookup<ReadOnlySpan<char>>();
        bool ignored = false;

        segments: while (!remaining.IsEmpty)
        {
            int sep = remaining.IndexOfAny(PathSeparators);
            ReadOnlySpan<char> segment;
            if (sep < 0)
            {
                segment = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }
            else
            {
                segment = remaining[..sep];
                remaining = TrimLeadingSeparators(remaining[(sep + 1)..]);
            }

            if (segment.IsEmpty)
                continue segments;

            switch (ClassifySegment(segment, remaining, ignoredLookup))
            {
                case SegmentDisposition.Continue:
                    continue segments;

                case SegmentDisposition.Ignore:
                    ignored = true;
                    break segments;

                case SegmentDisposition.GitMetadata:
                    isGitMetadata = true;
                    break segments;
            }
        }

        return ignored;
    }

    private enum SegmentDisposition
    {
        Continue = 0,
        Ignore = 1,
        GitMetadata = 2,
    }

    private static SegmentDisposition ClassifySegment(
        ReadOnlySpan<char> segment,
        ReadOnlySpan<char> rest,
        FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> ignoredLookup)
    {
        if (segment.Equals(".git", StringComparison.OrdinalIgnoreCase))
            return ClassifyGitSubpath(rest);

        if (ignoredLookup.Contains(segment))
            return SegmentDisposition.Ignore;

        if (rest.IsEmpty && IsAtomicTempFileName(segment))
            return SegmentDisposition.Ignore;

        return SegmentDisposition.Continue;
    }

    private static SegmentDisposition ClassifyGitSubpath(ReadOnlySpan<char> gitRelative)
    {
        // Bare `.git` directory or any `.lock` file inside `.git/` is ignored.
        if (gitRelative.IsEmpty || gitRelative.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            return SegmentDisposition.Ignore;

        int sep = gitRelative.IndexOfAny(PathSeparators);
        if (sep < 0)
        {
            return GitMetadataFiles.GetAlternateLookup<ReadOnlySpan<char>>().Contains(gitRelative)
                ? SegmentDisposition.GitMetadata
                : SegmentDisposition.Ignore;
        }

        ReadOnlySpan<char> firstSegment = gitRelative[..sep];
        ReadOnlySpan<char> tail = TrimLeadingSeparators(gitRelative[(sep + 1)..]);
        if (!tail.IsEmpty && firstSegment.Equals("refs", StringComparison.OrdinalIgnoreCase))
            return SegmentDisposition.GitMetadata;

        // `.git/objects/*`, `.git/logs/*`, and all other internal git paths are ignored.
        return SegmentDisposition.Ignore;
    }

    private static bool IsAtomicTempFileName(ReadOnlySpan<char> fileName) =>
        fileName.Length >= 13 &&
        fileName.StartsWith(".awacode-", StringComparison.OrdinalIgnoreCase) &&
        fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    private static bool IsAtomicTempPath(string fullPath)
    {
        ReadOnlySpan<char> span = TrimTrailingSeparators(fullPath.AsSpan());
        int lastSep = span.LastIndexOfAny(PathSeparators);
        ReadOnlySpan<char> fileName = lastSep >= 0 ? span[(lastSep + 1)..] : span;
        return IsAtomicTempFileName(fileName);
    }

    private static bool TrySliceRelative(
        ReadOnlySpan<char> rootSpan,
        ReadOnlySpan<char> pathSpan,
        out ReadOnlySpan<char> relative)
    {
        if (TrySliceRelativeExact(rootSpan, pathSpan, out relative))
            return true;

        // On macOS, temp paths under /var/... can resolve to /private/var/... in FSEvents.
        if (OperatingSystem.IsMacOS())
        {
            const string PrivatePrefix = "/private";
            if (pathSpan.StartsWith(PrivatePrefix, StringComparison.Ordinal) &&
                pathSpan.Length > PrivatePrefix.Length &&
                IsSeparator(pathSpan[PrivatePrefix.Length]) &&
                !rootSpan.StartsWith(PrivatePrefix, StringComparison.Ordinal))
            {
                return TrySliceRelativeExact(rootSpan, pathSpan[PrivatePrefix.Length..], out relative);
            }

            if (rootSpan.StartsWith(PrivatePrefix, StringComparison.Ordinal) &&
                rootSpan.Length > PrivatePrefix.Length &&
                IsSeparator(rootSpan[PrivatePrefix.Length]) &&
                !pathSpan.StartsWith(PrivatePrefix, StringComparison.Ordinal))
            {
                return TrySliceRelativeExact(rootSpan[PrivatePrefix.Length..], pathSpan, out relative);
            }
        }

        relative = ReadOnlySpan<char>.Empty;
        return false;
    }

    private static bool TrySliceRelativeExact(
        ReadOnlySpan<char> rootSpan,
        ReadOnlySpan<char> pathSpan,
        out ReadOnlySpan<char> relative)
    {
        if (pathSpan.Length < rootSpan.Length)
        {
            relative = ReadOnlySpan<char>.Empty;
            return false;
        }

        bool ignoreCase = OperatingSystem.IsWindows();
        for (int i = 0; i < rootSpan.Length; i++)
        {
            char rc = rootSpan[i];
            char pc = pathSpan[i];
            if (rc == pc)
                continue;
            if (IsSeparator(rc) && IsSeparator(pc))
                continue;
            if (ignoreCase && char.ToUpperInvariant(rc) == char.ToUpperInvariant(pc))
                continue;

            relative = ReadOnlySpan<char>.Empty;
            return false;
        }

        if (pathSpan.Length == rootSpan.Length)
        {
            relative = ReadOnlySpan<char>.Empty;
            return true;
        }

        if (!IsSeparator(pathSpan[rootSpan.Length]))
        {
            relative = ReadOnlySpan<char>.Empty;
            return false;
        }

        relative = TrimLeadingSeparators(pathSpan[(rootSpan.Length + 1)..]);
        return true;
    }

    private static bool IsSeparator(char c) => c is '/' or '\\';

    private static ReadOnlySpan<char> TrimLeadingSeparators(ReadOnlySpan<char> span)
    {
        int i = 0;
        while ((uint)i < (uint)span.Length && IsSeparator(span[i]))
            i++;
        return span[i..];
    }

    private static ReadOnlySpan<char> TrimTrailingSeparators(ReadOnlySpan<char> span)
    {
        int end = span.Length;
        while (end > 0 && IsSeparator(span[end - 1]))
            end--;
        return span[..end];
    }

    private static string TryNormalizeRoot(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return string.Empty;

        try
        {
            return Path.GetFullPath(workspaceRoot);
        }
        catch
        {
            return string.Empty;
        }
    }

    private void OnCreated(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref disposedFlag))
            return;

        if (ShouldIgnorePath(workspaceRoot, e.FullPath, out bool isGit))
            return;

        lock (sync)
        {
            if (disposed)
                return;

            if (isGit)
            {
                gitMetadataChanged = true;
            }
            else
            {
                structureChanged = true;
                deletedPaths.Remove(e.FullPath);
                TryTrackPathLocked(createdPaths, e.FullPath);
            }

            MarkPendingAndArmTimerLocked();
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref disposedFlag))
            return;

        if (ShouldIgnorePath(workspaceRoot, e.FullPath, out bool isGit))
            return;

        lock (sync)
        {
            if (disposed)
                return;

            if (isGit)
            {
                gitMetadataChanged = true;
            }
            else if (!createdPaths.Contains(e.FullPath))
            {
                TryTrackPathLocked(modifiedPaths, e.FullPath);
            }

            MarkPendingAndArmTimerLocked();
        }
    }

    private void OnDeleted(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref disposedFlag))
            return;

        if (ShouldIgnorePath(workspaceRoot, e.FullPath, out bool isGit))
            return;

        lock (sync)
        {
            if (disposed)
                return;

            if (isGit)
            {
                gitMetadataChanged = true;
            }
            else
            {
                structureChanged = true;
                createdPaths.Remove(e.FullPath);
                modifiedPaths.Remove(e.FullPath);
                TryTrackPathLocked(deletedPaths, e.FullPath);
            }

            MarkPendingAndArmTimerLocked();
        }
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        if (Volatile.Read(ref disposedFlag))
            return;

        bool oldIgnored = ShouldIgnorePath(workspaceRoot, e.OldFullPath, out bool oldGit);
        bool newIgnored = ShouldIgnorePath(workspaceRoot, e.FullPath, out bool newGit);
        if (oldIgnored && newIgnored)
            return;

        lock (sync)
        {
            if (disposed)
                return;

            if (oldGit || newGit)
            {
                gitMetadataChanged = true;
            }
            else if (oldIgnored)
            {
                structureChanged = true;
                if (IsAtomicTempPath(e.OldFullPath))
                    TryTrackPathLocked(modifiedPaths, e.FullPath);
                else
                    TryTrackPathLocked(createdPaths, e.FullPath);
            }
            else if (newIgnored)
            {
                structureChanged = true;
                createdPaths.Remove(e.OldFullPath);
                modifiedPaths.Remove(e.OldFullPath);
                TryTrackPathLocked(deletedPaths, e.OldFullPath);
            }
            else
            {
                structureChanged = true;
                TryTrackRenameLocked(new WorkspaceFileRename(e.OldFullPath, e.FullPath));
            }

            MarkPendingAndArmTimerLocked();
        }
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        if (Volatile.Read(ref disposedFlag))
            return;

        lock (sync)
        {
            if (disposed)
                return;

            overflowed = true;
            structureChanged = true;
            MarkPendingAndArmTimerLocked();
        }
    }

    private int TrackedCountLocked =>
        createdPaths.Count + modifiedPaths.Count + deletedPaths.Count + renamedEntries.Count;

    private void TryTrackPathLocked(HashSet<string> target, string path)
    {
        if (target.Contains(path))
            return;

        if (TrackedCountLocked >= maxTrackedPathsPerBatch)
        {
            overflowed = true;
            structureChanged = true;
            return;
        }

        target.Add(path);
    }

    private void TryTrackRenameLocked(WorkspaceFileRename rename)
    {
        if (renamedEntries.Contains(rename))
            return;

        if (TrackedCountLocked >= maxTrackedPathsPerBatch)
        {
            overflowed = true;
            structureChanged = true;
            return;
        }

        renamedEntries.Add(rename);
    }

    private void MarkPendingAndArmTimerLocked()
    {
        hasPending = true;
        if (debounceTimer is null)
            return;

        // Once overflowed and already armed, let the scheduled flush fire instead of starving under continuous bursts.
        if (overflowed && timerArmed)
            return;

        try
        {
            debounceTimer.Change(debounceDelay, Timeout.InfiniteTimeSpan);
            timerArmed = true;
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnDebounceTimerElapsed()
    {
        WorkspaceFileWatchBatch? batch;
        Action<WorkspaceFileWatchBatch>? handler;

        lock (sync)
        {
            timerArmed = false;
            if (disposed || !hasPending)
                return;

            batch = DrainBatchLocked();
            handler = BatchReady;
        }

        if (handler is not null && !Volatile.Read(ref disposedFlag))
            handler(batch);
    }

    private WorkspaceFileWatchBatch DrainBatchLocked()
    {
        IReadOnlyList<string> created = createdPaths.Count == 0
            ? []
            : (List<string>)[with(capacity: createdPaths.Count), .. createdPaths];

        IReadOnlyList<string> modified = modifiedPaths.Count == 0
            ? []
            : (List<string>)[with(capacity: modifiedPaths.Count), .. modifiedPaths];

        IReadOnlyList<string> deleted = deletedPaths.Count == 0
            ? []
            : (List<string>)[with(capacity: deletedPaths.Count), .. deletedPaths];

        IReadOnlyList<WorkspaceFileRename> renamed = renamedEntries.Count == 0
            ? []
            : (List<WorkspaceFileRename>)[with(capacity: renamedEntries.Count), .. renamedEntries];

        var batch = new WorkspaceFileWatchBatch(
            StructureChanged: structureChanged,
            GitMetadataChanged: gitMetadataChanged,
            CreatedPaths: created,
            ModifiedPaths: modified,
            DeletedPaths: deleted,
            RenamedEntries: renamed,
            Overflowed: overflowed);

        ClearPendingLocked();
        return batch;
    }

    private void ClearPendingLocked()
    {
        createdPaths.Clear();
        modifiedPaths.Clear();
        deletedPaths.Clear();
        renamedEntries.Clear();
        hasPending = false;
        structureChanged = false;
        gitMetadataChanged = false;
        overflowed = false;
    }

    private void UnhookAndDisposeWatcher(FileSystemWatcher fsw)
    {
        try { fsw.EnableRaisingEvents = false; }
        catch { }

        fsw.Created -= OnCreated;
        fsw.Changed -= OnChanged;
        fsw.Deleted -= OnDeleted;
        fsw.Renamed -= OnRenamed;
        fsw.Error -= OnError;

        try { fsw.Dispose(); }
        catch { }
    }

    private sealed class RenameComparer : IEqualityComparer<WorkspaceFileRename>
    {
        public static readonly RenameComparer Instance = new();

        public bool Equals(WorkspaceFileRename? x, WorkspaceFileRename? y)
        {
            if (ReferenceEquals(x, y))
                return true;
            if (x is null || y is null)
                return false;
            return PathComparer.Equals(x.OldPath, y.OldPath) && PathComparer.Equals(x.NewPath, y.NewPath);
        }

        public int GetHashCode(WorkspaceFileRename obj) =>
            HashCode.Combine(PathComparer.GetHashCode(obj.OldPath), PathComparer.GetHashCode(obj.NewPath));
    }
}
