using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AwA.Code.Core.Recovery;

/// <summary>
/// Profile- and workspace-isolated atomic generational storage for workspace layout snapshots
/// and Hot Exit dirty draft crash recovery.
/// Never writes into the workspace root; stores data exclusively under
/// <c>&lt;profileDir&gt;/recovery/&lt;workspaceKey&gt;/</c>.
/// </summary>
public sealed class WorkspaceRecoveryStore : IDraftBackupWriter
{
    public const string RecoveryDirectoryName = "recovery";
    public const string ManifestFileName = "manifest.json";
    public const string PreviousManifestFileName = "manifest.prev.json";
    public const string ChunksDirectoryName = "chunks";

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string profileRoot;
    private readonly TimeProvider timeProvider;
    private readonly WorkspaceRecoveryStoreOptions options;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> workspaceLocks = new(StringComparer.Ordinal);

    public WorkspaceRecoveryStore(
        string profileDirectory,
        TimeProvider? timeProvider = null,
        WorkspaceRecoveryStoreOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        profileRoot = Path.GetFullPath(profileDirectory);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.options = options ?? new WorkspaceRecoveryStoreOptions();
    }

    public string ProfileDirectory => profileRoot;

    public static string BuildWorkspaceKey(string workspaceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var trimmed = workspaceId.Trim();
        var hash = RecoveryHashing.ComputeUtf8Sha256Hex(trimmed)[..16];
        var safePrefix = SanitizePathSegment(trimmed, maxLength: 24);
        return string.IsNullOrEmpty(safePrefix) ? $"ws-{hash}" : $"{safePrefix}-{hash}";
    }

    public string GetWorkspaceDirectory(string workspaceId) =>
        Path.Combine(profileRoot, RecoveryDirectoryName, BuildWorkspaceKey(workspaceId));

    public string GetManifestPath(string workspaceId) =>
        Path.Combine(GetWorkspaceDirectory(workspaceId), ManifestFileName);

    public string GetPreviousManifestPath(string workspaceId) =>
        Path.Combine(GetWorkspaceDirectory(workspaceId), PreviousManifestFileName);

    public string GetChunksDirectory(string workspaceId) =>
        Path.Combine(GetWorkspaceDirectory(workspaceId), ChunksDirectoryName);

    public async Task<RecoveryCommitResult> SaveSnapshotAsync(
        WorkspaceRecoverySnapshotInput snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.WorkspaceId);

        var gate = GetWorkspaceGate(snapshot.WorkspaceId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CommitGenerationLockedAsync(
                snapshot.WorkspaceId,
                snapshot.WorkspaceRoot,
                snapshot.LayoutTreeJson,
                snapshot.Chrome,
                snapshot.Drafts,
                preservedExistingRecords: null,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RecoveryCommitResult> SaveLayoutAsync(
        string workspaceId,
        string workspaceRoot,
        string? layoutTreeJson,
        WorkspaceChromeSnapshot? chrome = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);

        var gate = GetWorkspaceGate(workspaceId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var workspaceDir = GetWorkspaceDirectory(workspaceId);
            var existing = await TryLoadLatestValidManifestLockedAsync(workspaceDir, workspaceId, cancellationToken)
                .ConfigureAwait(false);
            var preservedDrafts = existing?.Drafts ?? [];

            return await CommitGenerationLockedAsync(
                workspaceId,
                string.IsNullOrWhiteSpace(workspaceRoot) ? (existing?.WorkspaceRoot ?? string.Empty) : workspaceRoot,
                layoutTreeJson,
                chrome ?? existing?.Chrome,
                newDraftInputs: [],
                preservedExistingRecords: preservedDrafts,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RecoveryCommitResult> UpsertDraftAsync(
        string workspaceId,
        string workspaceRoot,
        DraftBackupInput draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.DocumentId);

        var gate = GetWorkspaceGate(workspaceId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var workspaceDir = GetWorkspaceDirectory(workspaceId);
            var existing = await TryLoadLatestValidManifestLockedAsync(workspaceDir, workspaceId, cancellationToken)
                .ConfigureAwait(false);

            var preserved = new List<DraftBackupRecord>();
            if (existing is not null)
            {
                foreach (var record in existing.Drafts)
                {
                    if (string.Equals(record.DocumentId, draft.DocumentId, StringComparison.Ordinal))
                    {
                        // Older revision must NEVER overwrite a newer committed revision.
                        if (draft.Revision < record.Revision)
                        {
                            return new RecoveryCommitResult(
                                Succeeded: true,
                                Manifest: existing,
                                GarbageCollectedChunkCount: 0);
                        }
                        continue;
                    }
                    preserved.Add(record);
                }
            }

            return await CommitGenerationLockedAsync(
                workspaceId,
                string.IsNullOrWhiteSpace(workspaceRoot) ? (existing?.WorkspaceRoot ?? string.Empty) : workspaceRoot,
                existing?.LayoutTreeJson,
                existing?.Chrome,
                newDraftInputs: [draft],
                preservedExistingRecords: preserved,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<RecoveryCommitResult> RemoveDraftAsync(
        string workspaceId,
        string documentId,
        long? maxRevisionToRemove = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);

        var gate = GetWorkspaceGate(workspaceId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var workspaceDir = GetWorkspaceDirectory(workspaceId);
            var existing = await TryLoadLatestValidManifestLockedAsync(workspaceDir, workspaceId, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                return new RecoveryCommitResult(true, null, 0);
            }

            bool found = false;
            var remaining = new List<DraftBackupRecord>(existing.Drafts.Count);
            foreach (var record in existing.Drafts)
            {
                if (string.Equals(record.DocumentId, documentId, StringComparison.Ordinal))
                {
                    // If a newer dirty revision exists beyond what was saved, preserve the newer draft!
                    if (maxRevisionToRemove.HasValue && record.Revision > maxRevisionToRemove.Value)
                    {
                        remaining.Add(record);
                    }
                    else
                    {
                        found = true;
                    }
                }
                else
                {
                    remaining.Add(record);
                }
            }

            if (!found)
            {
                int gcCount = await CollectUnreferencedChunksLockedAsync(workspaceDir, workspaceId, cancellationToken)
                    .ConfigureAwait(false);
                return new RecoveryCommitResult(true, existing, gcCount);
            }

            return await CommitGenerationLockedAsync(
                workspaceId,
                existing.WorkspaceRoot,
                existing.LayoutTreeJson,
                existing.Chrome,
                newDraftInputs: [],
                preservedExistingRecords: remaining,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<int> CollectGarbageAsync(string workspaceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var gate = GetWorkspaceGate(workspaceId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var workspaceDir = GetWorkspaceDirectory(workspaceId);
            if (!Directory.Exists(workspaceDir))
                return 0;
            return await CollectUnreferencedChunksLockedAsync(workspaceDir, workspaceId, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<WorkspaceRecoveryReport> RecoverAsync(
        string workspaceId,
        Func<string, DiskFileSnapshot> readDiskSnapshotByPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readDiskSnapshotByPath);
        return RecoverAsync(
            workspaceId,
            (record, _) => ValueTask.FromResult(readDiskSnapshotByPath(record.ResourcePath)),
            cancellationToken);
    }

    public Task<WorkspaceRecoveryReport> RecoverAsync(
        string workspaceId,
        Func<string, CancellationToken, ValueTask<DiskFileSnapshot>> readDiskSnapshotByPathAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readDiskSnapshotByPathAsync);
        return RecoverAsync(
            workspaceId,
            (record, ct) => readDiskSnapshotByPathAsync(record.ResourcePath, ct),
            cancellationToken);
    }

    public Task<WorkspaceRecoveryReport> RecoverAsync(
        string workspaceId,
        CancellationToken cancellationToken = default) =>
        RecoverAsync(workspaceId, ReadLocalDiskSnapshotAsync, cancellationToken);

    public async Task<WorkspaceRecoveryReport> RecoverAsync(
        string workspaceId,
        Func<DraftBackupRecord, CancellationToken, ValueTask<DiskFileSnapshot>> readDiskSnapshotAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentNullException.ThrowIfNull(readDiskSnapshotAsync);

        var gate = GetWorkspaceGate(workspaceId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var warnings = new List<string>();
            var workspaceDir = GetWorkspaceDirectory(workspaceId);
            if (!Directory.Exists(workspaceDir))
            {
                return new WorkspaceRecoveryReport(
                    workspaceId,
                    ManifestFound: false,
                    RecoveredFromPreviousManifest: false,
                    Manifest: null,
                    Drafts: ImmutableArray<RecoveredDraftItem>.Empty,
                    Warnings: warnings);
            }

            var manifestPath = Path.Combine(workspaceDir, ManifestFileName);
            var prevManifestPath = Path.Combine(workspaceDir, PreviousManifestFileName);
            bool anyManifestExists = File.Exists(manifestPath) || File.Exists(prevManifestPath);

            WorkspaceRecoveryManifest? manifest = null;
            bool usedPrevious = false;
            string? primaryError = null;

            if (File.Exists(manifestPath))
            {
                var (parsed, err) = await TryReadManifestFileAsync(manifestPath, workspaceId, cancellationToken)
                    .ConfigureAwait(false);
                if (parsed is not null)
                    manifest = parsed;
                else
                    primaryError = err;
            }

            if (manifest is null && File.Exists(prevManifestPath))
            {
                var (prevParsed, prevErr) = await TryReadManifestFileAsync(prevManifestPath, workspaceId, cancellationToken)
                    .ConfigureAwait(false);
                if (prevParsed is not null)
                {
                    manifest = prevParsed;
                    usedPrevious = true;
                    warnings.Add(
                        $"Primary recovery manifest was unusable ({primaryError ?? "missing"}); fell back to {PreviousManifestFileName} (generation {prevParsed.Generation}).");
                }
                else
                {
                    warnings.Add(
                        $"Both primary manifest ({primaryError ?? "missing"}) and previous manifest ({prevErr}) are corrupted.");
                }
            }
            else if (manifest is null && primaryError is not null)
            {
                warnings.Add($"Primary recovery manifest is corrupted and no previous manifest exists: {primaryError}");
            }

            if (manifest is null)
            {
                return new WorkspaceRecoveryReport(
                    workspaceId,
                    ManifestFound: anyManifestExists,
                    RecoveredFromPreviousManifest: false,
                    Manifest: null,
                    Drafts: ImmutableArray<RecoveredDraftItem>.Empty,
                    Warnings: warnings);
            }

            // Deduplicate by DocumentId (multiple views of the same document recover content once).
            var deduplicated = new Dictionary<string, DraftBackupRecord>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var draft in manifest.Drafts)
            {
                if (string.IsNullOrWhiteSpace(draft.DocumentId))
                {
                    warnings.Add("Skipped malformed draft entry with blank DocumentId.");
                    continue;
                }

                if (deduplicated.TryGetValue(draft.DocumentId, out var existing))
                {
                    if (draft.Revision > existing.Revision)
                        deduplicated[draft.DocumentId] = draft;
                    warnings.Add($"Deduplicated multiple draft entries for document '{draft.DocumentId}'.");
                }
                else
                {
                    deduplicated[draft.DocumentId] = draft;
                    order.Add(draft.DocumentId);
                }
            }

            var recoveredItems = new List<RecoveredDraftItem>(order.Count);
            foreach (var docId in order)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = deduplicated[docId];
                var item = await RecoverSingleDraftAsync(workspaceDir, record, readDiskSnapshotAsync, warnings, cancellationToken)
                    .ConfigureAwait(false);
                recoveredItems.Add(item);
            }

            return new WorkspaceRecoveryReport(
                WorkspaceId: workspaceId,
                ManifestFound: true,
                RecoveredFromPreviousManifest: usedPrevious,
                Manifest: manifest,
                Drafts: recoveredItems.ToImmutableArray(),
                Warnings: warnings.ToImmutableArray());
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<RecoveryCommitResult> CommitGenerationLockedAsync(
        string workspaceId,
        string workspaceRoot,
        string? layoutTreeJson,
        WorkspaceChromeSnapshot? chrome,
        IReadOnlyList<DraftBackupInput> newDraftInputs,
        IReadOnlyList<DraftBackupRecord>? preservedExistingRecords,
        CancellationToken cancellationToken)
    {
        var workspaceDir = GetWorkspaceDirectory(workspaceId);
        var chunksDir = Path.Combine(workspaceDir, ChunksDirectoryName);
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(chunksDir);

        var manifestPath = Path.Combine(workspaceDir, ManifestFileName);
        var prevManifestPath = Path.Combine(workspaceDir, PreviousManifestFileName);

        WorkspaceRecoveryManifest? currentManifest = null;
        if (File.Exists(manifestPath))
        {
            var (parsed, _) = await TryReadManifestFileAsync(manifestPath, workspaceId, cancellationToken)
                .ConfigureAwait(false);
            currentManifest = parsed;
        }

        WorkspaceRecoveryManifest? prevManifest = null;
        if (File.Exists(prevManifestPath))
        {
            var (parsed, _) = await TryReadManifestFileAsync(prevManifestPath, workspaceId, cancellationToken)
                .ConfigureAwait(false);
            prevManifest = parsed;
        }

        long baseGeneration = Math.Max(currentManifest?.Generation ?? 0, prevManifest?.Generation ?? 0);
        long nextGeneration = baseGeneration + 1;

        // Deduplicate new inputs by DocumentId, keeping highest revision.
        var deduplicatedInputs = new Dictionary<string, DraftBackupInput>(StringComparer.Ordinal);
        foreach (var input in newDraftInputs)
        {
            if (string.IsNullOrWhiteSpace(input.DocumentId))
                throw new ArgumentException("Draft DocumentId cannot be blank.", nameof(newDraftInputs));

            if (!deduplicatedInputs.TryGetValue(input.DocumentId, out var existing) || input.Revision >= existing.Revision)
                deduplicatedInputs[input.DocumentId] = input;
        }

        // Prepare chunk payloads and check quota BEFORE writing chunks (never delete referenced dirty chunks!).
        var pendingChunks = new List<(DraftBackupInput Input, byte[] Bytes, string Sha256, string ContentRef, string FullPath, bool NeedsWrite)>();
        long newBytesNeeded = 0;

        foreach (var input in deduplicatedInputs.Values.OrderBy(static d => d.DocumentId, StringComparer.Ordinal))
        {
            var bytes = StrictUtf8.GetBytes(input.Text);
            var sha256 = RecoveryHashing.ComputeSha256Hex(bytes);
            var contentRef = BuildChunkRelativePath(input.DocumentId, input.Revision, sha256);
            var fullChunkPath = ResolveContainedPath(workspaceDir, contentRef)
                ?? throw new InvalidOperationException($"Chunk path '{contentRef}' escaped workspace recovery directory.");

            bool alreadyValid = await IsExistingChunkValidAsync(fullChunkPath, bytes.Length, sha256, cancellationToken)
                .ConfigureAwait(false);
            if (!alreadyValid)
                newBytesNeeded += bytes.Length;

            pendingChunks.Add((input, bytes, sha256, contentRef, fullChunkPath, !alreadyValid));
        }

        int preGcCleaned = 0;
        if (options.MaxStorageBytes.HasValue && newBytesNeeded > 0)
        {
            long currentBytes = ComputeDirectoryBytes(chunksDir);
            if (currentBytes + newBytesNeeded > options.MaxStorageBytes.Value)
            {
                // First reclaim ONLY unreferenced chunks; never delete chunks referenced by current/prev manifests!
                preGcCleaned = await CollectUnreferencedChunksLockedAsync(workspaceDir, workspaceId, cancellationToken)
                    .ConfigureAwait(false);
                currentBytes = ComputeDirectoryBytes(chunksDir);

                if (currentBytes + newBytesNeeded > options.MaxStorageBytes.Value)
                {
                    return new RecoveryCommitResult(
                        Succeeded: false,
                        Manifest: null,
                        GarbageCollectedChunkCount: preGcCleaned,
                        ErrorMessage: $"Recovery storage quota ({options.MaxStorageBytes.Value} bytes) exceeded; kept existing recovery generation intact without deleting referenced drafts.");
                }
            }
        }

        // Step 1: Write all new content chunks atomically (temp write + flushToDisk + SHA-256 verify + atomic move).
        var allRecords = new Dictionary<string, DraftBackupRecord>(StringComparer.Ordinal);
        if (preservedExistingRecords is not null)
        {
            foreach (var preserved in preservedExistingRecords)
                allRecords[preserved.DocumentId] = preserved;
        }

        foreach (var item in pendingChunks)
        {
            if (item.NeedsWrite)
            {
                options.OnBeforeWriteStage?.Invoke(RecoveryWriteStage.BeforeChunkWrite);
                await WriteFileAtomicWithVerifyAsync(
                    item.FullPath,
                    item.Bytes,
                    item.Sha256,
                    cancellationToken).ConfigureAwait(false);
                options.OnBeforeWriteStage?.Invoke(RecoveryWriteStage.AfterChunkWrite);
            }

            allRecords[item.Input.DocumentId] = new DraftBackupRecord(
                DocumentId: item.Input.DocumentId,
                ResourcePath: item.Input.ResourcePath,
                Revision: item.Input.Revision,
                EncodingName: item.Input.EncodingName,
                HasBom: item.Input.HasBom,
                Eol: item.Input.Eol,
                BaseDiskSha256: item.Input.BaseDiskSha256,
                BaseDiskMissing: item.Input.BaseDiskMissing,
                ContentRef: item.ContentRef,
                ContentSha256: item.Sha256,
                ByteLength: item.Bytes.LongLength);
        }

        var orderedDraftRecords = allRecords.Values
            .OrderBy(static d => d.DocumentId, StringComparer.Ordinal)
            .ToImmutableArray();

        var nextManifest = new WorkspaceRecoveryManifest(
            SchemaVersion: WorkspaceRecoveryManifest.CurrentSchemaVersion,
            Generation: nextGeneration,
            WorkspaceId: workspaceId,
            WorkspaceRoot: workspaceRoot ?? string.Empty,
            SavedAtUtc: timeProvider.GetUtcNow(),
            LayoutTreeJson: layoutTreeJson,
            Drafts: orderedDraftRecords,
            Chrome: chrome);

        // Step 2: Write manifest temp file and flush to disk.
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(nextManifest, JsonOptions);
        var tempManifestPath = Path.Combine(workspaceDir, $"{ManifestFileName}.tmp.{Guid.NewGuid():N}");

        try
        {
            options.OnBeforeWriteStage?.Invoke(RecoveryWriteStage.BeforeManifestTempWrite);
            await WriteTempFileDurableAsync(tempManifestPath, manifestBytes, cancellationToken).ConfigureAwait(false);

            // Step 3: Preserve the current valid manifest as manifest.prev.json BEFORE replacing manifest.json.
            if (currentManifest is not null && File.Exists(manifestPath))
            {
                options.OnBeforeWriteStage?.Invoke(RecoveryWriteStage.BeforePrevManifestUpdate);
                var prevTempPath = Path.Combine(workspaceDir, $"{PreviousManifestFileName}.tmp.{Guid.NewGuid():N}");
                try
                {
                    var currentBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
                    await WriteTempFileDurableAsync(prevTempPath, currentBytes, cancellationToken).ConfigureAwait(false);
                    File.Move(prevTempPath, prevManifestPath, overwrite: true);
                }
                catch
                {
                    SafeDeleteFile(prevTempPath);
                    throw;
                }
            }

            // Step 4: Atomically publish the new generation manifest.
            options.OnBeforeWriteStage?.Invoke(RecoveryWriteStage.BeforeManifestPublish);
            File.Move(tempManifestPath, manifestPath, overwrite: true);
        }
        catch
        {
            SafeDeleteFile(tempManifestPath);
            throw;
        }

        // Step 5: Safe GC ONLY AFTER publishing the new generation succeeds!
        options.OnBeforeWriteStage?.Invoke(RecoveryWriteStage.BeforeGarbageCollect);
        int gcCleaned = await CollectUnreferencedChunksLockedAsync(workspaceDir, workspaceId, cancellationToken)
            .ConfigureAwait(false);

        return new RecoveryCommitResult(
            Succeeded: true,
            Manifest: nextManifest,
            GarbageCollectedChunkCount: preGcCleaned + gcCleaned);
    }

    private async Task<RecoveredDraftItem> RecoverSingleDraftAsync(
        string workspaceDir,
        DraftBackupRecord record,
        Func<DraftBackupRecord, CancellationToken, ValueTask<DiskFileSnapshot>> readDiskSnapshotAsync,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var chunkFullPath = ResolveContainedPath(workspaceDir, record.ContentRef);
        if (chunkFullPath is null)
        {
            var msg = $"Draft '{record.DocumentId}' content reference '{record.ContentRef}' escapes recovery storage directory.";
            warnings.Add(msg);
            return new RecoveredDraftItem(
                record,
                DraftRecoveryDisposition.CorruptedSkipped,
                DraftText: null,
                CurrentDiskText: null,
                CurrentDiskSha256: null,
                SuggestedPath: record.ResourcePath,
                DiagnosticMessage: msg);
        }

        if (!File.Exists(chunkFullPath))
        {
            var msg = $"Draft '{record.DocumentId}' content chunk '{record.ContentRef}' is missing.";
            warnings.Add(msg);
            return new RecoveredDraftItem(
                record,
                DraftRecoveryDisposition.CorruptedSkipped,
                DraftText: null,
                CurrentDiskText: null,
                CurrentDiskSha256: null,
                SuggestedPath: record.ResourcePath,
                DiagnosticMessage: msg);
        }

        byte[] rawChunk;
        try
        {
            rawChunk = await File.ReadAllBytesAsync(chunkFullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var msg = $"Draft '{record.DocumentId}' content chunk could not be read: {ex.Message}";
            warnings.Add(msg);
            return new RecoveredDraftItem(
                record,
                DraftRecoveryDisposition.CorruptedSkipped,
                DraftText: null,
                CurrentDiskText: null,
                CurrentDiskSha256: null,
                SuggestedPath: record.ResourcePath,
                DiagnosticMessage: msg);
        }

        if (rawChunk.LongLength != record.ByteLength)
        {
            var msg = $"Draft '{record.DocumentId}' byte length mismatch (expected {record.ByteLength}, actual {rawChunk.LongLength}).";
            warnings.Add(msg);
            return new RecoveredDraftItem(
                record,
                DraftRecoveryDisposition.CorruptedSkipped,
                DraftText: null,
                CurrentDiskText: null,
                CurrentDiskSha256: null,
                SuggestedPath: record.ResourcePath,
                DiagnosticMessage: msg);
        }

        var actualSha256 = RecoveryHashing.ComputeSha256Hex(rawChunk);
        if (!string.Equals(actualSha256, record.ContentSha256, StringComparison.OrdinalIgnoreCase))
        {
            var msg = $"Draft '{record.DocumentId}' SHA-256 checksum verification failed.";
            warnings.Add(msg);
            return new RecoveredDraftItem(
                record,
                DraftRecoveryDisposition.CorruptedSkipped,
                DraftText: null,
                CurrentDiskText: null,
                CurrentDiskSha256: null,
                SuggestedPath: record.ResourcePath,
                DiagnosticMessage: msg);
        }

        string draftText;
        try
        {
            draftText = StrictUtf8.GetString(rawChunk);
        }
        catch (DecoderFallbackException)
        {
            var msg = $"Draft '{record.DocumentId}' chunk contains invalid UTF-8 bytes.";
            warnings.Add(msg);
            return new RecoveredDraftItem(
                record,
                DraftRecoveryDisposition.CorruptedSkipped,
                DraftText: null,
                CurrentDiskText: null,
                CurrentDiskSha256: null,
                SuggestedPath: record.ResourcePath,
                DiagnosticMessage: msg);
        }

        var disk = await readDiskSnapshotAsync(record, cancellationToken).ConfigureAwait(false);
        if (!disk.Exists)
        {
            return new RecoveredDraftItem(
                Record: record,
                Disposition: DraftRecoveryDisposition.MissingDiskRestoreAsUntitled,
                DraftText: draftText,
                CurrentDiskText: null,
                CurrentDiskSha256: null,
                SuggestedPath: record.ResourcePath,
                DiagnosticMessage: record.BaseDiskMissing
                    ? "Restoring unsaved untitled draft."
                    : "Target file no longer exists on disk; restored as untitled with suggested path.");
        }

        bool diskMatchesBaseline = !record.BaseDiskMissing
            && !string.IsNullOrWhiteSpace(record.BaseDiskSha256)
            && !string.IsNullOrWhiteSpace(disk.Sha256)
            && string.Equals(disk.Sha256, record.BaseDiskSha256, StringComparison.OrdinalIgnoreCase);

        if (diskMatchesBaseline)
        {
            return new RecoveredDraftItem(
                Record: record,
                Disposition: DraftRecoveryDisposition.RestoreDirty,
                DraftText: draftText,
                CurrentDiskText: disk.Text,
                CurrentDiskSha256: disk.Sha256,
                SuggestedPath: record.ResourcePath,
                DiagnosticMessage: null);
        }

        return new RecoveredDraftItem(
            Record: record,
            Disposition: DraftRecoveryDisposition.ConflictWithModifiedDisk,
            DraftText: draftText,
            CurrentDiskText: disk.Text,
            CurrentDiskSha256: disk.Sha256,
            SuggestedPath: record.ResourcePath,
            DiagnosticMessage: "Disk file changed since draft baseline; open recovery diff comparison.");
    }

    private async Task<WorkspaceRecoveryManifest?> TryLoadLatestValidManifestLockedAsync(
        string workspaceDir,
        string workspaceId,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(workspaceDir, ManifestFileName);
        if (File.Exists(manifestPath))
        {
            var (parsed, _) = await TryReadManifestFileAsync(manifestPath, workspaceId, cancellationToken)
                .ConfigureAwait(false);
            if (parsed is not null)
                return parsed;
        }

        var prevPath = Path.Combine(workspaceDir, PreviousManifestFileName);
        if (File.Exists(prevPath))
        {
            var (prevParsed, _) = await TryReadManifestFileAsync(prevPath, workspaceId, cancellationToken)
                .ConfigureAwait(false);
            if (prevParsed is not null)
                return prevParsed;
        }

        return null;
    }

    private async Task<int> CollectUnreferencedChunksLockedAsync(
        string workspaceDir,
        string workspaceId,
        CancellationToken cancellationToken)
    {
        var chunksDir = Path.Combine(workspaceDir, ChunksDirectoryName);
        var referenced = new HashSet<string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        foreach (var fileName in new[] { ManifestFileName, PreviousManifestFileName })
        {
            var path = Path.Combine(workspaceDir, fileName);
            if (!File.Exists(path))
                continue;

            var (manifest, _) = await TryReadManifestFileAsync(path, workspaceId, cancellationToken)
                .ConfigureAwait(false);
            if (manifest is null)
                continue;

            foreach (var draft in manifest.Drafts)
            {
                var full = ResolveContainedPath(workspaceDir, draft.ContentRef);
                if (full is not null)
                    referenced.Add(Path.GetFullPath(full));
            }
        }

        int removed = 0;

        // Clean stale manifest temp files.
        if (Directory.Exists(workspaceDir))
        {
            foreach (var pattern in new[] { $"{ManifestFileName}.tmp.*", $"{PreviousManifestFileName}.tmp.*" })
            {
                foreach (var tmp in Directory.EnumerateFiles(workspaceDir, pattern))
                    SafeDeleteFile(tmp);
            }
        }

        if (!Directory.Exists(chunksDir))
            return 0;

        foreach (var file in Directory.EnumerateFiles(chunksDir))
        {
            var full = Path.GetFullPath(file);
            if (!referenced.Contains(full))
            {
                if (SafeDeleteFile(full))
                    removed++;
            }
        }

        return removed;
    }

    private static async Task<(WorkspaceRecoveryManifest? Manifest, string? Error)> TryReadManifestFileAsync(
        string filePath,
        string expectedWorkspaceId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous);

            var manifest = await JsonSerializer.DeserializeAsync<WorkspaceRecoveryManifest>(
                stream,
                JsonOptions,
                cancellationToken).ConfigureAwait(false);

            if (manifest is null)
                return (null, "Manifest deserialized to null.");
            if (manifest.SchemaVersion != WorkspaceRecoveryManifest.CurrentSchemaVersion)
                return (null, $"Unsupported recovery manifest schema version {manifest.SchemaVersion}.");
            if (manifest.Generation < 1)
                return (null, $"Invalid manifest generation {manifest.Generation}.");
            if (!string.Equals(manifest.WorkspaceId, expectedWorkspaceId, StringComparison.Ordinal))
                return (null, $"Manifest workspaceId '{manifest.WorkspaceId}' does not match expected workspace '{expectedWorkspaceId}'.");
            if (manifest.Drafts is null)
                return (null, "Manifest drafts collection is null.");

            return (manifest, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, ex.Message);
        }
    }

    private static async Task WriteFileAtomicWithVerifyAsync(
        string finalPath,
        byte[] bytes,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(finalPath)!;
        var fileName = Path.GetFileName(finalPath);
        var tempPath = Path.Combine(directory, $"{fileName}.tmp.{Guid.NewGuid():N}");

        try
        {
            await WriteTempFileDurableAsync(tempPath, bytes, cancellationToken).ConfigureAwait(false);

            // Read back and verify SHA-256 before publishing chunk.
            var written = await File.ReadAllBytesAsync(tempPath, cancellationToken).ConfigureAwait(false);
            var verifiedSha = RecoveryHashing.ComputeSha256Hex(written);
            if (written.Length != bytes.Length || !string.Equals(verifiedSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Written draft content chunk failed SHA-256 verification.");

            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch
        {
            SafeDeleteFile(tempPath);
            throw;
        }
    }

    private static async Task WriteTempFileDurableAsync(
        string tempPath,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var streamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 4096,
            Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
        };
        if (!OperatingSystem.IsWindows())
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        await using var stream = new FileStream(tempPath, streamOptions);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private static async Task<bool> IsExistingChunkValidAsync(
        string fullPath,
        long expectedLength,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(fullPath))
            return false;

        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length != expectedLength)
                return false;

            var existingBytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            return string.Equals(
                RecoveryHashing.ComputeSha256Hex(existingBytes),
                expectedSha256,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async ValueTask<DiskFileSnapshot> ReadLocalDiskSnapshotAsync(
        DraftBackupRecord record,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(record.ResourcePath) || !File.Exists(record.ResourcePath))
            return DiskFileSnapshot.Missing();

        var rawBytes = await File.ReadAllBytesAsync(record.ResourcePath, cancellationToken).ConfigureAwait(false);
        var sha256 = RecoveryHashing.ComputeSha256Hex(rawBytes);

        // Decode UTF-8 / UTF-16 BOM text cleanly for recovery comparison.
        string text;
        ReadOnlySpan<byte> span = rawBytes;
        if (span.StartsWith(Encoding.UTF8.Preamble))
            text = Encoding.UTF8.GetString(span[Encoding.UTF8.Preamble.Length..]);
        else if (span.StartsWith(Encoding.Unicode.Preamble))
            text = Encoding.Unicode.GetString(span[Encoding.Unicode.Preamble.Length..]);
        else if (span.StartsWith(Encoding.BigEndianUnicode.Preamble))
            text = Encoding.BigEndianUnicode.GetString(span[Encoding.BigEndianUnicode.Preamble.Length..]);
        else
            text = Encoding.UTF8.GetString(span);

        text = text.Replace("\r\n", "\n");
        return new DiskFileSnapshot(Exists: true, Text: text, Sha256: sha256);
    }

    private static string BuildChunkRelativePath(string documentId, long revision, string contentSha256)
    {
        var safeDoc = SanitizePathSegment(documentId, maxLength: 32);
        if (string.IsNullOrEmpty(safeDoc))
            safeDoc = "doc";
        var shortHash = contentSha256.Length >= 16 ? contentSha256[..16] : contentSha256;
        return $"{ChunksDirectoryName}/draft-{safeDoc}-r{revision}-{shortHash}.chunk";
    }

    private static string? ResolveContainedPath(string rootDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;
        if (Path.IsPathRooted(relativePath))
            return null;

        var fullRoot = Path.GetFullPath(rootDirectory);
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return candidate.StartsWith(prefix, comparison) ? candidate : null;
    }

    private static long ComputeDirectoryBytes(string directory)
    {
        if (!Directory.Exists(directory))
            return 0;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch
            {
                // Ignore transient files.
            }
        }
        return total;
    }

    private static string SanitizePathSegment(string value, int maxLength)
    {
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        for (int i = 0; i < value.Length && sb.Length < maxLength; i++)
        {
            char c = value[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                sb.Append(char.ToLowerInvariant(c));
            else
                sb.Append('_');
        }
        return sb.ToString().Trim('_');
    }

    private static bool SafeDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch
        {
            // Best effort cleanup.
        }
        return false;
    }

    private SemaphoreSlim GetWorkspaceGate(string workspaceId) =>
        workspaceLocks.GetOrAdd(workspaceId, static _ => new SemaphoreSlim(1, 1));
}
