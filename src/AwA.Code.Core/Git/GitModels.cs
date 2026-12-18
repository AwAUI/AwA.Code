namespace AwA.Code.Core.Git;

/// <summary>
/// High-level classification for a file change reported by Git status.
/// </summary>
public enum GitFileChangeKind
{
    Modified = 0,
    Added = 1,
    Deleted = 2,
    Renamed = 3,
    Copied = 4,
    Untracked = 5,
    Unmerged = 6,
}

/// <summary>
/// Preserved merge-conflict stage metadata from <c>git status --porcelain=v2</c> unmerged (<c>u</c>) entries.
/// Unresolved conflicts are never masked as resolved or normal staged edits.
/// </summary>
public sealed record GitConflictInfo(
    string StatusCode,
    string? BaseOid = null,
    string? OursOid = null,
    string? TheirsOid = null);

/// <summary>
/// Single file entry within a <see cref="GitRepositorySnapshot"/>.
/// A file that has both staged and unstaged changes appears in both
/// <see cref="GitRepositorySnapshot.StagedChanges"/> and <see cref="GitRepositorySnapshot.WorkingTreeChanges"/>.
/// </summary>
public sealed record GitFileChange(
    string RelativePath,
    string FullPath,
    string? OriginalRelativePath,
    GitFileChangeKind Kind,
    char IndexCode,
    char WorkTreeCode,
    bool IsStaged,
    GitConflictInfo? Conflict = null)
{
    public string StatusCode => string.Create(2, (IndexCode, WorkTreeCode), static (span, state) =>
    {
        span[0] = state.IndexCode;
        span[1] = state.WorkTreeCode;
    });

    public bool IsConflict => Kind == GitFileChangeKind.Unmerged;
}

/// <summary>
/// Structured, immutable repository status snapshot produced from
/// <c>git status --porcelain=v2 --branch -z --untracked-files=all</c>.
/// </summary>
public sealed record GitRepositorySnapshot(
    bool IsGitAvailable,
    bool IsRepository,
    string? RepositoryRoot,
    string? BranchName,
    string? HeadOid,
    string? UpstreamBranch,
    int AheadCount,
    int BehindCount,
    IReadOnlyList<GitFileChange> StagedChanges,
    IReadOnlyList<GitFileChange> WorkingTreeChanges,
    IReadOnlyList<GitFileChange> UntrackedFiles,
    IReadOnlyList<GitFileChange> MergeConflicts,
    bool IsDetachedHead = false,
    bool IsInitialBranch = false,
    string? ErrorMessage = null)
{
    private static readonly IReadOnlyList<GitFileChange> EmptyChanges = Array.Empty<GitFileChange>();

    public bool HasHead => !string.IsNullOrEmpty(HeadOid);

    public bool HasConflicts => MergeConflicts.Count > 0;

    public bool HasChanges =>
        StagedChanges.Count > 0 ||
        WorkingTreeChanges.Count > 0 ||
        UntrackedFiles.Count > 0 ||
        MergeConflicts.Count > 0;

    public int TotalChangeCount =>
        StagedChanges.Count +
        WorkingTreeChanges.Count +
        UntrackedFiles.Count +
        MergeConflicts.Count;

    public static GitRepositorySnapshot GitUnavailable(string? errorMessage = null) =>
        new(
            IsGitAvailable: false,
            IsRepository: false,
            RepositoryRoot: null,
            BranchName: null,
            HeadOid: null,
            UpstreamBranch: null,
            AheadCount: 0,
            BehindCount: 0,
            StagedChanges: EmptyChanges,
            WorkingTreeChanges: EmptyChanges,
            UntrackedFiles: EmptyChanges,
            MergeConflicts: EmptyChanges,
            IsDetachedHead: false,
            IsInitialBranch: false,
            ErrorMessage: errorMessage);

    public static GitRepositorySnapshot NotARepository(bool isGitAvailable = true, string? errorMessage = null) =>
        new(
            IsGitAvailable: isGitAvailable,
            IsRepository: false,
            RepositoryRoot: null,
            BranchName: null,
            HeadOid: null,
            UpstreamBranch: null,
            AheadCount: 0,
            BehindCount: 0,
            StagedChanges: EmptyChanges,
            WorkingTreeChanges: EmptyChanges,
            UntrackedFiles: EmptyChanges,
            MergeConflicts: EmptyChanges,
            IsDetachedHead: false,
            IsInitialBranch: false,
            ErrorMessage: errorMessage);
}

/// <summary>
/// Decoded snapshot of a blob read from Git (<c>HEAD:&lt;path&gt;</c> or <c>:&lt;path&gt;</c>).
/// Missing HEAD (before initial commit) or missing paths return <see cref="Exists"/> = <c>false</c>
/// with empty text instead of failing.
/// </summary>
public sealed record GitBlobSnapshot(
    bool Exists,
    string Text,
    bool IsBinary,
    string? ErrorMessage = null)
{
    public static GitBlobSnapshot Missing { get; } = new(Exists: false, Text: string.Empty, IsBinary: false);

    public static GitBlobSnapshot Binary { get; } = new(Exists: true, Text: string.Empty, IsBinary: true);
}

/// <summary>
/// Structured commit history entry returned by <see cref="IGitRepositoryService.GetRecentCommitsAsync"/>.
/// </summary>
public sealed record GitCommitSummary(
    string Oid,
    string ShortOid,
    string Subject,
    string AuthorName,
    string AuthorEmail,
    DateTimeOffset AuthoredAt,
    IReadOnlyList<string> ParentOids,
    string? Body = null);

/// <summary>
/// Aggregate line change statistics for a single commit (<c>git show --numstat</c>).
/// </summary>
public sealed record GitCommitStats(
    int FilesChanged,
    int Insertions,
    int Deletions);

/// <summary>
/// Mode passed to <c>git reset</c> when resetting the current branch to a target commit.
/// </summary>
public enum GitResetMode
{
    Soft = 0,
    Mixed = 1,
    Hard = 2,
}

/// <summary>
/// Explicit result of a Git write operation, accompanied by a freshly re-queried repository status snapshot.
/// </summary>
public sealed record GitOperationResult(
    bool Succeeded,
    string? ErrorMessage,
    GitRepositorySnapshot? UpdatedSnapshot)
{
    public static GitOperationResult Success(GitRepositorySnapshot updatedSnapshot) =>
        new(Succeeded: true, ErrorMessage: null, UpdatedSnapshot: updatedSnapshot);

    public static GitOperationResult Failure(string errorMessage, GitRepositorySnapshot? updatedSnapshot = null) =>
        new(Succeeded: false, ErrorMessage: errorMessage, UpdatedSnapshot: updatedSnapshot);
}

/// <summary>
/// Configuration options for <see cref="GitRepositoryService"/>.
/// </summary>
public sealed record GitServiceOptions
{
    public string? GitExecutablePath { get; init; }
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxBlobBytes { get; init; } = 16 * 1024 * 1024;
    public int MaxCommandOutputBytes { get; init; } = 32 * 1024 * 1024;
}
