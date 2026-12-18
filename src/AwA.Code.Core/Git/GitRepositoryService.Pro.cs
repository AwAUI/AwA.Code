using System.Buffers;
using System.Globalization;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Git;

public sealed partial class GitRepositoryService
{
    private const int BinaryProbeBytes = 8192;

    // -------------------------------------------------------------------------
    // Branches
    // -------------------------------------------------------------------------

    public async Task<IReadOnlyList<GitBranchInfo>> GetBranchesAsync(
        string repoRoot,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable || string.IsNullOrWhiteSpace(repoRoot))
            return Array.Empty<GitBranchInfo>();

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.branches");
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitBranchInfo>();
            }

            var result = await RunGitAsync(
                effectiveRoot,
                [
                    "-c", "i18n.logOutputEncoding=utf-8",
                    "for-each-ref",
                    "--format=%(HEAD)%1f%(refname)%1f%(refname:short)%1f%(upstream:short)%1f%(upstream:track)%1f%(objectname)%1f%(symref)%1f%(contents:subject)%00",
                    "refs/heads",
                    "refs/remotes",
                ],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (!result.Succeeded || result.StdoutBytes.Length == 0)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitBranchInfo>();
            }

            var branches = ParseBranchRefs(result.StdoutBytes);
            timed.Complete(DiagnosticSeverity.Info, count: branches.Count);
            return branches;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return Array.Empty<GitBranchInfo>();
        }
    }

    public Task<GitOperationResult> CheckoutBranchAsync(
        string repoRoot,
        string branchName,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.branch.checkout",
            async (effectiveRoot, token) =>
            {
                if (!TryValidateBranchRefName(branchName, out var validName, out var validationError))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure(validationError!, current);
                }

                // Strip explicit refs/heads/ or refs/remotes/ prefix if provided by caller.
                bool explicitRemoteRef = validName.StartsWith("refs/remotes/", StringComparison.Ordinal);
                if (validName.StartsWith("refs/heads/", StringComparison.Ordinal))
                    validName = validName["refs/heads/".Length..];
                else if (explicitRemoteRef)
                    validName = validName["refs/remotes/".Length..];

                IReadOnlyList<string> args;
                bool hasLocal = !explicitRemoteRef && await RefExistsAsync(effectiveRoot, "refs/heads/" + validName, token).ConfigureAwait(false);
                if (hasLocal)
                {
                    args = ["checkout", validName];
                }
                else if (await RefExistsAsync(effectiveRoot, "refs/remotes/" + validName, token).ConfigureAwait(false))
                {
                    var localBranchName = await ResolveLocalBranchNameFromRemoteAsync(effectiveRoot, validName, token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(localBranchName) &&
                        await RefExistsAsync(effectiveRoot, "refs/heads/" + localBranchName, token).ConfigureAwait(false))
                    {
                        args = ["checkout", localBranchName];
                    }
                    else if (!string.IsNullOrEmpty(localBranchName))
                    {
                        args = ["checkout", "-b", localBranchName, "--track", validName];
                    }
                    else
                    {
                        args = ["checkout", "--track", validName];
                    }
                }
                else
                {
                    // Allows Git's DWIM auto-tracking when a short branch name matches a unique remote branch.
                    args = ["checkout", validName];
                }

                var result = await RunGitAsync(
                    effectiveRoot,
                    args,
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure($"Failed to checkout branch '{validName}'.", result), updated);
            },
            ct);

    public Task<GitOperationResult> CreateAndCheckoutBranchAsync(
        string repoRoot,
        string branchName,
        string? startPoint = null,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.branch.create",
            async (effectiveRoot, token) =>
            {
                if (!TryValidateBranchRefName(branchName, out var validName, out var nameError))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure(nameError!, current);
                }

                var args = new List<string>(4) { "checkout", "-b", validName };
                if (!string.IsNullOrWhiteSpace(startPoint))
                {
                    if (!TryValidateRevision(startPoint, out var validStart, out var startError))
                    {
                        var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                        return GitOperationResult.Failure(startError!, current);
                    }
                    args.Add(validStart);
                }

                var result = await RunGitAsync(
                    effectiveRoot,
                    args,
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure($"Failed to create branch '{validName}'.", result), updated);
            },
            ct);

    public Task<GitOperationResult> DeleteBranchAsync(
        string repoRoot,
        string branchName,
        bool force = false,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.branch.delete",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (!TryValidateBranchRefName(branchName, out var validName, out var nameError))
                    return GitOperationResult.Failure(nameError!, before);

                if (validName.StartsWith("refs/heads/", StringComparison.Ordinal))
                    validName = validName["refs/heads/".Length..];

                if (!before.IsDetachedHead &&
                    string.Equals(before.BranchName, validName, StringComparison.Ordinal))
                {
                    return GitOperationResult.Failure(
                        $"Cannot delete the currently checked-out branch '{validName}'.",
                        before);
                }

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["branch", force ? "-D" : "-d", "--", validName],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure($"Failed to delete branch '{validName}'.", result), updated);
            },
            ct);

    public Task<GitOperationResult> MergeBranchAsync(
        string repoRoot,
        string branchName,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.branch.merge",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (before.HasConflicts || IsMergeInProgress(effectiveRoot))
                    return GitOperationResult.Failure("A merge is already in progress. Resolve conflicts or abort the current merge first.", before);

                if (!TryValidateBranchRefName(branchName, out var validName, out var nameError))
                    return GitOperationResult.Failure(nameError!, before);

                if (validName.StartsWith("refs/heads/", StringComparison.Ordinal))
                    validName = validName["refs/heads/".Length..];

                if (!before.IsDetachedHead &&
                    string.Equals(before.BranchName, validName, StringComparison.Ordinal))
                {
                    return GitOperationResult.Failure(
                        $"Cannot merge branch '{validName}' into itself.",
                        before);
                }

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["merge", "--no-edit", "--", validName],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (result.Succeeded)
                    return GitOperationResult.Success(updated);

                if (updated.HasConflicts)
                {
                    return GitOperationResult.Failure(
                        $"Merge of '{validName}' produced {updated.MergeConflicts.Count} conflict(s). Resolve conflicts and commit, or abort the merge.",
                        updated);
                }

                return GitOperationResult.Failure(FormatGitFailure($"Failed to merge branch '{validName}'.", result), updated);
            },
            ct);

    public Task<GitOperationResult> AbortMergeAsync(
        string repoRoot,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.merge.abort",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["merge", "--abort"],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to abort merge.", result), updated);
            },
            ct);

    public bool IsMergeInProgress(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot))
            return false;

        try
        {
            var dotGit = Path.Combine(repoRoot, ".git");
            if (Directory.Exists(dotGit))
                return File.Exists(Path.Combine(dotGit, "MERGE_HEAD"));

            if (File.Exists(dotGit))
            {
                var line = File.ReadLines(dotGit).FirstOrDefault()?.Trim();
                if (line is not null && line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    var rawDir = line["gitdir:".Length..].Trim();
                    var resolved = Path.IsPathRooted(rawDir) ? rawDir : Path.GetFullPath(Path.Combine(repoRoot, rawDir));
                    return File.Exists(Path.Combine(resolved, "MERGE_HEAD"));
                }
            }
        }
        catch
        {
            // Best-effort filesystem probe.
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // Stash
    // -------------------------------------------------------------------------

    public async Task<IReadOnlyList<GitStashEntry>> GetStashesAsync(
        string repoRoot,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable || string.IsNullOrWhiteSpace(repoRoot))
            return Array.Empty<GitStashEntry>();

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.stash.list");
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitStashEntry>();
            }

            var result = await RunGitAsync(
                effectiveRoot,
                [
                    "-c", "i18n.logOutputEncoding=utf-8",
                    "stash",
                    "list",
                    "-z",
                    "--format=%gd%x1f%aI%x1f%gs",
                ],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (!result.Succeeded || result.StdoutBytes.Length == 0)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitStashEntry>();
            }

            var stashes = ParseStashList(result.StdoutBytes);
            timed.Complete(DiagnosticSeverity.Info, count: stashes.Count);
            return stashes;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return Array.Empty<GitStashEntry>();
        }
    }

    public Task<GitOperationResult> CreateStashAsync(
        string repoRoot,
        string? message = null,
        bool includeUntracked = false,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.stash.push",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (!before.HasHead)
                    return GitOperationResult.Failure("Cannot stash changes before the initial commit.", before);

                bool hasStashableChanges =
                    before.StagedChanges.Count > 0 ||
                    before.WorkingTreeChanges.Count > 0 ||
                    before.MergeConflicts.Count > 0 ||
                    (includeUntracked && before.UntrackedFiles.Count > 0);
                if (!hasStashableChanges)
                    return GitOperationResult.Failure("No local changes to stash.", before);

                var args = new List<string>(5) { "stash", "push" };
                if (includeUntracked)
                    args.Add("-u");
                if (!string.IsNullOrWhiteSpace(message))
                {
                    args.Add("-m");
                    args.Add(message.Trim());
                }

                var result = await RunGitAsync(
                    effectiveRoot,
                    args,
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to create stash.", result), updated);
            },
            ct);

    public Task<GitOperationResult> ApplyStashAsync(
        string repoRoot,
        string stashRef,
        CancellationToken ct = default) =>
        ExecuteStashRefOperationAsync(repoRoot, stashRef, "apply", "git.stash.apply", ct);

    public Task<GitOperationResult> PopStashAsync(
        string repoRoot,
        string stashRef,
        CancellationToken ct = default) =>
        ExecuteStashRefOperationAsync(repoRoot, stashRef, "pop", "git.stash.pop", ct);

    public Task<GitOperationResult> DropStashAsync(
        string repoRoot,
        string stashRef,
        CancellationToken ct = default) =>
        ExecuteStashRefOperationAsync(repoRoot, stashRef, "drop", "git.stash.drop", ct);

    private Task<GitOperationResult> ExecuteStashRefOperationAsync(
        string repoRoot,
        string stashRef,
        string subCommand,
        string diagnosticEventName,
        CancellationToken ct) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            diagnosticEventName,
            async (effectiveRoot, token) =>
            {
                if (!TryValidateStashRef(stashRef, out var validRef, out var refError))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure(refError!, current);
                }

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["stash", subCommand, validRef],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure($"Failed to {subCommand} stash '{validRef}'.", result), updated);
            },
            ct);

    // -------------------------------------------------------------------------
    // Remote Sync & Commit Management
    // -------------------------------------------------------------------------

    public Task<GitOperationResult> FetchAsync(
        string repoRoot,
        bool prune = false,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.fetch",
            async (effectiveRoot, token) =>
            {
                IReadOnlyList<string> args = prune
                    ? ["fetch", "--all", "--prune"]
                    : ["fetch", "--all"];

                var result = await RunGitAsync(
                    effectiveRoot,
                    args,
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to fetch from remote.", result), updated);
            },
            ct);

    public Task<GitOperationResult> PullAsync(
        string repoRoot,
        bool rebase = false,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.pull",
            async (effectiveRoot, token) =>
            {
                IReadOnlyList<string> args = rebase
                    ? ["pull", "--rebase"]
                    : ["pull"];

                var result = await RunGitAsync(
                    effectiveRoot,
                    args,
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to pull from remote.", result), updated);
            },
            ct);

    public Task<GitOperationResult> PushAsync(
        string repoRoot,
        bool setUpstream = false,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.push",
            async (effectiveRoot, token) =>
            {
                IReadOnlyList<string> args;
                if (setUpstream)
                {
                    var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    if (!before.IsGitAvailable || !before.IsRepository)
                        return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                    if (before.IsDetachedHead || string.IsNullOrWhiteSpace(before.BranchName))
                    {
                        return GitOperationResult.Failure(
                            "Cannot push with --set-upstream from a detached HEAD.",
                            before);
                    }

                    var remoteName = await ResolveDefaultRemoteAsync(effectiveRoot, before.UpstreamBranch, token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(remoteName))
                        return GitOperationResult.Failure("No Git remote is configured for this repository.", before);

                    args = ["push", "-u", remoteName, before.BranchName];
                }
                else
                {
                    args = ["push"];
                }

                var result = await RunGitAsync(
                    effectiveRoot,
                    args,
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to push to remote.", result), updated);
            },
            ct);

    public Task<GitOperationResult> AmendCommitAsync(
        string repoRoot,
        string? message = null,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.commit.amend",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (!before.HasHead)
                    return GitOperationResult.Failure("Cannot amend commit because the repository has no commits yet.", before);

                if (before.MergeConflicts.Count > 0)
                    return GitOperationResult.Failure("Cannot amend commit while unresolved merge conflicts remain.", before);

                IReadOnlyList<string> args;
                byte[]? stdinBytes = null;
                if (!string.IsNullOrWhiteSpace(message))
                {
                    args = ["commit", "--amend", "-F", "-"];
                    stdinBytes = LenientUtf8NoBom.GetBytes(message);
                }
                else
                {
                    args = ["commit", "--amend", "--no-edit"];
                }

                var result = await RunGitAsync(
                    effectiveRoot,
                    args,
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: stdinBytes,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to amend commit.", result), updated);
            },
            ct);

    public Task<GitOperationResult> UndoLastCommitAsync(
        string repoRoot,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.commit.undo",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (!before.HasHead)
                    return GitOperationResult.Failure("Cannot undo last commit because the repository has no commits.", before);

                var parentCheck = await RunGitAsync(
                    effectiveRoot,
                    ["rev-parse", "--verify", "-q", "HEAD~1"],
                    isReadOnly: true,
                    timeout: options.ReadTimeout,
                    maxStdoutBytes: 4096,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                if (!parentCheck.Succeeded || parentCheck.StdoutBytes.Length == 0)
                {
                    return GitOperationResult.Failure(
                        "Cannot undo the initial commit because HEAD has no parent commit.",
                        before);
                }

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["reset", "--soft", "HEAD~1"],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to undo last commit.", result), updated);
            },
            ct);

    public async Task<IReadOnlyList<GitCommitFileChange>> GetCommitFilesAsync(
        string repoRoot,
        string commitHash,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable || string.IsNullOrWhiteSpace(repoRoot) ||
            !TryValidateRevision(commitHash, out var validHash, out _))
        {
            return Array.Empty<GitCommitFileChange>();
        }

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.commit.files");
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitCommitFileChange>();
            }

            var result = await RunGitAsync(
                effectiveRoot,
                ["show", "--name-status", "--format=", "-z", "-m", "--first-parent", "-M", validHash],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (!result.Succeeded || result.StdoutBytes.Length == 0)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitCommitFileChange>();
            }

            var files = ParseCommitFileChanges(result.StdoutBytes);
            timed.Complete(DiagnosticSeverity.Info, count: files.Count);
            return files;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return Array.Empty<GitCommitFileChange>();
        }
    }

    public async Task<GitCommitStats?> GetCommitStatsAsync(
        string repoRoot,
        string commitHash,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable || string.IsNullOrWhiteSpace(repoRoot) ||
            !TryValidateRevision(commitHash, out var validHash, out _))
        {
            return null;
        }

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.commit.stats");
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return null;
            }

            var result = await RunGitAsync(
                effectiveRoot,
                ["show", "--numstat", "--format=", "-m", "--first-parent", "--root", validHash],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return null;
            }

            var stats = ParseCommitNumStat(result.StdoutBytes);
            timed.Complete(DiagnosticSeverity.Info, count: stats.FilesChanged);
            return stats;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return null;
        }
    }

    internal static GitCommitStats ParseCommitNumStat(byte[] stdoutBytes)
    {
        if (stdoutBytes.Length == 0)
            return new GitCommitStats(0, 0, 0);

        var text = LenientUtf8NoBom.GetString(stdoutBytes);
        int filesChanged = 0;
        int insertions = 0;
        int deletions = 0;

        foreach (var rawLine in text.AsSpan().EnumerateLines())
        {
            if (rawLine.IsEmpty)
                continue;

            int firstTab = rawLine.IndexOf('\t');
            if (firstTab <= 0)
                continue;

            var rest = rawLine[(firstTab + 1)..];
            int secondTab = rest.IndexOf('\t');
            if (secondTab <= 0)
                continue;

            var insSpan = rawLine[..firstTab].Trim();
            var delSpan = rest[..secondTab].Trim();

            filesChanged++;
            if (int.TryParse(insSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ins) && ins > 0)
                insertions += ins;
            if (int.TryParse(delSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int del) && del > 0)
                deletions += del;
        }

        return new GitCommitStats(filesChanged, insertions, deletions);
    }

    public Task<GitOperationResult> CheckoutCommitAsync(
        string repoRoot,
        string commitHash,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.commit.checkout",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (!TryValidateRevision(commitHash, out var validHash, out var revError))
                    return GitOperationResult.Failure(revError!, before);

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["checkout", "--detach", validHash],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure($"Failed to checkout commit '{validHash}'.", result), updated);
            },
            ct);

    public Task<GitOperationResult> CherryPickCommitAsync(
        string repoRoot,
        string commitHash,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.commit.cherry_pick",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (before.MergeConflicts.Count > 0)
                    return GitOperationResult.Failure("Cannot cherry-pick while unresolved merge conflicts remain.", before);

                if (!TryValidateRevision(commitHash, out var validHash, out var revError))
                    return GitOperationResult.Failure(revError!, before);

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["cherry-pick", validHash],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure($"Failed to cherry-pick commit '{validHash}'.", result), updated);
            },
            ct);

    public Task<GitOperationResult> RevertCommitAsync(
        string repoRoot,
        string commitHash,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.commit.revert",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (before.MergeConflicts.Count > 0)
                    return GitOperationResult.Failure("Cannot revert while unresolved merge conflicts remain.", before);

                if (!TryValidateRevision(commitHash, out var validHash, out var revError))
                    return GitOperationResult.Failure(revError!, before);

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["revert", "--no-edit", validHash],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure($"Failed to revert commit '{validHash}'.", result), updated);
            },
            ct);

    public Task<GitOperationResult> ResetToCommitAsync(
        string repoRoot,
        string commitHash,
        GitResetMode mode,
        CancellationToken ct = default) =>
        ExecuteSerializedWriteAsync(
            repoRoot,
            "git.commit.reset",
            async (effectiveRoot, token) =>
            {
                var before = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                if (!before.IsGitAvailable || !before.IsRepository)
                    return GitOperationResult.Failure(before.ErrorMessage ?? "Target is not a Git repository.", before);

                if (!TryValidateRevision(commitHash, out var validHash, out var revError))
                    return GitOperationResult.Failure(revError!, before);

                var modeFlag = mode switch
                {
                    GitResetMode.Soft => "--soft",
                    GitResetMode.Hard => "--hard",
                    _ => "--mixed",
                };

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["reset", modeFlag, validHash],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: null,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure($"Failed to reset ({modeFlag}) to commit '{validHash}'.", result), updated);
            },
            ct);

    public Task<GitBlobSnapshot> ReadCommitFileAsync(
        string repoRoot,
        string commitHash,
        string relativePath,
        CancellationToken ct = default)
    {
        if (!TryValidateRevision(commitHash, out var validHash, out _))
            return Task.FromResult(GitBlobSnapshot.Missing);

        return ReadObjectFileAsync(repoRoot, relativePath, validHash + ":", "git.show.commit", ct);
    }

    public Task<GitBlobSnapshot> ReadCommitParentFileAsync(
        string repoRoot,
        string commitHash,
        string relativePath,
        CancellationToken ct = default)
    {
        if (!TryValidateRevision(commitHash, out var validHash, out _))
            return Task.FromResult(GitBlobSnapshot.Missing);

        return ReadObjectFileAsync(repoRoot, relativePath, validHash + "^:", "git.show.commit_parent", ct);
    }

    // -------------------------------------------------------------------------
    // Line-Level Working Tree Gutter Diff Hunks
    // -------------------------------------------------------------------------

    public async Task<IReadOnlyList<GitLineChange>> GetWorkingTreeLineChangesAsync(
        string repoRoot,
        string relativePath,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable || string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(relativePath))
            return Array.Empty<GitLineChange>();

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.diff.lines");
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null ||
                !TryNormalizeRepoRelativePath(effectiveRoot, relativePath, out var normalizedPath, out _))
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitLineChange>();
            }

            var diffResult = await RunGitAsync(
                effectiveRoot,
                ["diff", "-U0", "--no-color", "--no-ext-diff", "HEAD", "--", normalizedPath],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (diffResult.Succeeded && diffResult.StdoutBytes.Length > 0)
            {
                var diffText = LenientUtf8NoBom.GetString(diffResult.StdoutBytes);
                var parsed = GitDiffHunkParser.ParseUnifiedDiff(diffText);
                timed.Complete(DiagnosticSeverity.Debug, count: parsed.Count);
                return parsed;
            }

            // Either the repository has no HEAD commit yet, OR the file is untracked (so `git diff HEAD` is empty),
            // OR the tracked file is clean/ignored. Check single-file status to distinguish untracked/unborn-added cleanly.
            var fullPath = GitPorcelainV2Parser.CombineRepositoryPath(effectiveRoot, normalizedPath);
            if (!File.Exists(fullPath))
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitLineChange>();
            }

            var statusResult = await RunGitAsync(
                effectiveRoot,
                ["status", "--porcelain=v2", "-z", "--untracked-files=all", "--", normalizedPath],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: 64 * 1024,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (!statusResult.Succeeded || statusResult.StdoutBytes.Length == 0)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitLineChange>();
            }

            var snapshot = GitPorcelainV2Parser.Parse(effectiveRoot, statusResult.StdoutBytes);
            bool isAllNewFile =
                snapshot.UntrackedFiles.Count > 0 ||
                (!diffResult.Succeeded && snapshot.StagedChanges.Any(c => c.Kind == GitFileChangeKind.Added));

            if (!isAllNewFile)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitLineChange>();
            }

            var addedRange = await ComputeAllAddedLineRangeAsync(fullPath, ct).ConfigureAwait(false);
            timed.Complete(DiagnosticSeverity.Debug, count: addedRange.Count);
            return addedRange;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return Array.Empty<GitLineChange>();
        }
    }

    // -------------------------------------------------------------------------
    // Git Blame
    // -------------------------------------------------------------------------

    public async Task<IReadOnlyList<GitBlameLine>> GetFileBlameAsync(
        string repoRoot,
        string relativePath,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsGitAvailable || string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(relativePath))
            return Array.Empty<GitBlameLine>();

        var timed = diagnostics.BeginTimed(DiagnosticCategory, "git.blame");
        try
        {
            var effectiveRoot = await ResolveEffectiveRepositoryRootAsync(repoRoot, ct).ConfigureAwait(false);
            if (effectiveRoot is null ||
                !TryNormalizeRepoRelativePath(effectiveRoot, relativePath, out var normalizedPath, out _))
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitBlameLine>();
            }

            var fullPath = GitPorcelainV2Parser.CombineRepositoryPath(effectiveRoot, normalizedPath);
            if (File.Exists(fullPath) && await IsLikelyBinaryFileAsync(fullPath, ct).ConfigureAwait(false))
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitBlameLine>();
            }

            var result = await RunGitAsync(
                effectiveRoot,
                [
                    "-c", "i18n.logOutputEncoding=utf-8",
                    "blame",
                    "--porcelain",
                    "--",
                    normalizedPath,
                ],
                isReadOnly: true,
                timeout: options.ReadTimeout,
                maxStdoutBytes: options.MaxCommandOutputBytes,
                stdinBytes: null,
                ct).ConfigureAwait(false);

            if (!result.Succeeded || result.StdoutBytes.Length == 0)
            {
                timed.Complete(DiagnosticSeverity.Debug, count: 0);
                return Array.Empty<GitBlameLine>();
            }

            var output = LenientUtf8NoBom.GetString(result.StdoutBytes);
            var blameLines = GitBlameParser.Parse(output);
            timed.Complete(DiagnosticSeverity.Info, count: blameLines.Count);
            return blameLines;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            timed.Fail(ex);
            throw;
        }
        catch (Exception ex)
        {
            timed.Fail(ex);
            return Array.Empty<GitBlameLine>();
        }
    }

    // -------------------------------------------------------------------------
    // Per-Hunk Stage / Unstage / Revert (Wave 27)
    // -------------------------------------------------------------------------

    public Task<GitOperationResult> StageHunkAsync(
        string repositoryRoot,
        string relativePath,
        GitDiffHunk hunk,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hunk);

        return ExecuteSerializedWriteAsync(
            repositoryRoot,
            "git.hunk.stage",
            async (effectiveRoot, token) =>
            {
                if (!TryNormalizeRepoRelativePath(effectiveRoot, relativePath, out var normalizedPath, out var pathError))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure(pathError!, current);
                }

                if (hunk.RemovedLines.Count == 0 && hunk.AddedLines.Count == 0)
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure("Diff hunk contains no changes to stage.", current);
                }

                bool isUntrackedNewFile = false;
                if (hunk.OriginalStartLine == 0 && hunk.OriginalLineCount == 0 && hunk.RemovedLines.Count == 0)
                {
                    var lsResult = await RunGitAsync(
                        effectiveRoot,
                        ["ls-files", "--", normalizedPath],
                        isReadOnly: true,
                        timeout: options.ReadTimeout,
                        maxStdoutBytes: 8192,
                        stdinBytes: null,
                        token).ConfigureAwait(false);
                    isUntrackedNewFile = lsResult.Succeeded && lsResult.StdoutBytes.Length == 0;
                }

                var patch = isUntrackedNewFile
                    ? GitHunkPatchBuilder.BuildNewFileUnifiedPatch(normalizedPath, hunk)
                    : GitHunkPatchBuilder.BuildUnifiedPatch(normalizedPath, hunk, reverse: false);
                var patchBytes = LenientUtf8NoBom.GetBytes(patch);

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["apply", "--cached", "--unidiff-zero", "--whitespace=nowarn", "-"],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: patchBytes,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to stage hunk.", result), updated);
            },
            ct);
    }

    public Task<GitOperationResult> UnstageHunkAsync(
        string repositoryRoot,
        string relativePath,
        GitDiffHunk hunk,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hunk);

        return ExecuteSerializedWriteAsync(
            repositoryRoot,
            "git.hunk.unstage",
            async (effectiveRoot, token) =>
            {
                if (!TryNormalizeRepoRelativePath(effectiveRoot, relativePath, out var normalizedPath, out var pathError))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure(pathError!, current);
                }

                if (hunk.RemovedLines.Count == 0 && hunk.AddedLines.Count == 0)
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure("Diff hunk contains no changes to unstage.", current);
                }

                var patch = GitHunkPatchBuilder.BuildUnifiedPatchForGitReverseFlag(normalizedPath, hunk);
                var patchBytes = LenientUtf8NoBom.GetBytes(patch);

                var result = await RunGitAsync(
                    effectiveRoot,
                    ["apply", "--cached", "--reverse", "--unidiff-zero", "--whitespace=nowarn", "-"],
                    isReadOnly: false,
                    timeout: options.WriteTimeout,
                    maxStdoutBytes: options.MaxCommandOutputBytes,
                    stdinBytes: patchBytes,
                    token).ConfigureAwait(false);

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return result.Succeeded
                    ? GitOperationResult.Success(updated)
                    : GitOperationResult.Failure(FormatGitFailure("Failed to unstage hunk.", result), updated);
            },
            ct);
    }

    public Task<GitOperationResult> RevertHunkAsync(
        string repositoryRoot,
        string relativePath,
        GitDiffHunk hunk,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hunk);

        return ExecuteSerializedWriteAsync(
            repositoryRoot,
            "git.hunk.revert",
            async (effectiveRoot, token) =>
            {
                if (!TryNormalizeRepoRelativePath(effectiveRoot, relativePath, out var normalizedPath, out var pathError))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure(pathError!, current);
                }

                if (hunk.RemovedLines.Count == 0 && hunk.AddedLines.Count == 0)
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure("Diff hunk contains no changes to revert.", current);
                }

                var fullPath = GitPorcelainV2Parser.CombineRepositoryPath(effectiveRoot, normalizedPath);
                if (!IsPathStrictlyWithin(fullPath, effectiveRoot))
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure("Target path escapes the repository root.", current);
                }

                string currentText;
                byte[]? bomPrefix = null;
                System.Text.Encoding writeEncoding = StrictUtf8NoBom;

                if (File.Exists(fullPath))
                {
                    var info = new FileInfo(fullPath);
                    if (info.Length > options.MaxBlobBytes)
                    {
                        var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                        return GitOperationResult.Failure("File exceeds maximum editable size for hunk revert.", current);
                    }

                    byte[] rawBytes;
                    try
                    {
                        rawBytes = await File.ReadAllBytesAsync(fullPath, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                        return GitOperationResult.Failure($"Failed to read working tree file: {ex.Message}", current);
                    }

                    var decoded = DecodeBlobBytes(rawBytes);
                    if (decoded.IsBinary)
                    {
                        var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                        return GitOperationResult.Failure("Cannot revert hunk in a binary file.", current);
                    }

                    currentText = decoded.Text;
                    var rawSpan = rawBytes.AsSpan();
                    if (rawSpan.StartsWith(Utf8BomBytes))
                    {
                        bomPrefix = Utf8BomBytes;
                        writeEncoding = StrictUtf8NoBom;
                    }
                    else if (rawSpan.StartsWith(Utf16LeBomBytes))
                    {
                        bomPrefix = Utf16LeBomBytes;
                        writeEncoding = StrictUtf16LeNoBom;
                    }
                    else if (rawSpan.StartsWith(Utf16BeBomBytes))
                    {
                        bomPrefix = Utf16BeBomBytes;
                        writeEncoding = StrictUtf16BeNoBom;
                    }
                }
                else
                {
                    currentText = string.Empty;
                }

                var revertedText = GitHunkPatchBuilder.ApplyRevertHunkToText(currentText, hunk);

                try
                {
                    var parentDir = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    var encodedBody = writeEncoding.GetBytes(revertedText);
                    var tempPath = Path.Combine(
                        parentDir ?? effectiveRoot,
                        $".awacode-hunk-revert-{Guid.NewGuid():N}.tmp");
                    try
                    {
                        await using (var fs = new FileStream(
                            tempPath,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None,
                            bufferSize: 64 * 1024,
                            FileOptions.Asynchronous | FileOptions.WriteThrough))
                        {
                            if (bomPrefix is { Length: > 0 })
                                await fs.WriteAsync(bomPrefix, token).ConfigureAwait(false);
                            if (encodedBody.Length > 0)
                                await fs.WriteAsync(encodedBody, token).ConfigureAwait(false);
                            await fs.FlushAsync(token).ConfigureAwait(false);
                        }

                        File.Move(tempPath, fullPath, overwrite: true);
                    }
                    catch
                    {
                        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                        throw;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var current = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                    return GitOperationResult.Failure($"Failed to write reverted working tree file: {ex.Message}", current);
                }

                var updated = await GetStatusCoreAsync(effectiveRoot, token).ConfigureAwait(false);
                return GitOperationResult.Success(updated);
            },
            ct);
    }

    // -------------------------------------------------------------------------
    // Pro Parsing & Validation Helpers
    // -------------------------------------------------------------------------

    internal static IReadOnlyList<GitBranchInfo> ParseBranchRefs(ReadOnlySpan<byte> stdoutBytes)
    {
        if (stdoutBytes.IsEmpty)
            return Array.Empty<GitBranchInfo>();

        var branches = new List<GitBranchInfo>();
        int start = 0;

        for (int i = 0; i <= stdoutBytes.Length; i++)
        {
            bool atEnd = i == stdoutBytes.Length;
            if (!atEnd && stdoutBytes[i] != 0)
                continue;

            int length = i - start;
            if (length > 0)
            {
                var raw = LenientUtf8NoBom.GetString(stdoutBytes.Slice(start, length)).TrimStart('\r', '\n');
                if (raw.Length > 0)
                {
                    var parts = raw.Split('\x1f', 8);
                    if (parts.Length >= 7)
                    {
                        var headMarker = parts[0];
                        var fullRefName = parts[1];
                        var shortName = parts[2];
                        var upstream = parts[3];
                        var track = parts[4];
                        var tipHash = parts[5];
                        var symref = parts[6];
                        var tipSubject = parts.Length >= 8 ? parts[7].TrimEnd('\r', '\n') : string.Empty;

                        // Skip symbolic remote HEAD pointers such as refs/remotes/origin/HEAD.
                        if (!string.IsNullOrEmpty(symref) ||
                            string.IsNullOrEmpty(fullRefName) ||
                            string.IsNullOrEmpty(shortName))
                        {
                            start = i + 1;
                            continue;
                        }

                        bool isCurrent = string.Equals(headMarker, "*", StringComparison.Ordinal);
                        bool isRemote = fullRefName.StartsWith("refs/remotes/", StringComparison.Ordinal);
                        ParseUpstreamTrack(track, out int ahead, out int behind);

                        branches.Add(new GitBranchInfo(
                            Name: shortName,
                            FullRefName: fullRefName,
                            IsCurrent: isCurrent,
                            IsRemote: isRemote,
                            Upstream: upstream.Length > 0 ? upstream : null,
                            Ahead: ahead,
                            Behind: behind,
                            TipHash: tipHash.Length > 0 ? tipHash : null,
                            TipSubject: tipSubject.Length > 0 ? tipSubject : null));
                    }
                }
            }

            start = i + 1;
        }

        branches.Sort(static (a, b) =>
        {
            if (a.IsCurrent != b.IsCurrent)
                return a.IsCurrent ? -1 : 1;
            if (a.IsRemote != b.IsRemote)
                return a.IsRemote ? 1 : -1;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        return branches;
    }

    internal static void ParseUpstreamTrack(string track, out int ahead, out int behind)
    {
        ahead = 0;
        behind = 0;
        if (string.IsNullOrWhiteSpace(track))
            return;

        var span = track.AsSpan().Trim();
        if (span.Length >= 2 && span[0] == '[' && span[^1] == ']')
            span = span[1..^1];

        while (!span.IsEmpty)
        {
            int comma = span.IndexOf(',');
            var segment = comma >= 0 ? span[..comma].Trim() : span.Trim();
            span = comma >= 0 ? span[(comma + 1)..] : ReadOnlySpan<char>.Empty;

            if (segment.StartsWith("ahead ", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(segment[6..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int a) && a >= 0)
                    ahead = a;
            }
            else if (segment.StartsWith("behind ", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(segment[7..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int b) && b >= 0)
                    behind = b;
            }
        }
    }

    internal static IReadOnlyList<GitStashEntry> ParseStashList(ReadOnlySpan<byte> stdoutBytes)
    {
        if (stdoutBytes.IsEmpty)
            return Array.Empty<GitStashEntry>();

        var entries = new List<GitStashEntry>();
        int start = 0;

        for (int i = 0; i <= stdoutBytes.Length; i++)
        {
            bool atEnd = i == stdoutBytes.Length;
            if (!atEnd && stdoutBytes[i] != 0)
                continue;

            int length = i - start;
            if (length > 0)
            {
                var record = LenientUtf8NoBom.GetString(stdoutBytes.Slice(start, length)).TrimStart('\r', '\n');
                var parts = record.Split('\x1f', 3);
                if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[0]))
                {
                    var refName = parts[0].Trim();
                    int stashIndex = TryParseStashIndex(refName, out int parsedIdx) ? parsedIdx : entries.Count;
                    DateTimeOffset? createdAt = DateTimeOffset.TryParse(
                        parts[1],
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out var parsedTime)
                        ? parsedTime
                        : null;

                    var rawMessage = parts[2].TrimEnd('\r', '\n');
                    ParseStashSubject(rawMessage, out var branchName, out var message);

                    entries.Add(new GitStashEntry(
                        Index: stashIndex,
                        RefName: refName,
                        BranchName: branchName,
                        Message: message,
                        CreatedAt: createdAt));
                }
            }

            start = i + 1;
        }

        return entries;
    }

    internal static IReadOnlyList<GitCommitFileChange> ParseCommitFileChanges(ReadOnlySpan<byte> stdoutBytes)
    {
        if (stdoutBytes.IsEmpty)
            return Array.Empty<GitCommitFileChange>();

        var tokens = new List<string>();
        int start = 0;
        for (int i = 0; i < stdoutBytes.Length; i++)
        {
            if (stdoutBytes[i] != 0)
                continue;

            var token = i > start ? LenientUtf8NoBom.GetString(stdoutBytes.Slice(start, i - start)) : string.Empty;
            if (tokens.Count == 0)
                token = token.TrimStart('\r', '\n');
            if (token.Length > 0)
                tokens.Add(token);
            start = i + 1;
        }

        if (start < stdoutBytes.Length)
        {
            var tail = LenientUtf8NoBom.GetString(stdoutBytes[start..]);
            if (tokens.Count == 0)
                tail = tail.TrimStart('\r', '\n');
            if (tail.Length > 0)
                tokens.Add(tail);
        }

        var changes = new List<GitCommitFileChange>();
        int idx = 0;
        while (idx < tokens.Count)
        {
            var statusToken = tokens[idx++];
            if (statusToken.Length == 0)
                continue;

            char code = statusToken[0];
            if (code is 'R' or 'C')
            {
                if (idx + 1 >= tokens.Count)
                    break;
                var oldPath = tokens[idx++];
                var newPath = tokens[idx++];
                changes.Add(new GitCommitFileChange(
                    RelativePath: newPath,
                    PreviousPath: oldPath,
                    Kind: code == 'R' ? GitFileChangeKind.Renamed : GitFileChangeKind.Copied));
            }
            else
            {
                if (idx >= tokens.Count)
                    break;
                var path = tokens[idx++];
                changes.Add(new GitCommitFileChange(
                    RelativePath: path,
                    PreviousPath: null,
                    Kind: MapNameStatusKind(code)));
            }
        }

        return changes;
    }

    private static GitFileChangeKind MapNameStatusKind(char code) => code switch
    {
        'A' => GitFileChangeKind.Added,
        'D' => GitFileChangeKind.Deleted,
        'R' => GitFileChangeKind.Renamed,
        'C' => GitFileChangeKind.Copied,
        'U' => GitFileChangeKind.Unmerged,
        'M' or 'T' => GitFileChangeKind.Modified,
        _ => GitFileChangeKind.Modified,
    };

    private static void ParseStashSubject(string raw, out string branchName, out string message)
    {
        const string wipPrefix = "WIP on ";
        const string onPrefix = "On ";

        string? afterPrefix = null;
        if (raw.StartsWith(wipPrefix, StringComparison.Ordinal))
            afterPrefix = raw[wipPrefix.Length..];
        else if (raw.StartsWith(onPrefix, StringComparison.Ordinal))
            afterPrefix = raw[onPrefix.Length..];

        if (afterPrefix is not null)
        {
            int colon = afterPrefix.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0)
            {
                branchName = afterPrefix[..colon];
                message = afterPrefix[(colon + 2)..];
                return;
            }
        }

        branchName = string.Empty;
        message = raw;
    }

    private static bool TryParseStashIndex(string refName, out int index)
    {
        index = 0;
        const string prefix = "stash@{";
        if (!refName.StartsWith(prefix, StringComparison.Ordinal) || !refName.EndsWith('}'))
            return false;

        var inner = refName.AsSpan(prefix.Length, refName.Length - prefix.Length - 1);
        return int.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 0;
    }

    private async Task<bool> RefExistsAsync(string effectiveRoot, string fullRefName, CancellationToken ct)
    {
        var check = await RunGitAsync(
            effectiveRoot,
            ["show-ref", "--verify", "--quiet", fullRefName],
            isReadOnly: true,
            timeout: options.ReadTimeout,
            maxStdoutBytes: 4096,
            stdinBytes: null,
            ct).ConfigureAwait(false);

        return check.Succeeded;
    }

    private async Task<string?> ResolveLocalBranchNameFromRemoteAsync(
        string effectiveRoot,
        string remoteTrackingName,
        CancellationToken ct)
    {
        var remotes = await GetRemotesAsync(effectiveRoot, ct).ConfigureAwait(false);
        string? bestPrefix = null;
        for (int i = 0; i < remotes.Count; i++)
        {
            var prefix = remotes[i] + "/";
            if (remoteTrackingName.StartsWith(prefix, StringComparison.Ordinal) &&
                (bestPrefix is null || prefix.Length > bestPrefix.Length))
            {
                bestPrefix = prefix;
            }
        }

        if (bestPrefix is not null && remoteTrackingName.Length > bestPrefix.Length)
            return remoteTrackingName[bestPrefix.Length..];

        int slash = remoteTrackingName.IndexOf('/');
        if (slash > 0 && slash + 1 < remoteTrackingName.Length)
            return remoteTrackingName[(slash + 1)..];

        return null;
    }

    private async Task<string?> ResolveDefaultRemoteAsync(
        string effectiveRoot,
        string? upstreamBranch,
        CancellationToken ct)
    {
        var remotes = await GetRemotesAsync(effectiveRoot, ct).ConfigureAwait(false);
        if (remotes.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(upstreamBranch))
        {
            for (int i = 0; i < remotes.Count; i++)
            {
                if (upstreamBranch.StartsWith(remotes[i] + "/", StringComparison.Ordinal))
                    return remotes[i];
            }
        }

        for (int i = 0; i < remotes.Count; i++)
        {
            if (string.Equals(remotes[i], "origin", StringComparison.Ordinal))
                return "origin";
        }

        return remotes[0];
    }

    private async Task<IReadOnlyList<string>> GetRemotesAsync(string effectiveRoot, CancellationToken ct)
    {
        var result = await RunGitAsync(
            effectiveRoot,
            ["remote"],
            isReadOnly: true,
            timeout: options.ReadTimeout,
            maxStdoutBytes: 64 * 1024,
            stdinBytes: null,
            ct).ConfigureAwait(false);

        if (!result.Succeeded || result.StdoutBytes.Length == 0)
            return Array.Empty<string>();

        var text = LenientUtf8NoBom.GetString(result.StdoutBytes);
        return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private async Task<IReadOnlyList<GitLineChange>> ComputeAllAddedLineRangeAsync(string fullPath, CancellationToken ct)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length == 0 || info.Length > options.MaxBlobBytes)
            return Array.Empty<GitLineChange>();

        var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
        var decoded = DecodeBlobBytes(bytes);
        if (decoded.IsBinary)
            return Array.Empty<GitLineChange>();

        int lineCount = GitDiffHunkParser.CountTextLines(decoded.Text);
        return GitDiffHunkParser.CreateAddedRange(lineCount);
    }

    private static async Task<bool> IsLikelyBinaryFileAsync(string fullPath, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: BinaryProbeBytes,
                useAsync: true);

            var buffer = ArrayPool<byte>.Shared.Rent(BinaryProbeBytes);
            try
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, BinaryProbeBytes), ct).ConfigureAwait(false);
                if (read == 0)
                    return false;

                var span = buffer.AsSpan(0, read);
                if (span.StartsWith(Utf16LeBomBytes) || span.StartsWith(Utf16BeBomBytes))
                    return false;
                if (span.StartsWith(Utf32LeBomBytes) || span.StartsWith(Utf32BeBomBytes))
                    return true;

                return span.IndexOf((byte)0) >= 0;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool TryValidateBranchRefName(string? rawName, out string validName, out string? errorMessage)
    {
        validName = string.Empty;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            errorMessage = "Branch name cannot be empty.";
            return false;
        }

        var trimmed = rawName.Trim();
        if (trimmed[0] == '-')
        {
            errorMessage = "Branch name cannot start with '-'.";
            return false;
        }

        if (trimmed.StartsWith('/') || trimmed.EndsWith('/') || trimmed.EndsWith('.') ||
            trimmed.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains("//", StringComparison.Ordinal) ||
            trimmed.Contains("@{", StringComparison.Ordinal) ||
            trimmed == "@")
        {
            errorMessage = $"Invalid Git branch name '{trimmed}'.";
            return false;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c <= 0x20 || c == 0x7F || c is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            {
                errorMessage = $"Invalid character in Git branch name '{trimmed}'.";
                return false;
            }
        }

        validName = trimmed;
        errorMessage = null;
        return true;
    }

    internal static bool TryValidateRevision(string? rawRevision, out string validRevision, out string? errorMessage)
    {
        validRevision = string.Empty;
        if (string.IsNullOrWhiteSpace(rawRevision))
        {
            errorMessage = "Revision or commit hash cannot be empty.";
            return false;
        }

        var trimmed = rawRevision.Trim();
        if (trimmed[0] == '-')
        {
            errorMessage = "Revision cannot start with '-'.";
            return false;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c <= 0x20 || c == 0x7F || c is ':' or '\\')
            {
                errorMessage = $"Invalid character in Git revision '{trimmed}'.";
                return false;
            }
        }

        validRevision = trimmed;
        errorMessage = null;
        return true;
    }

    internal static bool TryValidateStashRef(string? rawStashRef, out string validStashRef, out string? errorMessage)
    {
        validStashRef = string.Empty;
        if (string.IsNullOrWhiteSpace(rawStashRef))
        {
            errorMessage = "Stash reference cannot be empty.";
            return false;
        }

        var trimmed = rawStashRef.Trim();
        if (trimmed[0] == '-' || !TryParseStashIndex(trimmed, out _))
        {
            errorMessage = $"Invalid stash reference '{trimmed}'. Expected format 'stash@{{N}}'.";
            return false;
        }

        validStashRef = trimmed;
        errorMessage = null;
        return true;
    }
}
