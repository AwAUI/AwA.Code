using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Track 30C (Git Graph Visual Commit History Tree) state, async query coordinator,
/// commit file inspector, and Commit Diff bridge for <see cref="Workbench"/>.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
public sealed partial class Workbench
{
    private const int DefaultGitGraphCommitLimit = 120;
    private const int GitGraphLoadMoreStep = 120;
    private const int MaxGitGraphCommitLimit = 2000;
    internal const double DefaultGitGraphInspectorHeightPx = 320.0;
    internal const double MinGitGraphInspectorHeightPx = 160.0;
    internal const double MaxGitGraphInspectorHeightPx = 720.0;

    private readonly State<bool> gitGraphOpen = new(false);
    private readonly State<GitGraphSnapshot> gitGraphSnapshot = new(GitGraphSnapshot.Empty());
    private readonly State<bool> gitGraphLoading = new(false);
    private readonly State<string?> gitGraphSelectedHash = new((string?)null);
    private readonly State<IReadOnlyList<GitCommitFileChange>> gitGraphSelectedFiles = new(Array.Empty<GitCommitFileChange>());
    private readonly State<GitCommitStats?> gitGraphSelectedStats = new((GitCommitStats?)null);
    private readonly State<bool> gitGraphSelectedFilesLoading = new(false);
    private readonly State<string?> gitGraphBranchFilter = new((string?)null);
    private readonly State<string> gitGraphSearchQuery = new(string.Empty);
    private readonly State<string?> gitGraphError = new((string?)null);
    private readonly State<int> gitGraphLimit = new(DefaultGitGraphCommitLimit);
    private readonly State<double> gitGraphInspectorHeightPx = new(DefaultGitGraphInspectorHeightPx);

    private long gitGraphRequestSequence;
    private long gitGraphSelectRequestSequence;
    private int gitGraphDisposed;

    // ---- Reactive State Accessors for GitGraphView & Stage 2 Layout Wiring ----

    internal State<bool> GitGraphOpenState => gitGraphOpen;
    internal State<GitGraphSnapshot> GitGraphSnapshotState => gitGraphSnapshot;
    internal State<bool> GitGraphLoadingState => gitGraphLoading;
    internal State<string?> GitGraphSelectedHashState => gitGraphSelectedHash;
    internal State<IReadOnlyList<GitCommitFileChange>> GitGraphSelectedFilesState => gitGraphSelectedFiles;
    internal State<GitCommitStats?> GitGraphSelectedStatsState => gitGraphSelectedStats;
    internal State<bool> GitGraphSelectedFilesLoadingState => gitGraphSelectedFilesLoading;
    internal State<string?> GitGraphBranchFilterState => gitGraphBranchFilter;
    internal State<string> GitGraphSearchQueryState => gitGraphSearchQuery;
    internal State<string?> GitGraphErrorState => gitGraphError;
    internal State<int> GitGraphLimitState => gitGraphLimit;
    internal State<double> GitGraphInspectorHeightPxState => gitGraphInspectorHeightPx;

    // ---- Public Reflection-Free Properties ----

    public bool IsGitGraphOpen => gitGraphOpen.Peek();
    public GitGraphSnapshot GitGraphSnapshot => gitGraphSnapshot.Peek();
    public bool IsGitGraphLoading => gitGraphLoading.Peek();
    public string? GitGraphSelectedHash => gitGraphSelectedHash.Peek();
    public IReadOnlyList<GitCommitFileChange> GitGraphSelectedFiles => gitGraphSelectedFiles.Peek();
    public GitCommitStats? GitGraphSelectedStats => gitGraphSelectedStats.Peek();
    public string? GitGraphBranchFilter => gitGraphBranchFilter.Peek();
    public string GitGraphSearchQuery => gitGraphSearchQuery.Peek();
    public string? GitGraphError => gitGraphError.Peek();
    public int GitGraphLimit => gitGraphLimit.Peek();
    public double GitGraphInspectorHeightPx => gitGraphInspectorHeightPx.Peek();

    public void SetGitGraphInspectorHeightPxOnUi(double heightPx)
    {
        double clamped = Math.Clamp(Math.Round(heightPx), MinGitGraphInspectorHeightPx, MaxGitGraphInspectorHeightPx);
        if (Math.Abs(gitGraphInspectorHeightPx.Peek() - clamped) >= 0.5)
            gitGraphInspectorHeightPx.Value = clamped;
    }

    public void ResetGitGraphInspectorHeightPxOnUi() =>
        gitGraphInspectorHeightPx.Value = DefaultGitGraphInspectorHeightPx;

    /// <summary>
    /// Optional deterministic loader override for headless unit tests.
    /// Signature: <c>(workspacePath, maxCount, branchFilter, searchQuery, cancellationToken) =&gt; Task&lt;GitGraphSnapshot&gt;</c>.
    /// </summary>
    internal Func<string, int, string?, string?, CancellationToken, Task<GitGraphSnapshot>>? GitGraphLoaderOverrideForTesting { get; set; }

    // ---- Stage 2 Tab Host Hook ----

    internal Node BuildGitGraphTabHostOnUi() => new GitGraphView(this) { Key = "git-graph-view" };

    // ---- Open / Close / Filter / Search UI Actions ----

    public void OpenGitGraphOnUi()
    {
        if (Volatile.Read(ref gitGraphDisposed) != 0)
            return;

        RunGitGraphUiMutation(() =>
        {
            CloseManageMenuOnUi();
            CloseEditorContextMenu(restoreFocus: false);
            CloseExplorerOrTabContextMenuCoreOnUi(restoreFocus: false);

            if (settingsModalOpen.Peek())
                settingsModalOpen.Value = false;
            if (settingsEditorTabOpen.Peek())
                CloseSettingsEditorTabOnUi();
            if (keybindingsEditorTabOpen.Peek())
                CloseKeybindingsEditorTabOnUi();
            if (extensionDetailTabOpen.Peek())
                CloseExtensionDetailTabOnUi();
            if (gitDiff.Peek() is not null)
                CloseGitDiff();

            if (!gitGraphOpen.Peek())
                gitGraphOpen.Value = true;
        });

        TriggerRefreshGitGraphFromUi();
    }

    public void CloseGitGraphOnUi()
    {
        RunGitGraphUiMutation(() =>
        {
            if (gitGraphOpen.Peek())
                gitGraphOpen.Value = false;
        });
    }

    public void SetGitGraphSearchQueryOnUi(string? query)
    {
        var next = query ?? string.Empty;
        RunGitGraphUiMutation(() =>
        {
            if (!string.Equals(gitGraphSearchQuery.Peek(), next, StringComparison.Ordinal))
                gitGraphSearchQuery.Value = next;
        });
    }

    public void SetGitGraphBranchFilterOnUi(string? branchOrRef)
    {
        var next = string.IsNullOrWhiteSpace(branchOrRef) ? null : branchOrRef.Trim();
        bool changed = false;

        RunGitGraphUiMutation(() =>
        {
            if (!string.Equals(gitGraphBranchFilter.Peek(), next, StringComparison.Ordinal))
            {
                gitGraphBranchFilter.Value = next;
                gitGraphLimit.Value = DefaultGitGraphCommitLimit;
                changed = true;
            }
        });

        if (changed)
            TriggerRefreshGitGraphFromUi();
    }

    internal void ClearGitGraphSelectionOnUi()
    {
        Interlocked.Increment(ref gitGraphSelectRequestSequence);
        RunGitGraphUiMutation(() =>
        {
            if (gitGraphSelectedHash.Peek() is not null)
                gitGraphSelectedHash.Value = null;
            if (gitGraphSelectedFiles.Peek().Count > 0)
                gitGraphSelectedFiles.Value = Array.Empty<GitCommitFileChange>();
            if (gitGraphSelectedStats.Peek() is not null)
                gitGraphSelectedStats.Value = null;
            if (gitGraphSelectedFilesLoading.Peek())
                gitGraphSelectedFilesLoading.Value = false;
        });
    }

    internal void TriggerRefreshGitGraphFromUi()
    {
        TrackGitGraphUiOperation("scm.graph.refresh", ct => RefreshGitGraphAsync(ct));
    }

    internal void TriggerLoadMoreGitGraphCommitsFromUi()
    {
        TrackGitGraphUiOperation("scm.graph.load_more", ct => LoadMoreGitGraphCommitsAsync(ct));
    }

    // ---- Async Commit Graph Loading & Pagination ----

    public async Task<GitGraphSnapshot> RefreshGitGraphAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref gitGraphDisposed) != 0 ||
            Volatile.Read(ref sourceControlDetached) != 0 ||
            !WindowScope.IsActive)
        {
            return gitGraphSnapshot.Peek();
        }

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var reqSeq = Interlocked.Increment(ref gitGraphRequestSequence);
        var limit = Math.Clamp(gitGraphLimit.Peek(), 1, MaxGitGraphCommitLimit);
        var branchFilter = gitGraphBranchFilter.Peek();
        var rawSearch = gitGraphSearchQuery.Peek();
        string? normalizedSearch = string.IsNullOrWhiteSpace(rawSearch) ? null : rawSearch.Trim();

        await RunGitGraphUiAsync(() =>
        {
            if (!IsGitGraphRequestCurrent(reqSeq, capturedWorkspaceId, capturedEpoch))
                return;
            gitGraphLoading.Value = true;
            gitGraphError.Value = null;
        }, ct).ConfigureAwait(false);

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        GitGraphSnapshot loadedSnapshot = GitGraphSnapshot.Empty();
        string? errorMessage = null;

        try
        {
            var loaderOverride = GitGraphLoaderOverrideForTesting;
            if (loaderOverride is not null)
            {
                var probePath = ResolveSourceControlWorkspacePath() ?? gitStatus.Peek().RepositoryRoot ?? string.Empty;
                loadedSnapshot = await loaderOverride(probePath, limit, branchFilter, normalizedSearch, token)
                    .ConfigureAwait(false) ?? GitGraphSnapshot.Empty(probePath);
            }
            else if (!CurrentGitEnabled)
            {
                errorMessage = L("git.disabledNotification");
            }
            else
            {
                var service = GetGitService();
                if (!service.IsGitAvailable)
                {
                    errorMessage = L("git.noGitExecutable");
                }
                else
                {
                    var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(repoRoot))
                    {
                        errorMessage = L("git.notARepository");
                    }
                    else if (service is GitRepositoryService concreteGit)
                    {
                        // Keep the full topological commit window intact in the snapshot so client-side
                        // search queries can filter and clear instantaneously without re-spawning git.
                        loadedSnapshot = await concreteGit.GetCommitGraphAsync(
                            repoRoot,
                            maxCount: limit,
                            branchOrRef: branchFilter,
                            searchQuery: null,
                            ct: token).ConfigureAwait(false);
                    }
                    else if (Directory.Exists(repoRoot))
                    {
                        var fallbackGit = new GitRepositoryService(diagnostics: Diagnostics);
                        loadedSnapshot = await fallbackGit.GetCommitGraphAsync(
                            repoRoot,
                            maxCount: limit,
                            branchOrRef: branchFilter,
                            searchQuery: null,
                            ct: token).ConfigureAwait(false);
                    }
                    else
                    {
                        loadedSnapshot = GitGraphSnapshot.Empty(repoRoot);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await RunGitGraphUiAsync(() =>
            {
                if (IsGitGraphRequestCurrent(reqSeq, capturedWorkspaceId, capturedEpoch))
                    gitGraphLoading.Value = false;
            }, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            await RunGitGraphUiAsync(() =>
            {
                if (IsGitGraphRequestCurrent(reqSeq, capturedWorkspaceId, capturedEpoch))
                    gitGraphLoading.Value = false;
            }, CancellationToken.None).ConfigureAwait(false);
            return gitGraphSnapshot.Peek();
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                GitRepositoryService.DiagnosticCategory,
                "scm.graph.refresh_failed",
                ex,
                WindowId.Value,
                capturedEpoch);
            errorMessage = L("gitGraph.loadFailed", ex.Message);
        }

        await RunGitGraphUiAsync(() =>
        {
            if (!IsGitGraphRequestCurrent(reqSeq, capturedWorkspaceId, capturedEpoch))
                return;

            gitGraphSnapshot.Value = loadedSnapshot;
            gitGraphError.Value = errorMessage;
            gitGraphLoading.Value = false;

            var selected = gitGraphSelectedHash.Peek();
            if (!string.IsNullOrEmpty(selected) && !ContainsCommitHash(loadedSnapshot.Rows, selected))
            {
                gitGraphSelectedHash.Value = null;
                gitGraphSelectedFiles.Value = Array.Empty<GitCommitFileChange>();
                gitGraphSelectedStats.Value = null;
                gitGraphSelectedFilesLoading.Value = false;
            }
        }, ct).ConfigureAwait(false);

        return IsGitGraphRequestCurrent(reqSeq, capturedWorkspaceId, capturedEpoch)
            ? loadedSnapshot
            : gitGraphSnapshot.Peek();
    }

    public async Task<GitGraphSnapshot> LoadMoreGitGraphCommitsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        await RunGitGraphUiAsync(() =>
        {
            int nextLimit = Math.Min(MaxGitGraphCommitLimit, Math.Max(DefaultGitGraphCommitLimit, gitGraphLimit.Peek()) + GitGraphLoadMoreStep);
            if (gitGraphLimit.Peek() != nextLimit)
                gitGraphLimit.Value = nextLimit;
        }, ct).ConfigureAwait(false);

        return await RefreshGitGraphAsync(ct).ConfigureAwait(false);
    }

    // ---- Commit Selection & File Diff Inspection ----

    public async Task<IReadOnlyList<GitCommitFileChange>> SelectGitGraphCommitAsync(
        string commitHash,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref gitGraphDisposed) != 0 ||
            Volatile.Read(ref sourceControlDetached) != 0 ||
            !WindowScope.IsActive)
        {
            return Array.Empty<GitCommitFileChange>();
        }

        if (string.IsNullOrWhiteSpace(commitHash))
        {
            ClearGitGraphSelectionOnUi();
            return Array.Empty<GitCommitFileChange>();
        }

        var trimmedHash = commitHash.Trim();
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var selectSeq = Interlocked.Increment(ref gitGraphSelectRequestSequence);

        GitCommitStats? cachedStats = null;
        await RunGitGraphUiAsync(() =>
        {
            if (!IsGitGraphSelectCurrent(selectSeq, capturedWorkspaceId, capturedEpoch))
                return;

            recentCommitStatsByOid.TryGetValue(trimmedHash, out cachedStats);
            gitGraphSelectedHash.Value = trimmedHash;
            gitGraphSelectedFiles.Value = Array.Empty<GitCommitFileChange>();
            gitGraphSelectedStats.Value = cachedStats;
            gitGraphSelectedFilesLoading.Value = true;
        }, ct).ConfigureAwait(false);

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        IReadOnlyList<GitCommitFileChange> files = Array.Empty<GitCommitFileChange>();
        GitCommitStats? stats = cachedStats;
        try
        {
            var service = GetGitService();
            var repoRoot = await ResolveGitGraphRepositoryRootAsync(service, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(repoRoot))
            {
                var filesTask = service.GetCommitFilesAsync(repoRoot, trimmedHash, token);
                if (stats is null)
                {
                    var statsTask = LoadCommitStatsSafeAsync(service, repoRoot, trimmedHash, capturedEpoch, token, ct);
                    await Task.WhenAll(filesTask, statsTask).ConfigureAwait(false);
                    files = await filesTask.ConfigureAwait(false);
                    stats = await statsTask.ConfigureAwait(false);
                }
                else
                {
                    files = await filesTask.ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await RunGitGraphUiAsync(() =>
            {
                if (IsGitGraphSelectCurrent(selectSeq, capturedWorkspaceId, capturedEpoch))
                    gitGraphSelectedFilesLoading.Value = false;
            }, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            await RunGitGraphUiAsync(() =>
            {
                if (IsGitGraphSelectCurrent(selectSeq, capturedWorkspaceId, capturedEpoch))
                    gitGraphSelectedFilesLoading.Value = false;
            }, CancellationToken.None).ConfigureAwait(false);
            return gitGraphSelectedFiles.Peek();
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                GitRepositoryService.DiagnosticCategory,
                "scm.graph.commit_files_failed",
                ex,
                WindowId.Value,
                capturedEpoch);
            files = Array.Empty<GitCommitFileChange>();
        }

        await RunGitGraphUiAsync(() =>
        {
            if (!IsGitGraphSelectCurrent(selectSeq, capturedWorkspaceId, capturedEpoch))
                return;

            gitGraphSelectedFiles.Value = files;
            gitGraphSelectedStats.Value = stats;
            if (stats is not null)
            {
                failedRecentCommitStatsOids.Remove(trimmedHash);
                recentCommitStatsByOid[trimmedHash] = stats;
            }
            gitGraphSelectedFilesLoading.Value = false;
        }, ct).ConfigureAwait(false);

        return IsGitGraphSelectCurrent(selectSeq, capturedWorkspaceId, capturedEpoch)
            ? files
            : gitGraphSelectedFiles.Peek();
    }

    private async Task<GitCommitStats?> LoadCommitStatsSafeAsync(
        IGitRepositoryService service,
        string repoRoot,
        string commitHash,
        long capturedEpoch,
        CancellationToken linkedToken,
        CancellationToken callerToken)
    {
        try
        {
            return await service.GetCommitStatsAsync(repoRoot, commitHash, linkedToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                GitRepositoryService.DiagnosticCategory,
                "scm.graph.commit_stats_failed",
                ex,
                WindowId.Value,
                capturedEpoch);
            return null;
        }
    }

    public void TriggerSelectGitGraphCommitFromUi(string commitHash)
    {
        if (string.IsNullOrWhiteSpace(commitHash))
            return;

        TrackGitGraphUiOperation("scm.graph.select_commit", ct => SelectGitGraphCommitAsync(commitHash, ct));
    }

    public void TriggerOpenGitGraphFileDiffFromUi(string commitHash, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(commitHash) || string.IsNullOrWhiteSpace(relativePath))
            return;

        TrackGitGraphUiOperation("scm.graph.open_file_diff", ct => OpenGitGraphFileDiffAsync(commitHash, relativePath, ct));
    }

    public async Task<GitDiffSnapshot?> OpenGitGraphFileDiffAsync(
        string commitHash,
        string relativePath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commitHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref gitGraphDisposed) != 0 ||
            Volatile.Read(ref sourceControlDetached) != 0 ||
            !WindowScope.IsActive)
        {
            return null;
        }

        var trimmedHash = commitHash.Trim();
        var snapshot = gitGraphSnapshot.Peek();
        string? commitSubject = null;
        string shortHash = trimmedHash.Length > 7 ? trimmedHash[..7] : trimmedHash;

        for (int i = 0; i < snapshot.Rows.Count; i++)
        {
            var commit = snapshot.Rows[i].Commit;
            if (string.Equals(commit.Hash, trimmedHash, StringComparison.Ordinal))
            {
                commitSubject = commit.Subject;
                if (!string.IsNullOrWhiteSpace(commit.ShortHash))
                    shortHash = commit.ShortHash;
                break;
            }
        }

        string? previousPath = null;
        var selectedFiles = gitGraphSelectedFiles.Peek();
        var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (int i = 0; i < selectedFiles.Count; i++)
        {
            if (string.Equals(selectedFiles[i].RelativePath, relativePath, pathCmp))
            {
                previousPath = selectedFiles[i].PreviousPath;
                break;
            }
        }

        // Fast path: when no rename previous path differs and the active workspace matches, reuse OpenGitCommitFileDiffAsync directly.
        if (string.IsNullOrWhiteSpace(previousPath) || string.Equals(previousPath, relativePath, pathCmp))
        {
            var directDiff = await OpenGitCommitFileDiffAsync(trimmedHash, relativePath, commitSubject, ct)
                .ConfigureAwait(false);
            if (directDiff is not null)
                return directDiff;
        }

        // Handle renamed/copied files (with distinct parent path) or explicit snapshot RepositoryRoot fallback.
        var service = GetGitService();
        if (!CurrentGitEnabled || !service.IsGitAvailable)
            return null;

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var repoRoot = await ResolveGitGraphRepositoryRootAsync(service, linked.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
            return null;

        if (!TryResolveRepoRelativePath(repoRoot, relativePath, out var normalizedRel, out _, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(
                GitFeedbackSeverity.Error,
                pathError ?? L("git.diff.invalidPath"),
                WorkspaceScope?.Id,
                WorkspaceEpoch,
                ct).ConfigureAwait(false);
            return null;
        }

        var parentRel = normalizedRel;
        if (!string.IsNullOrWhiteSpace(previousPath) &&
            TryResolveRepoRelativePath(repoRoot, previousPath, out var normalizedPrev, out _, out _))
        {
            parentRel = normalizedPrev;
        }

        return await OpenGitCommitFileDiffCoreAsync(
            service,
            repoRoot,
            trimmedHash,
            shortHash,
            commitSubject,
            normalizedRel,
            parentRel,
            ct).ConfigureAwait(false);
    }

    // ---- Teardown Hook (Wired by Stage 2 Coordinator) ----

    internal void DisposeGitGraphOnTeardown()
    {
        if (Interlocked.Exchange(ref gitGraphDisposed, 1) != 0)
            return;

        Interlocked.Increment(ref gitGraphRequestSequence);
        Interlocked.Increment(ref gitGraphSelectRequestSequence);
    }

    // ---- Internal Helpers ----

    private async Task<string?> ResolveGitGraphRepositoryRootAsync(IGitRepositoryService service, CancellationToken ct)
    {
        var snapshotRoot = gitGraphSnapshot.Peek().RepositoryRoot;
        if (!string.IsNullOrWhiteSpace(snapshotRoot))
            return snapshotRoot;

        return await ResolveActiveRepositoryRootAsync(service, ct).ConfigureAwait(false);
    }

    private bool IsGitGraphRequestCurrent(long reqSeq, WorkspaceId? expectedWorkspaceId, long expectedEpoch) =>
        Volatile.Read(ref gitGraphDisposed) == 0 &&
        IsSourceControlEpochValid(expectedWorkspaceId, expectedEpoch) &&
        Volatile.Read(ref gitGraphRequestSequence) == reqSeq;

    private bool IsGitGraphSelectCurrent(long selectSeq, WorkspaceId? expectedWorkspaceId, long expectedEpoch) =>
        Volatile.Read(ref gitGraphDisposed) == 0 &&
        IsSourceControlEpochValid(expectedWorkspaceId, expectedEpoch) &&
        Volatile.Read(ref gitGraphSelectRequestSequence) == selectSeq;

    private void RunGitGraphUiMutation(Action action)
    {
        if (Volatile.Read(ref gitGraphDisposed) != 0 || Volatile.Read(ref sourceControlDetached) != 0)
            return;

        UpdateOnUiOrInline(action);
    }

    private Task RunGitGraphUiAsync(Action action, CancellationToken ct)
    {
        if (Volatile.Read(ref gitGraphDisposed) != 0 || Volatile.Read(ref sourceControlDetached) != 0)
            return Task.CompletedTask;

        if (uiDispatcher.CheckAccess() || !IsMounted || !uiDispatcher.IsAlive)
        {
            action();
            return Task.CompletedTask;
        }

        return InvokeOnUiSoftAsync(action, ct);
    }

    private void TrackGitGraphUiOperation(string operationName, Func<CancellationToken, Task> work)
    {
        if (Volatile.Read(ref gitGraphDisposed) != 0 ||
            Volatile.Read(ref sourceControlDetached) != 0 ||
            !WindowScope.IsActive)
        {
            return;
        }

        var epoch = WorkspaceEpoch;
        Tasks.Track(
            GitRepositoryService.DiagnosticCategory,
            operationName,
            RunTrackedAsync(),
            epoch);

        async Task RunTrackedAsync()
        {
            try
            {
                await work(WindowScope.LifetimeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    GitRepositoryService.DiagnosticCategory,
                    operationName + ".failed",
                    ex,
                    WindowId.Value,
                    epoch);
                await RunGitGraphUiAsync(() =>
                {
                    if (IsSourceControlEpochValid(WorkspaceScope?.Id, epoch))
                        gitGraphError.Value = ex.Message;
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static bool ContainsCommitHash(IReadOnlyList<GitGraphRow> rows, string hash)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (string.Equals(rows[i].Commit.Hash, hash, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
