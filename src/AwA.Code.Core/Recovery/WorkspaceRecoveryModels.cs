using System.Security.Cryptography;
using System.Text;

namespace AwA.Code.Core.Recovery;

public sealed record WorkspaceChromeSnapshot(
    string? ActiveSidebarView,
    bool SidebarVisible,
    bool BottomPanelVisible,
    string? ActiveBottomPanelTab,
    double BottomPanelHeight,
    bool? ScmTreeView = null,
    Dictionary<string, double>? ExplorerSectionHeights = null);

public sealed record DraftBackupRecord(
    string DocumentId,
    string ResourcePath,
    long Revision,
    string EncodingName,
    bool HasBom,
    string Eol,
    string BaseDiskSha256,
    bool BaseDiskMissing,
    string ContentRef,
    string ContentSha256,
    long ByteLength);

public sealed record WorkspaceRecoveryManifest(
    int SchemaVersion,
    long Generation,
    string WorkspaceId,
    string WorkspaceRoot,
    DateTimeOffset SavedAtUtc,
    string? LayoutTreeJson,
    IReadOnlyList<DraftBackupRecord> Drafts,
    WorkspaceChromeSnapshot? Chrome)
{
    public const int CurrentSchemaVersion = 1;
}

public enum DraftRecoveryDisposition
{
    /// <summary>Disk baseline matches the draft's base fingerprint; restore as dirty working copy.</summary>
    RestoreDirty = 0,

    /// <summary>Disk file changed since the draft baseline; open recovery diff comparison.</summary>
    ConflictWithModifiedDisk = 1,

    /// <summary>Target file is missing on disk; restore as untitled draft preserving suggested path.</summary>
    MissingDiskRestoreAsUntitled = 2,

    /// <summary>Draft chunk is missing, unreadable, or failed integrity verification; explicitly reported.</summary>
    CorruptedSkipped = 3,
}

public sealed record RecoveredDraftItem(
    DraftBackupRecord Record,
    DraftRecoveryDisposition Disposition,
    string? DraftText,
    string? CurrentDiskText,
    string? CurrentDiskSha256,
    string? SuggestedPath,
    string? DiagnosticMessage = null);

public sealed record WorkspaceRecoveryReport(
    string WorkspaceId,
    bool ManifestFound,
    bool RecoveredFromPreviousManifest,
    WorkspaceRecoveryManifest? Manifest,
    IReadOnlyList<RecoveredDraftItem> Drafts,
    IReadOnlyList<string> Warnings)
{
    public int CorruptedDraftCount => Drafts.Count(static d => d.Disposition == DraftRecoveryDisposition.CorruptedSkipped);
}

public sealed record DiskFileSnapshot(
    bool Exists,
    string? Text,
    string? Sha256)
{
    public static DiskFileSnapshot Missing() => new(false, null, null);

    public static DiskFileSnapshot Present(string text, string sha256)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        return new(true, text, sha256);
    }

    public static DiskFileSnapshot FromUtf8Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new(true, text, RecoveryHashing.ComputeUtf8Sha256Hex(text));
    }

    public static DiskFileSnapshot FromRawBytes(ReadOnlySpan<byte> rawBytes, string decodedText)
    {
        ArgumentNullException.ThrowIfNull(decodedText);
        return new(true, decodedText, RecoveryHashing.ComputeSha256Hex(rawBytes));
    }
}

public sealed record DraftBackupInput(
    string DocumentId,
    string ResourcePath,
    long Revision,
    string Text,
    string EncodingName = "UTF-8",
    bool HasBom = false,
    string Eol = "\n",
    string BaseDiskSha256 = "",
    bool BaseDiskMissing = false);

public sealed record WorkspaceRecoverySnapshotInput(
    string WorkspaceId,
    string WorkspaceRoot,
    string? LayoutTreeJson,
    IReadOnlyList<DraftBackupInput> Drafts,
    WorkspaceChromeSnapshot? Chrome = null);

public sealed record RecoveryCommitResult(
    bool Succeeded,
    WorkspaceRecoveryManifest? Manifest,
    int GarbageCollectedChunkCount,
    string? ErrorMessage = null);

public enum RecoveryWriteStage
{
    BeforeChunkWrite = 0,
    AfterChunkWrite = 1,
    BeforeManifestTempWrite = 2,
    BeforePrevManifestUpdate = 3,
    BeforeManifestPublish = 4,
    BeforeGarbageCollect = 5,
}

public sealed record WorkspaceRecoveryStoreOptions(
    long? MaxStorageBytes = null,
    Action<RecoveryWriteStage>? OnBeforeWriteStage = null);

public interface IDraftBackupWriter
{
    Task<RecoveryCommitResult> UpsertDraftAsync(
        string workspaceId,
        string workspaceRoot,
        DraftBackupInput draft,
        CancellationToken cancellationToken = default);

    Task<RecoveryCommitResult> RemoveDraftAsync(
        string workspaceId,
        string documentId,
        long? maxRevisionToRemove = null,
        CancellationToken cancellationToken = default);
}

public static class RecoveryHashing
{
    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string ComputeUtf8Sha256Hex(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return ComputeSha256Hex(Encoding.UTF8.GetBytes(text));
    }
}
