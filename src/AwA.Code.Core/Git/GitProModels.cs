namespace AwA.Code.Core.Git;

/// <summary>
/// Metadata for a local or remote-tracking Git branch returned by <c>git for-each-ref</c>.
/// </summary>
public sealed record GitBranchInfo(
    string Name,
    string FullRefName,
    bool IsCurrent,
    bool IsRemote,
    string? Upstream,
    int Ahead,
    int Behind,
    string? TipHash,
    string? TipSubject);

/// <summary>
/// Metadata for a single Git stash entry returned by <c>git stash list</c>.
/// </summary>
public sealed record GitStashEntry(
    int Index,
    string RefName,
    string BranchName,
    string Message,
    DateTimeOffset? CreatedAt);

/// <summary>
/// Single file modification entry within a Git commit (<c>git show --name-status</c>).
/// </summary>
public sealed record GitCommitFileChange(
    string RelativePath,
    string? PreviousPath,
    GitFileChangeKind Kind);

/// <summary>
/// Line-level working-tree gutter diff classification relative to HEAD.
/// </summary>
public enum GitLineChangeKind
{
    Added = 0,
    Modified = 1,
    Deleted = 2,
}

/// <summary>
/// 1-based inclusive line range for editor gutter diff decorations.
/// </summary>
public sealed record GitLineChange(
    int StartLine,
    int EndLine,
    GitLineChangeKind Kind);

/// <summary>
/// Per-line authorship and commit annotation returned by <c>git blame --line-porcelain</c>.
/// </summary>
public sealed record GitBlameLine(
    int LineNumber,
    string CommitHash,
    string ShortHash,
    string Author,
    string? AuthorEmail,
    DateTimeOffset AuthorTime,
    string Summary,
    bool IsUncommitted);

/// <summary>
/// Parsed 2-way (<c>&lt;&lt;&lt;&lt;&lt;&lt;&lt;</c>/<c>=======</c>/<c>&gt;&gt;&gt;&gt;&gt;&gt;&gt;</c>)
/// or 3-way diff3 (<c>|||||||</c>) merge conflict block with 1-based line coordinates.
/// </summary>
public sealed record GitMergeConflictBlock(
    int Index,
    int StartLine,
    int SeparatorLine,
    int EndLine,
    int? BaseSeparatorLine,
    string CurrentLabel,
    string IncomingLabel,
    string CurrentContent,
    string IncomingContent,
    string? BaseContent);

/// <summary>
/// Resolution strategy for a merge conflict block.
/// </summary>
public enum GitConflictResolutionKind
{
    AcceptCurrent = 0,
    AcceptIncoming = 1,
    AcceptBoth = 2,
}
