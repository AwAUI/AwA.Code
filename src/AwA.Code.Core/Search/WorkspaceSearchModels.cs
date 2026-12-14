using AwA.Code.Core.Editing;

namespace AwA.Code.Core.Search;

/// <summary>
/// Query specification for workspace full-text search.
/// </summary>
public sealed record WorkspaceSearchQuery(
    string Pattern,
    bool MatchCase = false,
    bool WholeWord = false,
    bool UseRegex = false,
    string? IncludeGlob = null,
    string? ExcludeGlob = null,
    int MaxResults = 2000,
    int MaxFileSizeBytes = 2 * 1024 * 1024,
    long WorkspaceEpoch = 0,
    long QueryId = 0,
    string? ReplacementPattern = null,
    bool UseDefaultExcludes = true,
    int PreviewMaxLength = 240,
    bool UseIgnoreFiles = false,
    bool FollowSymlinks = false);

/// <summary>
/// In-memory text snapshot for an currently open document that takes precedence over disk content
/// during workspace search so dirty buffers never yield stale or duplicated disk matches.
/// </summary>
public sealed record OpenDocumentSearchOverlay(
    string Text,
    int? Version = null,
    bool IsDirty = false,
    long? SessionId = null);

/// <summary>
/// A single full-text match with 1-based UTF-16 coordinates, line preview window, and optional regex captures.
/// </summary>
public sealed record WorkspaceSearchMatch(
    string MatchId,
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    string LineText,
    int PreviewMatchStart,
    int PreviewMatchLength,
    string MatchedText,
    string? ReplacementPreview = null,
    IReadOnlyList<string?>? CapturedGroups = null,
    IReadOnlyDictionary<string, string?>? NamedCapturedGroups = null)
{
    public OneBasedRange Range => new(StartLineNumber, StartColumn, EndLineNumber, EndColumn);
}

/// <summary>
/// Grouped full-text search matches for a single workspace resource.
/// </summary>
public sealed record WorkspaceSearchFileResult(
    string FilePath,
    string RelativePath,
    string WorkspaceRoot,
    Uri ResourceUri,
    IReadOnlyList<WorkspaceSearchMatch> Matches,
    bool IsFromOpenDocument = false,
    bool IsDirty = false,
    int? DocumentVersion = null,
    long? SessionId = null)
{
    public int MatchCount => Matches.Count;
}

/// <summary>
/// Final aggregated result of a workspace full-text search execution.
/// </summary>
public sealed record WorkspaceSearchResult(
    long QueryId,
    long WorkspaceEpoch,
    IReadOnlyList<WorkspaceSearchFileResult> Files,
    int TotalMatchCount,
    int SearchedFileCount,
    bool IsTruncated,
    string? InvalidPatternError = null,
    WorkspaceSearchQuery? Query = null,
    int SkippedBinaryFileCount = 0,
    int SkippedLargeFileCount = 0)
{
    public bool HasError => !string.IsNullOrEmpty(InvalidPatternError);
    public int MatchedFileCount => Files.Count;
}

/// <summary>
/// Reason why a cross-file replace plan cannot execute immediately.
/// </summary>
public enum WorkspaceSearchReplaceBlockReason
{
    None = 0,
    SearchResultTruncated = 1,
    SearchHasError = 2,
    NoMatchesToReplace = 3,
    InvalidReplacementText = 4,
    OverlappingMatches = 5,
}

/// <summary>
/// Per-file summary produced by <see cref="WorkspaceSearchReplacePlanner"/>.
/// </summary>
public sealed record WorkspaceSearchReplaceFileSummary(
    string FilePath,
    string RelativePath,
    Uri ResourceUri,
    int ReplacementCount,
    int ExcludedCount,
    bool IsCurrentlyOpen,
    bool IsDirty,
    int? ExpectedDocumentVersion,
    IReadOnlyList<WorkspaceTextEdit> Edits);

/// <summary>
/// Cross-file replace plan ready for preview and execution via <see cref="WorkspaceEditTransactionCoordinator"/>.
/// Truncated search results are blocked by default unless partial replacement is explicitly confirmed.
/// </summary>
public sealed record WorkspaceSearchReplacePlan(
    bool CanExecute,
    WorkspaceSearchReplaceBlockReason BlockReason,
    string? WarningMessage,
    bool IsPartialReplaceOfTruncatedResults,
    WorkspaceEditRequest? EditRequest,
    IReadOnlyList<WorkspaceSearchReplaceFileSummary> Files,
    int TotalReplacementCount,
    int ExcludedMatchCount,
    long QueryId,
    long WorkspaceEpoch)
{
    public bool IsBlockedByTruncation => BlockReason == WorkspaceSearchReplaceBlockReason.SearchResultTruncated;
    public int AffectedFileCount => Files.Count;
}
