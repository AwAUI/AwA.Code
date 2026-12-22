namespace AwA.Code.Core.Git;

/// <summary>
/// Classification of a Git ref decoration attached to a commit (<c>git log --format=%D</c>).
/// </summary>
public enum GitRefDecorationKind
{
    Head = 0,
    LocalBranch = 1,
    RemoteBranch = 2,
    Tag = 3,
}

/// <summary>
/// Parsed ref decoration badge on a commit (e.g., <c>HEAD -&gt; main</c>, detached <c>HEAD</c>,
/// <c>origin/main</c>, or <c>tag: v1.2.3</c>).
/// </summary>
public readonly record struct GitRefDecoration(
    string Name,
    GitRefDecorationKind Kind,
    bool IsCurrentHead = false);

/// <summary>
/// Structured commit record parsed from <c>git log --topo-order</c> for commit graph layout.
/// </summary>
public sealed record GitGraphCommit(
    string Hash,
    string ShortHash,
    IReadOnlyList<string> ParentHashes,
    string AuthorName,
    string AuthorEmail,
    DateTimeOffset AuthoredAt,
    string Subject,
    IReadOnlyList<GitRefDecoration> Refs,
    string Body = "");

/// <summary>
/// Directed lane connector edge entering or leaving a commit row in the visual commit DAG.
/// </summary>
public readonly record struct GitGraphEdge(
    int FromColumn,
    int ToColumn,
    int ColorIndex,
    bool IsMerge = false);

/// <summary>
/// Computed visual lane layout for a single commit row in the topological commit graph.
/// </summary>
public sealed record GitGraphRow(
    GitGraphCommit Commit,
    int Column,
    int ColorIndex,
    int LaneCount,
    IReadOnlyList<(int Column, int ColorIndex)> PassThroughLanes,
    IReadOnlyList<GitGraphEdge> IncomingEdges,
    IReadOnlyList<GitGraphEdge> OutgoingEdges,
    bool IsMergeCommit);

/// <summary>
/// Immutable commit graph snapshot produced by <see cref="GitGraphLayoutEngine.ComputeLayout"/>
/// and <see cref="GitRepositoryService.GetCommitGraphAsync"/>.
/// </summary>
public sealed record GitGraphSnapshot(
    string RepositoryRoot,
    IReadOnlyList<GitGraphRow> Rows,
    int MaxLanes,
    bool HasMore,
    string? ActiveBranchFilter = null,
    string? SearchQuery = null)
{
    public static GitGraphSnapshot Empty(string repoRoot = "") => new(repoRoot, [], 0, false);
}
