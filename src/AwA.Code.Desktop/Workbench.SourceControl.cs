using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwAUI.Platform;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Distinguishes the Git comparison variants aligned with <c>design/10-scm-terminal-debug.md</c>.
/// Unsaved working-copy comparisons (Saved ↔ Memory) remain on <see cref="Workbench"/> without querying Git.
/// </summary>
public enum GitDiffKind
{
    /// <summary>Index snapshot (left) ↔ disk working tree file (right).</summary>
    WorkingTree = 0,

    /// <summary>HEAD commit blob (left, empty before initial commit) ↔ Index snapshot (right).</summary>
    Staged = 1,

    /// <summary>Read-only merge-conflict inspection preserving Base/Ours/Theirs stages without pretending resolved.</summary>
    Conflict = 2,

    /// <summary>Read-only historical commit comparison (parent commit ↔ target commit).</summary>
    Commit = 3,
}

/// <summary>
/// Immutable, read-only diff model displayed by the Source Control diff view.
/// Never mutates or pollutes any writable <see cref="WorkingCopy"/> or <see cref="EditorSession"/>.
/// </summary>
public sealed record GitDiffSnapshot(
    GitDiffKind Kind,
    string RepositoryRoot,
    string RelativePath,
    string FullPath,
    string LanguageId,
    string Title,
    string LeftLabel,
    string RightLabel,
    string LeftText,
    string RightText,
    bool IsReadOnly = true,
    bool IsBinary = false,
    bool HasUnsavedBufferWarning = false,
    string? WarningMessage = null,
    GitConflictInfo? Conflict = null,
    string? BaseText = null,
    string? OursText = null,
    string? TheirsText = null)
{
    public bool IsConflict => Kind == GitDiffKind.Conflict;
}

/// <summary>
/// Explicit result returned by workbench Source Control write operations (stage, unstage, discard, delete untracked, commit).
/// Always carries the freshly re-queried <see cref="GitRepositorySnapshot"/> and explicit guard flags for
/// unsaved in-memory buffers or required confirmations.
/// </summary>
public sealed record GitScmOperationResult(
    bool Succeeded,
    string? Message,
    GitRepositorySnapshot Snapshot,
    bool HasUnsavedDirtyWarning = false,
    IReadOnlyList<string>? DirtyRelativePaths = null,
    bool RequiresConfirmation = false)
{
    public string? ErrorMessage => Succeeded ? null : Message;

    public string? WarningMessage => HasUnsavedDirtyWarning ? Message : null;
}

internal enum GitFeedbackSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

internal sealed record GitFeedbackBanner(GitFeedbackSeverity Severity, string Message);

internal sealed record GitPendingDiscardTarget(
    string RelativePath,
    string FullPath,
    bool IsUntracked,
    bool HasDirtyBuffer,
    IReadOnlyList<GitFileChange>? BatchItems = null,
    string? SummaryLabel = null)
{
    public bool IsBatch => BatchItems is { Count: > 0 };
}

/// <summary>
/// Phase 3 / Track P4-GIT-UI Source Control integration for <see cref="Workbench"/>.
/// Implements real Git repository discovery, status refresh with <see cref="WorkspaceEpoch"/> stale-result dropping,
/// strict four-version diff comparison (<c>design/10-scm-terminal-debug.md</c>), dirty-buffer and explicit-confirmation
/// safety guardrails, commit history loading, and Wave 5 UI/lifecycle hooks.
/// </summary>
public sealed partial class Workbench
{
    private const int MaxWorkingTreeDiffBytes = 16 * 1024 * 1024;
    internal const int DefaultRecentCommitLimit = 15;
    internal const int ScmFileSectionPageSize = 100;
    internal const double ScmCommitsAutoLoadThresholdPx = 120.0;

    private static readonly UTF8Encoding ScmStrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding ScmStrictUtf16LeNoBom = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding ScmStrictUtf16BeNoBom = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly byte[] ScmUtf8BomBytes = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] ScmUtf16LeBomBytes = [0xFF, 0xFE];
    private static readonly byte[] ScmUtf16BeBomBytes = [0xFE, 0xFF];
    private static readonly byte[] ScmUtf32LeBomBytes = [0xFF, 0xFE, 0x00, 0x00];
    private static readonly byte[] ScmUtf32BeBomBytes = [0x00, 0x00, 0xFE, 0xFF];

    private readonly State<GitRepositorySnapshot> gitStatus = new(GitRepositorySnapshot.NotARepository(isGitAvailable: true));
    private readonly State<IReadOnlyList<GitRepositorySnapshot>> gitRepositories = new(Array.Empty<GitRepositorySnapshot>());
    private readonly State<string?> activeGitRepositoryRoot = new((string?)null);
    private readonly State<bool> gitRepositoriesExpanded = new(true);
    private readonly State<GitDiffSnapshot?> gitDiff = new((GitDiffSnapshot?)null);
    private readonly State<IReadOnlyList<GitCommitSummary>> recentGitCommits = new(Array.Empty<GitCommitSummary>());
    private readonly State<string> gitCommitMessage = new("");
    private readonly Dictionary<string, string> gitCommitDraftsByRepo = new(StringComparer.Ordinal);
    private readonly State<bool> gitBusy = new(false);
    private readonly State<bool> gitCommitDropdownOpen = new(false);
    private readonly State<GitFeedbackBanner?> gitFeedback = new((GitFeedbackBanner?)null);
    private readonly State<GitPendingDiscardTarget?> gitPendingDiscard = new((GitPendingDiscardTarget?)null);
    private readonly State<bool> gitConflictsExpanded = new(true);
    private readonly State<bool> gitStagedExpanded = new(true);
    private readonly State<bool> gitChangesExpanded = new(true);
    private readonly State<bool> gitCommitsExpanded = new(true);
    private readonly State<bool> gitUnsavedExpanded = new(true);
    private readonly State<bool> gitCommitsLoaded = new(false);
    private readonly State<bool> hasMoreRecentCommits = new(false);
    private readonly State<bool> isLoadingMoreRecentCommits = new(false);
    private readonly State<int> scmStagedVisibleLimit = new(ScmFileSectionPageSize);
    private readonly State<int> scmChangesVisibleLimit = new(ScmFileSectionPageSize);
    private readonly ScrollController scmSidebarScrollController = new();
    private readonly Ref<Element> scmCommitInputRef = new();
    private readonly State<int> recentCommitExpansionRevision = new(0);
    private readonly HashSet<string> expandedRecentCommitOids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<GitCommitFileChange>> recentCommitFilesByOid = new(StringComparer.Ordinal);
    private readonly HashSet<string> loadingRecentCommitOids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GitCommitStats> recentCommitStatsByOid = new(StringComparer.Ordinal);
    private readonly HashSet<string> loadingRecentCommitStatsOids = new(StringComparer.Ordinal);
    private readonly State<bool> gitDiffHideUnchangedRegions = new(false);
    private readonly State<int> gitDiffCurrentHunkIndex = new(0);
    private readonly State<string?> gitDiffModifiedDraft = new((string?)null);
    private readonly State<bool> gitDiffDirty = new(false);
    private readonly State<bool> gitScmTreeView = new(false);
    private bool gitScmTreeViewExplicitlySet;
    private readonly State<int> gitScmTreeRevision = new(0);
    private readonly HashSet<string> collapsedScmFolders = new(StringComparer.Ordinal);
    private readonly State<int> gitScmSelectionRevision = new(0);
    private readonly HashSet<string> selectedStagedPaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> selectedWorkingPaths = new(StringComparer.Ordinal);
    private string? lastSelectedStagedPath;
    private string? lastSelectedWorkingPath;

    private readonly Lock sourceControlSync = new();
    private IGitRepositoryService? gitServiceOverride;
    private IGitRepositoryService? defaultGitService;
    private CancellationTokenSource? sourceControlCts;
    private string? sourceControlWorkspaceSwitchedFromFolder;
    private int sourceControlInitialized;
    private int sourceControlDetached;
    private long gitStatusRequestSequence;
    private long gitStatusAppliedSequence;
    private long gitDiffRequestSequence;
    private long gitCommitsRequestSequence;
    private int loadMoreRecentCommitsInFlight;
    private string? recentCommitsLoadedRepoKey;
    private int gitSaveRefreshQueued;
    private GitDiffSnapshot? cachedGitDiffMetaSnapshot;
    private IReadOnlyList<GitDiffHunk> cachedGitDiffPatchHunks = Array.Empty<GitDiffHunk>();
    private bool cachedGitDiffFileExists;

    internal IReadOnlyList<GitDiffHunk> GetCachedGitDiffPatchHunksOnUi(GitDiffSnapshot diff)
    {
        EnsureGitDiffMetadataCachedOnUi(diff);
        return cachedGitDiffPatchHunks;
    }

    internal bool GetCachedGitDiffFileExistsOnUi(GitDiffSnapshot diff)
    {
        EnsureGitDiffMetadataCachedOnUi(diff);
        return cachedGitDiffFileExists;
    }

    private void EnsureGitDiffMetadataCachedOnUi(GitDiffSnapshot diff)
    {
        if (ReferenceEquals(cachedGitDiffMetaSnapshot, diff))
            return;

        cachedGitDiffMetaSnapshot = diff;
        cachedGitDiffPatchHunks = diff.IsBinary
            ? Array.Empty<GitDiffHunk>()
            : GitHunkPatchBuilder.ComputeHunks(diff.LeftText, diff.RightText);
        cachedGitDiffFileExists = diff.Kind == GitDiffKind.WorkingTree &&
                                  !string.IsNullOrWhiteSpace(diff.FullPath) &&
                                  File.Exists(diff.FullPath);
    }

    // ---- Internal reactive state accessors for SourceControlView.cs ----

    internal State<GitRepositorySnapshot> GitStatusState => gitStatus;
    internal State<IReadOnlyList<GitRepositorySnapshot>> GitRepositoriesState => gitRepositories;
    internal State<string?> ActiveGitRepositoryRootState => activeGitRepositoryRoot;
    internal State<bool> GitRepositoriesExpandedState => gitRepositoriesExpanded;
    internal State<GitDiffSnapshot?> GitDiffState => gitDiff;
    internal State<IReadOnlyList<GitCommitSummary>> RecentGitCommitsState => recentGitCommits;
    internal State<string> GitCommitMessageState => gitCommitMessage;
    internal State<bool> GitBusyState => gitBusy;
    internal State<bool> GitCommitDropdownOpenState => gitCommitDropdownOpen;
    internal State<GitFeedbackBanner?> GitFeedbackState => gitFeedback;

    internal void SetGitCommitDropdownOpenOnUi(bool open)
    {
        if (gitCommitDropdownOpen.Peek() != open)
            gitCommitDropdownOpen.Value = open;
    }
    internal State<GitPendingDiscardTarget?> GitPendingDiscardState => gitPendingDiscard;
    internal State<bool> GitConflictsExpandedState => gitConflictsExpanded;
    internal State<bool> GitStagedExpandedState => gitStagedExpanded;
    internal State<bool> GitChangesExpandedState => gitChangesExpanded;
    internal State<bool> GitCommitsExpandedState => gitCommitsExpanded;
    internal State<bool> GitUnsavedExpandedState => gitUnsavedExpanded;
    internal State<bool> GitCommitsLoadedState => gitCommitsLoaded;
    internal State<bool> HasMoreRecentCommitsState => hasMoreRecentCommits;
    internal State<bool> IsLoadingMoreRecentCommitsState => isLoadingMoreRecentCommits;
    internal State<int> ScmStagedVisibleLimitState => scmStagedVisibleLimit;
    internal State<int> ScmChangesVisibleLimitState => scmChangesVisibleLimit;
    internal ScrollController ScmSidebarScrollController => scmSidebarScrollController;
    internal Ref<Element> ScmCommitInputRef => scmCommitInputRef;
    internal State<int> RecentCommitExpansionRevisionState => recentCommitExpansionRevision;
    internal State<bool> GitDiffHideUnchangedRegionsState => gitDiffHideUnchangedRegions;
    internal State<int> GitDiffCurrentHunkIndexState => gitDiffCurrentHunkIndex;
    internal State<string?> GitDiffModifiedDraftState => gitDiffModifiedDraft;
    internal State<bool> GitDiffDirtyState => gitDiffDirty;
    internal State<bool> GitScmTreeViewState => gitScmTreeView;
    internal State<int> GitScmTreeRevisionState => gitScmTreeRevision;
    internal State<int> GitScmSelectionRevisionState => gitScmSelectionRevision;

    // ---- Public reflection-free properties ----

    public GitRepositorySnapshot GitStatus => gitStatus.Peek();

    public IReadOnlyList<GitRepositorySnapshot> GitRepositories => gitRepositories.Peek();

    public string? ActiveGitRepositoryRoot => activeGitRepositoryRoot.Peek();

    public bool IsGitScmTreeView => gitScmTreeView.Peek();

    public int SelectedStagedGitPathCount => selectedStagedPaths.Count;

    public int SelectedWorkingGitPathCount => selectedWorkingPaths.Count;

    public GitDiffSnapshot? ActiveGitDiff => gitDiff.Peek();

    public bool GitDiffHideUnchangedRegions => gitDiffHideUnchangedRegions.Peek();

    public int GitDiffCurrentHunkIndex => gitDiffCurrentHunkIndex.Peek();

    public bool IsGitDiffDirty => gitDiffDirty.Peek();

    public string? GitDiffModifiedDraft => gitDiffModifiedDraft.Peek();

    public IReadOnlyList<GitCommitSummary> RecentGitCommits => recentGitCommits.Peek();

    public bool HasMoreRecentCommits => hasMoreRecentCommits.Peek();

    public bool IsLoadingMoreRecentCommits => isLoadingMoreRecentCommits.Peek();

    public string GitCommitMessage => gitCommitMessage.Peek();

    public bool IsGitBusy => gitBusy.Peek();

    public string? GitFeedbackMessage => gitFeedback.Peek()?.Message;

    /// <summary>
    /// Injects a custom <see cref="IGitRepositoryService"/> (e.g. for deterministic tests or host composition).
    /// When not called, the production <see cref="GitRepositoryService"/> is lazily created on first use.
    /// </summary>
    public void ConfigureGitService(IGitRepositoryService gitService)
    {
        ArgumentNullException.ThrowIfNull(gitService);
        lock (sourceControlSync)
        {
            gitServiceOverride = gitService;
        }
    }

    public void CloseGitDiff() => RunSourceControlUiMutation(() =>
    {
        if (gitDiff.Peek() is not null)
            gitDiff.Value = null;
        ResetGitDiffDraftStateOnUi();
    });

    public void ToggleGitDiffHideUnchangedRegionsOnUi() => RunSourceControlUiMutation(() =>
    {
        gitDiffHideUnchangedRegions.Value = !gitDiffHideUnchangedRegions.Peek();
    });

    public void SetGitDiffCurrentHunkIndexOnUi(int hunkIndex) => RunSourceControlUiMutation(() =>
    {
        int clamped = Math.Max(0, hunkIndex);
        if (gitDiffCurrentHunkIndex.Peek() != clamped)
            gitDiffCurrentHunkIndex.Value = clamped;
    });

    internal void NavigateGitDiffHunkOnUi(string signature, int delta, IReadOnlyList<DiffChangeHunk> hunks)
    {
        NavigateDiffHunkOnUi(signature, delta, hunks);
        if (hunks.Count > 0)
        {
            int nextIdx = GetActiveDiffHunkIndexOnUi(signature, hunks.Count);
            if (nextIdx >= 0 && gitDiffCurrentHunkIndex.Peek() != nextIdx)
                gitDiffCurrentHunkIndex.Value = nextIdx;
        }
    }

    public void OnGitDiffModifiedTextChangedOnUi(string text) => RunSourceControlUiMutation(() =>
    {
        if (gitDiff.Peek() is not { } currentDiff ||
            currentDiff.IsReadOnly ||
            currentDiff.IsBinary ||
            currentDiff.Kind != GitDiffKind.WorkingTree)
        {
            return;
        }

        var nextText = text ?? string.Empty;
        if (string.Equals(currentDiff.RightText, nextText, StringComparison.Ordinal) &&
            gitDiffDirty.Peek() &&
            string.Equals(gitDiffModifiedDraft.Peek(), nextText, StringComparison.Ordinal))
        {
            return;
        }

        gitDiffModifiedDraft.Value = nextText;
        gitDiff.Value = currentDiff with { RightText = nextText };
        if (!gitDiffDirty.Peek())
            gitDiffDirty.Value = true;
    });

    private void ResetGitDiffDraftStateOnUi(int nextHunkIndex = 0)
    {
        if (gitDiffDirty.Peek())
            gitDiffDirty.Value = false;
        if (gitDiffModifiedDraft.Peek() is not null)
            gitDiffModifiedDraft.Value = null;
        int clamped = Math.Max(0, nextHunkIndex);
        if (gitDiffCurrentHunkIndex.Peek() != clamped)
            gitDiffCurrentHunkIndex.Value = clamped;
    }

    // ---- Wave 5 lifecycle & UI integration hooks ----

    internal void InitializeSourceControl()
    {
        if (Interlocked.Exchange(ref sourceControlInitialized, 1) != 0)
            return;

        _ = GetGitService();
        EnsureSourceControlCts();
        if (!gitScmTreeViewExplicitlySet)
        {
            var defaultMode = ConfigurationSnapshot.Get<string>("scm.defaultViewMode", fallback: "list");
            if (string.Equals(defaultMode?.Trim(), "tree", StringComparison.OrdinalIgnoreCase))
                gitScmTreeView.Value = true;
        }
        WindowScope.RegisterCleanup(DetachSourceControlOnTeardown, "source_control");
        // Initial Git repository discovery is triggered from StartLanguageServicesOnMount() once
        // uiDispatcher is attached, avoiding both a duplicate pre-mount git spawn and pre-attach races.
    }

    internal void DetachSourceControlOnTeardown()
    {
        if (Interlocked.Exchange(ref sourceControlDetached, 1) != 0)
            return;

        CancellationTokenSource? ctsToDispose;
        lock (sourceControlSync)
        {
            ctsToDispose = sourceControlCts;
            sourceControlCts = null;
        }

        if (ctsToDispose is not null)
        {
            try { ctsToDispose.Cancel(); } catch { }
            try { ctsToDispose.Dispose(); } catch { }
        }

        DetachGitProOnTeardown();
    }

    internal void OnSourceControlWorkspaceChanged()
    {
        if (Volatile.Read(ref sourceControlDetached) != 0)
            return;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        RotateSourceControlCts();
        Interlocked.Increment(ref gitStatusRequestSequence);
        Interlocked.Increment(ref gitDiffRequestSequence);
        Interlocked.Increment(ref gitCommitsRequestSequence);

        lock (sourceControlSync)
        {
            sourceControlWorkspaceSwitchedFromFolder = folder.Peek();
        }

        var available = GetGitService().IsGitAvailable;
        RunSourceControlUiMutation(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            gitStatus.Value = GitRepositorySnapshot.NotARepository(isGitAvailable: available);
            gitRepositories.Value = Array.Empty<GitRepositorySnapshot>();
            activeGitRepositoryRoot.Value = null;
            gitDiff.Value = null;
            ResetGitDiffDraftStateOnUi();
            recentGitCommits.Value = Array.Empty<GitCommitSummary>();
            gitCommitsLoaded.Value = false;
            hasMoreRecentCommits.Value = false;
            isLoadingMoreRecentCommits.Value = false;
            recentCommitsLoadedRepoKey = null;
            scmStagedVisibleLimit.Value = ScmFileSectionPageSize;
            scmChangesVisibleLimit.Value = ScmFileSectionPageSize;
            ResetRecentCommitExpansionStateOnUi();
            gitFeedback.Value = null;
            gitPendingDiscard.Value = null;
            gitBusy.Value = false;
            collapsedScmFolders.Clear();
            ClearScmSelectionInternalOnUi(stagedOnly: null);
            OnGitProWorkspaceChangedOnUi();
        });

        if (uiDispatcher.IsAlive && WindowScope.IsActive)
        {
            DispatchBackgroundUiWork(
                GitRepositoryService.DiagnosticCategory,
                "scm.workspace_refresh",
                _ => RefreshGitStatusSafeBackgroundAsync(capturedEpoch),
                epoch: capturedEpoch);
        }
    }

    internal void NotifySourceControlDocumentSaved()
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        if (Interlocked.Exchange(ref gitSaveRefreshQueued, 1) != 0)
            return;

        var capturedEpoch = WorkspaceEpoch;
        Tasks.Track(
            GitRepositoryService.DiagnosticCategory,
            "scm.save_refresh",
            RunCoalescedSaveRefreshAsync(capturedEpoch),
            capturedEpoch);
    }

    internal void RenderSourceControlSidebarOnUi(NodeList heading, NodeList body) =>
        SourceControlView.RenderSidebar(this, heading, body);

    internal Node BuildSourceControlSidebarContentOnUi(NodeList body) =>
        SourceControlView.BuildSidebarContent(this, body);

    internal double GetCurrentSidebarWidthPxOnUi()
    {
        double widthPx = DefaultSidebarWidthPx;
        QuerySidebarWidthPxOnUi(ref widthPx);
        return widthPx;
    }

    internal Node BuildStatusBarGitBranchButton() =>
        new Fragment
        {
            Children =
            [
                new StatusBarGitBranchButton(this),
                BuildStatusBarGitBlameOnUi(),
            ],
        };

    internal Node? BuildGitDiffViewOnUi() =>
        SourceControlView.BuildDiffView(this);

    // ---- Core async Source Control operations ----

    /// <summary>
    /// Discovers the Git repository root for the active workspace folder and refreshes <see cref="GitStatus"/>.
    /// Protects against stale results across workspace switches using <see cref="WorkspaceEpoch"/> and monotonic
    /// request sequencing. Non-Git directories safely resolve to <see cref="GitRepositorySnapshot.NotARepository"/>.
    /// </summary>
    public async Task<GitRepositorySnapshot> RefreshGitStatusAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var service = GetGitService();
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return gitStatus.Peek();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var requestSeq = Interlocked.Increment(ref gitStatusRequestSequence);

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        GitRepositorySnapshot snapshot;
        IReadOnlyList<GitRepositorySnapshot>? discoveredSnapshots = null;
        if (!CurrentGitEnabled)
        {
            snapshot = GitRepositorySnapshot.NotARepository(
                isGitAvailable: false,
                L("scmOp.gitDisabled"));
            discoveredSnapshots = Array.Empty<GitRepositorySnapshot>();
        }
        else if (!service.IsGitAvailable)
        {
            snapshot = GitRepositorySnapshot.GitUnavailable(L("scmOp.gitMissing"));
            discoveredSnapshots = Array.Empty<GitRepositorySnapshot>();
        }
        else
        {
            var probePath = ResolveSourceControlWorkspacePath();
            if (string.IsNullOrWhiteSpace(probePath))
            {
                snapshot = GitRepositorySnapshot.NotARepository(isGitAvailable: true);
                discoveredSnapshots = Array.Empty<GitRepositorySnapshot>();
            }
            else
            {
                try
                {
                    var repoRoots = await service.DiscoverRepositoriesAsync(probePath, CurrentGitRepositoryScanMaxDepth, token)
                        .ConfigureAwait(false);
                    if (repoRoots.Count == 0)
                    {
                        snapshot = GitRepositorySnapshot.NotARepository(isGitAvailable: true);
                        discoveredSnapshots = Array.Empty<GitRepositorySnapshot>();
                    }
                    else if (repoRoots.Count == 1)
                    {
                        var single = await service.GetStatusAsync(repoRoots[0], token).ConfigureAwait(false);
                        snapshot = single;
                        discoveredSnapshots = single.IsRepository ? [single] : Array.Empty<GitRepositorySnapshot>();
                    }
                    else
                    {
                        var snapshots = new List<GitRepositorySnapshot>(repoRoots.Count);
                        for (int i = 0; i < repoRoots.Count; i++)
                        {
                            var repoSnap = await service.GetStatusAsync(repoRoots[i], token).ConfigureAwait(false);
                            if (repoSnap.IsRepository)
                                snapshots.Add(repoSnap);
                        }

                        if (snapshots.Count == 0)
                        {
                            snapshot = GitRepositorySnapshot.NotARepository(isGitAvailable: true);
                            discoveredSnapshots = Array.Empty<GitRepositorySnapshot>();
                        }
                        else
                        {
                            discoveredSnapshots = snapshots;
                            snapshot = SelectPreferredRepositorySnapshot(snapshots);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return gitStatus.Peek();
                }
                catch (Exception ex)
                {
                    Diagnostics.RecordException(
                        GitRepositoryService.DiagnosticCategory,
                        "scm.refresh_failed",
                        ex,
                        WindowId.Value,
                        capturedEpoch);
                    snapshot = GitRepositorySnapshot.NotARepository(isGitAvailable: service.IsGitAvailable, ex.Message);
                    discoveredSnapshots = Array.Empty<GitRepositorySnapshot>();
                }
            }
        }

        if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
        {
            Diagnostics.RecordEvent(
                GitRepositoryService.DiagnosticCategory,
                "scm.refresh_dropped_stale_workspace",
                AwA.Code.Core.Foundation.DiagnosticSeverity.Debug,
                WindowId.Value,
                capturedEpoch);
            return gitStatus.Peek();
        }

        await TryApplyGitStatusSnapshotOnUiAsync(snapshot, capturedWorkspaceId, capturedEpoch, requestSeq, ct, discoveredSnapshots)
            .ConfigureAwait(false);

        return IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch) ? snapshot : gitStatus.Peek();
    }

    /// <summary>
    /// Opens read-only Working Tree diff: Left = Git Index snapshot (<c>:0:&lt;path&gt;</c>), Right = Disk working tree file.
    /// If the target file currently has unsaved changes in an open editor buffer, sets
    /// <see cref="GitDiffSnapshot.HasUnsavedBufferWarning"/> = <c>true</c> with an explicit "尚未保存" warning
    /// and never writes the dirty memory buffer to disk or index.
    /// </summary>
    public async Task<GitDiffSnapshot?> OpenGitWorkingTreeDiffAsync(string relativePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ct.ThrowIfCancellationRequested();

        var service = GetGitService();
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return null;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var diffSeq = Interlocked.Increment(ref gitDiffRequestSequence);

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepoDiff"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return null;
        }

        if (!TryResolveRepoRelativePath(repoRoot, relativePath, out var normalizedRelative, out var fullPath, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("scmOp.invalidPath"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return null;
        }

        // If the file is an unresolved merge conflict, present the dedicated read-only conflict comparison.
        var existingConflict = FindConflictEntry(gitStatus.Peek(), normalizedRelative);
        if (existingConflict is not null)
            return await OpenGitConflictDiffCoreAsync(service, repoRoot, normalizedRelative, fullPath, existingConflict.Conflict, capturedWorkspaceId, capturedEpoch, diffSeq, token, ct).ConfigureAwait(false);

        var indexBlob = await service.ReadIndexFileAsync(repoRoot, normalizedRelative, token).ConfigureAwait(false);
        var diskBlob = await ReadWorkingTreeFileForDiffAsync(fullPath, token).ConfigureAwait(false);
        var dirtyPaths = await FindDirtyOpenPathsOnUiAsync(repoRoot, [normalizedRelative], ct).ConfigureAwait(false);
        bool hasUnsavedMemoryChanges = dirtyPaths.Count > 0;

        var fileName = Path.GetFileName(fullPath);
        var leftLabel = indexBlob.Exists ? L("scmOp.diffIndex") : L("scmOp.diffIndexUntracked");
        var rightLabel = !diskBlob.Exists
            ? L("scmOp.diffWorktreeDeleted")
            : hasUnsavedMemoryChanges
                ? L("scmOp.diffWorktreeUnsaved")
                : L("scmOp.diffWorktree");

        string? warningMessage = null;
        if (hasUnsavedMemoryChanges)
        {
            warningMessage = L("scmOp.diffUnsavedWarning", fileName);
        }
        else if (!string.IsNullOrWhiteSpace(indexBlob.ErrorMessage))
        {
            warningMessage = indexBlob.ErrorMessage;
        }
        else if (!string.IsNullOrWhiteSpace(diskBlob.ErrorMessage))
        {
            warningMessage = diskBlob.ErrorMessage;
        }

        bool isBinary = indexBlob.IsBinary || diskBlob.IsBinary;
        bool isReadOnly = isBinary || hasUnsavedMemoryChanges || !diskBlob.Exists;

        var snapshot = new GitDiffSnapshot(
            Kind: GitDiffKind.WorkingTree,
            RepositoryRoot: repoRoot,
            RelativePath: normalizedRelative,
            FullPath: fullPath,
            LanguageId: EditorTab.LanguageFor(fullPath),
            Title: L("scmOp.diffTitleIndexWorktree", fileName),
            LeftLabel: leftLabel,
            RightLabel: rightLabel,
            LeftText: indexBlob.IsBinary ? string.Empty : indexBlob.Text,
            RightText: diskBlob.IsBinary ? string.Empty : diskBlob.Text,
            IsReadOnly: isReadOnly,
            IsBinary: isBinary,
            HasUnsavedBufferWarning: hasUnsavedMemoryChanges,
            WarningMessage: warningMessage);

        return await CommitGitDiffOnUiAsync(snapshot, capturedWorkspaceId, capturedEpoch, diffSeq, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens read-only Staged diff: Left = <c>HEAD</c> blob (empty string before initial commit / for newly added files),
    /// Right = Git Index snapshot (<c>:0:&lt;path&gt;</c>).
    /// </summary>
    public async Task<GitDiffSnapshot?> OpenGitStagedDiffAsync(string relativePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ct.ThrowIfCancellationRequested();

        var service = GetGitService();
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return null;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var diffSeq = Interlocked.Increment(ref gitDiffRequestSequence);

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepoStagedDiff"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return null;
        }

        if (!TryResolveRepoRelativePath(repoRoot, relativePath, out var normalizedRelative, out var fullPath, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("scmOp.invalidPath"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return null;
        }

        // For staged renames, read HEAD from the original path so rename diffs show real edits instead of whole-file additions.
        var stagedEntry = FindStagedEntry(gitStatus.Peek(), normalizedRelative);
        var headLookupPath = !string.IsNullOrWhiteSpace(stagedEntry?.OriginalRelativePath)
            ? stagedEntry.OriginalRelativePath
            : normalizedRelative;

        var headBlob = await service.ReadHeadFileAsync(repoRoot, headLookupPath, token).ConfigureAwait(false);
        var indexBlob = await service.ReadIndexFileAsync(repoRoot, normalizedRelative, token).ConfigureAwait(false);

        var fileName = Path.GetFileName(fullPath);
        var leftLabel = headBlob.Exists
            ? (!string.IsNullOrWhiteSpace(stagedEntry?.OriginalRelativePath) ? $"HEAD ({stagedEntry.OriginalRelativePath})" : "HEAD")
            : L("scmOp.diffHeadEmpty");
        var rightLabel = indexBlob.Exists ? L("scmOp.diffIndex") : L("scmOp.diffIndexDeleted");

        string? warningMessage = !string.IsNullOrWhiteSpace(headBlob.ErrorMessage)
            ? headBlob.ErrorMessage
            : !string.IsNullOrWhiteSpace(indexBlob.ErrorMessage)
                ? indexBlob.ErrorMessage
                : null;

        var snapshot = new GitDiffSnapshot(
            Kind: GitDiffKind.Staged,
            RepositoryRoot: repoRoot,
            RelativePath: normalizedRelative,
            FullPath: fullPath,
            LanguageId: EditorTab.LanguageFor(fullPath),
            Title: L("scmOp.diffTitleHeadIndex", fileName),
            LeftLabel: leftLabel,
            RightLabel: rightLabel,
            LeftText: headBlob.IsBinary ? string.Empty : headBlob.Text,
            RightText: indexBlob.IsBinary ? string.Empty : indexBlob.Text,
            IsReadOnly: true,
            IsBinary: headBlob.IsBinary || indexBlob.IsBinary,
            HasUnsavedBufferWarning: false,
            WarningMessage: warningMessage);

        return await CommitGitDiffOnUiAsync(snapshot, capturedWorkspaceId, capturedEpoch, diffSeq, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens read-only Merge Conflict diff inspecting Git index stages 1 (Base), 2 (Ours), and 3 (Theirs).
    /// Never marks the conflict as resolved.
    /// </summary>
    public async Task<GitDiffSnapshot?> OpenGitConflictDiffAsync(string relativePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ct.ThrowIfCancellationRequested();

        var service = GetGitService();
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return null;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var diffSeq = Interlocked.Increment(ref gitDiffRequestSequence);

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
            return null;

        if (!TryResolveRepoRelativePath(repoRoot, relativePath, out var normalizedRelative, out var fullPath, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("scmOp.invalidPath"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return null;
        }

        var conflictEntry = FindConflictEntry(gitStatus.Peek(), normalizedRelative);
        return await OpenGitConflictDiffCoreAsync(
            service,
            repoRoot,
            normalizedRelative,
            fullPath,
            conflictEntry?.Conflict,
            capturedWorkspaceId,
            capturedEpoch,
            diffSeq,
            token,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stages the confirmed on-disk versions of <paramref name="relativePaths"/>.
    /// Never silently saves or writes dirty in-memory buffers to disk or index; returns
    /// <see cref="GitScmOperationResult.HasUnsavedDirtyWarning"/> = <c>true</c> when any target file is dirty in memory.
    /// </summary>
    public async Task<GitScmOperationResult> StageGitFilesAsync(
        IReadOnlyList<string> relativePaths,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);
        ct.ThrowIfCancellationRequested();

        var service = GetGitService();
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        if (relativePaths.Count == 0)
            return new GitScmOperationResult(false, L("scmOp.noFiles"), gitStatus.Peek());

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            var notRepo = GitRepositorySnapshot.NotARepository(service.IsGitAvailable);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepo"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, L("scmOp.notRepo"), notRepo);
        }

        if (!TryNormalizeRelativePathList(repoRoot, relativePaths, out var normalizedPaths, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("scmOp.invalidPath"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, pathError ?? L("scmOp.invalidPath"), gitStatus.Peek());
        }

        // Refuse to mark unresolved merge conflicts as resolved via staging.
        var currentSnap = gitStatus.Peek();
        var conflictPaths = FindMatchingConflicts(currentSnap, normalizedPaths);
        if (conflictPaths.Count > 0)
        {
            var conflictMsg = L("scmOp.conflictsBlockStage", string.Join("、", conflictPaths));
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, conflictMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, conflictMsg, currentSnap);
        }

        var dirtyPaths = await FindDirtyOpenPathsOnUiAsync(repoRoot, normalizedPaths, ct).ConfigureAwait(false);
        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var result = await service.StageAsync(repoRoot, normalizedPaths, token).ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? gitStatus.Peek();
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.stageFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(
                    Succeeded: false,
                    Message: err,
                    Snapshot: updated,
                    HasUnsavedDirtyWarning: dirtyPaths.Count > 0,
                    DirtyRelativePaths: dirtyPaths.Count > 0 ? dirtyPaths : null);
            }

            if (dirtyPaths.Count > 0)
            {
                var warn = L("scmOp.stagedDiskOnly", string.Join("、", dirtyPaths));
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, warn, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(
                    Succeeded: true,
                    Message: warn,
                    Snapshot: updated,
                    HasUnsavedDirtyWarning: true,
                    DirtyRelativePaths: dirtyPaths);
            }

            await SetGitFeedbackOnUiAsync(null, null, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(Succeeded: true, Message: null, Snapshot: updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stages all working-tree and untracked disk changes in the repository.
    /// Never writes dirty in-memory buffers to disk; reports <see cref="GitScmOperationResult.HasUnsavedDirtyWarning"/>
    /// if any open repository document is dirty in memory, and refuses to silently resolve merge conflicts.
    /// </summary>
    public async Task<GitScmOperationResult> StageAllGitChangesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var service = GetGitService();
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            var notRepo = GitRepositorySnapshot.NotARepository(service.IsGitAvailable);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepo"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, L("scmOp.notRepo"), notRepo);
        }

        // Check real current status so unresolved merge conflicts are never silently marked resolved by `git add -A`.
        var beforeStatus = await service.GetStatusAsync(repoRoot, token).ConfigureAwait(false);
        if (beforeStatus.HasConflicts)
        {
            var seq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(beforeStatus, capturedWorkspaceId, capturedEpoch, seq, ct).ConfigureAwait(false);
            var conflictMsg = L("scmOp.conflictsBlockStageAll");
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, conflictMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, conflictMsg, beforeStatus);
        }

        var dirtyPaths = await FindAllDirtyOpenRepoPathsOnUiAsync(repoRoot, ct).ConfigureAwait(false);
        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var result = await service.StageAllAsync(repoRoot, token).ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? gitStatus.Peek();
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.stageAllFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(
                    Succeeded: false,
                    Message: err,
                    Snapshot: updated,
                    HasUnsavedDirtyWarning: dirtyPaths.Count > 0,
                    DirtyRelativePaths: dirtyPaths.Count > 0 ? dirtyPaths : null);
            }

            if (dirtyPaths.Count > 0)
            {
                var warn = L("scmOp.stagedAllDiskOnly", string.Join("、", dirtyPaths));
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, warn, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(
                    Succeeded: true,
                    Message: warn,
                    Snapshot: updated,
                    HasUnsavedDirtyWarning: true,
                    DirtyRelativePaths: dirtyPaths);
            }

            await SetGitFeedbackOnUiAsync(null, null, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(Succeeded: true, Message: null, Snapshot: updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Unstages <paramref name="relativePaths"/> from the Git index only; never touches working tree files or in-memory edits.
    /// </summary>
    public async Task<GitScmOperationResult> UnstageGitFilesAsync(
        IReadOnlyList<string> relativePaths,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);
        ct.ThrowIfCancellationRequested();

        var service = GetGitService();
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        if (relativePaths.Count == 0)
            return new GitScmOperationResult(false, L("scmOp.noFilesUnstage"), gitStatus.Peek());

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            var notRepo = GitRepositorySnapshot.NotARepository(service.IsGitAvailable);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepo"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, L("scmOp.notRepo"), notRepo);
        }

        if (!TryNormalizeRelativePathList(repoRoot, relativePaths, out var normalizedPaths, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("scmOp.invalidPath"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, pathError ?? L("scmOp.invalidPath"), gitStatus.Peek());
        }

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var result = await service.UnstageAsync(repoRoot, normalizedPaths, token).ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? gitStatus.Peek();
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.unstageFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, err, updated);
            }

            await SetGitFeedbackOnUiAsync(null, null, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(true, null, updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Unstages all staged entries from the Git index only; never touches working tree files or in-memory edits.
    /// </summary>
    public async Task<GitScmOperationResult> UnstageAllGitChangesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var service = GetGitService();
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            var notRepo = GitRepositorySnapshot.NotARepository(service.IsGitAvailable);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepo"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, L("scmOp.notRepo"), notRepo);
        }

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var result = await service.UnstageAllAsync(repoRoot, token).ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? gitStatus.Peek();
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.unstageAllFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, err, updated);
            }

            await SetGitFeedbackOnUiAsync(null, null, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(true, null, updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Discards working tree changes for <paramref name="relativePaths"/> back to the Git index snapshot.
    /// Enforces two strict safety guardrails:
    /// 1) <paramref name="confirmDiscard"/> MUST be <c>true</c>;
    /// 2) None of the target files may have unsaved dirty in-memory buffers or pending saves.
    /// After a confirmed discard succeeds, reloads any open clean editor sessions for the restored paths.
    /// </summary>
    public async Task<GitScmOperationResult> DiscardGitWorkingTreeChangesAsync(
        IReadOnlyList<string> relativePaths,
        bool confirmDiscard = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);
        ct.ThrowIfCancellationRequested();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        if (relativePaths.Count == 0)
            return new GitScmOperationResult(false, L("scmOp.noFilesDiscard"), gitStatus.Peek());

        if (!confirmDiscard)
        {
            var confirmMsg = L("scmOp.discardConfirm");
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, confirmMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(
                Succeeded: false,
                Message: confirmMsg,
                Snapshot: gitStatus.Peek(),
                RequiresConfirmation: true);
        }

        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            var notRepo = GitRepositorySnapshot.NotARepository(service.IsGitAvailable);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepo"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, L("scmOp.notRepo"), notRepo);
        }

        if (!TryNormalizeRelativePathList(repoRoot, relativePaths, out var normalizedPaths, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("scmOp.invalidPath"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, pathError ?? L("scmOp.invalidPath"), gitStatus.Peek());
        }

        var dirtyPaths = await FindDirtyOrSavingOpenPathsOnUiAsync(repoRoot, normalizedPaths, ct).ConfigureAwait(false);
        if (dirtyPaths.Count > 0)
        {
            var dirtyMsg = L("scmOp.discardProtectedDirty", string.Join("、", dirtyPaths));
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, dirtyMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(
                Succeeded: false,
                Message: dirtyMsg,
                Snapshot: gitStatus.Peek(),
                HasUnsavedDirtyWarning: true,
                DirtyRelativePaths: dirtyPaths);
        }

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var result = await service.DiscardWorkingTreeChangesAsync(repoRoot, normalizedPaths, token).ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? gitStatus.Peek();
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.discardFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, err, updated);
            }

            await ReloadCleanOpenSessionsAfterDiscardAsync(repoRoot, normalizedPaths, capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);

            await CloseStaleGitDiffIfMatchingOnUiAsync(GitDiffKind.WorkingTree, normalizedPaths, capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);

            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Info, L("scmOp.discardDone"), capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);
            return new GitScmOperationResult(true, L("scmOp.discardDone"), updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes a single untracked file after explicit confirmation and dirty-buffer verification.
    /// </summary>
    public async Task<GitScmOperationResult> DeleteUntrackedGitFileAsync(
        string relativePath,
        bool confirmDelete = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ct.ThrowIfCancellationRequested();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        if (!confirmDelete)
        {
            var confirmMsg = L("scmOp.deleteNeedsConfirm");
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, confirmMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, confirmMsg, gitStatus.Peek(), RequiresConfirmation: true);
        }

        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            var notRepo = GitRepositorySnapshot.NotARepository(service.IsGitAvailable);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepo"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, L("scmOp.notRepo"), notRepo);
        }

        if (!TryResolveRepoRelativePath(repoRoot, relativePath, out var normalizedRelative, out _, out var pathError))
        {
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("scmOp.invalidPath"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, pathError ?? L("scmOp.invalidPath"), gitStatus.Peek());
        }

        var dirtyPaths = await FindDirtyOrSavingOpenPathsOnUiAsync(repoRoot, [normalizedRelative], ct).ConfigureAwait(false);
        if (dirtyPaths.Count > 0)
        {
            var dirtyMsg = L("scmOp.deleteProtectedDirty", normalizedRelative);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, dirtyMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, dirtyMsg, gitStatus.Peek(), HasUnsavedDirtyWarning: true, DirtyRelativePaths: dirtyPaths);
        }

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var result = await service.DeleteUntrackedFileAsync(repoRoot, normalizedRelative, token).ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? gitStatus.Peek();
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.deleteFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, err, updated);
            }

            await CloseStaleGitDiffIfMatchingOnUiAsync(GitDiffKind.WorkingTree, [normalizedRelative], capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Info, L("scmOp.deleteDone", normalizedRelative), capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);
            return new GitScmOperationResult(true, L("scmOp.deleteDone", normalizedRelative), updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Commits currently staged changes after validating non-empty commit message, absence of merge conflicts,
    /// and presence of real staged changes. Re-queries real repository state after commit rather than optimistically clearing lists.
    /// </summary>
    public async Task<GitScmOperationResult> CommitGitChangesAsync(string message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        if (string.IsNullOrWhiteSpace(message))
        {
            var emptyMsg = L("scmOp.commitEmpty");
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, emptyMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, emptyMsg, gitStatus.Peek());
        }

        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            var notRepo = GitRepositorySnapshot.NotARepository(service.IsGitAvailable);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepo"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, L("scmOp.notRepo"), notRepo);
        }

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var before = await service.GetStatusAsync(repoRoot, token).ConfigureAwait(false);
            var beforeSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(before, capturedWorkspaceId, capturedEpoch, beforeSeq, ct).ConfigureAwait(false);

            if (!before.IsGitAvailable || !before.IsRepository)
            {
                var notRepoMsg = before.ErrorMessage ?? L("scmOp.notRepo");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, notRepoMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, notRepoMsg, before);
            }

            if (before.HasConflicts)
            {
                var conflictMsg = L("scmOp.commitConflicts");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, conflictMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, conflictMsg, before);
            }

            if (before.StagedChanges.Count == 0)
            {
                var noStagedMsg = L("scmOp.commitNoStaged");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, noStagedMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, noStagedMsg, before);
            }

            var result = await service.CommitAsync(repoRoot, message, token).ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? await service.GetStatusAsync(repoRoot, token).ConfigureAwait(false);
            var afterSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, afterSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.commitFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, err, updated);
            }

            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                    return;

                gitCommitMessage.Value = "";
                if (gitDiff.Peek()?.Kind == GitDiffKind.Staged)
                    gitDiff.Value = null;
                gitFeedback.Value = null;
                ShowNotificationOnUi(NotificationSeverity.Info, L("scmOp.commitSucceeded"), source: "Git");
            }, ct).ConfigureAwait(false);

            // Re-query commit history from Git so the sidebar history reflects the real new commit.
            _ = await LoadRecentGitCommitsAsync(DefaultRecentCommitLimit, ct).ConfigureAwait(false);
            return new GitScmOperationResult(true, L("scmOp.commitSucceeded"), updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Queries recent commits from the active Git repository for the collapsible "最近提交" sidebar section.
    /// Requests <c>maxCount + 1</c> commits to accurately determine whether additional pages exist.
    /// </summary>
    public async Task<IReadOnlyList<GitCommitSummary>> LoadRecentGitCommitsAsync(
        int maxCount = DefaultRecentCommitLimit,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (maxCount <= 0)
            return Array.Empty<GitCommitSummary>();

        var service = GetGitService();
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return recentGitCommits.Peek();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var reqSeq = Interlocked.Increment(ref gitCommitsRequestSequence);

        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        IReadOnlyList<GitCommitSummary> commits;
        bool hasMore = false;
        string? loadedRepoKey = null;
        if (!service.IsGitAvailable)
        {
            commits = Array.Empty<GitCommitSummary>();
        }
        else
        {
            var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                commits = Array.Empty<GitCommitSummary>();
            }
            else
            {
                loadedRepoKey = NormalizeRealPathKey(repoRoot);
                try
                {
                    int fetchCount = maxCount == int.MaxValue ? int.MaxValue : maxCount + 1;
                    var rawCommits = await service.GetRecentCommitsAsync(repoRoot, fetchCount, skip: 0, token).ConfigureAwait(false);
                    if (rawCommits.Count > maxCount)
                    {
                        hasMore = true;
                        var page = new GitCommitSummary[maxCount];
                        for (int i = 0; i < maxCount; i++)
                            page[i] = rawCommits[i];
                        commits = page;
                    }
                    else
                    {
                        commits = rawCommits;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return recentGitCommits.Peek();
                }
                catch (Exception ex)
                {
                    Diagnostics.RecordException(
                        GitRepositoryService.DiagnosticCategory,
                        "scm.commits_failed",
                        ex,
                        WindowId.Value,
                        capturedEpoch);
                    commits = Array.Empty<GitCommitSummary>();
                }
            }
        }

        if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
            return recentGitCommits.Peek();

        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;
            if (reqSeq < Volatile.Read(ref gitCommitsRequestSequence))
                return;

            recentGitCommits.Value = commits;
            gitCommitsLoaded.Value = true;
            hasMoreRecentCommits.Value = hasMore;
            isLoadingMoreRecentCommits.Value = false;
            recentCommitsLoadedRepoKey = loadedRepoKey;
            PruneRecentCommitExpansionStateOnUi(commits);
        }, ct).ConfigureAwait(false);

        return commits;
    }

    /// <summary>
    /// Incrementally loads the next page of recent commits for the active Git repository and appends
    /// deduplicated entries to <see cref="RecentGitCommits"/>. Protected against re-entrancy, stale
    /// refreshes, and repository/workspace switches.
    /// </summary>
    public async Task<IReadOnlyList<GitCommitSummary>> LoadMoreRecentGitCommitsAsync(
        int pageSize = DefaultRecentCommitLimit,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (pageSize <= 0 || Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return Array.Empty<GitCommitSummary>();

        if (!gitCommitsLoaded.Peek() || !hasMoreRecentCommits.Peek())
            return Array.Empty<GitCommitSummary>();

        if (Interlocked.CompareExchange(ref loadMoreRecentCommitsInFlight, 1, 0) != 0)
            return Array.Empty<GitCommitSummary>();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var expectedReqSeq = Volatile.Read(ref gitCommitsRequestSequence);

        try
        {
            var service = GetGitService();
            if (!service.IsGitAvailable)
                return Array.Empty<GitCommitSummary>();

            int skip = recentGitCommits.Peek().Count;
            var expectedRepoKey = recentCommitsLoadedRepoKey;

            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                    return;
                if (Volatile.Read(ref gitCommitsRequestSequence) != expectedReqSeq)
                    return;
                isLoadingMoreRecentCommits.Value = true;
            }, ct).ConfigureAwait(false);

            using var linked = CreateLinkedSourceControlTokenSource(ct);
            var token = linked.Token;

            var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(repoRoot))
                return Array.Empty<GitCommitSummary>();

            var currentRepoKey = NormalizeRealPathKey(repoRoot);
            if (expectedRepoKey is not null && !string.Equals(expectedRepoKey, currentRepoKey, StringComparison.Ordinal))
                return Array.Empty<GitCommitSummary>();

            IReadOnlyList<GitCommitSummary> rawPage;
            try
            {
                int fetchCount = pageSize == int.MaxValue ? int.MaxValue : pageSize + 1;
                rawPage = await service.GetRecentCommitsAsync(repoRoot, fetchCount, skip, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return Array.Empty<GitCommitSummary>();
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    GitRepositoryService.DiagnosticCategory,
                    "scm.commits_load_more_failed",
                    ex,
                    WindowId.Value,
                    capturedEpoch);
                return Array.Empty<GitCommitSummary>();
            }

            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch) ||
                Volatile.Read(ref gitCommitsRequestSequence) != expectedReqSeq)
            {
                return Array.Empty<GitCommitSummary>();
            }

            bool hasMore = rawPage.Count > pageSize;
            int take = Math.Min(rawPage.Count, pageSize);
            List<GitCommitSummary> appended = [with(capacity: take)];

            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                    return;
                if (Volatile.Read(ref gitCommitsRequestSequence) != expectedReqSeq)
                    return;
                if (recentCommitsLoadedRepoKey is not null &&
                    !string.Equals(recentCommitsLoadedRepoKey, currentRepoKey, StringComparison.Ordinal))
                {
                    return;
                }

                var existing = recentGitCommits.Peek();
                HashSet<string> seen = [with(existing.Count + take, StringComparer.Ordinal)];
                for (int i = 0; i < existing.Count; i++)
                    seen.Add(existing[i].Oid);

                for (int i = 0; i < take; i++)
                {
                    var candidate = rawPage[i];
                    if (seen.Add(candidate.Oid))
                        appended.Add(candidate);
                }

                if (appended.Count > 0)
                {
                    var merged = new GitCommitSummary[existing.Count + appended.Count];
                    for (int i = 0; i < existing.Count; i++)
                        merged[i] = existing[i];
                    for (int i = 0; i < appended.Count; i++)
                        merged[existing.Count + i] = appended[i];
                    recentGitCommits.Value = merged;
                }

                hasMoreRecentCommits.Value = hasMore && appended.Count > 0;
                isLoadingMoreRecentCommits.Value = false;
            }, ct).ConfigureAwait(false);

            return appended;
        }
        finally
        {
            Interlocked.Exchange(ref loadMoreRecentCommitsInFlight, 0);
            if (isLoadingMoreRecentCommits.Peek())
            {
                await InvokeOnUiSoftAsync(() =>
                {
                    if (Volatile.Read(ref sourceControlDetached) != 0)
                        return;
                    if (Volatile.Read(ref gitCommitsRequestSequence) == expectedReqSeq &&
                        isLoadingMoreRecentCommits.Peek())
                    {
                        isLoadingMoreRecentCommits.Value = false;
                    }
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    // ---- Internal UI interaction helpers called by SourceControlView.cs ----

    internal void SetGitCommitMessage(string value) => RunSourceControlUiMutation(() =>
    {
        var normalized = value ?? string.Empty;
        if (!string.Equals(gitCommitMessage.Peek(), normalized, StringComparison.Ordinal))
        {
            gitCommitMessage.Value = normalized;
            if (activeGitRepositoryRoot.Peek() is { Length: > 0 } activeRoot)
                gitCommitDraftsByRepo[NormalizeRealPathKey(activeRoot)] = normalized;
            NotifyExtensionHostGitStateChangedOnUi();
        }
    });

    internal void ClearGitFeedback() => RunSourceControlUiMutation(() =>
    {
        if (gitFeedback.Peek() is not null)
            gitFeedback.Value = null;
    });

    internal void ToggleGitSectionExpanded(string sectionId) => RunSourceControlUiMutation(() =>
    {
        switch (sectionId)
        {
            case "repositories":
                gitRepositoriesExpanded.Value = !gitRepositoriesExpanded.Peek();
                break;
            case "conflicts":
                gitConflictsExpanded.Value = !gitConflictsExpanded.Peek();
                break;
            case "staged":
            {
                var next = !gitStagedExpanded.Peek();
                gitStagedExpanded.Value = next;
                if (!next && scmStagedVisibleLimit.Peek() != ScmFileSectionPageSize)
                    scmStagedVisibleLimit.Value = ScmFileSectionPageSize;
                break;
            }
            case "changes":
            {
                var next = !gitChangesExpanded.Peek();
                gitChangesExpanded.Value = next;
                if (!next && scmChangesVisibleLimit.Peek() != ScmFileSectionPageSize)
                    scmChangesVisibleLimit.Value = ScmFileSectionPageSize;
                break;
            }
            case "commits":
            {
                var next = !gitCommitsExpanded.Peek();
                gitCommitsExpanded.Value = next;
                if (next && !gitCommitsLoaded.Peek())
                    TriggerLoadRecentGitCommits();
                break;
            }
            case "unsaved":
                gitUnsavedExpanded.Value = !gitUnsavedExpanded.Peek();
                break;
        }
    });

    internal void FocusSourceControlSidebarFromStatusBar() => RunSourceControlUiMutation(() =>
    {
        sidebar.Value = View.Changes;
        TriggerRefreshGitStatus();
    });

    internal bool CurrentGitEnabled =>
        ConfigurationSnapshot.Get<bool>("git.enabled", fallback: true);

    internal int CurrentGitRepositoryScanMaxDepth =>
        Math.Clamp(ConfigurationSnapshot.Get<int>("git.repositoryScanMaxDepth", fallback: 1), -1, 20);

    internal string FormatGitRepositoryDisplayName(string? repositoryRoot)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot))
            return string.Empty;

        var workspacePath = ResolveSourceControlWorkspacePath();
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            try
            {
                var normWs = NormalizeRealPathKey(workspacePath);
                var normRepo = NormalizeRealPathKey(repositoryRoot);
                if (string.Equals(normWs, normRepo, StringComparison.Ordinal))
                {
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(repositoryRoot));
                    return string.IsNullOrWhiteSpace(name) ? repositoryRoot : name;
                }

                if (IsRealPathWithinOrEqual(normRepo, normWs))
                {
                    var rel = Path.GetRelativePath(workspacePath, repositoryRoot).Replace('\\', '/');
                    if (!string.IsNullOrWhiteSpace(rel) && !rel.StartsWith("..", StringComparison.Ordinal))
                        return rel;
                }
            }
            catch
            {
            }
        }

        var fallbackName = Path.GetFileName(Path.TrimEndingDirectorySeparator(repositoryRoot));
        return string.IsNullOrWhiteSpace(fallbackName) ? repositoryRoot : fallbackName;
    }

    internal void TriggerSelectActiveGitRepositoryOnUi(string repositoryRoot)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot))
            return;

        TrackSourceControlUiOperation("scm.ui_select_repo", ct => SelectActiveGitRepositoryAsync(repositoryRoot, ct));
    }

    public async Task<GitRepositorySnapshot?> SelectActiveGitRepositoryAsync(string repositoryRoot, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return null;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var targetKey = NormalizeRealPathKey(repositoryRoot);

        GitRepositorySnapshot? matched = null;
        var currentRepos = gitRepositories.Peek();
        for (int i = 0; i < currentRepos.Count; i++)
        {
            if (currentRepos[i].RepositoryRoot is { Length: > 0 } candidateRoot &&
                string.Equals(NormalizeRealPathKey(candidateRoot), targetKey, StringComparison.Ordinal))
            {
                matched = currentRepos[i];
                break;
            }
        }

        var effectiveRoot = matched?.RepositoryRoot ?? repositoryRoot;
        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var refreshed = await service.GetStatusAsync(effectiveRoot, linked.Token).ConfigureAwait(false);
        if (!refreshed.IsRepository || refreshed.RepositoryRoot is not { Length: > 0 } refreshedRoot)
            return null;

        var seq = Interlocked.Increment(ref gitStatusRequestSequence);
        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            var prevRoot = activeGitRepositoryRoot.Peek();
            bool repoChanged = string.IsNullOrWhiteSpace(prevRoot) ||
                !string.Equals(NormalizeRealPathKey(prevRoot), NormalizeRealPathKey(refreshedRoot), StringComparison.Ordinal);

            activeGitRepositoryRoot.Value = refreshedRoot;
            if (repoChanged)
            {
                if (!string.IsNullOrWhiteSpace(prevRoot))
                    gitCommitDraftsByRepo[NormalizeRealPathKey(prevRoot)] = gitCommitMessage.Peek() ?? string.Empty;
                var restoredDraft = gitCommitDraftsByRepo.TryGetValue(NormalizeRealPathKey(refreshedRoot), out var existingDraft)
                    ? existingDraft
                    : string.Empty;
                if (!string.Equals(gitCommitMessage.Peek(), restoredDraft, StringComparison.Ordinal))
                    gitCommitMessage.Value = restoredDraft;

                gitDiff.Value = null;
                ResetGitDiffDraftStateOnUi();
                Interlocked.Increment(ref gitCommitsRequestSequence);
                recentGitCommits.Value = Array.Empty<GitCommitSummary>();
                gitCommitsLoaded.Value = false;
                hasMoreRecentCommits.Value = false;
                isLoadingMoreRecentCommits.Value = false;
                recentCommitsLoadedRepoKey = null;
                scmStagedVisibleLimit.Value = ScmFileSectionPageSize;
                scmChangesVisibleLimit.Value = ScmFileSectionPageSize;
                ResetRecentCommitExpansionStateOnUi();
                gitPendingDiscard.Value = null;
                collapsedScmFolders.Clear();
                ClearScmSelectionInternalOnUi(stagedOnly: null);
            }
        }, ct).ConfigureAwait(false);

        await TryApplyGitStatusSnapshotOnUiAsync(refreshed, capturedWorkspaceId, capturedEpoch, seq, ct)
            .ConfigureAwait(false);

        if (gitCommitsExpanded.Peek())
            _ = await LoadRecentGitCommitsAsync(DefaultRecentCommitLimit, ct).ConfigureAwait(false);

        if (gitGraphOpen.Peek())
            TriggerRefreshGitGraphFromUi();

        return refreshed;
    }

    internal void OpenGitRepositoryQuickPickOnUi()
    {
        if (!CurrentGitEnabled)
            return;

        TrackSourceControlUiOperation("scm.repo_quickpick", OpenGitRepositoryQuickPickCoreAsync);
    }

    private async Task OpenGitRepositoryQuickPickCoreAsync(CancellationToken ct)
    {
        var repos = gitRepositories.Peek();
        if (repos.Count == 0)
            return;

        var activeRoot = activeGitRepositoryRoot.Peek();
        var activeKey = string.IsNullOrWhiteSpace(activeRoot) ? null : NormalizeRealPathKey(activeRoot);
        var items = new List<ExtensionQuickPickItem>(repos.Count);
        var repoByHandle = new Dictionary<int, GitRepositorySnapshot>(repos.Count);

        for (int i = 0; i < repos.Count; i++)
        {
            var repo = repos[i];
            int handle = i + 1;
            repoByHandle[handle] = repo;

            bool isActive = activeKey is not null &&
                !string.IsNullOrWhiteSpace(repo.RepositoryRoot) &&
                string.Equals(NormalizeRealPathKey(repo.RepositoryRoot), activeKey, StringComparison.Ordinal);

            var displayName = FormatGitRepositoryDisplayName(repo.RepositoryRoot);
            var branchText = FormatStatusBarBranchText(repo);
            int changes = repo.MergeConflicts.Count + repo.StagedChanges.Count + repo.WorkingTreeChanges.Count + repo.UntrackedFiles.Count;
            var changeSummary = changes > 0 ? L("scm.repoChangeCount", changes) : L("scm.repoClean");

            items.Add(new ExtensionQuickPickItem(
                Handle: handle,
                Label: isActive ? $"✓ {displayName}" : displayName,
                Description: string.IsNullOrEmpty(branchText) ? changeSummary : $"{branchText} · {changeSummary}",
                Detail: repo.RepositoryRoot,
                Picked: isActive));
        }

        var pick = await ShowQuickPickAsync(
            new ExtensionQuickPickOptions(
                Title: L("scm.switchRepositoryTitle"),
                PlaceHolder: L("scm.switchRepositoryPlaceholder"),
                MatchOnDescription: true,
                MatchOnDetail: true),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
            ct).ConfigureAwait(false);

        if (!pick.Accepted || pick.SelectedHandle is not { } selectedHandle)
            return;

        if (repoByHandle.TryGetValue(selectedHandle, out var chosen) && !string.IsNullOrWhiteSpace(chosen.RepositoryRoot))
        {
            await SelectActiveGitRepositoryAsync(chosen.RepositoryRoot, ct).ConfigureAwait(false);
        }
    }

    private GitRepositorySnapshot SelectPreferredRepositorySnapshot(IReadOnlyList<GitRepositorySnapshot> snapshots)
    {
        var currentActiveRoot = activeGitRepositoryRoot.Peek();
        if (!string.IsNullOrWhiteSpace(currentActiveRoot))
        {
            var activeKey = NormalizeRealPathKey(currentActiveRoot);
            for (int i = 0; i < snapshots.Count; i++)
            {
                if (snapshots[i].RepositoryRoot is { Length: > 0 } snapRoot &&
                    string.Equals(NormalizeRealPathKey(snapRoot), activeKey, StringComparison.Ordinal))
                {
                    return snapshots[i];
                }
            }
        }

        var activeTab = current.Peek();
        var activeTabPath = activeTab is { Session.IsDisposed: false } ? activeTab.Document.Path : null;
        if (!string.IsNullOrWhiteSpace(activeTabPath))
        {
            var roots = new List<string>(snapshots.Count);
            for (int i = 0; i < snapshots.Count; i++)
            {
                if (snapshots[i].RepositoryRoot is { Length: > 0 } snapRoot)
                    roots.Add(snapRoot);
            }

            var matchedRoot = roots.Count > 0 ? GitRepositoryService.MatchLongestRepositoryRoot(activeTabPath, roots) : null;
            if (!string.IsNullOrWhiteSpace(matchedRoot))
            {
                var matchedKey = NormalizeRealPathKey(matchedRoot);
                for (int i = 0; i < snapshots.Count; i++)
                {
                    if (snapshots[i].RepositoryRoot is { Length: > 0 } snapRoot &&
                        string.Equals(NormalizeRealPathKey(snapRoot), matchedKey, StringComparison.Ordinal))
                    {
                        return snapshots[i];
                    }
                }
            }
        }

        return snapshots[0];
    }

    internal bool CurrentDiffRenderSideBySide =>
        ConfigurationSnapshot.Get<bool>("diffEditor.renderSideBySide", fallback: true);

    internal bool CurrentDiffIgnoreTrimWhitespace =>
        ConfigurationSnapshot.Get<bool>("diffEditor.ignoreTrimWhitespace", fallback: true);

    internal int CurrentDiffOverviewRulerWidthPx =>
        Math.Clamp(
            ConfigurationSnapshot.Get<int>("diffEditor.overviewRulerWidth", fallback: DiffOverviewRuler.DefaultWidthPx),
            DiffOverviewRuler.MinWidthPx,
            DiffOverviewRuler.MaxWidthPx);

    internal void JumpToDiffOverviewHunkOnUi(int targetHunkIndex, int totalHunks)
    {
        if (totalHunks <= 0)
            return;

        int clamped = Math.Clamp(targetHunkIndex, 0, totalHunks - 1);
        gitDiffCurrentHunkIndex.Value = clamped;
        diffActiveHunkIndex.Value = clamped;
        diffNavRevision.Value = diffNavRevision.Peek() + 1;

        if (activeMountedDiffEditor is { } editor)
        {
            var hunks = GitHunkPatchBuilder.ComputeHunks(editor.OriginalText ?? string.Empty, editor.ModifiedText ?? string.Empty);
            if (clamped < hunks.Count)
            {
                var h = hunks[clamped];
                int origLines = DiffOverviewRuler.CountLines(editor.OriginalText ?? string.Empty);
                int modLines = DiffOverviewRuler.CountLines(editor.ModifiedText ?? string.Empty);
                int targetOrigLine = h.OriginalLineCount > 0
                    ? Math.Clamp(h.OriginalStartLine, 1, origLines)
                    : Math.Clamp(h.OriginalStartLine + 1, 1, origLines);
                int targetModLine = h.ModifiedLineCount > 0
                    ? Math.Clamp(h.ModifiedStartLine, 1, modLines)
                    : Math.Clamp(h.ModifiedStartLine + 1, 1, modLines);
                bool isPureDeletion = h.OriginalLineCount > 0 && h.ModifiedLineCount == 0;

                if (TryScrollActiveDiffEditorToLinesOnUi(targetOrigLine, targetModLine, isPureDeletion, diffBodyHint: null))
                    return;
            }

            try
            {
                editor.ComputeDiffNow();
                _ = editor.GoToNextDiff();
            }
            catch
            {
            }
        }
    }

    internal void JumpToDiffOverviewTargetOnUi(
        DiffOverviewClickTarget target,
        int totalHunks,
        Element? diffBodyHint = null,
        string? diffSignature = null)
    {
        if (target.HitMarkerDirectly && target.HunkIndex >= 0 && totalHunks > 0)
        {
            int clamped = Math.Clamp(target.HunkIndex, 0, totalHunks - 1);
            gitDiffCurrentHunkIndex.Value = clamped;
            diffActiveHunkIndex.Value = clamped;
            if (!string.IsNullOrEmpty(diffSignature))
                lastDiffHunkSignature = diffSignature;
            diffNavRevision.Value = diffNavRevision.Peek() + 1;
        }

        if (TryScrollActiveDiffEditorToLinesOnUi(
                target.TargetOriginalLine,
                target.TargetModifiedLine,
                target.IsPureDeletion,
                diffBodyHint))
        {
            return;
        }

        if (target.HitMarkerDirectly && target.HunkIndex >= 0 && totalHunks > 0)
            JumpToDiffOverviewHunkOnUi(target.HunkIndex, totalHunks);
    }

    internal (CodeEditor? Original, CodeEditor? Modified) FindActiveDiffCodeEditorsOnUi(Element? diffBodyHint = null)
    {
        var diffEditor = activeMountedDiffEditor;
        Element? diffRoot = null;

        if (diffBodyHint is not null)
            diffRoot = FindElementOwnedByComponent(diffBodyHint, diffEditor);

        if (diffRoot is null && diffEditor is not null && Root?.RootElement is { } rootEl)
            diffRoot = FindElementOwnedByComponent(rootEl, diffEditor);

        if (diffRoot is null && diffBodyHint is not null)
            diffRoot = diffBodyHint;

        if (diffRoot is null)
            return (null, null);

        CodeEditor? first = null;
        CodeEditor? second = null;
        CollectMountedCodeEditors(diffRoot, ref first, ref second);
        return second is not null ? (first, second) : (null, first);
    }

    private bool TryScrollActiveDiffEditorToLinesOnUi(
        int targetOriginalLine,
        int targetModifiedLine,
        bool isPureDeletion,
        Element? diffBodyHint)
    {
        var (origEditor, modEditor) = FindActiveDiffCodeEditorsOnUi(diffBodyHint);
        if (modEditor is null && origEditor is null)
            return false;

        try
        {
            if (modEditor is not null)
            {
                int modMax = Math.Max(1, modEditor.Document?.LineCount ?? DiffOverviewRuler.CountLines(modEditor.GetText() ?? string.Empty));
                int clampedMod = Math.Clamp(targetModifiedLine, 1, modMax);
                modEditor.SetPosition(new TextPosition(clampedMod, 1), "diffOverviewRuler");

                if (isPureDeletion && EffectiveDiffRenderSideBySideOnUi && origEditor is not null)
                {
                    int origMax = Math.Max(1, origEditor.Document?.LineCount ?? DiffOverviewRuler.CountLines(origEditor.GetText() ?? string.Empty));
                    int clampedOrig = Math.Clamp(targetOriginalLine, 1, origMax);
                    origEditor.RevealLineInCenter(clampedOrig);
                }
                else
                {
                    modEditor.RevealLineInCenter(clampedMod);
                }
                return true;
            }

            if (origEditor is not null)
            {
                int origMax = Math.Max(1, origEditor.Document?.LineCount ?? DiffOverviewRuler.CountLines(origEditor.GetText() ?? string.Empty));
                int clampedOrig = Math.Clamp(targetOriginalLine, 1, origMax);
                origEditor.RevealLineInCenter(clampedOrig);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static Element? FindElementOwnedByComponent(Element root, Component? target)
    {
        if (target is null)
            return null;
        if (ReferenceEquals(root.Owner, target))
            return root;

        var children = root.Children;
        for (int i = 0; i < children.Count; i++)
        {
            var found = FindElementOwnedByComponent(children[i], target);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static void CollectMountedCodeEditors(Element root, ref CodeEditor? first, ref CodeEditor? second)
    {
        if (root.Owner is CodeEditor ce)
        {
            if (first is null)
                first = ce;
            else if (!ReferenceEquals(first, ce) && second is null)
                second = ce;

            if (second is not null)
                return;
        }

        var children = root.Children;
        for (int i = 0; i < children.Count; i++)
        {
            CollectMountedCodeEditors(children[i], ref first, ref second);
            if (second is not null)
                return;
        }
    }

    internal void OnGitEnabledSettingChangedOnUi()
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive)
            return;

        if (!CurrentGitEnabled)
        {
            gitStatus.Value = GitRepositorySnapshot.NotARepository(
                isGitAvailable: false,
                L("scmOp.gitDisabled"));
            ClearAllEditorsGitGutterAndBlameOnUi();
        }
        else
        {
            TriggerRefreshGitStatus();
        }
    }

    internal void TriggerRefreshGitStatus()
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        if (!CurrentGitEnabled)
        {
            gitStatus.Value = GitRepositorySnapshot.NotARepository(
                isGitAvailable: false,
                L("scmOp.gitDisabled"));
            return;
        }

        var epoch = WorkspaceEpoch;
        DispatchBackgroundUiWork(
            GitRepositoryService.DiagnosticCategory,
            "scm.ui_refresh",
            _ => RefreshGitStatusSafeBackgroundAsync(epoch),
            epoch: epoch);
    }

    internal void TriggerStageAllGitChanges() =>
        TrackSourceControlUiOperation("scm.ui_stage_all", ct => StageAllGitChangesAsync(ct));

    internal void TriggerUnstageAllGitChanges() =>
        TrackSourceControlUiOperation("scm.ui_unstage_all", ct => UnstageAllGitChangesAsync(ct));

    internal void TriggerStageGitFile(string relativePath) =>
        TrackSourceControlUiOperation("scm.ui_stage_file", ct => StageGitFilesAsync([relativePath], ct));

    internal void TriggerUnstageGitFile(string relativePath) =>
        TrackSourceControlUiOperation("scm.ui_unstage_file", ct => UnstageGitFilesAsync([relativePath], ct));

    internal void TriggerStageGitPaths(IReadOnlyList<string> relativePaths)
    {
        if (relativePaths.Count == 0)
            return;
        TrackSourceControlUiOperation("scm.ui_stage_batch", ct => StageGitFilesAsync(relativePaths, ct));
    }

    internal void TriggerUnstageGitPaths(IReadOnlyList<string> relativePaths)
    {
        if (relativePaths.Count == 0)
            return;
        TrackSourceControlUiOperation("scm.ui_unstage_batch", ct => UnstageGitFilesAsync(relativePaths, ct));
    }

    public void ToggleGitScmTreeViewOnUi() => RunSourceControlUiMutation(() =>
    {
        gitScmTreeViewExplicitlySet = true;
        gitScmTreeView.Value = !gitScmTreeView.Peek();
        ScheduleLayoutRecoverySave();
    });

    public void SetGitScmTreeViewOnUi(bool enabled) => RunSourceControlUiMutation(() =>
    {
        gitScmTreeViewExplicitlySet = true;
        if (gitScmTreeView.Peek() != enabled)
        {
            gitScmTreeView.Value = enabled;
            ScheduleLayoutRecoverySave();
        }
    });

    internal void ApplyRestoredScmTreeViewOnUi(bool? restoredTreeView)
    {
        if (restoredTreeView is { } saved)
        {
            gitScmTreeViewExplicitlySet = true;
            if (gitScmTreeView.Peek() != saved)
                gitScmTreeView.Value = saved;
            return;
        }

        if (!gitScmTreeViewExplicitlySet)
        {
            var defaultMode = ConfigurationSnapshot.Get<string>("scm.defaultViewMode", fallback: "list");
            bool preferTree = string.Equals(defaultMode?.Trim(), "tree", StringComparison.OrdinalIgnoreCase);
            if (gitScmTreeView.Peek() != preferTree)
                gitScmTreeView.Value = preferTree;
        }
    }

    internal bool IsScmFolderCollapsedOnUi(string folderKey) =>
        collapsedScmFolders.Contains(folderKey);

    internal void ToggleScmFolderCollapsedOnUi(string folderKey) => RunSourceControlUiMutation(() =>
    {
        if (!collapsedScmFolders.Add(folderKey))
            collapsedScmFolders.Remove(folderKey);
        gitScmTreeRevision.Value = gitScmTreeRevision.Peek() + 1;
    });

    internal bool IsScmPathSelectedOnUi(bool staged, string relativePath) =>
        (staged ? selectedStagedPaths : selectedWorkingPaths).Contains(relativePath);

    internal IReadOnlyList<string> GetSelectedScmPathsOnUi(bool staged)
    {
        var set = staged ? selectedStagedPaths : selectedWorkingPaths;
        if (set.Count == 0)
            return Array.Empty<string>();
        var list = new List<string>(set.Count);
        foreach (var path in set)
            list.Add(path);
        return list;
    }

    public void ToggleScmSelectionOnUi(bool staged, string relativePath) => RunSourceControlUiMutation(() =>
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return;
        var set = staged ? selectedStagedPaths : selectedWorkingPaths;
        if (!set.Add(relativePath))
            set.Remove(relativePath);
        if (staged)
            lastSelectedStagedPath = relativePath;
        else
            lastSelectedWorkingPath = relativePath;
        gitScmSelectionRevision.Value = gitScmSelectionRevision.Peek() + 1;
    });

    public void SelectScmRangeOnUi(bool staged, string targetRelativePath, IReadOnlyList<string> orderedVisiblePaths) => RunSourceControlUiMutation(() =>
    {
        if (string.IsNullOrWhiteSpace(targetRelativePath))
            return;

        var set = staged ? selectedStagedPaths : selectedWorkingPaths;
        var anchor = staged ? lastSelectedStagedPath : lastSelectedWorkingPath;
        int anchorIndex = -1;
        int targetIndex = -1;

        for (int i = 0; i < orderedVisiblePaths.Count; i++)
        {
            if (anchor is not null && string.Equals(orderedVisiblePaths[i], anchor, StringComparison.Ordinal))
                anchorIndex = i;
            if (string.Equals(orderedVisiblePaths[i], targetRelativePath, StringComparison.Ordinal))
                targetIndex = i;
        }

        if (anchorIndex >= 0 && targetIndex >= 0)
        {
            int start = Math.Min(anchorIndex, targetIndex);
            int end = Math.Max(anchorIndex, targetIndex);
            for (int i = start; i <= end; i++)
                set.Add(orderedVisiblePaths[i]);
        }
        else
        {
            set.Add(targetRelativePath);
        }

        if (staged)
            lastSelectedStagedPath = targetRelativePath;
        else
            lastSelectedWorkingPath = targetRelativePath;
        gitScmSelectionRevision.Value = gitScmSelectionRevision.Peek() + 1;
    });

    public void ClearScmSelectionOnUi(bool? stagedOnly = null) => RunSourceControlUiMutation(() =>
    {
        ClearScmSelectionInternalOnUi(stagedOnly);
    });

    private void ClearScmSelectionInternalOnUi(bool? stagedOnly)
    {
        bool changed = false;
        if (stagedOnly != false && selectedStagedPaths.Count > 0)
        {
            selectedStagedPaths.Clear();
            lastSelectedStagedPath = null;
            changed = true;
        }
        if (stagedOnly != true && selectedWorkingPaths.Count > 0)
        {
            selectedWorkingPaths.Clear();
            lastSelectedWorkingPath = null;
            changed = true;
        }
        if (changed)
            gitScmSelectionRevision.Value = gitScmSelectionRevision.Peek() + 1;
    }

    private void PruneScmSelectionOnUi(GitRepositorySnapshot snapshot)
    {
        bool changed = false;
        if (selectedStagedPaths.Count > 0)
        {
            var validStaged = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.StagedChanges.Count; i++)
                validStaged.Add(snapshot.StagedChanges[i].RelativePath);
            int removed = selectedStagedPaths.RemoveWhere(p => !validStaged.Contains(p));
            if (removed > 0)
            {
                if (lastSelectedStagedPath is not null && !validStaged.Contains(lastSelectedStagedPath))
                    lastSelectedStagedPath = null;
                changed = true;
            }
        }

        if (selectedWorkingPaths.Count > 0)
        {
            var validWorking = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.WorkingTreeChanges.Count; i++)
                validWorking.Add(snapshot.WorkingTreeChanges[i].RelativePath);
            for (int i = 0; i < snapshot.UntrackedFiles.Count; i++)
                validWorking.Add(snapshot.UntrackedFiles[i].RelativePath);
            int removed = selectedWorkingPaths.RemoveWhere(p => !validWorking.Contains(p));
            if (removed > 0)
            {
                if (lastSelectedWorkingPath is not null && !validWorking.Contains(lastSelectedWorkingPath))
                    lastSelectedWorkingPath = null;
                changed = true;
            }
        }

        if (changed)
            gitScmSelectionRevision.Value = gitScmSelectionRevision.Peek() + 1;
    }

    internal static bool ShouldOpenScmFileDirectly(bool staged, GitFileChange change)
    {
        if (change.IsConflict)
            return false;

        if (!staged)
        {
            return change.Kind == GitFileChangeKind.Untracked ||
                   (change.Kind == GitFileChangeKind.Added && string.IsNullOrWhiteSpace(change.OriginalRelativePath));
        }

        return change.Kind == GitFileChangeKind.Added &&
               string.IsNullOrWhiteSpace(change.OriginalRelativePath);
    }

    internal void HandleScmFileRowClickOnUi(
        bool staged,
        GitFileChange change,
        IReadOnlyList<string> orderedVisiblePaths,
        KeyModifiers modifiers)
    {
        if ((modifiers & KeyModifiers.Shift) != 0)
        {
            SelectScmRangeOnUi(staged, change.RelativePath, orderedVisiblePaths);
            return;
        }

        if ((modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
        {
            ToggleScmSelectionOnUi(staged, change.RelativePath);
            return;
        }

        if (ShouldOpenScmFileDirectly(staged, change) &&
            !string.IsNullOrWhiteSpace(change.FullPath) &&
            File.Exists(change.FullPath))
        {
            OpenFileFromGitDiff(change.FullPath);
            return;
        }

        if (staged)
            TriggerOpenGitStagedDiff(change.RelativePath);
        else
            TriggerOpenGitWorkingTreeDiff(change.RelativePath);
    }

    internal void ShowMoreScmSectionFilesOnUi(bool staged) => RunSourceControlUiMutation(() =>
    {
        var state = staged ? scmStagedVisibleLimit : scmChangesVisibleLimit;
        int currentLimit = state.Peek();
        state.Value = currentLimit > int.MaxValue - ScmFileSectionPageSize
            ? int.MaxValue
            : currentLimit + ScmFileSectionPageSize;
    });

    internal static bool ShouldAutoLoadMoreRecentCommits(
        double offsetY,
        double maxOffsetY,
        double contentHeight,
        double viewportHeight,
        double thresholdPx = ScmCommitsAutoLoadThresholdPx)
    {
        double clampedOffset = Math.Max(0.0, offsetY);
        double effectiveThreshold = Math.Max(0.0, thresholdPx);

        if (maxOffsetY > 0.0)
            return clampedOffset >= maxOffsetY - effectiveThreshold;

        if (contentHeight > 0.0 && viewportHeight > 0.0 && contentHeight > viewportHeight)
            return (contentHeight - (clampedOffset + viewportHeight)) <= effectiveThreshold;

        return false;
    }

    internal void HandleScmSidebarScrollOnUi(ScrollEvent e)
    {
        if (!gitCommitsExpanded.Peek() ||
            !gitCommitsLoaded.Peek() ||
            !hasMoreRecentCommits.Peek() ||
            isLoadingMoreRecentCommits.Peek() ||
            Volatile.Read(ref loadMoreRecentCommitsInFlight) != 0)
        {
            return;
        }

        var controller = e.Controller ?? scmSidebarScrollController;
        if (ShouldAutoLoadMoreRecentCommits(
                offsetY: e.Offset.Y,
                maxOffsetY: controller.MaxOffset.Y,
                contentHeight: controller.ContentSize.Height,
                viewportHeight: controller.ViewportSize.Height))
        {
            TriggerLoadMoreRecentGitCommits();
        }
    }

    internal void TriggerStageSelectedGitChangesOnUi()
    {
        var paths = GetSelectedScmPathsOnUi(staged: false);
        if (paths.Count == 0)
            return;
        ClearScmSelectionOnUi(stagedOnly: false);
        TriggerStageGitPaths(paths);
    }

    internal void TriggerUnstageSelectedGitChangesOnUi()
    {
        var paths = GetSelectedScmPathsOnUi(staged: true);
        if (paths.Count == 0)
            return;
        ClearScmSelectionOnUi(stagedOnly: true);
        TriggerUnstageGitPaths(paths);
    }

    internal void ArmSelectedGitDiscardConfirmationOnUi()
    {
        if (selectedWorkingPaths.Count == 0)
            return;

        var status = gitStatus.Peek();
        var items = new List<GitFileChange>(selectedWorkingPaths.Count);
        for (int i = 0; i < status.WorkingTreeChanges.Count; i++)
        {
            if (selectedWorkingPaths.Contains(status.WorkingTreeChanges[i].RelativePath))
                items.Add(status.WorkingTreeChanges[i]);
        }
        for (int i = 0; i < status.UntrackedFiles.Count; i++)
        {
            if (selectedWorkingPaths.Contains(status.UntrackedFiles[i].RelativePath))
                items.Add(status.UntrackedFiles[i]);
        }

        if (items.Count == 0)
            return;

        ArmBatchGitDiscardConfirmation(items, L("scm.selectedScope", items.Count));
    }

    internal void ArmDiscardAllGitChangesConfirmationOnUi()
    {
        var status = gitStatus.Peek();
        int total = status.WorkingTreeChanges.Count + status.UntrackedFiles.Count;
        if (total == 0)
            return;

        var items = new List<GitFileChange>(total);
        for (int i = 0; i < status.WorkingTreeChanges.Count; i++)
            items.Add(status.WorkingTreeChanges[i]);
        for (int i = 0; i < status.UntrackedFiles.Count; i++)
            items.Add(status.UntrackedFiles[i]);

        ArmBatchGitDiscardConfirmation(items, L("scm.discardAllLabel", items.Count));
    }

    internal void OpenFileHistoryForPathOnUi(string? fullPath = null) => RunSourceControlUiMutation(() =>
    {
        if (!string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath))
        {
            var activePath = current.Peek()?.Document.Path;
            if (string.IsNullOrWhiteSpace(activePath) ||
                !Documents.PathComparer.Equals(Path.GetFullPath(activePath), Path.GetFullPath(fullPath)))
            {
                Open(fullPath);
            }
        }

        if (activeCustomActivityContainerId.Peek() is not null)
            activeCustomActivityContainerId.Value = null;
        if (sidebar.Peek() != View.Files)
            sidebar.Value = View.Files;

        TriggerRefreshTimelineFromUi();
    });

    internal void TriggerOpenGitWorkingTreeDiff(string relativePath) =>
        TrackSourceControlUiOperation("scm.ui_diff_worktree", ct => OpenGitWorkingTreeDiffAsync(relativePath, ct));

    internal void TriggerOpenGitStagedDiff(string relativePath) =>
        TrackSourceControlUiOperation("scm.ui_diff_staged", ct => OpenGitStagedDiffAsync(relativePath, ct));

    internal void TriggerOpenGitConflictDiff(string relativePath) =>
        TrackSourceControlUiOperation("scm.ui_diff_conflict", ct => OpenGitConflictDiffAsync(relativePath, ct));

    internal void TriggerCommitGitChanges()
    {
        var msg = gitCommitMessage.Peek();
        TrackSourceControlUiOperation("scm.ui_commit", ct => CommitGitChangesAsync(msg, ct));
    }

    internal void TriggerCommitAndPushGitChangesOnUi()
    {
        var msg = gitCommitMessage.Peek();
        TrackSourceControlUiOperation("scm.ui_commit_and_push", async ct =>
        {
            var commitRes = await CommitGitChangesAsync(msg, ct).ConfigureAwait(false);
            if (commitRes.Succeeded)
            {
                bool setUpstream = string.IsNullOrWhiteSpace(gitStatus.Peek().UpstreamBranch);
                await PushGitAsync(setUpstream, ct).ConfigureAwait(false);
            }
        });
    }

    internal void TriggerCommitAndSyncGitChangesOnUi()
    {
        var msg = gitCommitMessage.Peek();
        TrackSourceControlUiOperation("scm.ui_commit_and_sync", async ct =>
        {
            var commitRes = await CommitGitChangesAsync(msg, ct).ConfigureAwait(false);
            if (!commitRes.Succeeded)
                return;
            var pullRes = await PullGitAsync(rebase: false, ct).ConfigureAwait(false);
            if (pullRes.Succeeded)
            {
                bool setUpstream = string.IsNullOrWhiteSpace(gitStatus.Peek().UpstreamBranch);
                await PushGitAsync(setUpstream, ct).ConfigureAwait(false);
            }
        });
    }

    internal void TriggerGitSyncFromUi()
    {
        TrackSourceControlUiOperation("scm.ui_sync", async ct =>
        {
            var pullRes = await PullGitAsync(rebase: false, ct).ConfigureAwait(false);
            if (pullRes.Succeeded)
            {
                bool setUpstream = string.IsNullOrWhiteSpace(gitStatus.Peek().UpstreamBranch);
                await PushGitAsync(setUpstream, ct).ConfigureAwait(false);
            }
        });
    }

    /// <summary>
    /// Saves the edited working-tree draft from the active editable diff editor to disk,
    /// reloads any clean open editor sessions for that file, and refreshes Git status and the active diff.
    /// </summary>
    public async Task<GitScmOperationResult> SaveActiveGitDiffAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var currentDiff = gitDiff.Peek();
        if (currentDiff is null)
            return new GitScmOperationResult(false, L("scmOp.noDiffOpen"), gitStatus.Peek());

        if (currentDiff.Kind != GitDiffKind.WorkingTree || currentDiff.IsReadOnly || currentDiff.IsBinary)
            return new GitScmOperationResult(false, L("scmOp.diffReadOnly"), gitStatus.Peek());

        if (!TryResolveRepoRelativePath(currentDiff.RepositoryRoot, currentDiff.RelativePath, out var normalizedRelative, out var fullPath, out var pathError))
        {
            var err = pathError ?? L("scmOp.invalidPath");
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, err, gitStatus.Peek());
        }

        var textToSave = gitDiffModifiedDraft.Peek() ?? currentDiff.RightText;
        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            await WriteWorkingTreeTextAtomicPreservingEncodingAsync(fullPath, textToSave, token).ConfigureAwait(false);

            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                    return;
                gitDiffDirty.Value = false;
                gitDiffModifiedDraft.Value = null;
            }, ct).ConfigureAwait(false);

            await ReloadCleanOpenSessionsAfterDiscardAsync(
                currentDiff.RepositoryRoot,
                [normalizedRelative],
                capturedWorkspaceId,
                capturedEpoch,
                ct).ConfigureAwait(false);

            var updatedStatus = await RefreshGitStatusAsync(ct).ConfigureAwait(false);
            await RefreshActiveGitDiffAfterMutationAsync(
                service,
                currentDiff.Kind,
                currentDiff.RepositoryRoot,
                normalizedRelative,
                fullPath,
                preferredHunkIndex: gitDiffCurrentHunkIndex.Peek(),
                closeWhenNoHunksRemain: false,
                capturedWorkspaceId,
                capturedEpoch,
                token,
                ct).ConfigureAwait(false);

            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Info, L("scmOp.diffSaved", normalizedRelative), capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);
            return new GitScmOperationResult(true, L("scmOp.diffSaved", normalizedRelative), updatedStatus);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var err = L("scmOp.diffSaveFailed", ex.Message);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, err, gitStatus.Peek());
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stages a single diff hunk from the active working-tree diff into the Git index via <c>git apply --cached --unidiff-zero</c>,
    /// then refreshes Git status and updates (or closes) the active diff snapshot.
    /// </summary>
    public async Task<GitScmOperationResult> StageActiveGitDiffHunkAsync(int? hunkIndex = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var currentDiff = gitDiff.Peek();
        if (currentDiff is null || currentDiff.Kind != GitDiffKind.WorkingTree || currentDiff.IsBinary)
            return new GitScmOperationResult(false, L("scmOp.noWorkingDiffHunk"), gitStatus.Peek());

        // If the user edited the right-hand pane in the editable diff editor, flush the draft to disk first so the patch matches disk.
        if (!currentDiff.IsReadOnly && gitDiffDirty.Peek())
        {
            var saveRes = await SaveActiveGitDiffAsync(ct).ConfigureAwait(false);
            if (!saveRes.Succeeded)
                return saveRes;
            currentDiff = gitDiff.Peek();
            if (currentDiff is null || currentDiff.Kind != GitDiffKind.WorkingTree || currentDiff.IsBinary)
                return new GitScmOperationResult(false, L("scmOp.hunkDiffClosed"), saveRes.Snapshot);
        }

        var hunks = GitHunkPatchBuilder.ComputeHunks(currentDiff.LeftText, currentDiff.RightText);
        if (hunks.Count == 0)
            return new GitScmOperationResult(false, L("scmOp.noWorkingHunk"), gitStatus.Peek());

        int targetIndex = hunkIndex ?? Math.Clamp(gitDiffCurrentHunkIndex.Peek(), 0, hunks.Count - 1);
        if ((uint)targetIndex >= (uint)hunks.Count)
            return new GitScmOperationResult(false, L("scmOp.invalidHunk", targetIndex), gitStatus.Peek());

        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var result = await service.StageHunkAsync(currentDiff.RepositoryRoot, currentDiff.RelativePath, hunks[targetIndex], token)
                .ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? await RefreshGitStatusAsync(ct).ConfigureAwait(false);
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.stageHunkFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, err, updated);
            }

            await RefreshActiveGitDiffAfterMutationAsync(
                service,
                GitDiffKind.WorkingTree,
                currentDiff.RepositoryRoot,
                currentDiff.RelativePath,
                currentDiff.FullPath,
                preferredHunkIndex: targetIndex,
                closeWhenNoHunksRemain: true,
                capturedWorkspaceId,
                capturedEpoch,
                token,
                ct).ConfigureAwait(false);

            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Info, L("scmOp.stageHunkDone"), capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);
            return new GitScmOperationResult(true, L("scmOp.stageHunkDone"), updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Unstages a single diff hunk from the active staged diff via <c>git apply --cached --reverse --unidiff-zero</c>,
    /// then refreshes Git status and updates (or closes) the active diff snapshot.
    /// </summary>
    public async Task<GitScmOperationResult> UnstageActiveGitDiffHunkAsync(int? hunkIndex = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var currentDiff = gitDiff.Peek();
        if (currentDiff is null || currentDiff.Kind != GitDiffKind.Staged || currentDiff.IsBinary)
            return new GitScmOperationResult(false, L("scmOp.noStagedDiffHunk"), gitStatus.Peek());

        var hunks = GitHunkPatchBuilder.ComputeHunks(currentDiff.LeftText, currentDiff.RightText);
        if (hunks.Count == 0)
            return new GitScmOperationResult(false, L("scmOp.noStagedHunk"), gitStatus.Peek());

        int targetIndex = hunkIndex ?? Math.Clamp(gitDiffCurrentHunkIndex.Peek(), 0, hunks.Count - 1);
        if ((uint)targetIndex >= (uint)hunks.Count)
            return new GitScmOperationResult(false, L("scmOp.invalidHunk", targetIndex), gitStatus.Peek());

        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var result = await service.UnstageHunkAsync(currentDiff.RepositoryRoot, currentDiff.RelativePath, hunks[targetIndex], token)
                .ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? await RefreshGitStatusAsync(ct).ConfigureAwait(false);
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.unstageHunkFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, err, updated);
            }

            await RefreshActiveGitDiffAfterMutationAsync(
                service,
                GitDiffKind.Staged,
                currentDiff.RepositoryRoot,
                currentDiff.RelativePath,
                currentDiff.FullPath,
                preferredHunkIndex: targetIndex,
                closeWhenNoHunksRemain: true,
                capturedWorkspaceId,
                capturedEpoch,
                token,
                ct).ConfigureAwait(false);

            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Info, L("scmOp.unstageHunkDone"), capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);
            return new GitScmOperationResult(true, L("scmOp.unstageHunkDone"), updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reverts a single diff hunk in the active working-tree diff back to the Git index version,
    /// reloads any clean open editor sessions, and refreshes Git status and the active diff.
    /// </summary>
    public async Task<GitScmOperationResult> RevertActiveGitDiffHunkAsync(int? hunkIndex = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var currentDiff = gitDiff.Peek();
        if (currentDiff is null || currentDiff.Kind != GitDiffKind.WorkingTree || currentDiff.IsBinary)
            return new GitScmOperationResult(false, L("scmOp.noWorktreeDiffForRevert"), gitStatus.Peek());

        var dirtyPaths = await FindDirtyOrSavingOpenPathsOnUiAsync(currentDiff.RepositoryRoot, [currentDiff.RelativePath], ct)
            .ConfigureAwait(false);
        if (currentDiff.HasUnsavedBufferWarning || dirtyPaths.Count > 0)
        {
            var dirtyMsg = L("scmOp.revertProtectedDirty", currentDiff.RelativePath);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, dirtyMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, dirtyMsg, gitStatus.Peek(), HasUnsavedDirtyWarning: true, DirtyRelativePaths: dirtyPaths);
        }

        if (!currentDiff.IsReadOnly && gitDiffDirty.Peek())
        {
            var saveRes = await SaveActiveGitDiffAsync(ct).ConfigureAwait(false);
            if (!saveRes.Succeeded)
                return saveRes;
            currentDiff = gitDiff.Peek();
            if (currentDiff is null || currentDiff.Kind != GitDiffKind.WorkingTree || currentDiff.IsBinary)
                return new GitScmOperationResult(false, L("scmOp.hunkDiffClosedRevert"), saveRes.Snapshot);
        }

        var hunks = GitHunkPatchBuilder.ComputeHunks(currentDiff.LeftText, currentDiff.RightText);
        if (hunks.Count == 0)
            return new GitScmOperationResult(false, L("scmOp.noRevertHunk"), gitStatus.Peek());

        int targetIndex = hunkIndex ?? Math.Clamp(gitDiffCurrentHunkIndex.Peek(), 0, hunks.Count - 1);
        if ((uint)targetIndex >= (uint)hunks.Count)
            return new GitScmOperationResult(false, L("scmOp.invalidHunk", targetIndex), gitStatus.Peek());

        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            var result = await service.RevertHunkAsync(currentDiff.RepositoryRoot, currentDiff.RelativePath, hunks[targetIndex], token)
                .ConfigureAwait(false);
            var updated = result.UpdatedSnapshot ?? await RefreshGitStatusAsync(ct).ConfigureAwait(false);
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var err = result.ErrorMessage ?? L("scmOp.revertHunkFailed");
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, err, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, err, updated);
            }

            await ReloadCleanOpenSessionsAfterDiscardAsync(
                currentDiff.RepositoryRoot,
                [currentDiff.RelativePath],
                capturedWorkspaceId,
                capturedEpoch,
                ct).ConfigureAwait(false);

            await RefreshActiveGitDiffAfterMutationAsync(
                service,
                GitDiffKind.WorkingTree,
                currentDiff.RepositoryRoot,
                currentDiff.RelativePath,
                currentDiff.FullPath,
                preferredHunkIndex: targetIndex,
                closeWhenNoHunksRemain: true,
                capturedWorkspaceId,
                capturedEpoch,
                token,
                ct).ConfigureAwait(false);

            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Info, L("scmOp.revertHunkDone"), capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);
            return new GitScmOperationResult(true, L("scmOp.revertHunkDone"), updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal void TriggerStageActiveGitDiffHunk() =>
        TrackSourceControlUiOperation("scm.ui_stage_hunk", ct => StageActiveGitDiffHunkAsync(hunkIndex: null, ct));

    internal void TriggerUnstageActiveGitDiffHunk() =>
        TrackSourceControlUiOperation("scm.ui_unstage_hunk", ct => UnstageActiveGitDiffHunkAsync(hunkIndex: null, ct));

    internal void TriggerRevertActiveGitDiffHunk() =>
        TrackSourceControlUiOperation("scm.ui_revert_hunk", ct => RevertActiveGitDiffHunkAsync(hunkIndex: null, ct));

    internal void TriggerSaveActiveGitDiff() =>
        TrackSourceControlUiOperation("scm.ui_save_diff", ct => SaveActiveGitDiffAsync(ct));

    internal void TriggerLoadRecentGitCommits() =>
        TrackSourceControlUiOperation("scm.ui_commits", ct => LoadRecentGitCommitsAsync(DefaultRecentCommitLimit, ct));

    internal void TriggerLoadMoreRecentGitCommits()
    {
        if (!gitCommitsLoaded.Peek() ||
            !hasMoreRecentCommits.Peek() ||
            isLoadingMoreRecentCommits.Peek() ||
            Volatile.Read(ref loadMoreRecentCommitsInFlight) != 0)
        {
            return;
        }

        TrackSourceControlUiOperation("scm.ui_commits_more", ct => LoadMoreRecentGitCommitsAsync(DefaultRecentCommitLimit, ct));
    }

    internal void ArmGitDiscardConfirmation(GitFileChange change) => RunSourceControlUiMutation(() =>
    {
        var dirtyKeys = CaptureDirtyRealPathKeysOnUi();
        bool hasDirty = dirtyKeys.Contains(NormalizeRealPathKey(change.FullPath));
        gitPendingDiscard.Value = new GitPendingDiscardTarget(
            RelativePath: change.RelativePath,
            FullPath: change.FullPath,
            IsUntracked: change.Kind == GitFileChangeKind.Untracked,
            HasDirtyBuffer: hasDirty);
    });

    internal void ArmBatchGitDiscardConfirmation(IReadOnlyList<GitFileChange> items, string summaryLabel) => RunSourceControlUiMutation(() =>
    {
        if (items.Count == 0)
            return;

        if (items.Count == 1)
        {
            ArmGitDiscardConfirmation(items[0]);
            return;
        }

        var dirtyKeys = CaptureDirtyRealPathKeysOnUi();
        bool anyDirty = false;
        bool allUntracked = true;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Kind != GitFileChangeKind.Untracked)
                allUntracked = false;
            if (!anyDirty && dirtyKeys.Contains(NormalizeRealPathKey(items[i].FullPath)))
                anyDirty = true;
        }

        gitPendingDiscard.Value = new GitPendingDiscardTarget(
            RelativePath: items[0].RelativePath,
            FullPath: items[0].FullPath,
            IsUntracked: allUntracked,
            HasDirtyBuffer: anyDirty,
            BatchItems: items,
            SummaryLabel: summaryLabel);
    });

    internal void CancelGitDiscardConfirmation() => RunSourceControlUiMutation(() =>
    {
        gitPendingDiscard.Value = null;
    });

    internal void ConfirmPendingGitDiscard()
    {
        var target = gitPendingDiscard.Peek();
        if (target is null)
            return;

        RunSourceControlUiMutation(() => gitPendingDiscard.Value = null);

        if (target.BatchItems is { Count: > 0 } batchItems)
        {
            ClearScmSelectionOnUi(stagedOnly: false);
            TrackSourceControlUiOperation("scm.ui_discard_batch", ct => DiscardMultipleGitChangesAsync(batchItems, confirmDiscard: true, ct));
        }
        else if (target.IsUntracked)
        {
            TrackSourceControlUiOperation("scm.ui_delete_untracked", ct => DeleteUntrackedGitFileAsync(target.RelativePath, confirmDelete: true, ct));
        }
        else
        {
            TrackSourceControlUiOperation("scm.ui_discard_worktree", ct => DiscardGitWorkingTreeChangesAsync([target.RelativePath], confirmDiscard: true, ct));
        }
    }

    /// <summary>
    /// Discards a mixed batch of tracked working-tree changes and/or untracked files in one guarded operation.
    /// Enforces explicit confirmation and rejects the entire batch if any target has unsaved in-memory edits.
    /// </summary>
    public async Task<GitScmOperationResult> DiscardMultipleGitChangesAsync(
        IReadOnlyList<GitFileChange> items,
        bool confirmDiscard = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ct.ThrowIfCancellationRequested();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        if (items.Count == 0)
            return new GitScmOperationResult(false, L("scmOp.noFilesDiscard"), gitStatus.Peek());

        if (!confirmDiscard)
        {
            var confirmMsg = L("scmOp.discardConfirm");
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, confirmMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, confirmMsg, gitStatus.Peek(), RequiresConfirmation: true);
        }

        var service = GetGitService();
        using var linked = CreateLinkedSourceControlTokenSource(ct);
        var token = linked.Token;

        var repoRoot = await ResolveActiveRepositoryRootAsync(service, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            var notRepo = GitRepositorySnapshot.NotARepository(service.IsGitAvailable);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, L("scmOp.notRepo"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(false, L("scmOp.notRepo"), notRepo);
        }

        var trackedPaths = new List<string>(items.Count);
        var untrackedPaths = new List<string>();
        var allPaths = new List<string>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < items.Count; i++)
        {
            if (!TryResolveRepoRelativePath(repoRoot, items[i].RelativePath, out var normalizedRelative, out _, out var pathError))
            {
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, pathError ?? L("scmOp.invalidPath"), capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, pathError ?? L("scmOp.invalidPath"), gitStatus.Peek());
            }

            if (!seen.Add(normalizedRelative))
                continue;

            allPaths.Add(normalizedRelative);
            if (items[i].Kind == GitFileChangeKind.Untracked)
                untrackedPaths.Add(normalizedRelative);
            else
                trackedPaths.Add(normalizedRelative);
        }

        var dirtyPaths = await FindDirtyOrSavingOpenPathsOnUiAsync(repoRoot, allPaths, ct).ConfigureAwait(false);
        if (dirtyPaths.Count > 0)
        {
            var dirtyMsg = L("scmOp.discardProtectedDirty", string.Join("、", dirtyPaths));
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Warning, dirtyMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(
                Succeeded: false,
                Message: dirtyMsg,
                Snapshot: gitStatus.Peek(),
                HasUnsavedDirtyWarning: true,
                DirtyRelativePaths: dirtyPaths);
        }

        await SetGitBusyOnUiAsync(true, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
        try
        {
            string? firstError = null;
            if (trackedPaths.Count > 0)
            {
                var trackedResult = await service.DiscardWorkingTreeChangesAsync(repoRoot, trackedPaths, token).ConfigureAwait(false);
                if (!trackedResult.Succeeded)
                    firstError = trackedResult.ErrorMessage ?? L("scmOp.discardFailed");
            }

            for (int i = 0; i < untrackedPaths.Count; i++)
            {
                var delResult = await service.DeleteUntrackedFileAsync(repoRoot, untrackedPaths[i], token).ConfigureAwait(false);
                if (!delResult.Succeeded && firstError is null)
                    firstError = delResult.ErrorMessage ?? L("scmOp.deleteFailed");
            }

            var updated = await service.GetStatusAsync(repoRoot, token).ConfigureAwait(false);
            var updateSeq = Interlocked.Increment(ref gitStatusRequestSequence);
            await TryApplyGitStatusSnapshotOnUiAsync(updated, capturedWorkspaceId, capturedEpoch, updateSeq, ct).ConfigureAwait(false);

            if (trackedPaths.Count > 0)
            {
                await ReloadCleanOpenSessionsAfterDiscardAsync(repoRoot, trackedPaths, capturedWorkspaceId, capturedEpoch, ct)
                    .ConfigureAwait(false);
            }

            await CloseStaleGitDiffIfMatchingOnUiAsync(GitDiffKind.WorkingTree, allPaths, capturedWorkspaceId, capturedEpoch, ct)
                .ConfigureAwait(false);

            if (firstError is not null)
            {
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, firstError, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
                return new GitScmOperationResult(false, firstError, updated);
            }

            var doneMsg = L("scmOp.batchDiscardDone", allPaths.Count);
            await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Info, doneMsg, capturedWorkspaceId, capturedEpoch, ct).ConfigureAwait(false);
            return new GitScmOperationResult(true, doneMsg, updated);
        }
        finally
        {
            await SetGitBusyOnUiAsync(false, capturedWorkspaceId, capturedEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal void OpenFileFromGitDiff(string fullPath) => RunSourceControlUiMutation(() =>
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            return;
        gitDiff.Value = null;
        ResetGitDiffDraftStateOnUi();
        Open(fullPath);
    });

    internal HashSet<string> CaptureDirtyRealPathKeysOnUi()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tab in tabs.Value)
        {
            if (!tab.Session.IsDisposed && (tab.Dirty.Value || tab.Document.Dirty))
                keys.Add(NormalizeRealPathKey(tab.Document.Path));
        }

        foreach (var session in GetAllOpenSessionsCore())
        {
            if (!session.IsDisposed && session.Document.Dirty)
                keys.Add(NormalizeRealPathKey(session.Document.Path));
        }

        return keys;
    }

    internal HashSet<string>? CaptureDirtyRepoRelativePathsOnUi(string? repoRoot)
    {
        var allTabs = tabs.Value;
        bool anyDirty = false;
        for (int i = 0; i < allTabs.Length; i++)
        {
            var tab = allTabs[i];
            if (!tab.Session.IsDisposed && (tab.Dirty.Value || tab.Document.Dirty))
            {
                anyDirty = true;
                break;
            }
        }

        if (!anyDirty)
        {
            foreach (var session in GetAllOpenSessionsCore())
            {
                if (!session.IsDisposed && session.Document.Dirty)
                {
                    anyDirty = true;
                    break;
                }
            }
        }

        if (!anyDirty || string.IsNullOrWhiteSpace(repoRoot))
            return null;

        var canonicalRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(repoRoot);
        var realRootKey = NormalizeRealPathKey(canonicalRoot);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        HashSet<string>? relativePaths = null;

        void TryAddDirtyPath(string docPath)
        {
            if (string.IsNullOrWhiteSpace(docPath))
                return;
            var realDocPath = LanguageServerConfigParser.NormalizePathWithRealTarget(docPath);
            var docKey = NormalizeRealPathKey(realDocPath);
            if (!IsRealPathWithinOrEqual(docKey, realRootKey) || string.Equals(docKey, realRootKey, StringComparison.Ordinal))
                return;
            var rel = Path.GetRelativePath(canonicalRoot, realDocPath);
            if (rel.Contains('\\'))
                rel = rel.Replace('\\', '/');
            relativePaths ??= new HashSet<string>(comparer);
            relativePaths.Add(rel);
        }

        for (int i = 0; i < allTabs.Length; i++)
        {
            var tab = allTabs[i];
            if (!tab.Session.IsDisposed && (tab.Dirty.Value || tab.Document.Dirty))
                TryAddDirtyPath(tab.Document.Path);
        }

        foreach (var session in GetAllOpenSessionsCore())
        {
            if (!session.IsDisposed && session.Document.Dirty)
                TryAddDirtyPath(session.Document.Path);
        }

        return relativePaths;
    }

    internal EditorTab[] GetUnsavedDirtyTabsOnUi() =>
        UniqueFiles.Where(static t => !t.Session.IsDisposed && t.Dirty.Value).ToArray();

    internal Node BuildUnsavedDirtyRowOnUi(EditorTab tab) =>
        FileRow(tab.Document.Path, 0, tab, showPath: true);

    internal static string NormalizeRealPathKey(string path)
    {
        var real = LanguageServerConfigParser.NormalizePathWithRealTarget(path);
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? real.ToLowerInvariant()
            : real;
    }

    // ---- Private implementation helpers ----

    private IGitRepositoryService GetGitService()
    {
        lock (sourceControlSync)
        {
            if (gitServiceOverride is not null)
                return gitServiceOverride;

            defaultGitService ??= new GitRepositoryService(diagnostics: Diagnostics);
            return defaultGitService;
        }
    }

    private CancellationTokenSource EnsureSourceControlCts()
    {
        lock (sourceControlSync)
        {
            if (sourceControlCts is null || sourceControlCts.IsCancellationRequested)
                sourceControlCts = new CancellationTokenSource();
            return sourceControlCts;
        }
    }

    private void RotateSourceControlCts()
    {
        CancellationTokenSource? previous;
        lock (sourceControlSync)
        {
            previous = sourceControlCts;
            sourceControlCts = Volatile.Read(ref sourceControlDetached) == 0 ? new CancellationTokenSource() : null;
        }

        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            try { previous.Dispose(); } catch { }
        }
    }

    private CancellationTokenSource CreateLinkedSourceControlTokenSource(CancellationToken callerToken)
    {
        CancellationToken scToken;
        lock (sourceControlSync)
        {
            if (Volatile.Read(ref sourceControlDetached) != 0)
            {
                var canceled = new CancellationTokenSource();
                canceled.Cancel();
                return canceled;
            }

            sourceControlCts ??= new CancellationTokenSource();
            scToken = sourceControlCts.Token;
        }

        return CancellationTokenSource.CreateLinkedTokenSource(callerToken, scToken, WindowScope.LifetimeToken);
    }

    private string? ResolveSourceControlWorkspacePath()
    {
        var liveFolder = WorkspaceFolderPath;
        var scopeRoot = WorkspaceScope?.WorkspaceRootPath;
        if (!string.IsNullOrWhiteSpace(liveFolder))
        {
            string? switchedFrom;
            lock (sourceControlSync)
                switchedFrom = sourceControlWorkspaceSwitchedFromFolder;

            if (!string.IsNullOrWhiteSpace(scopeRoot) &&
                !string.IsNullOrWhiteSpace(switchedFrom) &&
                Documents.PathComparer.Equals(liveFolder, switchedFrom) &&
                !Documents.PathComparer.Equals(scopeRoot, switchedFrom))
            {
                return scopeRoot;
            }

            return liveFolder;
        }

        if (!string.IsNullOrWhiteSpace(scopeRoot))
            return scopeRoot;

        if (IsWorkspaceExplicitlyClosed)
            return null;

        if (!string.IsNullOrWhiteSpace(initialPath))
            return Directory.Exists(initialPath) ? initialPath : Path.GetDirectoryName(initialPath);

        return null;
    }

    private async Task<string?> ResolveActiveRepositoryRootAsync(IGitRepositoryService service, CancellationToken ct)
    {
        if (!service.IsGitAvailable)
            return null;

        var probePath = ResolveSourceControlWorkspacePath();
        if (string.IsNullOrWhiteSpace(probePath))
            return null;

        var currentRoot = activeGitRepositoryRoot.Peek();
        if (string.IsNullOrWhiteSpace(currentRoot))
        {
            var current = gitStatus.Peek();
            if (current.IsRepository)
                currentRoot = current.RepositoryRoot;
        }

        if (!string.IsNullOrWhiteSpace(currentRoot) && Directory.Exists(currentRoot))
        {
            var realProbe = NormalizeRealPathKey(probePath);
            var realRoot = NormalizeRealPathKey(currentRoot);
            if (IsRealPathWithinOrEqual(realProbe, realRoot) || IsRealPathWithinOrEqual(realRoot, realProbe))
                return currentRoot;
        }

        var discovered = await service.DiscoverRepositoriesAsync(probePath, CurrentGitRepositoryScanMaxDepth, ct)
            .ConfigureAwait(false);
        return discovered.Count > 0 ? discovered[0] : null;
    }

    private async Task<GitDiffSnapshot?> OpenGitConflictDiffCoreAsync(
        IGitRepositoryService service,
        string repoRoot,
        string normalizedRelative,
        string fullPath,
        GitConflictInfo? conflictInfo,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch,
        long diffSeq,
        CancellationToken linkedToken,
        CancellationToken callerCt)
    {
        var baseBlob = await service.ReadIndexStageFileAsync(repoRoot, normalizedRelative, stage: 1, linkedToken).ConfigureAwait(false);
        var oursBlob = await service.ReadIndexStageFileAsync(repoRoot, normalizedRelative, stage: 2, linkedToken).ConfigureAwait(false);
        var theirsBlob = await service.ReadIndexStageFileAsync(repoRoot, normalizedRelative, stage: 3, linkedToken).ConfigureAwait(false);
        var diskBlob = await ReadWorkingTreeFileForDiffAsync(fullPath, linkedToken).ConfigureAwait(false);

        var fileName = Path.GetFileName(fullPath);
        var conflictCode = conflictInfo?.StatusCode ?? "UU";
        bool isBinary = baseBlob.IsBinary || oursBlob.IsBinary || theirsBlob.IsBinary || diskBlob.IsBinary;

        var leftText = oursBlob.Exists
            ? (oursBlob.IsBinary ? string.Empty : oursBlob.Text)
            : (baseBlob.IsBinary ? string.Empty : baseBlob.Text);
        var rightText = theirsBlob.Exists
            ? (theirsBlob.IsBinary ? string.Empty : theirsBlob.Text)
            : (diskBlob.IsBinary ? string.Empty : diskBlob.Text);

        var snapshot = new GitDiffSnapshot(
            Kind: GitDiffKind.Conflict,
            RepositoryRoot: repoRoot,
            RelativePath: normalizedRelative,
            FullPath: fullPath,
            LanguageId: EditorTab.LanguageFor(fullPath),
            Title: L("scmOp.mergeTitle", fileName, conflictCode),
            LeftLabel: oursBlob.Exists ? L("scmOp.mergeOurs") : L("scmOp.mergeBase"),
            RightLabel: theirsBlob.Exists ? L("scmOp.mergeTheirs") : L("scmOp.mergeWorktreeMarkers"),
            LeftText: leftText,
            RightText: rightText,
            IsReadOnly: true,
            IsBinary: isBinary,
            HasUnsavedBufferWarning: false,
            WarningMessage: L("scmOp.mergeReadonlyNotice", conflictCode),
            Conflict: conflictInfo ?? new GitConflictInfo(conflictCode),
            BaseText: baseBlob.Exists && !baseBlob.IsBinary ? baseBlob.Text : null,
            OursText: oursBlob.Exists && !oursBlob.IsBinary ? oursBlob.Text : null,
            TheirsText: theirsBlob.Exists && !theirsBlob.IsBinary ? theirsBlob.Text : null);

        return await CommitGitDiffOnUiAsync(snapshot, capturedWorkspaceId, capturedEpoch, diffSeq, callerCt).ConfigureAwait(false);
    }

    private async Task<GitDiffSnapshot?> CommitGitDiffOnUiAsync(
        GitDiffSnapshot snapshot,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch,
        long diffSeq,
        CancellationToken ct,
        int initialHunkIndex = 0)
    {
        if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
            return null;

        bool applied = false;
        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;
            if (diffSeq < Volatile.Read(ref gitDiffRequestSequence))
                return;

            gitDiff.Value = snapshot;
            ResetGitDiffDraftStateOnUi(initialHunkIndex);
            applied = true;
        }, ct).ConfigureAwait(false);

        return applied ? snapshot : null;
    }

    private async Task RefreshActiveGitDiffAfterMutationAsync(
        IGitRepositoryService service,
        GitDiffKind kind,
        string repoRoot,
        string normalizedRelative,
        string fullPath,
        int preferredHunkIndex,
        bool closeWhenNoHunksRemain,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch,
        CancellationToken linkedToken,
        CancellationToken callerCt)
    {
        var diffSeq = Interlocked.Increment(ref gitDiffRequestSequence);
        var fileName = Path.GetFileName(fullPath);

        if (kind == GitDiffKind.WorkingTree)
        {
            var indexBlob = await service.ReadIndexFileAsync(repoRoot, normalizedRelative, linkedToken).ConfigureAwait(false);
            var diskBlob = await ReadWorkingTreeFileForDiffAsync(fullPath, linkedToken).ConfigureAwait(false);
            var dirtyPaths = await FindDirtyOpenPathsOnUiAsync(repoRoot, [normalizedRelative], callerCt).ConfigureAwait(false);
            bool hasUnsavedMemoryChanges = dirtyPaths.Count > 0;

            bool isBinary = indexBlob.IsBinary || diskBlob.IsBinary;
            string leftText = indexBlob.IsBinary ? string.Empty : indexBlob.Text;
            string rightText = diskBlob.IsBinary ? string.Empty : diskBlob.Text;

            var remainingHunks = isBinary ? [] : GitHunkPatchBuilder.ComputeHunks(leftText, rightText);
            if (closeWhenNoHunksRemain && remainingHunks.Count == 0)
            {
                await InvokeOnUiSoftAsync(() =>
                {
                    if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                        return;
                    if (diffSeq < Volatile.Read(ref gitDiffRequestSequence))
                        return;
                    gitDiff.Value = null;
                    ResetGitDiffDraftStateOnUi();
                }, callerCt).ConfigureAwait(false);
                return;
            }

            var leftLabel = indexBlob.Exists ? L("scmOp.diffIndex") : L("scmOp.diffIndexUntracked");
            var rightLabel = !diskBlob.Exists
                ? L("scmOp.diffWorktreeDeleted")
                : hasUnsavedMemoryChanges
                    ? L("scmOp.diffWorktreeUnsaved")
                    : L("scmOp.diffWorktree");

            string? warningMessage = hasUnsavedMemoryChanges
                ? L("scmOp.diffUnsavedWarning", fileName)
                : !string.IsNullOrWhiteSpace(indexBlob.ErrorMessage)
                    ? indexBlob.ErrorMessage
                    : !string.IsNullOrWhiteSpace(diskBlob.ErrorMessage)
                        ? diskBlob.ErrorMessage
                        : null;

            bool isReadOnly = isBinary || hasUnsavedMemoryChanges || !diskBlob.Exists;
            int nextHunkIdx = remainingHunks.Count > 0 ? Math.Clamp(preferredHunkIndex, 0, remainingHunks.Count - 1) : 0;

            var refreshed = new GitDiffSnapshot(
                Kind: GitDiffKind.WorkingTree,
                RepositoryRoot: repoRoot,
                RelativePath: normalizedRelative,
                FullPath: fullPath,
                LanguageId: EditorTab.LanguageFor(fullPath),
                Title: L("scmOp.diffTitleIndexWorktree", fileName),
                LeftLabel: leftLabel,
                RightLabel: rightLabel,
                LeftText: leftText,
                RightText: rightText,
                IsReadOnly: isReadOnly,
                IsBinary: isBinary,
                HasUnsavedBufferWarning: hasUnsavedMemoryChanges,
                WarningMessage: warningMessage);

            await CommitGitDiffOnUiAsync(refreshed, capturedWorkspaceId, capturedEpoch, diffSeq, callerCt, nextHunkIdx)
                .ConfigureAwait(false);
        }
        else if (kind == GitDiffKind.Staged)
        {
            var stagedEntry = FindStagedEntry(gitStatus.Peek(), normalizedRelative);
            var headLookupPath = !string.IsNullOrWhiteSpace(stagedEntry?.OriginalRelativePath)
                ? stagedEntry.OriginalRelativePath
                : normalizedRelative;

            var headBlob = await service.ReadHeadFileAsync(repoRoot, headLookupPath, linkedToken).ConfigureAwait(false);
            var indexBlob = await service.ReadIndexFileAsync(repoRoot, normalizedRelative, linkedToken).ConfigureAwait(false);

            bool isBinary = headBlob.IsBinary || indexBlob.IsBinary;
            string leftText = headBlob.IsBinary ? string.Empty : headBlob.Text;
            string rightText = indexBlob.IsBinary ? string.Empty : indexBlob.Text;

            var remainingHunks = isBinary ? [] : GitHunkPatchBuilder.ComputeHunks(leftText, rightText);
            if (closeWhenNoHunksRemain && remainingHunks.Count == 0)
            {
                await InvokeOnUiSoftAsync(() =>
                {
                    if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                        return;
                    if (diffSeq < Volatile.Read(ref gitDiffRequestSequence))
                        return;
                    gitDiff.Value = null;
                    ResetGitDiffDraftStateOnUi();
                }, callerCt).ConfigureAwait(false);
                return;
            }

            var leftLabel = headBlob.Exists
                ? (!string.IsNullOrWhiteSpace(stagedEntry?.OriginalRelativePath) ? $"HEAD ({stagedEntry.OriginalRelativePath})" : "HEAD")
                : L("scmOp.diffHeadEmpty");
            var rightLabel = indexBlob.Exists ? L("scmOp.diffIndex") : L("scmOp.diffIndexDeleted");
            int nextHunkIdx = remainingHunks.Count > 0 ? Math.Clamp(preferredHunkIndex, 0, remainingHunks.Count - 1) : 0;

            var refreshed = new GitDiffSnapshot(
                Kind: GitDiffKind.Staged,
                RepositoryRoot: repoRoot,
                RelativePath: normalizedRelative,
                FullPath: fullPath,
                LanguageId: EditorTab.LanguageFor(fullPath),
                Title: L("scmOp.diffTitleHeadIndex", fileName),
                LeftLabel: leftLabel,
                RightLabel: rightLabel,
                LeftText: leftText,
                RightText: rightText,
                IsReadOnly: true,
                IsBinary: isBinary,
                HasUnsavedBufferWarning: false,
                WarningMessage: !string.IsNullOrWhiteSpace(headBlob.ErrorMessage) ? headBlob.ErrorMessage : indexBlob.ErrorMessage);

            await CommitGitDiffOnUiAsync(refreshed, capturedWorkspaceId, capturedEpoch, diffSeq, callerCt, nextHunkIdx)
                .ConfigureAwait(false);
        }
    }

    private static async Task WriteWorkingTreeTextAtomicPreservingEncodingAsync(
        string fullPath,
        string content,
        CancellationToken ct)
    {
        byte[]? bomPrefix = null;
        Encoding writeEncoding = ScmStrictUtf8NoBom;

        if (File.Exists(fullPath))
        {
            var probe = new byte[4];
            int read = 0;
            await using (var rs = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true))
            {
                read = await rs.ReadAsync(probe.AsMemory(), ct).ConfigureAwait(false);
            }

            var span = probe.AsSpan(0, read);
            if (span.StartsWith(ScmUtf8BomBytes))
            {
                bomPrefix = ScmUtf8BomBytes;
                writeEncoding = ScmStrictUtf8NoBom;
            }
            else if (span.StartsWith(ScmUtf16LeBomBytes))
            {
                bomPrefix = ScmUtf16LeBomBytes;
                writeEncoding = ScmStrictUtf16LeNoBom;
            }
            else if (span.StartsWith(ScmUtf16BeBomBytes))
            {
                bomPrefix = ScmUtf16BeBomBytes;
                writeEncoding = ScmStrictUtf16BeNoBom;
            }
        }

        var parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var bodyBytes = writeEncoding.GetBytes(content);
        var tempPath = Path.Combine(parentDir ?? Path.GetTempPath(), $".awacode-diff-save-{Guid.NewGuid():N}.tmp");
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
                    await fs.WriteAsync(bomPrefix, ct).ConfigureAwait(false);
                if (bodyBytes.Length > 0)
                    await fs.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private async Task TryApplyGitStatusSnapshotOnUiAsync(
        GitRepositorySnapshot snapshot,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch,
        long requestSeq,
        CancellationToken ct,
        IReadOnlyList<GitRepositorySnapshot>? discoveredRepositories = null)
    {
        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            var applied = Volatile.Read(ref gitStatusAppliedSequence);
            if (requestSeq < applied)
                return;

            Volatile.Write(ref gitStatusAppliedSequence, requestSeq);
            gitStatus.Value = snapshot;
            if (discoveredRepositories is not null)
            {
                gitRepositories.Value = discoveredRepositories;
                activeGitRepositoryRoot.Value = snapshot.IsRepository ? snapshot.RepositoryRoot : null;
            }
            else if (snapshot.IsRepository && !string.IsNullOrWhiteSpace(snapshot.RepositoryRoot))
            {
                activeGitRepositoryRoot.Value = snapshot.RepositoryRoot;
                UpsertGitRepositorySnapshotOnUi(snapshot);
            }
            else
            {
                gitRepositories.Value = Array.Empty<GitRepositorySnapshot>();
                activeGitRepositoryRoot.Value = null;
            }

            PruneScmSelectionOnUi(snapshot);
            if (!snapshot.IsRepository)
            {
                if (recentGitCommits.Peek().Count > 0)
                    recentGitCommits.Value = Array.Empty<GitCommitSummary>();
                gitCommitsLoaded.Value = false;
                hasMoreRecentCommits.Value = false;
                isLoadingMoreRecentCommits.Value = false;
                recentCommitsLoadedRepoKey = null;
                scmStagedVisibleLimit.Value = ScmFileSectionPageSize;
                scmChangesVisibleLimit.Value = ScmFileSectionPageSize;
                ResetRecentCommitExpansionStateOnUi();
                gitPendingDiscard.Value = null;
                collapsedScmFolders.Clear();
            }
            else if (snapshot.HasHead &&
                     gitCommitsExpanded.Peek() &&
                     !gitCommitsLoaded.Peek() &&
                     uiDispatcher.IsAlive &&
                     WindowScope.IsActive)
            {
                TriggerLoadRecentGitCommits();
            }
            NotifyGitStatusUpdatedForGitProOnUi(snapshot);
            NotifyExtensionHostGitStateChangedOnUi();
            if (Volatile.Read(ref commandService) is { } liveCommands)
                liveCommands.RefreshWindowContextKeysOnUi();
        }, ct).ConfigureAwait(false);
    }

    private void UpsertGitRepositorySnapshotOnUi(GitRepositorySnapshot snapshot)
    {
        if (!snapshot.IsRepository || string.IsNullOrWhiteSpace(snapshot.RepositoryRoot))
            return;

        var key = NormalizeRealPathKey(snapshot.RepositoryRoot);
        var current = gitRepositories.Peek();
        if (current.Count == 0)
        {
            gitRepositories.Value = [snapshot];
            return;
        }

        int idx = -1;
        for (int i = 0; i < current.Count; i++)
        {
            if (current[i].RepositoryRoot is { Length: > 0 } existingRoot &&
                string.Equals(NormalizeRealPathKey(existingRoot), key, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }

        if (idx >= 0)
        {
            var next = new GitRepositorySnapshot[current.Count];
            for (int i = 0; i < current.Count; i++)
                next[i] = i == idx ? snapshot : current[i];
            gitRepositories.Value = next;
        }
        else
        {
            var next = new GitRepositorySnapshot[current.Count + 1];
            for (int i = 0; i < current.Count; i++)
                next[i] = current[i];
            next[current.Count] = snapshot;
            gitRepositories.Value = next;
        }
    }

    private async Task SetGitBusyOnUiAsync(
        bool isBusy,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch,
        CancellationToken ct)
    {
        await InvokeOnUiSoftAsync(() =>
        {
            if (Volatile.Read(ref sourceControlDetached) != 0)
                return;
            if (isBusy && !IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;
            if (gitBusy.Peek() != isBusy)
                gitBusy.Value = isBusy;
        }, ct).ConfigureAwait(false);
    }

    private async Task SetGitFeedbackOnUiAsync(
        GitFeedbackSeverity? severity,
        string? message,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch,
        CancellationToken ct)
    {
        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            if (severity == GitFeedbackSeverity.Info && !string.IsNullOrWhiteSpace(message))
            {
                gitFeedback.Value = null;
                ShowNotificationOnUi(NotificationSeverity.Info, message, source: "Git");
                return;
            }

            gitFeedback.Value = severity.HasValue && !string.IsNullOrWhiteSpace(message)
                ? new GitFeedbackBanner(severity.Value, message)
                : null;
        }, ct).ConfigureAwait(false);
    }

    private async Task CloseStaleGitDiffIfMatchingOnUiAsync(
        GitDiffKind kind,
        IReadOnlyList<string> relativePaths,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch,
        CancellationToken ct)
    {
        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;
            if (gitDiff.Peek() is not { } currentDiff || currentDiff.Kind != kind)
                return;

            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            for (int i = 0; i < relativePaths.Count; i++)
            {
                if (string.Equals(currentDiff.RelativePath, relativePaths[i], cmp))
                {
                    gitDiff.Value = null;
                    ResetGitDiffDraftStateOnUi();
                    return;
                }
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task<List<string>> FindDirtyOpenPathsOnUiAsync(
        string repoRoot,
        IReadOnlyList<string> normalizedRelativePaths,
        CancellationToken ct)
    {
        return await FindMatchingOpenPathsOnUiAsync(repoRoot, normalizedRelativePaths, includePendingSaves: false, ct)
            .ConfigureAwait(false);
    }

    private async Task<List<string>> FindDirtyOrSavingOpenPathsOnUiAsync(
        string repoRoot,
        IReadOnlyList<string> normalizedRelativePaths,
        CancellationToken ct)
    {
        return await FindMatchingOpenPathsOnUiAsync(repoRoot, normalizedRelativePaths, includePendingSaves: true, ct)
            .ConfigureAwait(false);
    }

    private async Task<List<string>> FindMatchingOpenPathsOnUiAsync(
        string repoRoot,
        IReadOnlyList<string> normalizedRelativePaths,
        bool includePendingSaves,
        CancellationToken ct)
    {
        var result = new List<string>();
        await InvokeOnUiSoftAsync(() =>
        {
            var dirtyKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var session in GetAllOpenSessionsCore())
            {
                if (session.IsDisposed)
                    continue;
                if (session.Document.Dirty || (includePendingSaves && session.HasPendingSaves))
                    dirtyKeys.Add(NormalizeRealPathKey(session.Document.Path));
            }

            if (dirtyKeys.Count == 0)
                return;

            for (int i = 0; i < normalizedRelativePaths.Count; i++)
            {
                var rel = normalizedRelativePaths[i];
                var full = CombineRepoPath(repoRoot, rel);
                if (dirtyKeys.Contains(NormalizeRealPathKey(full)))
                    result.Add(rel);
            }
        }, ct).ConfigureAwait(false);

        return result;
    }

    private async Task<List<string>> FindAllDirtyOpenRepoPathsOnUiAsync(string repoRoot, CancellationToken ct)
    {
        var result = new List<string>();
        var realRoot = NormalizeRealPathKey(repoRoot);
        var canonicalRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(repoRoot);

        await InvokeOnUiSoftAsync(() =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var session in GetAllOpenSessionsCore())
            {
                if (session.IsDisposed || !session.Document.Dirty)
                    continue;

                var realDocPath = LanguageServerConfigParser.NormalizePathWithRealTarget(session.Document.Path);
                var key = NormalizeRealPathKey(realDocPath);
                if (!IsRealPathWithinOrEqual(key, realRoot) || string.Equals(key, realRoot, StringComparison.Ordinal))
                    continue;

                var rel = Path.GetRelativePath(canonicalRoot, realDocPath).Replace('\\', '/');
                if (seen.Add(rel))
                    result.Add(rel);
            }
        }, ct).ConfigureAwait(false);

        return result;
    }

    private sealed record ReloadTabDescriptor(
        EditorGroup Group,
        int IndexInTabs,
        bool WasGroupSelected,
        bool WasCurrent,
        EditorViewStateSnapshot ViewState);

    private async Task ReloadCleanOpenSessionsAfterDiscardAsync(
        string repoRoot,
        IReadOnlyList<string> normalizedRelativePaths,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch,
        CancellationToken ct)
    {
        if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
            return;

        var registry = EnsureDocumentSessionsInitialized();
        if (registry.IsShuttingDown)
            return;

        for (int i = 0; i < normalizedRelativePaths.Count; i++)
        {
            var fullPath = CombineRepoPath(repoRoot, normalizedRelativePaths[i]);
            var targetRealKey = NormalizeRealPathKey(fullPath);

            Uri? reloadUri = null;
            List<ReloadTabDescriptor>? tabDescriptors = null;

            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                    return;

                EditorSession? targetSession = null;
                foreach (var open in GetAllOpenSessionsCore())
                {
                    if (!open.IsDisposed && string.Equals(NormalizeRealPathKey(open.Document.Path), targetRealKey, StringComparison.Ordinal))
                    {
                        targetSession = open;
                        break;
                    }
                }

                // Never clobber an open session that became dirty or has an in-flight save.
                if (targetSession is null || targetSession.Document.Dirty || targetSession.HasPendingSaves)
                    return;

                if (registry.GetLeaseCount(targetSession, DocumentLeaseKind.Save) > 0)
                    return;

                if (!File.Exists(targetSession.Document.Path))
                    return;

                var allTabs = tabs.Peek();
                var matchingTabs = new List<EditorTab>();
                var descriptors = new List<ReloadTabDescriptor>();
                for (int t = 0; t < allTabs.Length; t++)
                {
                    var candidate = allTabs[t];
                    if (!ReferenceEquals(candidate.Session, targetSession))
                        continue;

                    matchingTabs.Add(candidate);
                    descriptors.Add(new ReloadTabDescriptor(
                        Group: candidate.Group,
                        IndexInTabs: t,
                        WasGroupSelected: ReferenceEquals(candidate.Group.Selected.Peek(), candidate),
                        WasCurrent: ReferenceEquals(current.Peek(), candidate),
                        ViewState: candidate.CaptureViewState()));
                }

                registry.ReleaseBackgroundLease(targetSession.CanonicalUri, discard: false);

                if (matchingTabs.Count == 0)
                    return;

                var matchingSet = new HashSet<EditorTab>(matchingTabs, ReferenceEqualityComparer.Instance);
                foreach (var oldTab in matchingTabs)
                {
                    oldTab.SelectionsChanged -= OnTabSelectionsChanged;
                    if (oldTab.Lease is { } lease)
                    {
                        lease.Release(discard: false);
                        oldTab.Lease = null;
                    }
                    if (ReferenceEquals(oldTab.Group.Selected.Peek(), oldTab))
                        oldTab.Group.Selected.Value = null;
                    if (ReferenceEquals(current.Peek(), oldTab))
                        current.Value = null;
                    if (ReferenceEquals(comparison.Peek()?.Tab, oldTab))
                        comparison.Value = null;
                }

                if (!targetSession.IsDisposed)
                {
                    documents.TryClose(targetSession.Document, discard: false);
                    DisposeSession(targetSession);
                }

                tabs.Value = allTabs.Where(t => !matchingSet.Contains(t)).ToArray();
                reloadUri = targetSession.CanonicalUri;
                tabDescriptors = descriptors;
            }, ct).ConfigureAwait(false);

            if (reloadUri is null || tabDescriptors is null || tabDescriptors.Count == 0)
                continue;

            DocumentSessionLease? freshLease = null;
            try
            {
                freshLease = await registry.OpenLeaseAsync(reloadUri, DocumentLeaseKind.View, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    GitRepositoryService.DiagnosticCategory,
                    "scm.discard_reload_failed",
                    ex,
                    WindowId.Value,
                    capturedEpoch);
                continue;
            }

            await InvokeOnUiSoftAsync(() =>
            {
                if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch) ||
                    registry.IsShuttingDown ||
                    freshLease.Session.IsDisposed)
                {
                    freshLease.Release(discard: false);
                    return;
                }

                var currentGroups = groups.Peek();
                var mutableTabs = tabs.Peek().ToList();
                EditorTab? nextCurrent = null;

                for (int d = 0; d < tabDescriptors.Count; d++)
                {
                    var desc = tabDescriptors[d];
                    var targetGroup = currentGroups.Contains(desc.Group) ? desc.Group : currentGroups[0];
                    var tabLease = d == 0
                        ? freshLease
                        : registry.TryAcquireLease(freshLease.Session, DocumentLeaseKind.View);
                    if (tabLease is null)
                        continue;

                    var newTab = new EditorTab(freshLease.Session, targetGroup) { Lease = tabLease };
                    newTab.Settings.Value = ResolveEditorSettingsForTab(freshLease.Session.CanonicalUri, newTab.Language);
                    newTab.SelectionsChanged += OnTabSelectionsChanged;
                    newTab.RestoreViewState(desc.ViewState);

                    int insertIndex = Math.Clamp(desc.IndexInTabs, 0, mutableTabs.Count);
                    mutableTabs.Insert(insertIndex, newTab);

                    if (desc.WasGroupSelected || targetGroup.Selected.Peek() is null)
                        targetGroup.Selected.Value = newTab;
                    if (desc.WasCurrent)
                        nextCurrent = newTab;
                }

                tabs.Value = mutableTabs.ToArray();
                if (nextCurrent is not null)
                    current.Value = nextCurrent;
                extensions.NotifyWorkbenchLayoutChanged();
            }, ct).ConfigureAwait(false);
        }
    }

    private async Task RefreshGitStatusSafeBackgroundAsync(long expectedEpoch)
    {
        try
        {
            if (WorkspaceEpoch != expectedEpoch || Volatile.Read(ref sourceControlDetached) != 0)
                return;
            await RefreshGitStatusAsync(WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on workspace switch or window teardown.
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                GitRepositoryService.DiagnosticCategory,
                "scm.background_refresh_failed",
                ex,
                WindowId.Value,
                expectedEpoch);
        }
    }

    private async Task RunCoalescedSaveRefreshAsync(long expectedEpoch)
    {
        try
        {
            await Task.Delay(75, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Exchange(ref gitSaveRefreshQueued, 0);
            return;
        }

        Interlocked.Exchange(ref gitSaveRefreshQueued, 0);
        await RefreshGitStatusSafeBackgroundAsync(expectedEpoch).ConfigureAwait(false);
        await InvokeOnUiSoftAsync(NotifyGitProDocumentSavedOnUi, CancellationToken.None).ConfigureAwait(false);
    }

    private void TrackSourceControlUiOperation(string operationName, Func<CancellationToken, Task> work)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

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
                // Expected during teardown or workspace switch.
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    GitRepositoryService.DiagnosticCategory,
                    operationName + ".failed",
                    ex,
                    WindowId.Value,
                    epoch);
                await SetGitFeedbackOnUiAsync(GitFeedbackSeverity.Error, ex.Message, WorkspaceScope?.Id, epoch, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    private bool IsSourceControlEpochValid(WorkspaceId? expectedWorkspaceId, long expectedWorkspaceEpoch) =>
        Volatile.Read(ref sourceControlDetached) == 0 &&
        WindowScope.IsActive &&
        WorkspaceEpoch == expectedWorkspaceEpoch &&
        WorkspaceScope?.Id == expectedWorkspaceId;

    private void RunSourceControlUiMutation(Action action)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0)
            return;

        if (uiDispatcher.CheckAccess())
            action();
        else
            Post(action);
    }

    private async Task InvokeOnUiSoftAsync(Action action, CancellationToken ct)
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || !uiDispatcher.IsAlive)
            return;

        if (uiDispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            await InvokeOnUiAsync(() =>
            {
                action();
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Window closed or UI gate invalidated while marshaling.
        }
    }

    private static GitFileChange? FindStagedEntry(GitRepositorySnapshot snapshot, string normalizedRelativePath)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (int i = 0; i < snapshot.StagedChanges.Count; i++)
        {
            if (string.Equals(snapshot.StagedChanges[i].RelativePath, normalizedRelativePath, cmp))
                return snapshot.StagedChanges[i];
        }
        return null;
    }

    private static GitFileChange? FindConflictEntry(GitRepositorySnapshot snapshot, string normalizedRelativePath)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (int i = 0; i < snapshot.MergeConflicts.Count; i++)
        {
            if (string.Equals(snapshot.MergeConflicts[i].RelativePath, normalizedRelativePath, cmp))
                return snapshot.MergeConflicts[i];
        }
        return null;
    }

    private static List<string> FindMatchingConflicts(GitRepositorySnapshot snapshot, IReadOnlyList<string> normalizedPaths)
    {
        var matches = new List<string>();
        if (snapshot.MergeConflicts.Count == 0)
            return matches;

        for (int i = 0; i < normalizedPaths.Count; i++)
        {
            if (FindConflictEntry(snapshot, normalizedPaths[i]) is not null)
                matches.Add(normalizedPaths[i]);
        }
        return matches;
    }

    private bool TryNormalizeRelativePathList(
        string repoRoot,
        IReadOnlyList<string> rawPaths,
        out List<string> normalizedPaths,
        out string? errorMessage)
    {
        normalizedPaths = new List<string>(rawPaths.Count);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (int i = 0; i < rawPaths.Count; i++)
        {
            if (!TryResolveRepoRelativePath(repoRoot, rawPaths[i], out var normalized, out _, out errorMessage))
                return false;

            if (seen.Add(normalized))
                normalizedPaths.Add(normalized);
        }

        errorMessage = null;
        return normalizedPaths.Count > 0;
    }

    internal bool TryResolveRepoRelativePath(
        string repoRoot,
        string? rawPath,
        out string normalizedRelativePath,
        out string fullPath,
        out string? errorMessage)
    {
        normalizedRelativePath = string.Empty;
        fullPath = string.Empty;

        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            errorMessage = L("scmOp.pathEmptyRoot");
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            errorMessage = L("scmOp.pathEmpty");
            return false;
        }

        if (rawPath.Contains('\0'))
        {
            errorMessage = L("scmOp.pathNullChar");
            return false;
        }

        var workingPath = rawPath.Trim();
        if (Path.IsPathFullyQualified(workingPath))
        {
            var realCandidate = LanguageServerConfigParser.NormalizePathWithRealTarget(workingPath);
            var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(repoRoot);
            var keyCandidate = NormalizeRealPathKey(realCandidate);
            var keyRoot = NormalizeRealPathKey(realRoot);

            if (!IsRealPathWithinOrEqual(keyCandidate, keyRoot) || string.Equals(keyCandidate, keyRoot, StringComparison.Ordinal))
            {
                errorMessage = L("scmOp.pathOutsideRepo");
                return false;
            }

            workingPath = Path.GetRelativePath(realRoot, realCandidate);
        }
        else if (Path.IsPathRooted(workingPath))
        {
            errorMessage = L("scmOp.pathAbsoluteOutside");
            return false;
        }

        workingPath = workingPath.Replace('\\', '/');
        var rawSegments = workingPath.Split('/');
        var segments = new List<string>(rawSegments.Length);

        for (int i = 0; i < rawSegments.Length; i++)
        {
            var segment = rawSegments[i];
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
            {
                errorMessage = L("scmOp.pathNoDotDot");
                return false;
            }
            segments.Add(segment);
        }

        if (segments.Count == 0)
        {
            errorMessage = L("scmOp.pathRootItself");
            return false;
        }

        if (string.Equals(segments[0], ".git", StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = L("scmOp.pathNoGitDir");
            return false;
        }

        normalizedRelativePath = string.Join('/', segments);
        fullPath = CombineRepoPath(repoRoot, normalizedRelativePath);

        var realCombinedKey = NormalizeRealPathKey(fullPath);
        var realRepoKey = NormalizeRealPathKey(repoRoot);
        if (!IsRealPathWithinOrEqual(realCombinedKey, realRepoKey) || string.Equals(realCombinedKey, realRepoKey, StringComparison.Ordinal))
        {
            normalizedRelativePath = string.Empty;
            fullPath = string.Empty;
            errorMessage = L("scmOp.pathEscapedRoot");
            return false;
        }

        errorMessage = null;
        return true;
    }

    private static string CombineRepoPath(string repoRoot, string normalizedRelativePath)
    {
        var osRelative = Path.DirectorySeparatorChar == '/'
            ? normalizedRelativePath
            : normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(repoRoot, osRelative);
    }

    private static bool IsRealPathWithinOrEqual(string candidateKey, string rootKey)
    {
        if (string.Equals(candidateKey, rootKey, StringComparison.Ordinal))
            return true;

        var sep = Path.DirectorySeparatorChar;
        var prefix = rootKey.EndsWith(sep) ? rootKey : rootKey + sep;
        return candidateKey.StartsWith(prefix, StringComparison.Ordinal);
    }

    private async Task<GitBlobSnapshot> ReadWorkingTreeFileForDiffAsync(string fullPath, CancellationToken ct)
    {
        if (!File.Exists(fullPath))
            return GitBlobSnapshot.Missing;

        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (stream.Length > MaxWorkingTreeDiffBytes)
            {
                return new GitBlobSnapshot(
                    Exists: true,
                    Text: string.Empty,
                    IsBinary: true,
                    ErrorMessage: L("scmOp.diffTooLarge", MaxWorkingTreeDiffBytes));
            }

            if (stream.Length == 0)
                return new GitBlobSnapshot(Exists: true, Text: string.Empty, IsBinary: false);

            var bytes = new byte[(int)stream.Length];
            int totalRead = 0;
            while (totalRead < bytes.Length)
            {
                int read = await stream.ReadAsync(bytes.AsMemory(totalRead), ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                totalRead += read;
            }

            return DecodeDiskBytesForDiff(bytes.AsSpan(0, totalRead));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new GitBlobSnapshot(Exists: false, Text: string.Empty, IsBinary: false, ErrorMessage: ex.Message);
        }
    }

    private static GitBlobSnapshot DecodeDiskBytesForDiff(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return new GitBlobSnapshot(Exists: true, Text: string.Empty, IsBinary: false);

        if (bytes.StartsWith(ScmUtf32LeBomBytes) || bytes.StartsWith(ScmUtf32BeBomBytes))
            return GitBlobSnapshot.Binary;

        if (bytes.StartsWith(ScmUtf8BomBytes))
            return TryDecodeDiskStrict(ScmStrictUtf8NoBom, bytes[ScmUtf8BomBytes.Length..]);

        if (bytes.StartsWith(ScmUtf16LeBomBytes))
            return TryDecodeDiskStrict(ScmStrictUtf16LeNoBom, bytes[ScmUtf16LeBomBytes.Length..]);

        if (bytes.StartsWith(ScmUtf16BeBomBytes))
            return TryDecodeDiskStrict(ScmStrictUtf16BeNoBom, bytes[ScmUtf16BeBomBytes.Length..]);

        if (bytes.IndexOf((byte)0) >= 0)
            return GitBlobSnapshot.Binary;

        return TryDecodeDiskStrict(ScmStrictUtf8NoBom, bytes);
    }

    private static GitBlobSnapshot TryDecodeDiskStrict(Encoding encoding, ReadOnlySpan<byte> payload)
    {
        try
        {
            var text = encoding.GetString(payload);
            return text.Contains('\0')
                ? GitBlobSnapshot.Binary
                : new GitBlobSnapshot(Exists: true, Text: text, IsBinary: false);
        }
        catch (DecoderFallbackException)
        {
            return GitBlobSnapshot.Binary;
        }
    }

    internal static string FormatStatusBarBranchText(GitRepositorySnapshot status)
    {
        if (!status.IsGitAvailable || !status.IsRepository || string.IsNullOrWhiteSpace(status.BranchName))
            return string.Empty;

        var branch = status.BranchName;
        if (status.AheadCount > 0 && status.BehindCount > 0)
            return string.Create(CultureInfo.InvariantCulture, $"{branch} ↑{status.AheadCount} ↓{status.BehindCount}");
        if (status.AheadCount > 0)
            return string.Create(CultureInfo.InvariantCulture, $"{branch} ↑{status.AheadCount}");
        if (status.BehindCount > 0)
            return string.Create(CultureInfo.InvariantCulture, $"{branch} ↓{status.BehindCount}");
        return branch;
    }

    // ---- Built-in vscode.git Extension Host Bridge & scm/title Menus ----

    internal readonly record struct ScmTitleExtensionAction(
        string CommandId,
        string Title,
        string? Icon,
        string? IconLight = null,
        string? IconDark = null,
        string? EntryDirectory = null,
        bool IsEnabled = true);

    internal IReadOnlyList<ScmTitleExtensionAction> GetScmTitleExtensionActionsOnUi()
    {
        _ = extensionContextRevision.Value;
        _ = keybindingsRevision.Value;
        _ = appearanceRevision.Value;
        var catalog = extensionCatalog.Value;
        var menus = GetTrustedAvailableMenus(catalog);
        if (menus.Count == 0)
            return Array.Empty<ScmTitleExtensionAction>();

        var commands = GetTrustedAvailableCommands(catalog);
        if (commands.Count == 0)
            return Array.Empty<ScmTitleExtensionAction>();

        var context = CommandService.CaptureContextSnapshotOnUi();
        List<ScmTitleExtensionAction>? actions = null;
        HashSet<string>? seen = null;

        foreach (var menu in menus)
        {
            if (!string.Equals(menu.MenuId, MenuIds.ScmTitle, StringComparison.Ordinal) ||
                menu.Kind != ExtensionMenuItemKind.Command ||
                string.IsNullOrWhiteSpace(menu.CommandId))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(menu.GroupName) &&
                !string.Equals(menu.GroupName, MenuGroupOrder.NavigationGroup, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!GetCachedWhenOnUi(menu.When).Evaluate(context).IsMatch)
                continue;

            var command = FindTrustedCommand(commands, menu.CommandId, menu.ExtensionId);
            if (command is null)
                continue;

            seen ??= new HashSet<string>(StringComparer.Ordinal);
            if (!seen.Add(command.CommandId))
                continue;

            bool isEnabled = string.IsNullOrWhiteSpace(command.Enablement) ||
                GetCachedWhenOnUi(command.Enablement).Evaluate(context).IsMatch;
            var entryDir = catalog.FindExtension(command.ExtensionId)?.EntryDirectory;

            actions ??= [];
            actions.Add(new ScmTitleExtensionAction(
                command.CommandId,
                command.ShortTitle ?? command.Title,
                command.Icon,
                command.IconLight,
                command.IconDark,
                entryDir,
                isEnabled));
        }

        return actions is null ? Array.Empty<ScmTitleExtensionAction>() : actions;
    }

    internal void InvokeScmTitleExtensionActionOnUi(string commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return;
        DispatchUiCommand(commandId, CommandOrigin.Toolbar);
    }

    internal ExtensionGitStateSnapshot BuildExtensionGitStateSnapshotOnUi()
    {
        var service = GetGitService();
        var gitExec = service.IsGitAvailable ? service.GitExecutablePath : null;
        var activeRoot = activeGitRepositoryRoot.Peek();
        var activeKey = string.IsNullOrWhiteSpace(activeRoot) ? null : NormalizeRealPathKey(activeRoot);
        var currentStatus = gitStatus.Peek();
        var currentRepos = gitRepositories.Peek();

        var sourceRepos = new List<GitRepositorySnapshot>(Math.Max(1, currentRepos.Count));
        if (currentRepos.Count > 0)
        {
            for (int i = 0; i < currentRepos.Count; i++)
            {
                if (currentRepos[i].IsRepository && !string.IsNullOrWhiteSpace(currentRepos[i].RepositoryRoot))
                    sourceRepos.Add(currentRepos[i]);
            }
        }
        else if (currentStatus.IsRepository && !string.IsNullOrWhiteSpace(currentStatus.RepositoryRoot))
        {
            sourceRepos.Add(currentStatus);
        }

        var wireRepos = new List<ExtensionGitRepositoryState>(sourceRepos.Count);
        var activeCommitMsg = gitCommitMessage.Peek() ?? string.Empty;
        for (int i = 0; i < sourceRepos.Count; i++)
        {
            var repo = sourceRepos[i];
            var rootPath = repo.RepositoryRoot!;
            var repoKey = NormalizeRealPathKey(rootPath);
            string inputBoxVal;
            if (activeKey is not null && string.Equals(repoKey, activeKey, StringComparison.Ordinal))
            {
                inputBoxVal = activeCommitMsg;
            }
            else if (gitCommitDraftsByRepo.TryGetValue(repoKey, out var draft))
            {
                inputBoxVal = draft;
            }
            else
            {
                inputBoxVal = sourceRepos.Count == 1 ? activeCommitMsg : string.Empty;
            }

            wireRepos.Add(new ExtensionGitRepositoryState(
                RootPath: rootPath,
                BranchName: repo.BranchName,
                HeadOid: repo.HeadOid,
                UpstreamBranch: repo.UpstreamBranch,
                AheadCount: repo.AheadCount,
                BehindCount: repo.BehindCount,
                IsDetachedHead: repo.IsDetachedHead,
                InputBoxValue: inputBoxVal,
                IndexChanges: MapExtensionGitChanges(repo.StagedChanges, isStaged: true, isUntracked: false, isConflict: false),
                WorkingTreeChanges: MapExtensionGitChanges(repo.WorkingTreeChanges, isStaged: false, isUntracked: false, isConflict: false),
                UntrackedChanges: MapExtensionGitChanges(repo.UntrackedFiles, isStaged: false, isUntracked: true, isConflict: false),
                MergeChanges: MapExtensionGitChanges(repo.MergeConflicts, isStaged: false, isUntracked: false, isConflict: true)));
        }

        return new ExtensionGitStateSnapshot(
            GitExecutablePath: gitExec,
            ActiveRepositoryRoot: activeRoot ?? (sourceRepos.Count > 0 ? sourceRepos[0].RepositoryRoot : null),
            Repositories: wireRepos);
    }

    internal ExtensionGitStateSnapshot? CaptureExtensionGitStateSnapshot()
    {
        if (uiDispatcher.CheckAccess())
            return BuildExtensionGitStateSnapshotOnUi();

        try
        {
            return InvokeOnUiAsync(BuildExtensionGitStateSnapshotOnUi, WindowScope.LifetimeToken)
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            return null;
        }
    }

    private void NotifyExtensionHostGitStateChangedOnUi()
    {
        if (Volatile.Read(ref sourceControlDetached) != 0 || IsTeardownStarted)
            return;

        var snapshot = BuildExtensionGitStateSnapshotOnUi();
        extensions.NotifyGitStateChanged(snapshot);
    }

    internal void SetGitCommitMessageFromExtensionOnUi(string rootPath, string value)
    {
        var normalized = value ?? string.Empty;
        var targetKey = string.IsNullOrWhiteSpace(rootPath) ? null : NormalizeRealPathKey(rootPath);
        if (targetKey is not null)
            gitCommitDraftsByRepo[targetKey] = normalized;

        var activeRoot = activeGitRepositoryRoot.Peek();
        var activeKey = string.IsNullOrWhiteSpace(activeRoot) ? null : NormalizeRealPathKey(activeRoot);
        bool appliesToActive = targetKey is null ||
            activeKey is null ||
            string.Equals(targetKey, activeKey, StringComparison.Ordinal) ||
            gitRepositories.Peek().Count <= 1;

        if (appliesToActive && !string.Equals(gitCommitMessage.Peek(), normalized, StringComparison.Ordinal))
            gitCommitMessage.Value = normalized;
    }

    internal async Task<ExtensionGitActionResult> ExecuteExtensionGitActionAsync(
        ExtensionGitActionRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!CurrentGitEnabled)
            return ExtensionGitActionResult.Fail("Git integration is disabled in settings.");

        var service = GetGitService();
        if (!service.IsGitAvailable)
            return ExtensionGitActionResult.Fail("Git executable is not available.");

        var repoRoot = string.IsNullOrWhiteSpace(request.RootPath)
            ? await InvokeOnUiAsync(() => activeGitRepositoryRoot.Peek() ?? gitStatus.Peek().RepositoryRoot, ct).ConfigureAwait(false)
            : Path.GetFullPath(request.RootPath);

        if (string.IsNullOrWhiteSpace(repoRoot))
            return ExtensionGitActionResult.Fail("No active Git repository.");

        var activeKey = await InvokeOnUiAsync(() =>
        {
            var r = activeGitRepositoryRoot.Peek() ?? gitStatus.Peek().RepositoryRoot;
            return string.IsNullOrWhiteSpace(r) ? null : NormalizeRealPathKey(r);
        }, ct).ConfigureAwait(false);
        bool isActiveRepo = activeKey is null ||
            string.Equals(NormalizeRealPathKey(repoRoot), activeKey, StringComparison.Ordinal);

        GitOperationResult opResult;
        bool refreshCommits = false;
        bool clearCommitMessage = false;

        switch (request.Action)
        {
            case "status":
            {
                var status = await service.GetStatusAsync(repoRoot, ct).ConfigureAwait(false);
                await ApplyExtensionGitUpdatedSnapshotAsync(repoRoot, status, isActiveRepo, refreshCommits: false, clearCommitMessage: false, ct).ConfigureAwait(false);
                var updated = await InvokeOnUiAsync(BuildExtensionGitStateSnapshotOnUi, ct).ConfigureAwait(false);
                return ExtensionGitActionResult.Ok(updated);
            }

            case "stage":
                opResult = request.Paths.Count == 0
                    ? await service.StageAllAsync(repoRoot, ct).ConfigureAwait(false)
                    : await service.StageAsync(repoRoot, request.Paths, ct).ConfigureAwait(false);
                break;

            case "unstage":
                opResult = request.Paths.Count == 0
                    ? await service.UnstageAllAsync(repoRoot, ct).ConfigureAwait(false)
                    : await service.UnstageAsync(repoRoot, request.Paths, ct).ConfigureAwait(false);
                break;

            case "commit":
                opResult = await service.CommitAsync(repoRoot, request.Message ?? string.Empty, ct).ConfigureAwait(false);
                refreshCommits = opResult.Succeeded;
                clearCommitMessage = opResult.Succeeded;
                break;

            case "push":
                opResult = await service.PushAsync(repoRoot, setUpstream: request.Flag, ct).ConfigureAwait(false);
                break;

            case "pull":
                opResult = await service.PullAsync(repoRoot, rebase: request.Flag, ct).ConfigureAwait(false);
                refreshCommits = opResult.Succeeded;
                break;

            case "fetch":
                opResult = await service.FetchAsync(repoRoot, prune: request.Flag, ct).ConfigureAwait(false);
                break;

            case "checkout":
                if (string.IsNullOrWhiteSpace(request.RefName))
                    return ExtensionGitActionResult.Fail("Checkout target branch/ref is empty.");
                opResult = await service.CheckoutBranchAsync(repoRoot, request.RefName, ct).ConfigureAwait(false);
                refreshCommits = opResult.Succeeded;
                break;

            default:
                return ExtensionGitActionResult.Unhandled();
        }

        if (opResult.UpdatedSnapshot is { } updatedSnap)
        {
            await ApplyExtensionGitUpdatedSnapshotAsync(
                repoRoot,
                updatedSnap,
                isActiveRepo,
                refreshCommits,
                clearCommitMessage,
                ct).ConfigureAwait(false);
        }

        var nextWire = await InvokeOnUiAsync(BuildExtensionGitStateSnapshotOnUi, ct).ConfigureAwait(false);
        return opResult.Succeeded
            ? ExtensionGitActionResult.Ok(nextWire)
            : ExtensionGitActionResult.Fail(opResult.ErrorMessage ?? $"Git action '{request.Action}' failed.", nextWire);
    }

    internal async Task<GitScmOperationResult> UndoLastGitCommitForRepositoryAsync(
        string targetRepoRoot,
        CancellationToken ct = default)
    {
        var activeRoot = await InvokeOnUiAsync(() => activeGitRepositoryRoot.Peek() ?? gitStatus.Peek().RepositoryRoot, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(targetRepoRoot) ||
            (activeRoot is not null && string.Equals(NormalizeRealPathKey(targetRepoRoot), NormalizeRealPathKey(activeRoot), StringComparison.Ordinal)))
        {
            return await UndoLastGitCommitAsync(ct).ConfigureAwait(false);
        }

        var service = GetGitService();
        if (!service.IsGitAvailable)
            return new GitScmOperationResult(false, L("scm.gitMissingTitle"), GitRepositorySnapshot.GitUnavailable());

        var op = await service.UndoLastCommitAsync(Path.GetFullPath(targetRepoRoot), ct).ConfigureAwait(false);
        var snap = op.UpdatedSnapshot ?? await service.GetStatusAsync(Path.GetFullPath(targetRepoRoot), ct).ConfigureAwait(false);
        await ApplyExtensionGitUpdatedSnapshotAsync(Path.GetFullPath(targetRepoRoot), snap, isActiveRepo: false, refreshCommits: false, clearCommitMessage: false, ct).ConfigureAwait(false);
        return new GitScmOperationResult(op.Succeeded, op.ErrorMessage, snap);
    }

    private async Task ApplyExtensionGitUpdatedSnapshotAsync(
        string repoRoot,
        GitRepositorySnapshot snapshot,
        bool isActiveRepo,
        bool refreshCommits,
        bool clearCommitMessage,
        CancellationToken ct)
    {
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var capturedEpoch = WorkspaceEpoch;
        await InvokeOnUiSoftAsync(() =>
        {
            if (!IsSourceControlEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            if (clearCommitMessage)
            {
                gitCommitDraftsByRepo[NormalizeRealPathKey(repoRoot)] = string.Empty;
                if (isActiveRepo)
                    gitCommitMessage.Value = string.Empty;
            }

            if (snapshot.IsRepository)
            {
                UpsertGitRepositorySnapshotOnUi(snapshot);
                if (isActiveRepo)
                {
                    gitStatus.Value = snapshot;
                    activeGitRepositoryRoot.Value = snapshot.RepositoryRoot;
                    PruneScmSelectionOnUi(snapshot);
                    NotifyGitStatusUpdatedForGitProOnUi(snapshot);
                }
            }

            NotifyExtensionHostGitStateChangedOnUi();
            if (Volatile.Read(ref commandService) is { } liveCommands)
                liveCommands.RefreshWindowContextKeysOnUi();
        }, ct).ConfigureAwait(false);

        if (refreshCommits && isActiveRepo && snapshot.IsRepository && snapshot.HasHead)
        {
            try
            {
                await LoadRecentGitCommitsAsync(ct: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
    }

    private static IReadOnlyList<ExtensionGitFileChange> MapExtensionGitChanges(
        IReadOnlyList<GitFileChange> changes,
        bool isStaged,
        bool isUntracked,
        bool isConflict)
    {
        if (changes.Count == 0)
            return Array.Empty<ExtensionGitFileChange>();

        var result = new ExtensionGitFileChange[changes.Count];
        for (int i = 0; i < changes.Count; i++)
        {
            var c = changes[i];
            result[i] = new ExtensionGitFileChange(
                RelativePath: c.RelativePath,
                FullPath: c.FullPath,
                OriginalRelativePath: c.OriginalRelativePath,
                Status: MapToVsCodeGitStatus(c, isStaged, isUntracked, isConflict),
                IsStaged: isStaged,
                IsUntracked: isUntracked,
                IsConflict: isConflict);
        }
        return result;
    }

    private static int MapToVsCodeGitStatus(GitFileChange change, bool isStaged, bool isUntracked, bool isConflict)
    {
        if (isUntracked || change.Kind == GitFileChangeKind.Untracked)
            return 7; // Status.UNTRACKED

        if (isConflict || change.IsConflict)
        {
            return (change.Conflict?.StatusCode ?? change.StatusCode) switch
            {
                "DD" => 16, // BOTH_DELETED
                "AU" => 12, // ADDED_BY_US
                "UD" => 15, // DELETED_BY_THEM
                "UA" => 13, // ADDED_BY_THEM
                "DU" => 14, // DELETED_BY_US
                "AA" => 17, // BOTH_ADDED
                _ => 18,    // BOTH_MODIFIED
            };
        }

        if (isStaged)
        {
            return change.Kind switch
            {
                GitFileChangeKind.Added => 1,    // INDEX_ADDED
                GitFileChangeKind.Deleted => 2,  // INDEX_DELETED
                GitFileChangeKind.Renamed => 3,  // INDEX_RENAMED
                GitFileChangeKind.Copied => 4,   // INDEX_COPIED
                _ => 0,                          // INDEX_MODIFIED
            };
        }

        return change.Kind switch
        {
            GitFileChangeKind.Deleted => 6,      // DELETED
            GitFileChangeKind.Added => 9,        // INTENT_TO_ADD
            GitFileChangeKind.Renamed => 10,     // INTENT_TO_RENAME
            _ => 5,                              // MODIFIED
        };
    }

    private static string? TryParseFilePathFromCommandArg(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile)
            return uri.LocalPath;
        return raw;
    }
}
