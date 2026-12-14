using System.Security.Cryptography;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Configuration;

public enum FileReloadReason
{
    InitialLoad = 0,
    ExplicitReload = 1,
    FileChanged = 2,
    FileCreated = 3,
    FileRenamed = 4,
    FileDeleted = 5,
    ParentDirectoryCreated = 6,
    WatcherOverflow = 7,
}

/// <summary>
/// Immutable snapshot of a watched file's raw bytes at a single reload generation.
/// Does not create or mutate any directory or file on disk.
/// </summary>
public sealed record FileContentSnapshot(
    bool Exists,
    byte[]? Utf8Bytes,
    string ContentFingerprint,
    long Generation,
    FileReloadReason Reason,
    DateTimeOffset ObservedAtUtc,
    string AnonymousSourceId)
{
    public const string MissingFingerprint = "<missing>";

    public static FileContentSnapshot Missing(long generation, FileReloadReason reason, string anonymousSourceId) =>
        new(
            Exists: false,
            Utf8Bytes: null,
            ContentFingerprint: MissingFingerprint,
            Generation: generation,
            Reason: reason,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            AnonymousSourceId: anonymousSourceId);
}

/// <summary>
/// Pure parser outcome returned by consumers of <see cref="FileHotReloadChannel{TSnapshot}"/>
/// (e.g., settings layers or <c>profile/keybindings.json</c>).
/// </summary>
public sealed record FileParseResult<TSnapshot>(
    bool Succeeded,
    TSnapshot? Snapshot,
    IReadOnlyList<JsoncDiagnostic> Diagnostics,
    string? ErrorKind = null)
{
    public static FileParseResult<TSnapshot> Ok(TSnapshot snapshot) =>
        new(true, snapshot, []);

    public static FileParseResult<TSnapshot> Failed(
        IReadOnlyList<JsoncDiagnostic> diagnostics,
        string? errorKind = null) =>
        new(false, default, diagnostics, errorKind ?? "ParseError");
}

/// <summary>
/// C# 15 closed hierarchy representing the outcome of a single reload generation.
/// </summary>
public closed record class FileReloadOutcome<TSnapshot>(long Generation, string AnonymousSourceId);

public sealed record class FileReloadApplied<TSnapshot>(
    long Generation,
    string AnonymousSourceId,
    TSnapshot Snapshot,
    bool FileExists,
    string ContentFingerprint)
    : FileReloadOutcome<TSnapshot>(Generation, AnonymousSourceId);

public sealed record class FileReloadRetainedPrevious<TSnapshot>(
    long Generation,
    string AnonymousSourceId,
    TSnapshot RetainedSnapshot,
    IReadOnlyList<JsoncDiagnostic> Diagnostics,
    string ErrorKind)
    : FileReloadOutcome<TSnapshot>(Generation, AnonymousSourceId);

public sealed record class FileReloadUnchanged<TSnapshot>(
    long Generation,
    string AnonymousSourceId,
    TSnapshot CurrentSnapshot)
    : FileReloadOutcome<TSnapshot>(Generation, AnonymousSourceId);

public sealed record class FileReloadCancelled<TSnapshot>(
    long Generation,
    string AnonymousSourceId)
    : FileReloadOutcome<TSnapshot>(Generation, AnonymousSourceId);

public sealed record ReliableFileWatcherOptions
{
    public TimeSpan DebounceDelay { get; init; } = TimeSpan.FromMilliseconds(80);
    public int MaxReadRetries { get; init; } = 3;
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromMilliseconds(15);
    public int MaxFileBytes { get; init; } = 4 * 1024 * 1024;
    public IDiagnosticSink? Diagnostics { get; init; }
    public string DiagnosticCategory { get; init; } = "configuration.watch";
    public string? ScopeId { get; init; }
    public long? Epoch { get; init; }
}

/// <summary>
/// Reliable, single-owner file watcher handling missing parent directories (via nearest existing ancestor
/// fallback without creating directories), atomic rename/replace, delete, recreate, buffer overflow,
/// async debounce, generation-based cancellation, and idempotent async disposal.
/// Reusable by both layered configuration files and <c>profile/keybindings.json</c>.
/// </summary>
public sealed class ReliableFileWatcher : IAsyncDisposable
{
    private static readonly StringComparison PathNameComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private readonly string targetPath;
    private readonly string targetDirectory;
    private readonly string targetFileName;
    private readonly string anonymousSourceId;
    private readonly ReliableFileWatcherOptions options;
    private readonly IDiagnosticSink diagnostics;
    private readonly Func<FileContentSnapshot, CancellationToken, ValueTask> onReload;
    private readonly Lock gate = new();

    private FileSystemWatcher? watcher;
    private string? watchedDirectory;
    private string? awaitedChildSegment;
    private bool watchingTargetDirectory;
    private CancellationTokenSource? pendingDebouncedCts;
    private CancellationTokenSource? activeImmediateCts;
    private readonly CancellationTokenSource disposeCts = new();
    private Task activeDebouncedTask = Task.CompletedTask;
    private Task activeImmediateTask = Task.CompletedTask;
    private long currentGeneration;
    private bool started;
    private bool disposed;

    public ReliableFileWatcher(
        string filePath,
        Func<FileContentSnapshot, CancellationToken, ValueTask> onReload,
        ReliableFileWatcherOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(onReload);

        targetPath = Path.GetFullPath(filePath);
        targetDirectory = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException("File path must have a parent directory.", nameof(filePath));
        targetFileName = Path.GetFileName(targetPath);
        if (string.IsNullOrEmpty(targetFileName))
            throw new ArgumentException("File path must include a file name.", nameof(filePath));

        anonymousSourceId = DiagnosticSanitizer.AnonymizePath(targetPath) ?? "path:unknown";
        this.options = options ?? new ReliableFileWatcherOptions();
        diagnostics = this.options.Diagnostics ?? NullDiagnosticSink.Instance;
        this.onReload = onReload;
    }

    public string TargetPath => targetPath;
    public string AnonymousSourceId => anonymousSourceId;
    public long CurrentGeneration => Volatile.Read(ref currentGeneration);
    public bool IsWatching { get { lock (gate) return started && !disposed; } }

    /// <summary>
    /// Starts OS file watching without creating or modifying any directory or file on disk.
    /// Idempotent: calling Start() multiple times does not spawn duplicate watchers.
    /// </summary>
    public void Start()
    {
        lock (gate)
        {
            if (disposed || started)
                return;
            started = true;
            RebindWatcherLocked();
        }
    }

    /// <summary>
    /// Reads the target file immediately (bypassing debounce), cancelling any older pending reload
    /// and advancing the generation counter. Never creates directories or files on disk.
    /// </summary>
    public async ValueTask<FileContentSnapshot> TriggerImmediateReloadAsync(
        FileReloadReason reason = FileReloadReason.ExplicitReload,
        CancellationToken cancellation = default)
    {
        long generation;
        CancellationTokenSource reloadCts;
        lock (gate)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(ReliableFileWatcher));

            generation = Interlocked.Increment(ref currentGeneration);
            CancelPendingDebouncedLocked();
            CancelActiveImmediateLocked();
            reloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation, disposeCts.Token);
            activeImmediateCts = reloadCts;
            if (started)
                RebindWatcherLocked();
        }

        var task = ExecuteImmediateReloadCoreAsync(generation, reason, reloadCts);
        lock (gate)
            activeImmediateTask = task;

        return await task.ConfigureAwait(false);
    }

    /// <summary>
    /// Schedules a debounced reload (used both by OS watcher events and programmatic nudges).
    /// Never cancels or invalidates an in-flight explicit <see cref="TriggerImmediateReloadAsync"/>.
    /// </summary>
    public void ScheduleReload(FileReloadReason reason = FileReloadReason.FileChanged)
    {
        CancellationTokenSource reloadCts;
        lock (gate)
        {
            if (disposed)
                return;

            CancelPendingDebouncedLocked();
            reloadCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
            pendingDebouncedCts = reloadCts;
            if (started)
                RebindWatcherLocked();
        }

        var task = ExecuteDebouncedReloadCoreAsync(reason, options.DebounceDelay, reloadCts);
        lock (gate)
            activeDebouncedTask = task;
    }

    private async Task<FileContentSnapshot> ExecuteImmediateReloadCoreAsync(
        long generation,
        FileReloadReason reason,
        CancellationTokenSource reloadCts)
    {
        var ct = reloadCts.Token;
        try
        {
            if (IsStale(generation) || ct.IsCancellationRequested)
                return FileContentSnapshot.Missing(generation, reason, anonymousSourceId);

            var snapshot = await ReadSnapshotWithRetryAsync(generation, reason, ct).ConfigureAwait(false);
            if (IsStale(generation) || ct.IsCancellationRequested)
                return snapshot;

            await onReload(snapshot, ct).ConfigureAwait(false);
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            return FileContentSnapshot.Missing(generation, reason, anonymousSourceId);
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(
                options.DiagnosticCategory,
                "reload_failed",
                ex,
                scopeId: options.ScopeId,
                epoch: options.Epoch,
                anonymousTargetId: anonymousSourceId);
            return FileContentSnapshot.Missing(generation, reason, anonymousSourceId);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(activeImmediateCts, reloadCts))
                    activeImmediateCts = null;
            }
            reloadCts.Dispose();
        }
    }

    private async Task<FileContentSnapshot> ExecuteDebouncedReloadCoreAsync(
        FileReloadReason reason,
        TimeSpan delay,
        CancellationTokenSource reloadCts)
    {
        var ct = reloadCts.Token;
        long generation = Volatile.Read(ref currentGeneration);
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, ct).ConfigureAwait(false);

            lock (gate)
            {
                if (disposed || ct.IsCancellationRequested || !ReferenceEquals(pendingDebouncedCts, reloadCts))
                    return FileContentSnapshot.Missing(generation, reason, anonymousSourceId);

                generation = Interlocked.Increment(ref currentGeneration);
                CancelActiveImmediateLocked();
            }

            var snapshot = await ReadSnapshotWithRetryAsync(generation, reason, ct).ConfigureAwait(false);
            if (IsStale(generation) || ct.IsCancellationRequested)
                return snapshot;

            await onReload(snapshot, ct).ConfigureAwait(false);
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            return FileContentSnapshot.Missing(generation, reason, anonymousSourceId);
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(
                options.DiagnosticCategory,
                "reload_failed",
                ex,
                scopeId: options.ScopeId,
                epoch: options.Epoch,
                anonymousTargetId: anonymousSourceId);
            return FileContentSnapshot.Missing(generation, reason, anonymousSourceId);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(pendingDebouncedCts, reloadCts))
                    pendingDebouncedCts = null;
            }
            reloadCts.Dispose();
        }
    }

    private async Task<FileContentSnapshot> ReadSnapshotWithRetryAsync(
        long generation,
        FileReloadReason reason,
        CancellationToken ct)
    {
        int retries = Math.Max(0, options.MaxReadRetries);
        TimeSpan retryDelay = options.InitialRetryDelay > TimeSpan.Zero
            ? options.InitialRetryDelay
            : TimeSpan.FromMilliseconds(15);

        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(targetPath))
                    return FileContentSnapshot.Missing(generation, reason, anonymousSourceId);

                var info = new FileInfo(targetPath);
                if (!info.Exists)
                    return FileContentSnapshot.Missing(generation, reason, anonymousSourceId);

                if (info.Length > options.MaxFileBytes)
                {
                    throw new IOException("Watched file exceeds configured maximum byte limit.");
                }

                await using var stream = new FileStream(
                    targetPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    useAsync: true);

                using var ms = new MemoryStream(info.Length > 0 && info.Length <= int.MaxValue ? (int)info.Length : 256);
                await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
                var bytes = ms.ToArray();
                var fingerprint = Convert.ToHexStringLower(SHA256.HashData(bytes));
                return new FileContentSnapshot(
                    Exists: true,
                    Utf8Bytes: bytes,
                    ContentFingerprint: fingerprint,
                    Generation: generation,
                    Reason: reason,
                    ObservedAtUtc: DateTimeOffset.UtcNow,
                    AnonymousSourceId: anonymousSourceId);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return FileContentSnapshot.Missing(generation, reason, anonymousSourceId);
            }
            catch (IOException) when (attempt < retries && !ct.IsCancellationRequested)
            {
                await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                retryDelay = TimeSpan.FromMilliseconds(Math.Min(retryDelay.TotalMilliseconds * 2, 200));
            }
        }
    }

    private bool IsStale(long generation) =>
        Volatile.Read(ref disposed) || Volatile.Read(ref currentGeneration) != generation;

    private void RebindWatcherLocked()
    {
        if (disposed || !started)
            return;

        var (desiredDir, nextChild, isTargetDir) = ResolveDeepestExistingDirectory();
        if (desiredDir is null)
        {
            DisposeWatcherLocked();
            return;
        }

        if (watcher is not null &&
            string.Equals(watchedDirectory, desiredDir, PathNameComparison) &&
            watchingTargetDirectory == isTargetDir &&
            string.Equals(awaitedChildSegment, nextChild, PathNameComparison))
        {
            return;
        }

        DisposeWatcherLocked();

        try
        {
            var fsw = new FileSystemWatcher(desiredDir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = isTargetDir
                    ? NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
                    : NotifyFilters.DirectoryName | NotifyFilters.FileName,
            };

            fsw.Changed += OnWatcherEvent;
            fsw.Created += OnWatcherEvent;
            fsw.Deleted += OnWatcherEvent;
            fsw.Renamed += OnWatcherRenamed;
            fsw.Error += OnWatcherError;
            fsw.EnableRaisingEvents = true;

            watcher = fsw;
            watchedDirectory = desiredDir;
            awaitedChildSegment = nextChild;
            watchingTargetDirectory = isTargetDir;
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(
                options.DiagnosticCategory,
                "watcher_bind_failed",
                ex,
                scopeId: options.ScopeId,
                epoch: options.Epoch,
                anonymousTargetId: anonymousSourceId);
        }
    }

    private (string? DirectoryPath, string? NextChildSegment, bool IsTargetDirectory) ResolveDeepestExistingDirectory()
    {
        if (Directory.Exists(targetDirectory))
            return (targetDirectory, null, true);

        string? current = targetDirectory;
        string? childSegment = null;
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
                return (current, childSegment, false);

            childSegment = Path.GetFileName(current);
            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, PathNameComparison))
                break;
            current = parent;
        }

        return (null, null, false);
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref disposed))
            return;

        var changedName = e.Name is not null ? Path.GetFileName(e.Name) : Path.GetFileName(e.FullPath);
        FileReloadReason? triggerReason = null;

        lock (gate)
        {
            if (disposed || !ReferenceEquals(sender, watcher))
                return;

            if (watchingTargetDirectory)
            {
                if (!Directory.Exists(targetDirectory))
                {
                    RebindWatcherLocked();
                    triggerReason = FileReloadReason.FileDeleted;
                }
                else if (string.Equals(changedName, targetFileName, PathNameComparison))
                {
                    triggerReason = e.ChangeType switch
                    {
                        WatcherChangeTypes.Created => FileReloadReason.FileCreated,
                        WatcherChangeTypes.Deleted => FileReloadReason.FileDeleted,
                        _ => FileReloadReason.FileChanged,
                    };
                }
            }
            else
            {
                if (string.IsNullOrEmpty(awaitedChildSegment) ||
                    string.Equals(changedName, awaitedChildSegment, PathNameComparison))
                {
                    bool wasTarget = watchingTargetDirectory;
                    RebindWatcherLocked();
                    if (!wasTarget && watchingTargetDirectory)
                        triggerReason = FileReloadReason.ParentDirectoryCreated;
                    else if (Directory.Exists(targetDirectory))
                        triggerReason = FileReloadReason.ParentDirectoryCreated;
                }
            }
        }

        if (triggerReason is { } reason)
            ScheduleReload(reason);
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (Volatile.Read(ref disposed))
            return;

        var oldName = e.OldName is not null ? Path.GetFileName(e.OldName) : Path.GetFileName(e.OldFullPath);
        var newName = e.Name is not null ? Path.GetFileName(e.Name) : Path.GetFileName(e.FullPath);
        FileReloadReason? triggerReason = null;

        lock (gate)
        {
            if (disposed || !ReferenceEquals(sender, watcher))
                return;

            if (watchingTargetDirectory)
            {
                if (string.Equals(newName, targetFileName, PathNameComparison))
                    triggerReason = FileReloadReason.FileRenamed;
                else if (string.Equals(oldName, targetFileName, PathNameComparison))
                    triggerReason = FileReloadReason.FileDeleted;
                else if (!Directory.Exists(targetDirectory))
                {
                    RebindWatcherLocked();
                    triggerReason = FileReloadReason.FileDeleted;
                }
            }
            else
            {
                if (string.Equals(newName, awaitedChildSegment, PathNameComparison) ||
                    string.Equals(oldName, awaitedChildSegment, PathNameComparison))
                {
                    RebindWatcherLocked();
                    if (watchingTargetDirectory)
                        triggerReason = FileReloadReason.ParentDirectoryCreated;
                }
            }
        }

        if (triggerReason is { } reason)
            ScheduleReload(reason);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        if (Volatile.Read(ref disposed))
            return;

        var ex = e.GetException();
        if (ex is not null)
        {
            diagnostics.RecordException(
                options.DiagnosticCategory,
                "watcher_overflow_or_error",
                ex,
                scopeId: options.ScopeId,
                epoch: options.Epoch,
                anonymousTargetId: anonymousSourceId);
        }

        lock (gate)
        {
            if (disposed || !ReferenceEquals(sender, watcher))
                return;
            DisposeWatcherLocked();
            RebindWatcherLocked();
        }

        ScheduleReload(FileReloadReason.WatcherOverflow);
    }

    private void CancelPendingDebouncedLocked()
    {
        if (pendingDebouncedCts is { } existing)
        {
            try { existing.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void CancelActiveImmediateLocked()
    {
        if (activeImmediateCts is { } existing)
        {
            try { existing.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void DisposeWatcherLocked()
    {
        if (watcher is not { } existing)
            return;

        watcher = null;
        watchedDirectory = null;
        awaitedChildSegment = null;
        watchingTargetDirectory = false;

        try { existing.EnableRaisingEvents = false; }
        catch { }
        existing.Changed -= OnWatcherEvent;
        existing.Created -= OnWatcherEvent;
        existing.Deleted -= OnWatcherEvent;
        existing.Renamed -= OnWatcherRenamed;
        existing.Error -= OnWatcherError;
        try { existing.Dispose(); }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        Task debouncedToAwait;
        Task immediateToAwait;
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            started = false;
            Interlocked.Increment(ref currentGeneration);
            CancelPendingDebouncedLocked();
            CancelActiveImmediateLocked();
            try { disposeCts.Cancel(); }
            catch (ObjectDisposedException) { }
            DisposeWatcherLocked();
            debouncedToAwait = activeDebouncedTask;
            immediateToAwait = activeImmediateTask;
        }

        try
        {
            await Task.WhenAll(debouncedToAwait, immediateToAwait).ConfigureAwait(false);
        }
        catch
        {
            // Disposal must never throw on cancelled or faulted background reload.
        }
        finally
        {
            disposeCts.Dispose();
        }
    }
}

/// <summary>
/// Generic hot-reload channel pairing <see cref="ReliableFileWatcher"/> with a pure parser.
/// Retains the last valid <typeparamref name="TSnapshot"/> on syntax/parse errors, resets to
/// <c>emptySnapshot</c> on deletion, deduplicates identical content fingerprints, and publishes
/// sanitized diagnostics without creating or modifying user directories on startup.
/// </summary>
public sealed class FileHotReloadChannel<TSnapshot> : IAsyncDisposable
{
    private readonly ReliableFileWatcher watcher;
    private readonly TSnapshot emptySnapshot;
    private readonly Func<FileContentSnapshot, FileParseResult<TSnapshot>> parser;
    private readonly IDiagnosticSink diagnostics;
    private readonly string diagnosticCategory;
    private readonly string? scopeId;
    private readonly long? epoch;
    private readonly Lock stateGate = new();

    private TSnapshot currentSnapshot;
    private IReadOnlyList<JsoncDiagnostic> currentDiagnostics = [];
    private string? lastObservedFingerprint;
    private bool lastObservedSucceeded;
    private bool hasLoadedOnce;
    private long committedGeneration;
    private bool disposed;

    public FileHotReloadChannel(
        string filePath,
        TSnapshot emptySnapshot,
        Func<FileContentSnapshot, FileParseResult<TSnapshot>> parser,
        ReliableFileWatcherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(parser);

        this.emptySnapshot = emptySnapshot;
        currentSnapshot = emptySnapshot;
        this.parser = parser;
        var resolvedOptions = options ?? new ReliableFileWatcherOptions();
        diagnostics = resolvedOptions.Diagnostics ?? NullDiagnosticSink.Instance;
        diagnosticCategory = resolvedOptions.DiagnosticCategory;
        scopeId = resolvedOptions.ScopeId;
        epoch = resolvedOptions.Epoch;
        watcher = new ReliableFileWatcher(filePath, HandleReloadAsync, resolvedOptions);
    }

    public string TargetPath => watcher.TargetPath;
    public string AnonymousSourceId => watcher.AnonymousSourceId;

    public TSnapshot CurrentSnapshot { get { lock (stateGate) return currentSnapshot; } }
    public IReadOnlyList<JsoncDiagnostic> CurrentDiagnostics { get { lock (stateGate) return currentDiagnostics; } }
    public long CommittedGeneration { get { lock (stateGate) return committedGeneration; } }

    public event Action<FileReloadOutcome<TSnapshot>>? Reloaded;
    public event Action<TSnapshot>? SnapshotChanged;
    public event Action<IReadOnlyList<JsoncDiagnostic>>? DiagnosticsChanged;

    public async ValueTask<FileReloadOutcome<TSnapshot>> LoadAsync(
        bool startWatching = true,
        CancellationToken cancellation = default)
    {
        if (startWatching)
            watcher.Start();

        var content = await watcher.TriggerImmediateReloadAsync(FileReloadReason.InitialLoad, cancellation)
            .ConfigureAwait(false);
        return BuildLatestOutcome(content.Generation);
    }

    public async ValueTask<FileReloadOutcome<TSnapshot>> ReloadAsync(CancellationToken cancellation = default)
    {
        var content = await watcher.TriggerImmediateReloadAsync(FileReloadReason.ExplicitReload, cancellation)
            .ConfigureAwait(false);
        return BuildLatestOutcome(content.Generation);
    }

    public void StartWatching() => watcher.Start();

    private ValueTask HandleReloadAsync(FileContentSnapshot content, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || Volatile.Read(ref disposed))
            return ValueTask.CompletedTask;

        bool skipParse;
        lock (stateGate)
        {
            if (disposed || content.Generation < committedGeneration)
                return ValueTask.CompletedTask;

            skipParse = hasLoadedOnce &&
                        string.Equals(lastObservedFingerprint, content.ContentFingerprint, StringComparison.Ordinal);
        }

        if (skipParse)
        {
            var unchanged = new FileReloadUnchanged<TSnapshot>(content.Generation, content.AnonymousSourceId, CurrentSnapshot);
            InvokeSafely(() => Reloaded?.Invoke(unchanged));
            return ValueTask.CompletedTask;
        }

        FileParseResult<TSnapshot> parsed;
        if (!content.Exists)
        {
            parsed = FileParseResult<TSnapshot>.Ok(emptySnapshot);
        }
        else
        {
            try
            {
                parsed = parser(content);
            }
            catch (Exception ex)
            {
                diagnostics.RecordException(
                    diagnosticCategory,
                    "parser_exception",
                    ex,
                    scopeId: scopeId,
                    epoch: epoch,
                    anonymousTargetId: content.AnonymousSourceId);
                parsed = FileParseResult<TSnapshot>.Failed(
                    [new JsoncDiagnostic(JsoncErrorCode.SyntaxError, 1, 1, 0, 1, content.AnonymousSourceId)],
                    DiagnosticSanitizer.ClassifyError(ex));
            }
        }

        if (ct.IsCancellationRequested || Volatile.Read(ref disposed))
            return ValueTask.CompletedTask;

        FileReloadOutcome<TSnapshot> outcome;
        bool snapshotChanged = false;
        bool diagnosticsChanged = false;
        TSnapshot snapshotForEvent;
        IReadOnlyList<JsoncDiagnostic> diagnosticsForEvent;

        lock (stateGate)
        {
            if (disposed || content.Generation < committedGeneration)
                return ValueTask.CompletedTask;

            committedGeneration = content.Generation;
            hasLoadedOnce = true;
            lastObservedFingerprint = content.ContentFingerprint;
            lastObservedSucceeded = parsed.Succeeded;

            if (parsed.Succeeded)
            {
                currentSnapshot = parsed.Snapshot!;
                snapshotChanged = true;
                diagnosticsChanged = currentDiagnostics.Count > 0 || parsed.Diagnostics.Count > 0;
                currentDiagnostics = parsed.Diagnostics;
                outcome = new FileReloadApplied<TSnapshot>(
                    content.Generation,
                    content.AnonymousSourceId,
                    currentSnapshot,
                    content.Exists,
                    content.ContentFingerprint);
            }
            else
            {
                // Retain previous valid snapshot; publish sanitized diagnostics only.
                diagnosticsChanged = true;
                currentDiagnostics = parsed.Diagnostics.Count > 0
                    ? parsed.Diagnostics
                    : [new JsoncDiagnostic(JsoncErrorCode.SyntaxError, 1, 1, 0, 1, content.AnonymousSourceId)];
                outcome = new FileReloadRetainedPrevious<TSnapshot>(
                    content.Generation,
                    content.AnonymousSourceId,
                    currentSnapshot,
                    currentDiagnostics,
                    parsed.ErrorKind ?? "SyntaxError");

                diagnostics.RecordEvent(
                    diagnosticCategory,
                    "parse_error_retained_previous",
                    DiagnosticSeverity.Warning,
                    scopeId: scopeId,
                    epoch: epoch,
                    errorKind: parsed.ErrorKind ?? "SyntaxError",
                    anonymousTargetId: content.AnonymousSourceId,
                    count: currentDiagnostics.Count);
            }

            snapshotForEvent = currentSnapshot;
            diagnosticsForEvent = currentDiagnostics;
        }

        if (snapshotChanged)
            InvokeSafely(() => SnapshotChanged?.Invoke(snapshotForEvent));
        if (diagnosticsChanged)
            InvokeSafely(() => DiagnosticsChanged?.Invoke(diagnosticsForEvent));
        InvokeSafely(() => Reloaded?.Invoke(outcome));

        return ValueTask.CompletedTask;
    }

    private FileReloadOutcome<TSnapshot> BuildLatestOutcome(long generation)
    {
        lock (stateGate)
        {
            if (!hasLoadedOnce)
                return new FileReloadCancelled<TSnapshot>(generation, watcher.AnonymousSourceId);

            if (!lastObservedSucceeded)
            {
                return new FileReloadRetainedPrevious<TSnapshot>(
                    committedGeneration,
                    watcher.AnonymousSourceId,
                    currentSnapshot,
                    currentDiagnostics,
                    "ParseError");
            }

            return new FileReloadApplied<TSnapshot>(
                committedGeneration,
                watcher.AnonymousSourceId,
                currentSnapshot,
                !string.Equals(lastObservedFingerprint, FileContentSnapshot.MissingFingerprint, StringComparison.Ordinal),
                lastObservedFingerprint ?? FileContentSnapshot.MissingFingerprint);
        }
    }

    private void InvokeSafely(Action callback)
    {
        try
        {
            callback();
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(
                diagnosticCategory,
                "subscriber_exception",
                ex,
                scopeId: scopeId,
                epoch: epoch,
                anonymousTargetId: watcher.AnonymousSourceId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (stateGate)
        {
            if (disposed)
                return;
            disposed = true;
        }

        await watcher.DisposeAsync().ConfigureAwait(false);
    }
}
