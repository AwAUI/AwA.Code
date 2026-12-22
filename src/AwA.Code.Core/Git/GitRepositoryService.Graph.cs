using System.Globalization;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Git;

public sealed partial class GitRepositoryService
{
    private const int MaxCommitGraphCount = 2000;

    /// <summary>
    /// Queries <c>git log --topo-order</c> for the repository containing <paramref name="workspacePath"/>
    /// and computes a deterministic visual DAG layout via <see cref="GitGraphLayoutEngine"/>.
    /// Rejects unsafe revision arguments (such as leading <c>'-'</c> option injection) without invoking Git.
    /// </summary>
    public async Task<GitGraphSnapshot> GetCommitGraphAsync(
        string workspacePath,
        int maxCount = 120,
        string? branchOrRef = null,
        string? searchQuery = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable || maxCount <= 0 || string.IsNullOrWhiteSpace(workspacePath))
            return GitGraphSnapshot.Empty();

        string? validatedBranchOrRef = null;
        if (!string.IsNullOrWhiteSpace(branchOrRef))
        {
            if (!TryValidateRevision(branchOrRef, out var validRef, out _))
            {
                diagnostics.RecordEvent(
                    DiagnosticCategory,
                    "git.graph.invalid_ref",
                    DiagnosticSeverity.Warning);
                return GitGraphSnapshot.Empty();
            }

            validatedBranchOrRef = validRef;
        }

        string? normalizedSearch = string.IsNullOrWhiteSpace(searchQuery) ? null : searchQuery.Trim();
        int clampedMax = Math.Clamp(maxCount, 1, MaxCommitGraphCount);

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.graph");
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(workspacePath, ct).ConfigureAwait(false);
            if (effectiveRoot is null)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return GitGraphSnapshot.Empty();
            }

            List<string> args = [with(capacity: 10)];
            args.Add("-c");
            args.Add("i18n.logOutputEncoding=utf-8");
            args.Add("log");
            args.Add("--topo-order");
            args.Add("--decorate=short");
            args.Add(string.Create(CultureInfo.InvariantCulture, $"--max-count={clampedMax + 1}"));
            args.Add("--format=%H%x1f%h%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%D%x1f%s%x1f%b%x00");

            if (validatedBranchOrRef is not null)
            {
                args.Add(validatedBranchOrRef);
                args.Add("--");
            }
            else
            {
                args.Add("--all");
            }

            var result = await RunGitAsync(
                effectiveRoot,
                args,
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (!result.Succeeded || result.StdoutBytes.Length == 0)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return GitGraphSnapshot.Empty(effectiveRoot);
            }

            var parsed = GitGraphLayoutEngine.ParseGitLogOutput(result.StdoutBytes);
            bool hasMore = parsed.Count > clampedMax;

            IReadOnlyList<GitGraphCommit> windowed = parsed;
            if (hasMore)
            {
                List<GitGraphCommit> sliced = [with(capacity: clampedMax)];
                for (int i = 0; i < clampedMax; i++)
                    sliced.Add(parsed[i]);
                windowed = sliced;
            }

            IReadOnlyList<GitGraphCommit> effectiveCommits = windowed;
            if (normalizedSearch is not null)
            {
                List<GitGraphCommit> filtered = [with(capacity: windowed.Count)];
                for (int i = 0; i < windowed.Count; i++)
                {
                    if (GitGraphLayoutEngine.MatchesSearchQuery(windowed[i], normalizedSearch))
                        filtered.Add(windowed[i]);
                }
                effectiveCommits = filtered;
            }

            var snapshot = GitGraphLayoutEngine.ComputeLayout(
                effectiveRoot,
                effectiveCommits,
                hasMore: hasMore,
                branchFilter: validatedBranchOrRef,
                searchQuery: normalizedSearch);

            timed.Complete(DiagnosticSeverity.Info, count: snapshot.Rows.Count);
            return snapshot;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return GitGraphSnapshot.Empty();
        }
    }
}
