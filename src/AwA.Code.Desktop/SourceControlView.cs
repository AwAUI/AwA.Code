using System.Buffers;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Motion;
using AwA.Code.Core.Git;
using AwA.Code.Desktop.Commanding;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using PopoverPrimitive = AwAUI.Controls.Primitives.Popover;
using PopperAlign = AwAUI.Controls.Primitives.PopperAlign;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Status-bar branch indicator component. Renders the real Git branch icon, branch name, and optional
/// ahead/behind counts strictly when the workspace is a real Git repository; renders an empty hidden
/// placeholder (zero simulated values) for non-Git folders or when Git is unavailable.
/// </summary>
internal sealed partial class StatusBarGitBranchButton(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is StatusBarGitBranchButton b && ReferenceEquals(owner, b.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((StatusBarGitBranchButton)other).owner;

    protected override Node Build()
    {
        _ = owner.AppearanceRevisionState.Value;
        _ = owner.SettingsUiRevisionState.Value;
        var status = owner.GitStatusState.Value;
        var branchText = owner.CurrentGitEnabled ? Workbench.FormatStatusBarBranchText(status) : string.Empty;
        if (string.IsNullOrEmpty(branchText))
        {
            var hidden = new Div { Class = "wb-hidden" };
            hidden.Attributes["data-slot"] = "status-git-branch-empty";
            return hidden;
        }

        var tooltip = string.IsNullOrWhiteSpace(status.UpstreamBranch)
            ? owner.L("scm.branchCurrent", branchText)
            : owner.L("scm.branchUpstream", branchText, status.UpstreamBranch);

        var syncGlyph = Workbench.Glyph(ArcIcons.RefreshCw, 11);
        syncGlyph.Style = "width:11px;height:11px;flex-shrink:0;pointer-events:none;";

        var button = Workbench.ActionButton(
            tooltip,
            "wb-changes wb-status-git-branch",
            owner.OpenGitBranchQuickPickOnUi,
            Workbench.Glyph(ArcIcons.GitBranch, 13),
            new Text(branchText),
            syncGlyph);
        button.Style = "height:100%;padding:0 6px;gap:5px;font-size:12px;";
        button.Attributes["data-slot"] = "status-git-branch";
        button.Attributes["data-branch"] = status.BranchName ?? string.Empty;
        button.Attributes["data-ahead"] = status.AheadCount.ToString(CultureInfo.InvariantCulture);
        button.Attributes["data-behind"] = status.BehindCount.ToString(CultureInfo.InvariantCulture);
        button.Attributes["data-detached"] = status.IsDetachedHead ? "true" : "false";
        return button;
    }
}

/// <summary>
/// VS Code Dark Modern Source Control sidebar and read-only Git diff view builders.
/// Self-contained styling (reusing existing <c>Workbench.css</c> tokens plus compact inline layout rules)
/// so the view renders cleanly both standalone and after Wave 5 shell wiring.
/// </summary>
internal static partial class SourceControlView
{
    internal const int SectionSpringAnimationItemLimit = 24;
    internal const int CommitInputLineHeightPx = 18;
    internal const int CommitInputVerticalChromePx = 12;
    internal const int CommitInputMinHeightPx = 30;
    internal const int CommitInputMaxHeightPx = 148;
    internal const double CommitInputApproxCharWidthPx = 7.0;

    internal readonly record struct CommitInputMetrics(int VisualLines, int HeightPx, bool NeedsScroll);

    private static readonly SvgDocument GitMergeIcon = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <circle cx="18" cy="18" r="3"/>
          <circle cx="6" cy="6" r="3"/>
          <path d="M6 21V9a9 9 0 0 0 9 9"/>
        </svg>
        """);

    private static readonly SvgDocument FolderTreeIcon = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M20 10a1 1 0 0 0 1-1V6a1 1 0 0 0-1-1h-2.5a1 1 0 0 1-.8-.4l-.9-1.2A1 1 0 0 0 15 3h-2a1 1 0 0 0-1 1v5a1 1 0 0 0 1 1Z"/>
          <path d="M20 21a1 1 0 0 0 1-1v-3a1 1 0 0 0-1-1h-2.9a1 1 0 0 1-.88-.55l-.42-.85a1 1 0 0 0-.92-.6H13a1 1 0 0 0-1 1v5a1 1 0 0 0 1 1Z"/>
          <path d="M3 5a2 2 0 0 0 2 2h3"/>
          <path d="M3 3v13a2 2 0 0 0 2 2h3"/>
        </svg>
        """);

    internal sealed class ScmTreeFolder(string name, string fullPath)
    {
        public string Name { get; set; } = name;
        public string FullPath { get; set; } = fullPath;
        public List<ScmTreeFolder> Subfolders { get; } = [];
        public List<GitFileChange> Files { get; } = [];

        public void CollectAllChanges(List<GitFileChange> destination)
        {
            for (int i = 0; i < Files.Count; i++)
                destination.Add(Files[i]);
            for (int i = 0; i < Subfolders.Count; i++)
                Subfolders[i].CollectAllChanges(destination);
        }

        public void CollectVisiblePaths(bool isRoot, string groupPrefix, Workbench owner, List<string> destination, int maxFiles = int.MaxValue)
        {
            if (destination.Count >= maxFiles)
                return;
            if (!isRoot && owner.IsScmFolderCollapsedOnUi(groupPrefix + FullPath))
                return;
            for (int i = 0; i < Subfolders.Count && destination.Count < maxFiles; i++)
                Subfolders[i].CollectVisiblePaths(false, groupPrefix, owner, destination, maxFiles);
            for (int i = 0; i < Files.Count && destination.Count < maxFiles; i++)
                destination.Add(Files[i].RelativePath);
        }
    }

    internal static ScmTreeFolder BuildCompactChangeTree(IReadOnlyList<GitFileChange> changes)
    {
        var root = new ScmTreeFolder(string.Empty, string.Empty);
        for (int i = 0; i < changes.Count; i++)
        {
            var change = changes[i];
            var normalized = change.RelativePath.Contains('\\')
                ? change.RelativePath.Replace('\\', '/')
                : change.RelativePath;
            var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length <= 1)
            {
                root.Files.Add(change);
                continue;
            }

            var cursor = root;
            string accPath = string.Empty;
            for (int p = 0; p < parts.Length - 1; p++)
            {
                var segment = parts[p];
                accPath = accPath.Length == 0 ? segment : $"{accPath}/{segment}";
                ScmTreeFolder? next = null;
                for (int s = 0; s < cursor.Subfolders.Count; s++)
                {
                    if (string.Equals(cursor.Subfolders[s].Name, segment, StringComparison.Ordinal))
                    {
                        next = cursor.Subfolders[s];
                        break;
                    }
                }
                if (next is null)
                {
                    next = new ScmTreeFolder(segment, accPath);
                    cursor.Subfolders.Add(next);
                }
                cursor = next;
            }

            cursor.Files.Add(change);
        }

        SortAndCompactFolder(root, isRoot: true);
        return root;
    }

    private static void SortAndCompactFolder(ScmTreeFolder folder, bool isRoot)
    {
        for (int i = 0; i < folder.Subfolders.Count; i++)
            SortAndCompactFolder(folder.Subfolders[i], isRoot: false);

        folder.Subfolders.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        folder.Files.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));

        if (!isRoot && folder.Files.Count == 0 && folder.Subfolders.Count == 1)
        {
            var onlyChild = folder.Subfolders[0];
            folder.Name = $"{folder.Name}/{onlyChild.Name}";
            folder.FullPath = onlyChild.FullPath;
            folder.Subfolders.Clear();
            folder.Subfolders.AddRange(onlyChild.Subfolders);
            folder.Files.AddRange(onlyChild.Files);
        }
    }

    internal static Node BuildSidebarContent(Workbench owner, NodeList body)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(body);

        var scrollContainer = new Div
        {
            Key = "scm-sidebar-scroll",
            Class = "wb-tree wb-view-enter",
            ScrollController = owner.ScmSidebarScrollController,
            OnScroll = owner.HandleScmSidebarScrollOnUi,
            Children = body,
        };
        scrollContainer.Attributes["data-slot"] = "scm-sidebar-scroll";
        return scrollContainer;
    }

    internal static CommitInputMetrics ComputeCommitInputMetrics(string? text, double availableWidthPx)
    {
        double effectiveWidth = Math.Max(100.0, availableWidthPx);
        int columnsPerLine = Math.Max(12, (int)Math.Floor(effectiveWidth / CommitInputApproxCharWidthPx));
        int visualLines = EstimateCommitInputVisualLineCount(text, columnsPerLine);
        int rawHeightPx = visualLines * CommitInputLineHeightPx + CommitInputVerticalChromePx;
        int heightPx = Math.Clamp(rawHeightPx, CommitInputMinHeightPx, CommitInputMaxHeightPx);
        return new CommitInputMetrics(visualLines, heightPx, rawHeightPx > CommitInputMaxHeightPx);
    }

    private static int EstimateCommitInputVisualLineCount(string? text, int columnsPerLine)
    {
        if (string.IsNullOrEmpty(text))
            return 1;

        int totalVisualLines = 0;
        int currentLineColumns = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                totalVisualLines += currentLineColumns == 0
                    ? 1
                    : (currentLineColumns + columnsPerLine - 1) / columnsPerLine;
                currentLineColumns = 0;
                i++;
                continue;
            }

            if (c == '\n')
            {
                totalVisualLines += currentLineColumns == 0
                    ? 1
                    : (currentLineColumns + columnsPerLine - 1) / columnsPerLine;
                currentLineColumns = 0;
                i++;
                continue;
            }

            if (c == '\t')
            {
                currentLineColumns += 4 - (currentLineColumns % 4);
                i++;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int charsConsumed) == OperationStatus.Done &&
                charsConsumed > 0)
            {
                currentLineColumns += IsWideDisplayRune(rune) ? 2 : 1;
                i += charsConsumed;
            }
            else
            {
                currentLineColumns += 1;
                i++;
            }
        }

        totalVisualLines += currentLineColumns == 0
            ? 1
            : (currentLineColumns + columnsPerLine - 1) / columnsPerLine;

        return Math.Max(1, totalVisualLines);
    }

    private static bool IsWideDisplayRune(Rune rune)
    {
        int cp = rune.Value;
        return cp >= 0x1100 && (
            cp <= 0x115F ||
            cp is 0x2329 or 0x232A ||
            (cp >= 0x2E80 && cp <= 0x303E) ||
            (cp >= 0x3040 && cp <= 0xA4CF) ||
            (cp >= 0xAC00 && cp <= 0xD7A3) ||
            (cp >= 0xF900 && cp <= 0xFAFF) ||
            (cp >= 0xFE10 && cp <= 0xFE19) ||
            (cp >= 0xFE30 && cp <= 0xFE6F) ||
            (cp >= 0xFF00 && cp <= 0xFF60) ||
            (cp >= 0xFFE0 && cp <= 0xFFE6) ||
            (cp >= 0x1F300 && cp <= 0x1FAFF) ||
            (cp >= 0x20000 && cp <= 0x3FFFD));
    }

    private static double ResolveCommitInputAvailableWidthPx(Workbench owner)
    {
        if (owner.ScmCommitInputRef.Current is { IsAttached: true } inputEl)
        {
            var rect = inputEl.GetBoundingClientRect();
            if (rect.IsFinite && rect.Width > 24f)
                return Math.Max(100.0, rect.Width - 18.0);
        }

        return Math.Max(100.0, owner.GetCurrentSidebarWidthPxOnUi() - 38.0);
    }

    internal static void RenderSidebar(Workbench owner, NodeList heading, NodeList body)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(body);

        _ = owner.AppearanceRevisionState.Value;
        _ = owner.SettingsUiRevisionState.Value;
        bool gitEnabled = owner.CurrentGitEnabled;
        var status = owner.GitStatusState.Value;
        var repositories = owner.GitRepositoriesState.Value;
        var activeRepoRoot = owner.ActiveGitRepositoryRootState.Value;
        var reposExpanded = owner.GitRepositoriesExpandedState.Value;
        var commitMessage = owner.GitCommitMessageState.Value;
        var isBusy = owner.GitBusyState.Value;
        var feedback = owner.GitFeedbackState.Value;
        var commits = owner.RecentGitCommitsState.Value;
        var commitsLoaded = owner.GitCommitsLoadedState.Value;
        var hasMoreCommits = owner.HasMoreRecentCommitsState.Value;
        var isLoadingMoreCommits = owner.IsLoadingMoreRecentCommitsState.Value;
        _ = owner.RecentCommitExpansionRevisionState.Value;
        bool isTreeView = owner.GitScmTreeViewState.Value;
        _ = owner.GitScmTreeRevisionState.Value;
        _ = owner.GitScmSelectionRevisionState.Value;
        var conflictsExpanded = owner.GitConflictsExpandedState.Value;
        var stagedExpanded = owner.GitStagedExpandedState.Value;
        var changesExpanded = owner.GitChangesExpandedState.Value;
        var commitsExpanded = owner.GitCommitsExpandedState.Value;
        var unsavedExpanded = owner.GitUnsavedExpandedState.Value;
        int stagedVisibleLimit = owner.ScmStagedVisibleLimitState.Value;
        int changesVisibleLimit = owner.ScmChangesVisibleLimitState.Value;

        var unsavedTabs = owner.GetUnsavedDirtyTabsOnUi();
        HashSet<string>? dirtyRelativePaths = gitEnabled &&
                                              status.IsGitAvailable &&
                                              status.IsRepository &&
                                              changesExpanded &&
                                              (status.WorkingTreeChanges.Count + status.UntrackedFiles.Count) > 0
            ? owner.CaptureDirtyRepoRelativePathsOnUi(status.RepositoryRoot)
            : null;

        // Heading bar toolbar actions: Refresh, View Mode (Tree/List), Git Graph, Stage All, Unstage All.
        heading.Add(ScmTool(
            owner.L("scm.refreshStatus"),
            ArcIcons.RefreshCw,
            owner.TriggerRefreshGitStatus,
            "scm-action-refresh",
            disabled: isBusy));

        if (gitEnabled && status.IsGitAvailable && status.IsRepository)
        {
            var viewModeTool = ScmTool(
                isTreeView ? owner.L("scm.viewAsList") : owner.L("scm.viewAsTree"),
                isTreeView ? ArcIcons.List : FolderTreeIcon,
                owner.ToggleGitScmTreeViewOnUi,
                "scm-action-toggle-view-mode",
                disabled: false);
            heading.Add(viewModeTool);

            heading.Add(ScmTool(
                owner.L("scm.openGraph"),
                ArcIcons.GitBranch,
                owner.OpenGitGraphOnUi,
                "scm-open-git-graph",
                disabled: isBusy));

            int workingTotal = status.WorkingTreeChanges.Count + status.UntrackedFiles.Count;
            bool stageAllDisabled = isBusy || status.HasConflicts || workingTotal == 0;
            var stageAllLabel = status.HasConflicts
                ? owner.L("scm.stageAllConflicts")
                : workingTotal == 0 ? owner.L("scm.stageAllNoChanges") : owner.L("scm.stageAllShort");
            heading.Add(ScmTool(
                stageAllLabel,
                ArcIcons.Plus,
                owner.TriggerStageAllGitChanges,
                "scm-action-stage-all",
                disabled: stageAllDisabled));

            bool unstageAllDisabled = isBusy || status.StagedChanges.Count == 0;
            var unstageAllLabel = status.StagedChanges.Count == 0
                ? owner.L("scm.unstageAllNoChanges")
                : owner.L("scm.unstageAllShort");
            heading.Add(ScmTool(
                unstageAllLabel,
                ArcIcons.Minus,
                owner.TriggerUnstageAllGitChanges,
                "scm-action-unstage-all",
                disabled: unstageAllDisabled));

            var scmTitleActions = owner.GetScmTitleExtensionActionsOnUi();
            bool isLightTheme = owner.IsLightColorThemeOnUi;
            for (int i = 0; i < scmTitleActions.Count; i++)
            {
                var extAction = scmTitleActions[i];
                var capturedCmdId = extAction.CommandId;
                var iconNode = ExtensionIconResolver.BuildCommandIcon(
                    extAction.Icon,
                    extAction.IconLight,
                    extAction.IconDark,
                    extAction.EntryDirectory,
                    isLightTheme,
                    size: 15,
                    inheritColor: true,
                    fallbackIcon: ResolveScmExtensionActionIcon(extAction.Icon));
                var slot = $"scm-ext-action:{capturedCmdId}";
                var btn = CreateActionButton(
                    extAction.Title,
                    "wb-tool",
                    () => owner.InvokeScmTitleExtensionActionOnUi(capturedCmdId),
                    disabled: !extAction.IsEnabled,
                    iconNode);
                if (!extAction.IsEnabled)
                    btn.Style = "opacity:0.45;cursor:default;";
                btn.Attributes["data-slot"] = slot;
                heading.Add(new Tooltip
                {
                    Key = slot,
                    Content = extAction.Title,
                    Side = Side.Bottom,
                    Children = [btn],
                });
            }
        }

        if (isBusy)
            body.Add(WorkbenchMotion.BuildProgressBar("scm-progress", active: true));

        if (!gitEnabled)
        {
            body.Add(BuildInfoNotice(
                slot: "scm-git-disabled",
                title: owner.L("scm.gitDisabledTitle"),
                detail: owner.L("scm.gitDisabledDetail")));
        }
        else if (!status.IsGitAvailable)
        {
            body.Add(BuildInfoNotice(
                slot: "scm-git-unavailable",
                title: owner.L("scm.gitMissingTitle"),
                detail: string.IsNullOrWhiteSpace(status.ErrorMessage)
                    ? owner.L("scm.gitMissingDetail")
                    : status.ErrorMessage));
        }
        else if (!status.IsRepository)
        {
            body.Add(BuildInfoNotice(
                slot: "scm-not-repository",
                title: owner.L("scm.notRepoTitle"),
                detail: string.IsNullOrWhiteSpace(status.ErrorMessage)
                    ? owner.L("scm.notRepoDetail")
                    : status.ErrorMessage));
        }
        else
        {
            RenderGitRepositorySections(
                owner,
                body,
                status,
                repositories,
                activeRepoRoot,
                reposExpanded,
                commitMessage,
                isBusy,
                isTreeView,
                feedback,
                commits,
                commitsLoaded,
                hasMoreCommits,
                isLoadingMoreCommits,
                conflictsExpanded,
                stagedExpanded,
                changesExpanded,
                commitsExpanded,
                stagedVisibleLimit,
                changesVisibleLimit,
                dirtyRelativePaths);
        }

        // Show "未保存的更改" in non-Git folders or whenever there are actual unsaved dirty tabs.
        bool isGitRepoActive = gitEnabled && status.IsGitAvailable && status.IsRepository;
        if (unsavedTabs.Length > 0 || !isGitRepoActive)
        {
            RenderUnsavedChangesSection(owner, body, unsavedTabs, unsavedExpanded);
        }
    }

    internal static Node? BuildDiffView(Workbench owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        _ = owner.AppearanceRevisionState.Value;
        _ = owner.SettingsUiRevisionState.Value;
        _ = owner.DiffNavRevisionState.Value;
        bool hideUnchangedRegions = owner.GitDiffHideUnchangedRegionsState.Value;
        bool isDiffDirty = owner.GitDiffDirtyState.Value;
        int currentGitHunkIndex = owner.GitDiffCurrentHunkIndexState.Value;
        bool isBusy = owner.GitBusyState.Value;
        if (owner.GitDiffState.Value is not { } diff)
            return null;
        bool renderSideBySide = owner.EffectiveDiffRenderSideBySideOnUi;
        bool ignoreTrimWhitespace = owner.EffectiveDiffIgnoreTrimWhitespaceOnUi;

        var fileName = Path.GetFileName(diff.FullPath);
        if (string.IsNullOrEmpty(fileName))
            fileName = diff.RelativePath;

        var headerChildren = new NodeList
        {
            Workbench.FileIcon(fileName),
            new Text(diff.Title)
            {
                Class = "wb-truncate",
                Style = "font-size:12px;font-weight:600;color:var(--wb-text-bright);flex-shrink:1;",
            },
            new Text($"{diff.LeftLabel} ↔ {diff.RightLabel}")
            {
                Class = "wb-truncate",
                Style = "font-size:11px;color:var(--wb-muted);margin-left:4px;",
            },
        };

        if (diff.IsReadOnly)
        {
            var readonlyBadge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-muted",
                Children = [new Text(owner.L("scm.readOnly"))],
            };
            readonlyBadge.Attributes["data-slot"] = "git-diff-readonly-badge";
            headerChildren.Add(readonlyBadge);
        }
        else
        {
            var editableBadge = new Div
            {
                Class = isDiffDirty ? "wb-ext-badge wb-ext-badge-warn" : "wb-ext-badge wb-ext-badge-ok",
                Children = [new Text(isDiffDirty ? owner.L("scm.modified") : owner.L("scm.editable"))],
            };
            editableBadge.Attributes["data-slot"] = "git-diff-editable-badge";
            editableBadge.Attributes["data-dirty"] = isDiffDirty ? "true" : "false";
            headerChildren.Add(editableBadge);
        }

        headerChildren.Add(new Div { Class = "wb-fill" });

        IReadOnlyList<GitDiffHunk> patchHunks = owner.GetCachedGitDiffPatchHunksOnUi(diff);

        if (!diff.IsBinary)
        {
            var diffSignature = string.Create(
                CultureInfo.InvariantCulture,
                $"git:{diff.Kind}:{diff.RelativePath}:{diff.LeftLabel}:{diff.RightLabel}:{(ignoreTrimWhitespace ? 1 : 0)}:{diff.LeftText.Length}:{diff.RightText.Length}");
            AppendDiffToolbarControls(
                owner,
                headerChildren,
                diffSignature,
                diff.LeftText,
                diff.RightText,
                renderSideBySide,
                ignoreTrimWhitespace,
                onNavigateHunk: owner.NavigateGitDiffHunkOnUi);

            var hideUnchangedLabel = hideUnchangedRegions ? owner.L("scm.expandUnchanged") : owner.L("scm.collapseUnchanged");
            var hideUnchangedBtn = CreateDiffToolbarIconButton(
                label: hideUnchangedLabel,
                icon: hideUnchangedRegions ? ArcIcons.ChevronsUpDown : ArcIcons.ChevronsDownUp,
                slot: "git-diff-hide-unchanged",
                onClick: owner.ToggleGitDiffHideUnchangedRegionsOnUi,
                disabled: false,
                active: hideUnchangedRegions);
            hideUnchangedBtn.Attributes["aria-pressed"] = hideUnchangedRegions ? "true" : "false";
            hideUnchangedBtn.Attributes["data-hide-unchanged"] = hideUnchangedRegions ? "true" : "false";
            headerChildren.Add(new Tooltip
            {
                Key = "git-diff-hide-unchanged",
                Content = hideUnchangedLabel,
                Side = Side.Bottom,
                Children = [hideUnchangedBtn],
            });

            if (diff.Kind == GitDiffKind.WorkingTree)
            {
                if (patchHunks.Count > 0)
                {
                    var stageHunkBtn = CreateActionButton(
                        label: owner.L("scm.stageHunk"),
                        cls: "wb-ext-btn",
                        onClick: owner.TriggerStageActiveGitDiffHunk,
                        disabled: isBusy,
                        Workbench.Glyph(ArcIcons.Plus, 13),
                        new Text(owner.L("scm.stageHunkShort")));
                    stageHunkBtn.Attributes["data-slot"] = "git-diff-stage-hunk";
                    headerChildren.Add(stageHunkBtn);

                    bool revertDisabled = isBusy || diff.HasUnsavedBufferWarning;
                    var revertHunkBtn = CreateActionButton(
                        label: diff.HasUnsavedBufferWarning ? owner.L("scm.revertHunkUnsaved") : owner.L("scm.revertHunk"),
                        cls: "wb-ext-btn",
                        onClick: owner.TriggerRevertActiveGitDiffHunk,
                        disabled: revertDisabled,
                        Workbench.Glyph(ArcIcons.Undo2, 13),
                        new Text(owner.L("scm.revertHunkShort")));
                    revertHunkBtn.Attributes["data-slot"] = "git-diff-revert-hunk";
                    headerChildren.Add(revertHunkBtn);
                }

                if (!diff.IsReadOnly && isDiffDirty)
                {
                    var saveDiffBtn = CreateActionButton(
                        label: owner.L("scm.saveDiff"),
                        cls: "wb-ext-btn wb-ext-btn-primary",
                        onClick: owner.TriggerSaveActiveGitDiff,
                        disabled: isBusy,
                        Workbench.Glyph(ArcIcons.Download, 13),
                        new Text(owner.L("scm.saveChanges")));
                    saveDiffBtn.Attributes["data-slot"] = "git-diff-save";
                    headerChildren.Add(saveDiffBtn);
                }
            }
            else if (diff.Kind == GitDiffKind.Staged && patchHunks.Count > 0)
            {
                var unstageHunkBtn = CreateActionButton(
                    label: owner.L("scm.unstageHunk"),
                    cls: "wb-ext-btn",
                    onClick: owner.TriggerUnstageActiveGitDiffHunk,
                    disabled: isBusy,
                    Workbench.Glyph(ArcIcons.Minus, 13),
                    new Text(owner.L("scm.unstageHunkShort")));
                unstageHunkBtn.Attributes["data-slot"] = "git-diff-unstage-hunk";
                headerChildren.Add(unstageHunkBtn);
            }
        }

        if (diff.Kind == GitDiffKind.WorkingTree && owner.GetCachedGitDiffFileExistsOnUi(diff))
        {
            var capturedFullPath = diff.FullPath;
            var openBtn = Workbench.ActionButton(
                owner.L("scm.openFile"),
                "wb-ext-btn",
                () => owner.OpenFileFromGitDiff(capturedFullPath),
                Workbench.Glyph(ArcIcons.FileCode, 13),
                new Text(owner.L("scm.openFileShort")));
            openBtn.Attributes["data-slot"] = "git-diff-open-file";
            headerChildren.Add(openBtn);
        }

        var closeBtn = Workbench.ActionButton(
            owner.L("scm.closeCompare"),
            "wb-ext-btn",
            owner.CloseGitDiff,
            Workbench.Glyph(ArcIcons.X, 13),
            new Text(owner.L("scm.closeCompareShort")));
        closeBtn.Attributes["data-slot"] = "git-diff-close";
        headerChildren.Add(closeBtn);

        var header = new Div
        {
            Class = "wb-scm-diff-header",
            Style = "display:flex;flex-direction:row;align-items:center;height:35px;flex-shrink:0;padding:0 10px;gap:6px;background:var(--wb-chrome);border-bottom:1px solid var(--wb-border);min-width:0;",
            Children = headerChildren,
        };
        header.Attributes["data-slot"] = "git-diff-header";

        var viewChildren = new NodeList { header };

        if (diff.HasUnsavedBufferWarning || !string.IsNullOrWhiteSpace(diff.WarningMessage))
        {
            var bannerText = diff.WarningMessage ?? owner.L("scm.unsavedDiffWarning");
            var bannerStyle = diff.IsConflict
                ? "display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 10px;flex-shrink:0;background:var(--wb-danger-bg);border-bottom:1px solid var(--wb-danger-border);color:var(--wb-danger-fg);font-size:12px;"
                : "display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 10px;flex-shrink:0;background:var(--wb-warn-bg);border-bottom:1px solid var(--wb-warn-border);color:var(--wb-warn-fg);font-size:12px;";
            var bannerIcon = diff.IsConflict ? ArcIcons.CircleAlert : ArcIcons.TriangleAlert;

            var warningBar = new Div
            {
                Class = "wb-scm-diff-warning",
                Style = bannerStyle,
                Children =
                [
                    Workbench.Glyph(bannerIcon, 14),
                    new Text(bannerText) { Class = "wb-truncate" },
                ],
            };
            warningBar.Attributes["data-slot"] = "git-diff-warning";
            warningBar.Attributes["data-unsaved-warning"] = diff.HasUnsavedBufferWarning ? "true" : "false";
            viewChildren.Add(warningBar);
        }

        if (diff.IsBinary)
        {
            var binaryNotice = new Div
            {
                Class = "wb-scm-diff-binary",
                Style = "display:flex;flex:1;align-items:center;justify-content:center;padding:16px;color:var(--wb-muted);font-size:12px;",
                Children = [new Text(owner.L("scm.binaryDiffUnavailable"))],
            };
            binaryNotice.Attributes["data-slot"] = "git-diff-binary";
            viewChildren.Add(binaryNotice);
        }
        else
        {
            var isLightTheme = BuiltInColorThemeCatalog.ResolveDescriptor(owner.ResolvedActiveColorThemeIdOnUi).IsLight;
            var overviewWidth = owner.CurrentDiffOverviewRulerWidthPx;
            var capturedHunkCount = patchHunks.Count;
            var activeHunkIdx = capturedHunkCount > 0 ? Math.Clamp(currentGitHunkIndex, 0, capturedHunkCount - 1) : -1;

            viewChildren.Add(new Div
            {
                Key = ("git-diff-body", diff.Kind, diff.RelativePath),
                Style = "display:flex;flex-direction:row;flex:1;min-height:0;min-width:0;width:100%;overflow:hidden;",
                Children =
                [
                    new DiffEditor
                    {
                        Key = (diff.Kind, diff.RelativePath, diff.LeftLabel, diff.RightLabel),
                        OriginalText = diff.LeftText,
                        ModifiedText = diff.RightText,
                        LanguageId = diff.LanguageId,
                        IsReadOnly = diff.IsReadOnly,
                        RenderSideBySide = renderSideBySide,
                        HideUnchangedRegions = hideUnchangedRegions,
                        IgnoreTrimWhitespace = ignoreTrimWhitespace,
                        OnReady = owner.RegisterActiveDiffEditorOnUi,
                        OnModifiedTextChanged = diff.IsReadOnly ? null : owner.OnGitDiffModifiedTextChangedOnUi,
                        InlineStyle = "flex:1;min-width:0;min-height:0;height:100%;border-width:0;border-radius:0",
                    },
                    new DiffOverviewRuler
                    {
                        Key = ("git-diff-overview", diff.Kind, diff.RelativePath),
                        OriginalText = diff.LeftText,
                        ModifiedText = diff.RightText,
                        PrecomputedHunks = patchHunks,
                        ActiveHunkIndex = activeHunkIdx,
                        WidthPx = overviewWidth,
                        IsLightTheme = isLightTheme,
                        RenderSideBySide = renderSideBySide,
                        HideUnchangedRegions = hideUnchangedRegions,
                        OnSelectHunk = idx => owner.JumpToDiffOverviewHunkOnUi(idx, capturedHunkCount),
                        OnNavigate = (target, diffBody) => owner.JumpToDiffOverviewTargetOnUi(
                            target,
                            capturedHunkCount,
                            diffBody,
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"git:{diff.Kind}:{diff.RelativePath}:{diff.LeftLabel}:{diff.RightLabel}:{(ignoreTrimWhitespace ? 1 : 0)}:{diff.LeftText.Length}:{diff.RightText.Length}")),
                    },
                ],
            });
        }

        var container = new Div
        {
            Class = "wb-scm-diff-view",
            Style = "display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;width:100%;height:100%;background:var(--wb-editor);overflow:hidden;",
            Children = viewChildren,
        };
        container.Attributes["data-slot"] = "git-diff-view";
        container.Attributes["data-diff-kind"] = diff.Kind.ToString().ToLowerInvariant();
        container.Attributes["data-diff-path"] = diff.RelativePath;
        container.Attributes["data-diff-readonly"] = diff.IsReadOnly ? "true" : "false";
        container.Attributes["data-diff-hide-unchanged"] = hideUnchangedRegions ? "true" : "false";
        container.Attributes["data-diff-dirty"] = isDiffDirty ? "true" : "false";
        container.Attributes["data-diff-hunk-index"] = patchHunks.Count > 0
            ? Math.Clamp(currentGitHunkIndex, 0, patchHunks.Count - 1).ToString(CultureInfo.InvariantCulture)
            : "-1";
        container.Attributes["data-diff-side-by-side"] = renderSideBySide ? "true" : "false";
        container.Attributes["data-diff-ignore-trim-whitespace"] = ignoreTrimWhitespace ? "true" : "false";
        return container;
    }

    internal static Node BuildSavedDiffHeader(
        Workbench owner,
        string filePath,
        string originalText,
        string modifiedText,
        bool renderSideBySide,
        bool ignoreTrimWhitespace)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _ = owner.DiffNavRevisionState.Value;

        var fileName = Path.GetFileName(filePath);
        var headerChildren = new NodeList
        {
            Workbench.FileIcon(fileName),
            new Text(fileName)
            {
                Class = "wb-truncate",
                Style = "font-size:12px;font-weight:600;color:var(--wb-text-bright);flex-shrink:1;",
            },
            new Div { Class = "wb-fill" },
        };

        var signature = string.Create(
            CultureInfo.InvariantCulture,
            $"saved:{filePath}:{(ignoreTrimWhitespace ? 1 : 0)}:{originalText.Length}:{modifiedText.Length}");
        AppendDiffToolbarControls(
            owner,
            headerChildren,
            signature,
            originalText,
            modifiedText,
            renderSideBySide,
            ignoreTrimWhitespace);

        var header = new Div
        {
            Class = "wb-scm-diff-header",
            Style = "display:flex;flex-direction:row;align-items:center;height:30px;flex-shrink:0;padding:0 10px;gap:6px;background:var(--wb-chrome);border-bottom:1px solid var(--wb-border);min-width:0;",
            Children = headerChildren,
        };
        header.Attributes["data-slot"] = "saved-diff-header";
        return header;
    }

    internal static void AppendDiffToolbarControls(
        Workbench owner,
        NodeList headerChildren,
        string diffSignature,
        string originalText,
        string modifiedText,
        bool renderSideBySide,
        bool ignoreTrimWhitespace,
        Action<string, int, IReadOnlyList<Workbench.DiffChangeHunk>>? onNavigateHunk = null)
    {
        var hunks = owner.GetOrComputeDiffHunksOnUi(originalText, modifiedText, ignoreTrimWhitespace);
        int activeIndex = owner.GetActiveDiffHunkIndexOnUi(diffSignature, hunks.Count);
        bool hasChanges = hunks.Count > 0;
        var navigateHunk = onNavigateHunk ?? owner.NavigateDiffHunkOnUi;

        var counterText = hasChanges
            ? owner.L("scm.changeProgress", activeIndex + 1, hunks.Count)
            : owner.L("scm.noDiff");
        var counterPill = new Div
        {
            Style = "display:flex;align-items:center;height:20px;padding:0 7px;border-radius:3px;background:var(--wb-surface);border:1px solid var(--wb-border-strong);color:var(--wb-text);font-size:11px;flex-shrink:0;",
            Children = [new Text(counterText)],
        };
        counterPill.Attributes["data-slot"] = "diff-hunk-counter";
        counterPill.Attributes["data-hunk-count"] = hunks.Count.ToString(CultureInfo.InvariantCulture);
        counterPill.Attributes["data-active-hunk"] = hasChanges ? (activeIndex + 1).ToString(CultureInfo.InvariantCulture) : "0";
        headerChildren.Add(counterPill);

        var capturedSignature = diffSignature;
        var capturedHunks = hunks;
        var prevBtn = CreateDiffToolbarIconButton(
            label: owner.L("scm.previousChange"),
            icon: ArcIcons.ArrowUp,
            slot: "diff-prev-change",
            onClick: () => navigateHunk(capturedSignature, -1, capturedHunks),
            disabled: !hasChanges,
            active: false);
        headerChildren.Add(new Tooltip
        {
            Key = "diff-prev-change",
            Content = owner.L("scm.previousChange"),
            Side = Side.Bottom,
            Children = [prevBtn],
        });

        var nextBtn = CreateDiffToolbarIconButton(
            label: owner.L("scm.nextChange"),
            icon: ArcIcons.ArrowDown,
            slot: "diff-next-change",
            onClick: () => navigateHunk(capturedSignature, +1, capturedHunks),
            disabled: !hasChanges,
            active: false);
        headerChildren.Add(new Tooltip
        {
            Key = "diff-next-change",
            Content = owner.L("scm.nextChange"),
            Side = Side.Bottom,
            Children = [nextBtn],
        });

        var inlineLabel = renderSideBySide ? owner.L("scm.inlineView") : owner.L("scm.sideBySideView");
        var inlineBtn = CreateDiffToolbarIconButton(
            label: inlineLabel,
            icon: renderSideBySide ? ArcIcons.Rows2 : ArcIcons.Columns2,
            slot: "diff-toggle-inline",
            onClick: owner.ToggleDiffRenderSideBySideOnUi,
            disabled: false,
            active: !renderSideBySide);
        inlineBtn.Attributes["aria-pressed"] = !renderSideBySide ? "true" : "false";
        inlineBtn.Attributes["data-inline-mode"] = !renderSideBySide ? "true" : "false";
        headerChildren.Add(new Tooltip
        {
            Key = "diff-toggle-inline",
            Content = inlineLabel,
            Side = Side.Bottom,
            Children = [inlineBtn],
        });

        var wsLabel = ignoreTrimWhitespace ? owner.L("scm.ignoreWhitespaceOn") : owner.L("scm.ignoreWhitespaceOff");
        var wsBtn = CreateDiffToolbarIconButton(
            label: wsLabel,
            icon: ArcIcons.Pilcrow,
            slot: "diff-toggle-whitespace",
            onClick: owner.ToggleDiffIgnoreTrimWhitespaceOnUi,
            disabled: false,
            active: ignoreTrimWhitespace);
        wsBtn.Attributes["aria-pressed"] = ignoreTrimWhitespace ? "true" : "false";
        wsBtn.Attributes["data-ignore-whitespace"] = ignoreTrimWhitespace ? "true" : "false";
        headerChildren.Add(new Tooltip
        {
            Key = "diff-toggle-whitespace",
            Content = wsLabel,
            Side = Side.Bottom,
            Children = [wsBtn],
        });
    }

    private static Button CreateDiffToolbarIconButton(
        string label,
        SvgDocument icon,
        string slot,
        Action onClick,
        bool disabled,
        bool active)
    {
        var cls = active ? "wb-tool wb-tool-active" : "wb-tool";
        var btn = Workbench.ActionButton(label, cls, disabled ? static () => { } : onClick, Workbench.Glyph(icon, 14));
        btn.Style = disabled
            ? "width:22px;height:22px;border-radius:4px;opacity:0.4;cursor:default;"
            : active
                ? "width:22px;height:22px;border-radius:4px;background:var(--wb-selection-bg);color:var(--wb-selection-fg);"
                : "width:22px;height:22px;border-radius:4px;";
        btn.Attributes["data-slot"] = slot;
        if (disabled)
            btn.Attributes["aria-disabled"] = "true";
        return btn;
    }

    /// <summary>
    /// Lightweight, bounded, reflection-free line diff hunk detector returning 1-based line anchors for each
    /// contiguous changed region between <paramref name="originalText"/> and <paramref name="modifiedText"/>.
    /// </summary>
    internal static IReadOnlyList<Workbench.DiffChangeHunk> ComputeDiffHunks(
        string originalText,
        string modifiedText,
        bool ignoreTrimWhitespace)
    {
        var origLines = SplitNormalizedLines(originalText, ignoreTrimWhitespace);
        var modLines = SplitNormalizedLines(modifiedText, ignoreTrimWhitespace);

        int origLen = origLines.Length;
        int modLen = modLines.Length;

        int prefix = 0;
        int minLen = Math.Min(origLen, modLen);
        while (prefix < minLen && string.Equals(origLines[prefix], modLines[prefix], StringComparison.Ordinal))
            prefix++;

        if (prefix == origLen && prefix == modLen)
            return [];

        int suffix = 0;
        while (suffix < (origLen - prefix) &&
               suffix < (modLen - prefix) &&
               string.Equals(origLines[origLen - 1 - suffix], modLines[modLen - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        int m = origLen - prefix - suffix;
        int n = modLen - prefix - suffix;

        if (m == 0 && n == 0)
            return [];

        if (m == 0 || n == 0)
        {
            int origStart = Math.Min(prefix + 1, Math.Max(1, origLen));
            int modStart = Math.Min(prefix + 1, Math.Max(1, modLen));
            return [new Workbench.DiffChangeHunk(origStart, modStart)];
        }

        // Exact LCS DP for typical source files; bounded sliding-window fallback for giant files.
        const long MaxDpCells = 250_000;
        if ((long)(m + 1) * (n + 1) <= MaxDpCells)
        {
            return ComputeHunksViaLcs(origLines, modLines, prefix, m, n);
        }

        return ComputeHunksBoundedWindow(origLines, modLines, prefix, m, n);
    }

    private static string[] SplitNormalizedLines(string text, bool trimWhitespace)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var normalized = text.Contains('\r')
            ? text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            : text;
        var lines = normalized.Split('\n');
        if (trimWhitespace)
        {
            for (int i = 0; i < lines.Length; i++)
                lines[i] = lines[i].Trim();
        }
        return lines;
    }

    private static List<Workbench.DiffChangeHunk> ComputeHunksViaLcs(
        string[] origLines,
        string[] modLines,
        int prefix,
        int m,
        int n)
    {
        int stride = n + 1;
        var dp = new int[(m + 1) * stride];

        for (int i = m - 1; i >= 0; i--)
        {
            int rowOff = i * stride;
            int nextRowOff = (i + 1) * stride;
            var a = origLines[prefix + i];
            for (int j = n - 1; j >= 0; j--)
            {
                if (string.Equals(a, modLines[prefix + j], StringComparison.Ordinal))
                {
                    dp[rowOff + j] = dp[nextRowOff + j + 1] + 1;
                }
                else
                {
                    int down = dp[nextRowOff + j];
                    int right = dp[rowOff + j + 1];
                    dp[rowOff + j] = down >= right ? down : right;
                }
            }
        }

        var hunks = new List<Workbench.DiffChangeHunk>();
        int oi = 0;
        int mi = 0;
        bool inHunk = false;

        while (oi < m || mi < n)
        {
            if (oi < m && mi < n && string.Equals(origLines[prefix + oi], modLines[prefix + mi], StringComparison.Ordinal))
            {
                inHunk = false;
                oi++;
                mi++;
            }
            else
            {
                if (!inHunk)
                {
                    inHunk = true;
                    hunks.Add(new Workbench.DiffChangeHunk(prefix + oi + 1, prefix + mi + 1));
                }

                if (oi < m && (mi >= n || dp[(oi + 1) * stride + mi] >= dp[oi * stride + mi + 1]))
                {
                    oi++;
                }
                else
                {
                    mi++;
                }
            }
        }

        return hunks;
    }

    private static List<Workbench.DiffChangeHunk> ComputeHunksBoundedWindow(
        string[] origLines,
        string[] modLines,
        int prefix,
        int m,
        int n)
    {
        const int LookAhead = 16;
        var hunks = new List<Workbench.DiffChangeHunk>();
        int oi = 0;
        int mi = 0;
        bool inHunk = false;

        while (oi < m || mi < n)
        {
            if (oi < m && mi < n && string.Equals(origLines[prefix + oi], modLines[prefix + mi], StringComparison.Ordinal))
            {
                inHunk = false;
                oi++;
                mi++;
                continue;
            }

            if (!inHunk)
            {
                inHunk = true;
                hunks.Add(new Workbench.DiffChangeHunk(prefix + oi + 1, prefix + mi + 1));
            }

            // Look ahead slightly to resynchronize after short insertions/deletions.
            bool synced = false;
            for (int step = 1; step <= LookAhead && !synced; step++)
            {
                if (oi + step < m && mi < n && string.Equals(origLines[prefix + oi + step], modLines[prefix + mi], StringComparison.Ordinal))
                {
                    oi += step;
                    synced = true;
                }
                else if (mi + step < n && oi < m && string.Equals(origLines[prefix + oi], modLines[prefix + mi + step], StringComparison.Ordinal))
                {
                    mi += step;
                    synced = true;
                }
            }

            if (!synced)
            {
                if (oi < m) oi++;
                if (mi < n) mi++;
            }
        }

        return hunks;
    }

    private static void RenderGitRepositorySections(
        Workbench owner,
        NodeList body,
        GitRepositorySnapshot status,
        IReadOnlyList<GitRepositorySnapshot> repositories,
        string? activeRepoRoot,
        bool reposExpanded,
        string commitMessage,
        bool isBusy,
        bool isTreeView,
        GitFeedbackBanner? feedback,
        IReadOnlyList<GitCommitSummary> commits,
        bool commitsLoaded,
        bool hasMoreCommits,
        bool isLoadingMoreCommits,
        bool conflictsExpanded,
        bool stagedExpanded,
        bool changesExpanded,
        bool commitsExpanded,
        int stagedVisibleLimit,
        int changesVisibleLimit,
        HashSet<string>? dirtyRelativePaths)
    {
        bool mergeInProgress = owner.IsGitMergeInProgressOnUi;

        // Multi-repository selector section (rendered only when 2+ repositories are discovered in the workspace).
        if (repositories.Count > 1)
        {
            body.Add(BuildGroupHeader(
                slot: "scm-section-repositories",
                title: owner.L("scm.repositories"),
                count: repositories.Count,
                expanded: reposExpanded,
                badgeClass: "wb-ext-badge wb-ext-badge-muted",
                badgeSlot: "scm-repositories-badge",
                onToggle: () => owner.ToggleGitSectionExpanded("repositories")));

            NodeList? repoRows = null;
            if (reposExpanded)
            {
                var activeKey = string.IsNullOrWhiteSpace(activeRepoRoot)
                    ? (string.IsNullOrWhiteSpace(status.RepositoryRoot) ? null : Workbench.NormalizeRealPathKey(status.RepositoryRoot))
                    : Workbench.NormalizeRealPathKey(activeRepoRoot);

                repoRows = new NodeList(repositories.Count);
                for (int i = 0; i < repositories.Count; i++)
                {
                    var repo = repositories[i];
                    bool isActive = activeKey is not null &&
                        !string.IsNullOrWhiteSpace(repo.RepositoryRoot) &&
                        string.Equals(Workbench.NormalizeRealPathKey(repo.RepositoryRoot), activeKey, StringComparison.Ordinal);
                    repoRows.Add(BuildRepositoryRow(owner, repo, isActive, isBusy));
                }
            }

            AppendCollapsibleSectionBody(
                body,
                key: "scm-disclosure-repositories",
                slot: "scm-list-repositories",
                expanded: reposExpanded,
                itemCount: repositories.Count,
                rows: repoRows);
        }

        // Compact branch + Pro Git quick-actions bar (single balanced row that wraps gracefully when narrow).
        var branchText = Workbench.FormatStatusBarBranchText(status);
        var proActionChildren = new NodeList(10)
        {
            ScmMiniTool(owner.L("scm.pull"), ArcIcons.ArrowDown, owner.TriggerGitPullFromUi, "scm-action-pull", disabled: isBusy),
            ScmMiniTool(owner.L("scm.push"), ArcIcons.ArrowUp, owner.TriggerGitPushFromUi, "scm-action-push", disabled: isBusy),
            ScmMiniTool(owner.L("scm.fetch"), ArcIcons.Download, owner.TriggerGitFetchFromUi, "scm-action-fetch", disabled: isBusy),
            ScmMiniTool(owner.L("scm.stash"), ArcIcons.Archive, owner.OpenGitStashQuickPickOnUi, "scm-action-stash", disabled: isBusy),
            ScmMiniTool(owner.L("scm.mergeBranch"), GitMergeIcon, owner.OpenGitMergeBranchQuickPickOnUi, "scm-action-merge-branch", disabled: isBusy || status.HasConflicts),
            ScmMiniTool(
                owner.L("scm.amend"),
                ArcIcons.Pencil,
                owner.TriggerGitAmendCommitFromUi,
                "scm-action-amend",
                disabled: isBusy || !status.HasHead || status.HasConflicts),
            ScmMiniTool(
                owner.L("scm.undoCommit"),
                ArcIcons.Undo2,
                owner.TriggerGitUndoLastCommitFromUi,
                "scm-action-undo-commit",
                disabled: isBusy || !status.HasHead),
        };
        if (mergeInProgress)
        {
            var abortBtn = CreateActionButton(
                label: owner.L("scm.abortMerge"),
                cls: "wb-ext-btn wb-ext-btn-danger",
                onClick: owner.TriggerAbortGitMergeOnUi,
                disabled: isBusy,
                Workbench.Glyph(ArcIcons.X, 12),
                new Text(owner.L("scm.abortMerge")));
            abortBtn.Style = "height:20px;padding:0 6px;gap:3px;font-size:11px;";
            abortBtn.Attributes["data-slot"] = "scm-action-abort-merge";
            proActionChildren.Add(new Tooltip
            {
                Key = "scm-action-abort-merge",
                Content = owner.L("scm.abortMerge"),
                Side = Side.Bottom,
                Children = [abortBtn],
            });
        }

        var proActions = new Div
        {
            Class = "wb-scm-pro-actions",
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
            Children = proActionChildren,
        };
        proActions.Attributes["data-slot"] = "scm-pro-actions";

        var repoChildren = new NodeList(5);
        if (repositories.Count > 1 && !string.IsNullOrWhiteSpace(status.RepositoryRoot))
        {
            var activeRepoName = owner.FormatGitRepositoryDisplayName(status.RepositoryRoot);
            var repoPill = CreateActionButton(
                label: owner.L("scm.switchRepository", activeRepoName),
                cls: "wb-ext-btn",
                onClick: owner.OpenGitRepositoryQuickPickOnUi,
                disabled: isBusy,
                Workbench.Glyph(ArcIcons.Folder, 12),
                new Text(activeRepoName) { Class = "wb-truncate", Style = "font-size:11px;color:var(--wb-text-bright);" });
            repoPill.Style = "height:22px;padding:0 7px;gap:5px;max-width:48%;min-width:0;";
            repoPill.Attributes["data-slot"] = "scm-active-repo-picker";
            repoPill.Attributes["data-repo-root"] = status.RepositoryRoot;
            repoChildren.Add(repoPill);
        }

        if (!string.IsNullOrEmpty(branchText))
        {
            var branchPill = CreateActionButton(
                label: owner.L("scm.switchBranch", branchText),
                cls: "wb-ext-btn",
                onClick: owner.OpenGitBranchQuickPickOnUi,
                disabled: isBusy,
                Workbench.Glyph(ArcIcons.GitBranch, 12),
                new Text(branchText) { Class = "wb-truncate", Style = "font-size:11px;color:var(--wb-text-bright);" });
            branchPill.Style = "height:22px;padding:0 7px;gap:5px;max-width:100%;min-width:0;";
            branchPill.Attributes["data-slot"] = "scm-branch-picker";
            branchPill.Attributes["data-branch"] = status.BranchName ?? string.Empty;
            repoChildren.Add(branchPill);
        }
        if (status.IsInitialBranch && !status.HasHead)
        {
            repoChildren.Add(new Div
            {
                Class = "wb-ext-badge wb-ext-badge-muted",
                Children = [new Text(owner.L("scm.firstCommit"))],
            });
        }

        repoChildren.Add(proActions);

        var repoHeader = new Div
        {
            Class = "wb-scm-repo-header",
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:4px 6px;padding:6px 10px 4px;color:var(--wb-muted);min-width:0;",
            Children = repoChildren,
        };
        repoHeader.Attributes["data-slot"] = "scm-repo-header";
        repoHeader.Attributes["data-view-mode"] = isTreeView ? "tree" : "list";
        body.Add(repoHeader);

        // Commit message multiline auto-growing TextArea + primary Commit button.
        int stagedCount = status.StagedChanges.Count;
        var commitMetrics = ComputeCommitInputMetrics(commitMessage, ResolveCommitInputAvailableWidthPx(owner));
        var commitPlaceholder = owner.L("scm.commitPlaceholder");
        var commitAria = owner.L("scm.commitMessageAria");
        var commitInput = new TextArea
        {
            Key = "scm-commit-input",
            Ref = owner.ScmCommitInputRef,
            Value = commitMessage,
            Placeholder = commitPlaceholder,
            Disabled = isBusy,
            AriaLabel = commitAria,
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"width:100%;height:{commitMetrics.HeightPx}px;min-height:{CommitInputMinHeightPx}px;max-height:{CommitInputMaxHeightPx}px;box-sizing:border-box;flex-shrink:0;overflow-y:auto;overflow-x:hidden;white-space:pre-wrap;word-break:break-word;padding:5px 8px;border:1px solid var(--wb-border-strong);border-radius:4px;background-color:var(--wb-editor);color:var(--wb-text-bright);font-size:12px;line-height:{CommitInputLineHeightPx}px;outline:none;{(isBusy ? "opacity:0.55;" : string.Empty)}"),
            OnInput = e => owner.SetGitCommitMessage(e.Value),
            OnKeyDown = e =>
            {
                if (DesktopKeyMapper.IsImeOrDeadKey(e) ||
                    (owner.ScmCommitInputRef.Current is InputElement ie && ie.IsComposing))
                {
                    return;
                }

                if (e.PhysicalKey is PhysicalKey.Enter or PhysicalKey.NumpadEnter &&
                    (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    if (!isBusy)
                        owner.TriggerCommitGitChanges();
                }
            },
        };
        commitInput.Attributes["data-slot"] = "scm-commit-input";
        commitInput.Attributes["aria-label"] = commitAria;
        commitInput.Attributes["data-visual-lines"] = commitMetrics.VisualLines.ToString(CultureInfo.InvariantCulture);
        commitInput.Attributes["data-input-height-px"] = commitMetrics.HeightPx.ToString(CultureInfo.InvariantCulture);
        commitInput.Attributes["data-scrollable"] = commitMetrics.NeedsScroll ? "true" : "false";

        bool commitDisabled = isBusy || status.HasConflicts || stagedCount == 0;
        var commitButtonText = stagedCount > 0
            ? owner.L("scm.commitCount", stagedCount)
            : owner.L("scm.commit");
        var commitButtonTooltip = isBusy
            ? owner.L("scm.busy")
            : status.HasConflicts
                ? owner.L("scm.conflicts")
                : stagedCount == 0
                    ? owner.L("scm.noStaged")
                    : owner.L("scm.commitTooltip", stagedCount);

        bool commitDropdownOpen = owner.GitCommitDropdownOpenState.Value;
        var commitButton = CreateActionButton(
            label: commitButtonTooltip,
            cls: commitDisabled ? "wb-ext-btn" : "wb-ext-btn wb-ext-btn-primary",
            onClick: owner.TriggerCommitGitChanges,
            disabled: commitDisabled,
            Workbench.Glyph(ArcIcons.Check, 13),
            new Text(commitButtonText));
        commitButton.Style = commitDisabled
            ? "flex:1;min-width:0;height:28px;justify-content:center;border-top-right-radius:0;border-bottom-right-radius:0;opacity:0.55;cursor:default;"
            : "flex:1;min-width:0;height:28px;justify-content:center;border-top-right-radius:0;border-bottom-right-radius:0;";
        commitButton.Attributes["data-slot"] = "scm-commit-button";

        var commitMenuTrigger = CreateActionButton(
            label: owner.L("scm.commitMoreActions"),
            cls: commitDisabled ? "wb-ext-btn" : "wb-ext-btn wb-ext-btn-primary",
            onClick: static () => { },
            disabled: isBusy,
            Workbench.Glyph(ArcIcons.ChevronDown, 13));
        commitMenuTrigger.Style = commitDisabled
            ? "width:28px;height:28px;padding:0;justify-content:center;border-top-left-radius:0;border-bottom-left-radius:0;border-left:1px solid rgba(255,255,255,0.16);flex-shrink:0;"
            : "width:28px;height:28px;padding:0;justify-content:center;border-top-left-radius:0;border-bottom-left-radius:0;border-left:1px solid rgba(255,255,255,0.22);flex-shrink:0;";
        commitMenuTrigger.Attributes["data-slot"] = "scm-commit-menu-trigger";
        commitMenuTrigger.Attributes["aria-haspopup"] = "menu";
        commitMenuTrigger.Attributes["aria-expanded"] = commitDropdownOpen ? "true" : "false";

        var commitMenuItems = new NodeList(10)
        {
            BuildScmDropdownMenuItem(
                owner.L("scm.commit"),
                ArcIcons.Check,
                "scm-commit-menu-commit",
                disabled: commitDisabled,
                onClick: () =>
                {
                    owner.SetGitCommitDropdownOpenOnUi(false);
                    owner.TriggerCommitGitChanges();
                }),
            BuildScmDropdownMenuItem(
                owner.L("scm.commitAndPush"),
                ArcIcons.ArrowUp,
                "scm-commit-menu-commit-push",
                disabled: commitDisabled,
                onClick: () =>
                {
                    owner.SetGitCommitDropdownOpenOnUi(false);
                    owner.TriggerCommitAndPushGitChangesOnUi();
                }),
            BuildScmDropdownMenuItem(
                owner.L("scm.commitAndSync"),
                ArcIcons.RefreshCw,
                "scm-commit-menu-commit-sync",
                disabled: commitDisabled,
                onClick: () =>
                {
                    owner.SetGitCommitDropdownOpenOnUi(false);
                    owner.TriggerCommitAndSyncGitChangesOnUi();
                }),
            BuildScmDropdownMenuItem(
                owner.L("scm.amend"),
                ArcIcons.Pencil,
                "scm-commit-menu-amend",
                disabled: isBusy || !status.HasHead || status.HasConflicts,
                onClick: () =>
                {
                    owner.SetGitCommitDropdownOpenOnUi(false);
                    owner.TriggerGitAmendCommitFromUi();
                }),
            new Div { Style = "height:1px;margin:4px 6px;background:var(--wb-border);flex-shrink:0;" },
            BuildScmDropdownMenuItem(
                owner.L("scm.syncChanges"),
                ArcIcons.RefreshCw,
                "scm-commit-menu-sync",
                disabled: isBusy,
                onClick: () =>
                {
                    owner.SetGitCommitDropdownOpenOnUi(false);
                    owner.TriggerGitSyncFromUi();
                }),
            BuildScmDropdownMenuItem(
                owner.L("scm.pull"),
                ArcIcons.ArrowDown,
                "scm-commit-menu-pull",
                disabled: isBusy,
                onClick: () =>
                {
                    owner.SetGitCommitDropdownOpenOnUi(false);
                    owner.TriggerGitPullFromUi();
                }),
            BuildScmDropdownMenuItem(
                owner.L("scm.push"),
                ArcIcons.ArrowUp,
                "scm-commit-menu-push",
                disabled: isBusy,
                onClick: () =>
                {
                    owner.SetGitCommitDropdownOpenOnUi(false);
                    owner.TriggerGitPushFromUi();
                }),
            BuildScmDropdownMenuItem(
                owner.L("scm.undoCommit"),
                ArcIcons.Undo2,
                "scm-commit-menu-undo",
                disabled: isBusy || !status.HasHead,
                onClick: () =>
                {
                    owner.SetGitCommitDropdownOpenOnUi(false);
                    owner.TriggerGitUndoLastCommitFromUi();
                }),
        };

        var commitSplitRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:stretch;width:100%;gap:0;",
            Children =
            [
                commitButton,
                new PopoverPrimitive.Trigger { AsChild = true, Children = [commitMenuTrigger] },
            ],
        };

        var commitSplitPopover = new PopoverPrimitive.Root
        {
            Key = "scm-commit-menu-popover",
            Open = commitDropdownOpen,
            OnOpenChange = owner.SetGitCommitDropdownOpenOnUi,
            Children =
            [
                new PopoverPrimitive.Anchor { AsChild = true, Children = [commitSplitRow] },
                new PopoverPrimitive.Portal
                {
                    Children =
                    [
                        new PopoverPrimitive.Content
                        {
                            Side = Side.Bottom,
                            SideOffset = 4,
                            Align = PopperAlign.End,
                            CollisionPadding = 8,
                            Class = "wb-ext-title-menu",
                            Attributes = new AttributeDictionary
                            {
                                ["data-slot"] = "scm-commit-dropdown",
                                ["role"] = "menu",
                            },
                            Children = commitMenuItems,
                        },
                    ],
                },
            ],
        };

        var commitBox = new Div
        {
            Class = "wb-scm-commit-box",
            Style = "display:flex;flex-direction:column;gap:6px;padding:4px 10px 8px;",
            Children = [commitInput, commitSplitPopover],
        };
        commitBox.Attributes["data-slot"] = "scm-commit-box";
        body.Add(commitBox);

        // Inline feedback / warning / error bar.
        if (feedback is not null)
        {
            body.Add(BuildFeedbackBanner(owner, feedback, owner.ClearGitFeedback));
        }
        else if (!string.IsNullOrWhiteSpace(status.ErrorMessage))
        {
            body.Add(BuildFeedbackBanner(owner, new GitFeedbackBanner(GitFeedbackSeverity.Error, status.ErrorMessage), null));
        }

        // Inline Batch Action Bar when one or more files are multi-selected (Ctrl/Cmd+Click or Shift+Click).
        int selectedStagedCount = owner.SelectedStagedGitPathCount;
        int selectedWorkingCount = owner.SelectedWorkingGitPathCount;
        if (selectedStagedCount > 0 || selectedWorkingCount > 0)
        {
            body.Add(BuildBatchSelectionBar(owner, selectedStagedCount, selectedWorkingCount, isBusy, status.HasConflicts));
        }

        // Group 1: Merge Changes / Conflicts (shown when present, red badge, read-only diff + quick jump to editor).
        if (status.MergeConflicts.Count > 0)
        {
            var conflictHeaderActions = mergeInProgress
                ? new Node[]
                {
                    ScmMiniButton(
                        owner.L("scm.abortMerge"),
                        ArcIcons.X,
                        owner.TriggerAbortGitMergeOnUi,
                        "scm-group-abort-merge",
                        disabled: isBusy),
                }
                : Array.Empty<Node>();

            body.Add(BuildGroupHeader(
                slot: "scm-section-conflicts",
                title: owner.L("scm.mergeChanges"),
                count: status.MergeConflicts.Count,
                expanded: conflictsExpanded,
                badgeClass: "wb-ext-badge wb-ext-badge-err",
                badgeSlot: "scm-conflicts-badge",
                onToggle: () => owner.ToggleGitSectionExpanded("conflicts"),
                conflictHeaderActions));

            if (conflictsExpanded)
            {
                for (int i = 0; i < status.MergeConflicts.Count; i++)
                    body.Add(BuildConflictRow(owner, status.MergeConflicts[i]));
            }
        }

        // Group 2: Staged Changes (HEAD ↔ Index).
        if (status.StagedChanges.Count > 0)
        {
            var groupUnstageBtn = ScmMiniButton(
                owner.L("scm.unstageAllShort"),
                ArcIcons.Minus,
                owner.TriggerUnstageAllGitChanges,
                "scm-group-unstage-all",
                disabled: isBusy);
            body.Add(BuildGroupHeader(
                slot: "scm-section-staged",
                title: owner.L("scm.stagedChanges"),
                count: status.StagedChanges.Count,
                expanded: stagedExpanded,
                badgeClass: "wb-ext-badge wb-ext-badge-ok",
                badgeSlot: "scm-staged-badge",
                onToggle: () => owner.ToggleGitSectionExpanded("staged"),
                groupUnstageBtn));

            NodeList? stagedRows = null;
            if (stagedExpanded)
            {
                bool hasSelectedStaged = selectedStagedCount > 0;
                int maxVisible = Math.Max(Workbench.ScmFileSectionPageSize, stagedVisibleLimit);
                if (isTreeView)
                {
                    var tree = BuildCompactChangeTree(status.StagedChanges);
                    int visibleCap = Math.Min(status.StagedChanges.Count, maxVisible);
                    List<string> visiblePaths = [with(capacity: visibleCap)];
                    tree.CollectVisiblePaths(isRoot: true, "staged:", owner, visiblePaths, maxFiles: visibleCap);
                    stagedRows = new NodeList(visibleCap + 1);
                    int remainingBudget = visibleCap;
                    int renderedFiles = 0;
                    bool truncatedByBudget = false;
                    RenderChangeTreeNodes(
                        owner,
                        tree,
                        depth: 0,
                        staged: true,
                        groupPrefix: "staged:",
                        dirtyRelativePaths: null,
                        orderedVisiblePaths: visiblePaths,
                        hasSelectionInGroup: hasSelectedStaged,
                        isBusy: isBusy,
                        hasConflicts: status.HasConflicts,
                        remainingFileBudget: ref remainingBudget,
                        renderedFileCount: ref renderedFiles,
                        truncatedByBudget: ref truncatedByBudget,
                        destination: stagedRows);

                    int totalRemaining = status.StagedChanges.Count - renderedFiles;
                    if (truncatedByBudget && totalRemaining > 0)
                        stagedRows.Add(BuildShowMoreFilesButton(owner, staged: true, totalRemaining));
                }
                else
                {
                    int renderCount = Math.Min(status.StagedChanges.Count, maxVisible);
                    stagedRows = new NodeList(renderCount + (renderCount < status.StagedChanges.Count ? 1 : 0));
                    List<string> orderedPaths = [with(capacity: renderCount)];
                    for (int i = 0; i < renderCount; i++)
                        orderedPaths.Add(status.StagedChanges[i].RelativePath);
                    for (int i = 0; i < renderCount; i++)
                    {
                        var item = status.StagedChanges[i];
                        bool isSelected = hasSelectedStaged && owner.IsScmPathSelectedOnUi(staged: true, item.RelativePath);
                        stagedRows.Add(BuildStagedRow(owner, item, isBusy, indentDepth: 0, isTreeView: false, isSelected, orderedPaths));
                    }

                    int remaining = status.StagedChanges.Count - renderCount;
                    if (remaining > 0)
                        stagedRows.Add(BuildShowMoreFilesButton(owner, staged: true, remaining));
                }
            }

            AppendCollapsibleSectionBody(
                body,
                key: "scm-disclosure-staged",
                slot: "scm-list-staged",
                expanded: stagedExpanded,
                itemCount: status.StagedChanges.Count,
                rows: stagedRows);
        }

        // Group 3: Working Tree Changes + Untracked Files (Index ↔ Working Tree).
        int changesTotal = status.WorkingTreeChanges.Count + status.UntrackedFiles.Count;
        var groupDiscardAllBtn = ScmMiniButton(
            owner.L("scm.discardAll"),
            ArcIcons.Undo2,
            owner.ArmDiscardAllGitChangesConfirmationOnUi,
            "scm-group-discard-all",
            disabled: isBusy || changesTotal == 0);
        var groupStageBtn = ScmMiniButton(
            status.HasConflicts ? owner.L("scm.stageAllConflicts") : owner.L("scm.stageAll"),
            ArcIcons.Plus,
            owner.TriggerStageAllGitChanges,
            "scm-group-stage-all",
            disabled: isBusy || status.HasConflicts || changesTotal == 0);
        body.Add(BuildGroupHeader(
            slot: "scm-section-changes",
            title: owner.L("scm.changes"),
            count: changesTotal,
            expanded: changesExpanded,
            badgeClass: "wb-ext-badge wb-ext-badge-muted",
            badgeSlot: "scm-changes-badge",
            onToggle: () => owner.ToggleGitSectionExpanded("changes"),
            groupDiscardAllBtn,
            groupStageBtn));

        NodeList? changeRows = null;
        if (changesExpanded)
        {
            if (changesTotal == 0)
            {
                changeRows = new NodeList(1);
                if (status.StagedChanges.Count == 0 && !status.HasConflicts)
                    changeRows.Add(new Text(owner.L("scm.noChanges")) { Class = "wb-hint" });
            }
            else
            {
                bool hasSelectedWorking = selectedWorkingCount > 0;
                int maxVisible = Math.Max(Workbench.ScmFileSectionPageSize, changesVisibleLimit);
                if (isTreeView)
                {
                    List<GitFileChange> combined = [with(capacity: changesTotal)];
                    for (int i = 0; i < status.WorkingTreeChanges.Count; i++)
                        combined.Add(status.WorkingTreeChanges[i]);
                    for (int i = 0; i < status.UntrackedFiles.Count; i++)
                        combined.Add(status.UntrackedFiles[i]);

                    var tree = BuildCompactChangeTree(combined);
                    int visibleCap = Math.Min(changesTotal, maxVisible);
                    List<string> visiblePaths = [with(capacity: visibleCap)];
                    tree.CollectVisiblePaths(isRoot: true, "working:", owner, visiblePaths, maxFiles: visibleCap);
                    changeRows = new NodeList(visibleCap + 1);
                    int remainingBudget = visibleCap;
                    int renderedFiles = 0;
                    bool truncatedByBudget = false;
                    RenderChangeTreeNodes(
                        owner,
                        tree,
                        depth: 0,
                        staged: false,
                        groupPrefix: "working:",
                        dirtyRelativePaths: dirtyRelativePaths,
                        orderedVisiblePaths: visiblePaths,
                        hasSelectionInGroup: hasSelectedWorking,
                        isBusy: isBusy,
                        hasConflicts: status.HasConflicts,
                        remainingFileBudget: ref remainingBudget,
                        renderedFileCount: ref renderedFiles,
                        truncatedByBudget: ref truncatedByBudget,
                        destination: changeRows);

                    int totalRemaining = changesTotal - renderedFiles;
                    if (truncatedByBudget && totalRemaining > 0)
                        changeRows.Add(BuildShowMoreFilesButton(owner, staged: false, totalRemaining));
                }
                else
                {
                    int renderCount = Math.Min(changesTotal, maxVisible);
                    int workingRenderCount = Math.Min(status.WorkingTreeChanges.Count, renderCount);
                    int untrackedRenderCount = Math.Min(status.UntrackedFiles.Count, renderCount - workingRenderCount);

                    changeRows = new NodeList(renderCount + (renderCount < changesTotal ? 1 : 0));
                    List<string> orderedPaths = [with(capacity: renderCount)];
                    for (int i = 0; i < workingRenderCount; i++)
                        orderedPaths.Add(status.WorkingTreeChanges[i].RelativePath);
                    for (int i = 0; i < untrackedRenderCount; i++)
                        orderedPaths.Add(status.UntrackedFiles[i].RelativePath);

                    for (int i = 0; i < workingRenderCount; i++)
                    {
                        var item = status.WorkingTreeChanges[i];
                        bool isDirty = dirtyRelativePaths is not null && dirtyRelativePaths.Contains(item.RelativePath);
                        bool isSelected = hasSelectedWorking && owner.IsScmPathSelectedOnUi(staged: false, item.RelativePath);
                        changeRows.Add(BuildWorkingTreeRow(owner, item, isDirty, isBusy, indentDepth: 0, isTreeView: false, isSelected, orderedPaths));
                    }

                    for (int i = 0; i < untrackedRenderCount; i++)
                    {
                        var item = status.UntrackedFiles[i];
                        bool isDirty = dirtyRelativePaths is not null && dirtyRelativePaths.Contains(item.RelativePath);
                        bool isSelected = hasSelectedWorking && owner.IsScmPathSelectedOnUi(staged: false, item.RelativePath);
                        changeRows.Add(BuildWorkingTreeRow(owner, item, isDirty, isBusy, indentDepth: 0, isTreeView: false, isSelected, orderedPaths));
                    }

                    int remaining = changesTotal - renderCount;
                    if (remaining > 0)
                        changeRows.Add(BuildShowMoreFilesButton(owner, staged: false, remaining));
                }
            }
        }

        AppendCollapsibleSectionBody(
            body,
            key: "scm-disclosure-changes",
            slot: "scm-list-changes",
            expanded: changesExpanded,
            itemCount: changesTotal,
            rows: changeRows);

        // Group 4: Recent Commits (collapsible, with infinite scroll + Load More fallback).
        var refreshCommitsBtn = ScmMiniButton(
            owner.L("scm.refreshHistory"),
            ArcIcons.RefreshCw,
            owner.TriggerLoadRecentGitCommits,
            "scm-commits-refresh",
            disabled: isBusy);
        body.Add(BuildGroupHeader(
            slot: "scm-section-commits",
            title: owner.L("scm.recentCommits"),
            count: commitsLoaded ? commits.Count : null,
            expanded: commitsExpanded,
            badgeClass: "wb-ext-badge wb-ext-badge-muted",
            badgeSlot: "scm-commits-badge",
            onToggle: () => owner.ToggleGitSectionExpanded("commits"),
            refreshCommitsBtn));

        NodeList? commitRows = null;
        if (commitsExpanded)
        {
            commitRows = new NodeList(Math.Max(1, commits.Count + 1));
            if (commits.Count == 0)
            {
                commitRows.Add(new Text(commitsLoaded ? owner.L("scm.noHistory") : owner.L("scm.loadingHistory")) { Class = "wb-hint" });
            }
            else
            {
                for (int i = 0; i < commits.Count; i++)
                    commitRows.Add(BuildCommitRow(owner, commits[i]));

                if (isLoadingMoreCommits)
                {
                    var loadingMore = new Div
                    {
                        Key = "scm-commits-loading-more",
                        Style = "display:flex;align-items:center;justify-content:center;padding:6px 10px;",
                        Children =
                        [
                            new Text(owner.L("scm.loadingMoreCommits"))
                            {
                                Style = "font-size:11px;color:var(--wb-muted);",
                            },
                        ],
                    };
                    loadingMore.Attributes["data-slot"] = "scm-commits-loading-more";
                    commitRows.Add(loadingMore);
                }
                else if (hasMoreCommits)
                {
                    var loadMoreBtn = CreateActionButton(
                        label: owner.L("scm.loadMoreCommits"),
                        cls: "wb-ext-btn",
                        onClick: owner.TriggerLoadMoreRecentGitCommits,
                        disabled: isBusy,
                        new Text(owner.L("scm.loadMoreCommits")));
                    loadMoreBtn.Style = "width:100%;height:24px;justify-content:center;font-size:11px;";
                    loadMoreBtn.Attributes["data-slot"] = "scm-commits-load-more";

                    commitRows.Add(new Div
                    {
                        Key = "scm-commits-load-more-wrap",
                        Style = "padding:6px 10px;",
                        Children = [loadMoreBtn],
                    });
                }
            }
        }

        AppendCollapsibleSectionBody(
            body,
            key: "scm-disclosure-commits",
            slot: "scm-list-commits",
            expanded: commitsExpanded,
            itemCount: commits.Count,
            rows: commitRows);
    }

    private static void AppendCollapsibleSectionBody(
        NodeList body,
        string key,
        string slot,
        bool expanded,
        int itemCount,
        NodeList? rows)
    {
        if (itemCount > SectionSpringAnimationItemLimit)
        {
            if (!expanded || rows is null || rows.Count == 0)
                return;

            var instantContainer = new Div
            {
                Key = key + ":instant",
                Style = "display:flex;flex-direction:column;min-width:0;",
                Children = rows,
            };
            instantContainer.Attributes["data-slot"] = slot;
            instantContainer.Attributes["data-animated"] = "false";
            body.Add(instantContainer);
            return;
        }

        body.Add(new ArcSpringDisclosure
        {
            Key = key,
            IsOpen = expanded,
            Spring = ArcSpring.Smooth,
            Children = expanded && rows is not null ? rows : [],
        });
    }

    private static Node BuildShowMoreFilesButton(Workbench owner, bool staged, int remainingCount)
    {
        int nextBatch = Math.Min(Workbench.ScmFileSectionPageSize, remainingCount);
        var label = owner.L("scm.showMoreFiles", nextBatch, remainingCount);
        var btn = CreateActionButton(
            label: label,
            cls: "wb-ext-btn",
            onClick: () => owner.ShowMoreScmSectionFilesOnUi(staged),
            disabled: false,
            new Text(label));
        btn.Style = "width:100%;height:24px;justify-content:center;font-size:11px;";
        btn.Attributes["data-slot"] = staged ? "scm-staged-show-more" : "scm-changes-show-more";
        btn.Attributes["data-remaining"] = remainingCount.ToString(CultureInfo.InvariantCulture);

        return new Div
        {
            Key = staged ? "scm-staged-show-more-wrap" : "scm-changes-show-more-wrap",
            Style = "padding:6px 10px;",
            Children = [btn],
        };
    }

    private static void RenderUnsavedChangesSection(
        Workbench owner,
        NodeList body,
        EditorTab[] unsavedTabs,
        bool expanded)
    {
        body.Add(BuildGroupHeader(
            slot: "scm-section-unsaved",
            title: owner.L("scm.unsavedChanges"),
            count: unsavedTabs.Length,
            expanded: expanded,
            badgeClass: unsavedTabs.Length > 0 ? "wb-ext-badge wb-ext-badge-warn" : "wb-ext-badge wb-ext-badge-muted",
            badgeSlot: "scm-unsaved-badge",
            onToggle: () => owner.ToggleGitSectionExpanded("unsaved")));

        NodeList? unsavedRows = null;
        if (expanded)
        {
            unsavedRows = new NodeList(Math.Max(1, unsavedTabs.Length));
            if (unsavedTabs.Length == 0)
            {
                unsavedRows.Add(new Text(owner.L("scm.noUnsavedChanges")) { Class = "wb-hint" });
            }
            else
            {
                for (int i = 0; i < unsavedTabs.Length; i++)
                    unsavedRows.Add(owner.BuildUnsavedDirtyRowOnUi(unsavedTabs[i]));
            }
        }

        AppendCollapsibleSectionBody(
            body,
            key: "scm-disclosure-unsaved",
            slot: "scm-list-unsaved",
            expanded: expanded,
            itemCount: unsavedTabs.Length,
            rows: unsavedRows);
    }

    private static Node BuildRepositoryRow(Workbench owner, GitRepositorySnapshot repo, bool isActive, bool isBusy)
    {
        var displayName = owner.FormatGitRepositoryDisplayName(repo.RepositoryRoot);
        var branchText = Workbench.FormatStatusBarBranchText(repo);
        int changeCount = repo.MergeConflicts.Count + repo.StagedChanges.Count +
                          repo.WorkingTreeChanges.Count + repo.UntrackedFiles.Count;

        var labelChildren = new NodeList
        {
            Workbench.Glyph(ArcIcons.GitBranch, 12),
            new Text(displayName)
            {
                Class = "wb-truncate",
                Style = isActive ? "font-size:12px;font-weight:600;color:var(--wb-text-bright);" : "font-size:12px;color:var(--wb-text);",
            },
        };
        if (!string.IsNullOrEmpty(branchText))
        {
            labelChildren.Add(new Text(branchText)
            {
                Class = "wb-truncate",
                Style = "font-size:11px;color:var(--wb-subtle);",
            });
        }

        var capturedRoot = repo.RepositoryRoot ?? string.Empty;
        var tooltip = owner.L("scm.repoRowTooltip", displayName, string.IsNullOrEmpty(branchText) ? capturedRoot : branchText);
        var mainBtn = CreateActionButton(
            label: tooltip,
            cls: "wb-scm-row-main",
            onClick: () => owner.TriggerSelectActiveGitRepositoryOnUi(capturedRoot),
            disabled: isBusy || string.IsNullOrWhiteSpace(capturedRoot),
            [.. labelChildren]);
        mainBtn.Style = "flex:1;min-width:0;height:22px;padding:0 4px 0 18px;gap:5px;";

        var rowChildren = new NodeList { mainBtn };
        if (changeCount > 0)
        {
            var badge = new Div
            {
                Class = repo.HasConflicts ? "wb-ext-badge wb-ext-badge-err" : "wb-ext-badge wb-ext-badge-muted",
                Children = [new Text(changeCount.ToString(CultureInfo.InvariantCulture))],
            };
            badge.Attributes["data-slot"] = "scm-repo-item-badge";
            rowChildren.Add(badge);
        }

        var row = new Div
        {
            Key = "repo:" + repo.RepositoryRoot,
            Class = isActive ? "wb-scm-row wb-scm-row-selected" : "wb-scm-row",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding-right:8px;gap:4px;min-width:0;",
            Children = rowChildren,
        };
        row.Attributes["data-slot"] = "scm-repo-item";
        row.Attributes["data-repo-root"] = repo.RepositoryRoot;
        row.Attributes["data-repo-name"] = displayName;
        row.Attributes["data-branch"] = repo.BranchName ?? string.Empty;
        row.Attributes["data-active"] = isActive ? "true" : "false";
        row.Attributes["data-change-count"] = changeCount.ToString(CultureInfo.InvariantCulture);
        return row;
    }

    private static Node BuildConflictRow(Workbench owner, GitFileChange change)
    {
        var (fileName, dirPath) = SplitDisplayPath(change.RelativePath);
        var conflictCode = change.Conflict?.StatusCode ?? change.StatusCode;
        var capturedPath = change.RelativePath;

        var labelChildren = new NodeList
        {
            Workbench.FileIcon(fileName),
            new Text(fileName) { Class = "wb-truncate", Style = "color:var(--wb-danger-fg);" },
        };
        if (!string.IsNullOrEmpty(dirPath))
            labelChildren.Add(new Text(dirPath) { Class = "wb-truncate", Style = "font-size:11px;color:var(--wb-muted);" });

        var mainBtn = Workbench.ActionButton(
            owner.L("scm.viewConflict", conflictCode, change.RelativePath),
            "wb-scm-row-main",
            () => owner.TriggerOpenGitConflictDiff(capturedPath),
            [.. labelChildren]);
        mainBtn.Style = "flex:1;min-width:0;height:22px;padding:0 4px 0 18px;gap:5px;";

        var capturedFullPath = change.FullPath;
        var openFileBtn = ScmMiniButton(
            owner.L("scm.openConflict", fileName),
            ArcIcons.FileCode,
            () => owner.OpenFileFromGitDiff(capturedFullPath),
            "scm-conflict-open-file");
        openFileBtn.Attributes["data-path"] = change.RelativePath;

        var conflictActions = WrapScmRowActions(openFileBtn);

        var badge = new Div
        {
            Class = "wb-ext-badge wb-ext-badge-err",
            Children = [new Text(conflictCode)],
        };
        badge.Attributes["title"] = owner.L("scm.unresolvedConflict", conflictCode);
        badge.Attributes["data-slot"] = "scm-conflict-code";

        var row = new Div
        {
            Key = "conflict:" + change.RelativePath,
            Class = "wb-scm-row",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding-right:8px;gap:4px;min-width:0;",
            Children = [mainBtn, conflictActions, badge],
        };
        row.Attributes["data-slot"] = "scm-item-conflict";
        row.Attributes["data-path"] = change.RelativePath;
        row.Attributes["data-conflict-code"] = conflictCode;
        return row;
    }

    private static Node BuildBatchSelectionBar(
        Workbench owner,
        int selectedStagedCount,
        int selectedWorkingCount,
        bool isBusy,
        bool hasConflicts)
    {
        int totalSelected = selectedStagedCount + selectedWorkingCount;
        var actions = new NodeList
        {
            new Text(owner.L("scm.selectedCount", totalSelected))
            {
                Style = "font-size:11px;font-weight:600;color:var(--wb-info-fg);flex-shrink:0;",
            },
            new Div { Class = "wb-fill" },
        };

        if (selectedWorkingCount > 0)
        {
            var stageSelectedBtn = CreateActionButton(
                label: owner.L("scm.stageSelected"),
                cls: "wb-ext-btn",
                onClick: owner.TriggerStageSelectedGitChangesOnUi,
                disabled: isBusy || hasConflicts,
                Workbench.Glyph(ArcIcons.Plus, 12),
                new Text(owner.L("scm.stageSelected")));
            stageSelectedBtn.Style = "height:20px;padding:0 6px;gap:3px;font-size:11px;";
            stageSelectedBtn.Attributes["data-slot"] = "scm-batch-stage";
            actions.Add(stageSelectedBtn);

            var discardSelectedBtn = CreateActionButton(
                label: owner.L("scm.discardSelected"),
                cls: "wb-ext-btn wb-ext-btn-danger",
                onClick: owner.ArmSelectedGitDiscardConfirmationOnUi,
                disabled: isBusy,
                Workbench.Glyph(ArcIcons.Undo2, 12),
                new Text(owner.L("scm.discardSelected")));
            discardSelectedBtn.Style = "height:20px;padding:0 6px;gap:3px;font-size:11px;";
            discardSelectedBtn.Attributes["data-slot"] = "scm-batch-discard";
            actions.Add(discardSelectedBtn);
        }

        if (selectedStagedCount > 0)
        {
            var unstageSelectedBtn = CreateActionButton(
                label: owner.L("scm.unstageSelected"),
                cls: "wb-ext-btn",
                onClick: owner.TriggerUnstageSelectedGitChangesOnUi,
                disabled: isBusy,
                Workbench.Glyph(ArcIcons.Minus, 12),
                new Text(owner.L("scm.unstageSelected")));
            unstageSelectedBtn.Style = "height:20px;padding:0 6px;gap:3px;font-size:11px;";
            unstageSelectedBtn.Attributes["data-slot"] = "scm-batch-unstage";
            actions.Add(unstageSelectedBtn);
        }

        var clearBtn = ScmMiniButton(
            owner.L("scm.clearSelection"),
            ArcIcons.X,
            () => owner.ClearScmSelectionOnUi(stagedOnly: null),
            "scm-batch-clear",
            disabled: false);
        actions.Add(clearBtn);

        var bar = new Div
        {
            Class = "wb-scm-batch-bar",
            Style = "display:flex;flex-direction:row;align-items:center;flex-wrap:wrap;gap:4px;margin:0 10px 6px;padding:5px 7px;border-radius:4px;background:var(--wb-info-bg);border:1px solid var(--wb-info-border);",
            Children = actions,
        };
        bar.Attributes["data-slot"] = "scm-batch-bar";
        bar.Attributes["data-selected-count"] = totalSelected.ToString(CultureInfo.InvariantCulture);
        bar.Attributes["data-selected-staged"] = selectedStagedCount.ToString(CultureInfo.InvariantCulture);
        bar.Attributes["data-selected-working"] = selectedWorkingCount.ToString(CultureInfo.InvariantCulture);
        return bar;
    }

    private static void RenderChangeTreeNodes(
        Workbench owner,
        ScmTreeFolder folder,
        int depth,
        bool staged,
        string groupPrefix,
        HashSet<string>? dirtyRelativePaths,
        IReadOnlyList<string> orderedVisiblePaths,
        bool hasSelectionInGroup,
        bool isBusy,
        bool hasConflicts,
        ref int remainingFileBudget,
        ref int renderedFileCount,
        ref bool truncatedByBudget,
        NodeList destination)
    {
        for (int i = 0; i < folder.Subfolders.Count; i++)
        {
            if (remainingFileBudget <= 0)
            {
                truncatedByBudget = true;
                return;
            }

            var sub = folder.Subfolders[i];
            var folderKey = groupPrefix + sub.FullPath;
            bool expanded = !owner.IsScmFolderCollapsedOnUi(folderKey);
            var subtreeChanges = new List<GitFileChange>();
            sub.CollectAllChanges(subtreeChanges);

            destination.Add(BuildScmFolderRow(owner, sub, depth, staged, folderKey, expanded, subtreeChanges, isBusy, hasConflicts));
            if (expanded)
            {
                RenderChangeTreeNodes(
                    owner,
                    sub,
                    depth + 1,
                    staged,
                    groupPrefix,
                    dirtyRelativePaths,
                    orderedVisiblePaths,
                    hasSelectionInGroup,
                    isBusy,
                    hasConflicts,
                    ref remainingFileBudget,
                    ref renderedFileCount,
                    ref truncatedByBudget,
                    destination);
            }
        }

        for (int i = 0; i < folder.Files.Count; i++)
        {
            if (remainingFileBudget <= 0)
            {
                truncatedByBudget = true;
                return;
            }

            var item = folder.Files[i];
            bool isSelected = hasSelectionInGroup && owner.IsScmPathSelectedOnUi(staged, item.RelativePath);
            if (staged)
            {
                destination.Add(BuildStagedRow(owner, item, isBusy, depth, isTreeView: true, isSelected, orderedVisiblePaths));
            }
            else
            {
                bool isDirty = dirtyRelativePaths is not null && dirtyRelativePaths.Contains(item.RelativePath);
                destination.Add(BuildWorkingTreeRow(owner, item, isDirty, isBusy, depth, isTreeView: true, isSelected, orderedVisiblePaths));
            }

            remainingFileBudget--;
            renderedFileCount++;
        }
    }

    private static Node BuildScmFolderRow(
        Workbench owner,
        ScmTreeFolder folder,
        int depth,
        bool staged,
        string folderKey,
        bool expanded,
        List<GitFileChange> subtreeChanges,
        bool isBusy,
        bool hasConflicts)
    {
        int padLeft = 10 + depth * 12;
        var chevron = Workbench.Glyph(expanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight, 12);
        chevron.Style = "width:12px;height:12px;flex-shrink:0;color:var(--wb-muted);";
        var folderIcon = Workbench.Glyph(expanded ? ArcIcons.FolderOpen : ArcIcons.Folder, 13);
        folderIcon.Style = "width:13px;height:13px;flex-shrink:0;color:var(--wb-folder-icon);";

        var capturedFolderKey = folderKey;
        var toggleBtn = Workbench.ActionButton(
            folder.FullPath,
            "wb-scm-row-main",
            () => owner.ToggleScmFolderCollapsedOnUi(capturedFolderKey),
            chevron,
            folderIcon,
            new Text(folder.Name) { Class = "wb-truncate", Style = "font-size:12px;color:var(--wb-text);" },
            new Text(subtreeChanges.Count.ToString(CultureInfo.InvariantCulture))
            {
                Style = "font-size:10px;color:var(--wb-subtle);flex-shrink:0;margin-left:2px;",
            });
        toggleBtn.Style = $"flex:1;min-width:0;height:22px;padding:0 4px 0 {padLeft}px;gap:4px;";
        toggleBtn.Attributes["aria-expanded"] = expanded ? "true" : "false";

        var rowChildren = new NodeList { toggleBtn };
        var folderActions = new NodeList();
        var capturedChanges = subtreeChanges;
        var capturedFolderName = folder.FullPath;

        if (staged)
        {
            var paths = new string[capturedChanges.Count];
            for (int i = 0; i < capturedChanges.Count; i++)
                paths[i] = capturedChanges[i].RelativePath;

            var unstageFolderBtn = ScmMiniButton(
                owner.L("scm.unstageFolder", capturedFolderName),
                ArcIcons.Minus,
                () => owner.TriggerUnstageGitPaths(paths),
                "scm-folder-unstage",
                disabled: isBusy);
            unstageFolderBtn.Attributes["data-folder-path"] = folder.FullPath;
            folderActions.Add(unstageFolderBtn);
        }
        else
        {
            var paths = new string[capturedChanges.Count];
            for (int i = 0; i < capturedChanges.Count; i++)
                paths[i] = capturedChanges[i].RelativePath;

            var discardFolderBtn = ScmMiniButton(
                owner.L("scm.discardFolder", capturedFolderName),
                ArcIcons.Undo2,
                () => owner.ArmBatchGitDiscardConfirmation(
                    capturedChanges,
                    owner.L("scm.folderScope", capturedFolderName, capturedChanges.Count)),
                "scm-folder-discard",
                disabled: isBusy);
            discardFolderBtn.Attributes["data-folder-path"] = folder.FullPath;
            folderActions.Add(discardFolderBtn);

            var stageFolderBtn = ScmMiniButton(
                owner.L("scm.stageFolder", capturedFolderName),
                ArcIcons.Plus,
                () => owner.TriggerStageGitPaths(paths),
                "scm-folder-stage",
                disabled: isBusy || hasConflicts);
            stageFolderBtn.Attributes["data-folder-path"] = folder.FullPath;
            folderActions.Add(stageFolderBtn);
        }

        rowChildren.Add(WrapScmRowActions(folderActions));

        var row = new Div
        {
            Key = "folder:" + folderKey,
            Class = "wb-scm-row wb-scm-folder-row",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding-right:8px;gap:3px;min-width:0;",
            Children = rowChildren,
        };
        row.Attributes["data-slot"] = "scm-tree-folder";
        row.Attributes["data-group"] = staged ? "staged" : "changes";
        row.Attributes["data-folder-path"] = folder.FullPath;
        row.Attributes["data-folder-label"] = folder.Name;
        row.Attributes["data-expanded"] = expanded ? "true" : "false";
        row.Attributes["data-file-count"] = subtreeChanges.Count.ToString(CultureInfo.InvariantCulture);
        return row;
    }

    private static Node BuildStagedRow(
        Workbench owner,
        GitFileChange change,
        bool isBusy,
        int indentDepth,
        bool isTreeView,
        bool isSelected,
        IReadOnlyList<string> orderedVisiblePaths)
    {
        var (fileName, dirPath) = SplitDisplayPath(change.RelativePath);
        var secondary = !string.IsNullOrWhiteSpace(change.OriginalRelativePath)
            ? $"← {change.OriginalRelativePath}"
            : isTreeView ? string.Empty : dirPath;
        var letter = FormatStagedLetter(change);
        var capturedPath = change.RelativePath;
        var capturedFullPath = change.FullPath;
        var capturedChange = change;
        int padLeft = isTreeView ? 18 + indentDepth * 12 : 18;

        var labelChildren = new NodeList
        {
            Workbench.FileIcon(fileName),
            new Text(fileName) { Class = "wb-truncate" },
        };
        if (!string.IsNullOrEmpty(secondary))
            labelChildren.Add(new Text(secondary) { Class = "wb-truncate", Style = "font-size:11px;color:var(--wb-muted);" });

        bool openDirectly = Workbench.ShouldOpenScmFileDirectly(staged: true, change);
        var mainTooltip = openDirectly
            ? owner.L("scm.openFileDirect", change.RelativePath)
            : owner.L("scm.viewStaged", change.RelativePath);

        var mainBtn = new Button
        {
            Class = "wb-button wb-scm-row-main",
            Style = $"flex:1;min-width:0;height:22px;padding:0 4px 0 {padLeft}px;gap:5px;",
            OnClick = e => owner.HandleScmFileRowClickOnUi(staged: true, capturedChange, orderedVisiblePaths, e.Modifiers),
            Children = labelChildren,
        };
        mainBtn.Attributes["type"] = "button";
        mainBtn.Attributes["title"] = mainTooltip;
        mainBtn.Attributes["aria-label"] = mainTooltip;

        var historyBtn = ScmMiniButton(
            owner.L("scm.fileHistory", fileName),
            ArcIcons.Clock,
            () => owner.OpenFileHistoryForPathOnUi(capturedFullPath),
            "scm-row-history",
            disabled: string.IsNullOrWhiteSpace(capturedFullPath));
        historyBtn.Attributes["data-path"] = change.RelativePath;

        var unstageBtn = ScmMiniButton(
            owner.L("scm.unstageFile", fileName),
            ArcIcons.Minus,
            () => owner.TriggerUnstageGitFile(capturedPath),
            "scm-unstage-file",
            disabled: isBusy);
        unstageBtn.Attributes["data-path"] = change.RelativePath;

        var stagedActions = WrapScmRowActions(historyBtn, unstageBtn);
        var statusGlyph = BuildStatusLetterNode(letter, change.Kind);

        var row = new Div
        {
            Key = "staged:" + change.RelativePath,
            Class = isSelected ? "wb-scm-row wb-scm-row-selected" : "wb-scm-row",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding-right:8px;gap:3px;min-width:0;",
            Children = [mainBtn, stagedActions, statusGlyph],
        };
        row.Attributes["data-slot"] = "scm-item-staged";
        row.Attributes["data-path"] = change.RelativePath;
        row.Attributes["data-status-letter"] = letter;
        row.Attributes["data-selected"] = isSelected ? "true" : "false";
        row.Attributes["data-open-direct"] = openDirectly ? "true" : "false";
        return row;
    }

    private static Node BuildWorkingTreeRow(
        Workbench owner,
        GitFileChange change,
        bool isDirtyInMemory,
        bool isBusy,
        int indentDepth,
        bool isTreeView,
        bool isSelected,
        IReadOnlyList<string> orderedVisiblePaths)
    {
        var (fileName, dirPath) = SplitDisplayPath(change.RelativePath);
        bool isUntracked = change.Kind == GitFileChangeKind.Untracked;
        var letter = isUntracked ? "U" : FormatWorkingTreeLetter(change);
        var capturedPath = change.RelativePath;
        var capturedFullPath = change.FullPath;
        var capturedChange = change;
        int padLeft = isTreeView ? 18 + indentDepth * 12 : 18;

        var labelChildren = new NodeList
        {
            Workbench.FileIcon(fileName),
            new Text(fileName) { Class = "wb-truncate" },
        };
        if (!isTreeView && !string.IsNullOrEmpty(dirPath))
            labelChildren.Add(new Text(dirPath) { Class = "wb-truncate", Style = "font-size:11px;color:var(--wb-muted);" });

        bool openDirectly = Workbench.ShouldOpenScmFileDirectly(staged: false, change);
        var tooltip = openDirectly
            ? owner.L("scm.openFileDirect", change.RelativePath)
            : isDirtyInMemory
                ? owner.L("scm.viewWorkingDirty", change.RelativePath)
                : owner.L("scm.viewWorking", change.RelativePath);

        var mainBtn = new Button
        {
            Class = "wb-button wb-scm-row-main",
            Style = $"flex:1;min-width:0;height:22px;padding:0 4px 0 {padLeft}px;gap:5px;",
            OnClick = e => owner.HandleScmFileRowClickOnUi(staged: false, capturedChange, orderedVisiblePaths, e.Modifiers),
            Children = labelChildren,
        };
        mainBtn.Attributes["type"] = "button";
        mainBtn.Attributes["title"] = tooltip;
        mainBtn.Attributes["aria-label"] = tooltip;

        var rowChildren = new NodeList { mainBtn };

        if (isDirtyInMemory)
        {
            var dirtyBadge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-warn",
                Children = [new Text(owner.L("scm.unsaved"))],
            };
            dirtyBadge.Attributes["title"] = owner.L("scm.unsavedStageHint");
            dirtyBadge.Attributes["data-slot"] = "scm-item-dirty-badge";
            rowChildren.Add(dirtyBadge);
        }

        var actionButtons = new NodeList();
        if (!isUntracked && !string.IsNullOrWhiteSpace(capturedFullPath))
        {
            var historyBtn = ScmMiniButton(
                owner.L("scm.fileHistory", fileName),
                ArcIcons.Clock,
                () => owner.OpenFileHistoryForPathOnUi(capturedFullPath),
                "scm-row-history",
                disabled: false);
            historyBtn.Attributes["data-path"] = change.RelativePath;
            actionButtons.Add(historyBtn);
        }

        var discardBtn = ScmMiniButton(
            isUntracked ? owner.L("scm.deleteUntracked", fileName) : owner.L("scm.discardWorking", fileName),
            isUntracked ? ArcIcons.Trash2 : ArcIcons.Undo2,
            () => owner.ArmGitDiscardConfirmation(capturedChange),
            "scm-discard-file",
            disabled: isBusy);
        discardBtn.Attributes["data-path"] = change.RelativePath;
        actionButtons.Add(discardBtn);

        var stageBtn = ScmMiniButton(
            owner.L("scm.stageFile", fileName),
            ArcIcons.Plus,
            () => owner.TriggerStageGitFile(capturedPath),
            "scm-stage-file",
            disabled: isBusy);
        stageBtn.Attributes["data-path"] = change.RelativePath;
        actionButtons.Add(stageBtn);

        rowChildren.Add(WrapScmRowActions(actionButtons));
        rowChildren.Add(BuildStatusLetterNode(letter, change.Kind));

        var row = new Div
        {
            Key = (isUntracked ? "untracked:" : "worktree:") + change.RelativePath,
            Class = isSelected ? "wb-scm-row wb-scm-row-selected" : "wb-scm-row",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding-right:8px;gap:3px;min-width:0;",
            Children = rowChildren,
        };
        row.Attributes["data-slot"] = isUntracked ? "scm-item-untracked" : "scm-item-change";
        row.Attributes["data-path"] = change.RelativePath;
        row.Attributes["data-status-letter"] = letter;
        row.Attributes["data-dirty"] = isDirtyInMemory ? "true" : "false";
        row.Attributes["data-selected"] = isSelected ? "true" : "false";
        row.Attributes["data-open-direct"] = openDirectly ? "true" : "false";
        return row;
    }

    private static Div WrapScmRowActions(params Node[] buttons)
    {
        var list = new NodeList(buttons.Length);
        for (int i = 0; i < buttons.Length; i++)
            list.Add(buttons[i]);
        return WrapScmRowActions(list);
    }

    private static Div WrapScmRowActions(NodeList buttons)
    {
        var wrap = new Div
        {
            Class = "wb-scm-row-actions",
            Children = buttons,
        };
        wrap.Attributes["data-slot"] = "scm-row-actions";
        return wrap;
    }

    private static Node BuildCommitRow(Workbench owner, GitCommitSummary commit)
    {
        var timeText = commit.AuthoredAt == default
            ? string.Empty
            : commit.AuthoredAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var metaText = string.IsNullOrEmpty(timeText)
            ? commit.AuthorName
            : $"{commit.AuthorName} · {timeText}";

        bool isExpanded = owner.IsRecentCommitExpandedOnUi(commit.Oid);
        bool isLoading = owner.IsRecentCommitLoadingOnUi(commit.Oid);
        bool hasFiles = owner.TryGetRecentCommitFilesOnUi(commit.Oid, out var commitFiles);

        var chevron = Workbench.Glyph(isExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight, 12);
        chevron.Style = "width:12px;height:12px;flex-shrink:0;color:var(--wb-muted);";

        var topLine = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:5px;min-width:0;",
            Children =
            [
                chevron,
                new Text(commit.Subject) { Class = "wb-truncate", Style = "font-size:12px;color:var(--wb-text);" },
            ],
        };

        var bottomLine = new Text(metaText)
        {
            Class = "wb-truncate",
            Style = "font-size:11px;color:var(--wb-subtle);padding-left:17px;",
        };

        var capturedCommit = commit;
        var row = new Button
        {
            Key = "commit-btn:" + commit.Oid,
            Class = "wb-button wb-scm-commit-row",
            Style = "display:flex;flex-direction:column;align-items:stretch;text-align:left;gap:1px;padding:4px 10px 4px 10px;border-bottom:1px solid var(--wb-row-divider);min-width:0;width:100%;",
            OnClick = _ => owner.TriggerToggleRecentCommitExpandedFromUi(capturedCommit),
            OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Right)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    owner.OpenScmCommitContextMenuOnUi(capturedCommit, e.Position);
                }
            },
            Children = [topLine, bottomLine],
        };
        row.Attributes["type"] = "button";
        row.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
        row.Attributes["data-slot"] = "scm-commit-item";
        row.Attributes["data-oid"] = commit.Oid;
        row.Attributes["data-short-oid"] = commit.ShortOid;
        row.Attributes["data-expanded"] = isExpanded ? "true" : "false";

        var hoverCard = new HoverCard
        {
            Key = "commit-hover:" + commit.Oid,
            OpenDelayMs = 300,
            CloseDelayMs = 150,
            OnOpenChange = open =>
            {
                if (open)
                    owner.TriggerLoadRecentCommitStatsFromUi(capturedCommit.Oid);
            },
            Children =
            [
                new HoverCardTrigger
                {
                    AsChild = true,
                    Children = [row],
                },
                new HoverCardContent
                {
                    Side = Side.Right,
                    Align = PopperAlign.Start,
                    SideOffset = 8f,
                    AvoidCollisions = true,
                    CollisionPadding = 8f,
                    Sticky = AwAUI.Controls.Primitives.PopperSticky.Always,
                    Class = "p-3",
                    Rest = new AttributeDictionary
                    {
                        ["style"] = "width:320px;max-width:360px;max-height:min(460px, var(--aw-popper-available-height, calc(100vh - 16px)));overflow-y:auto;overflow-x:hidden;padding:12px;box-sizing:border-box;",
                    },
                    Children = [BuildCommitHoverDetails(owner, capturedCommit, timeText)],
                },
            ],
        };

        var rowChildren = new NodeList(isExpanded ? 2 : 1) { hoverCard };
        if (isExpanded)
        {
            var fileNodes = new NodeList(Math.Max(1, hasFiles ? commitFiles.Count : 1));
            if (isLoading)
            {
                fileNodes.Add(new Text(owner.L("scm.loadingCommitFiles"))
                {
                    Class = "wb-hint",
                    Style = "padding:3px 10px 4px 28px;font-size:11px;",
                });
            }
            else if (!hasFiles || commitFiles.Count == 0)
            {
                fileNodes.Add(new Text(owner.L("scm.noCommitFiles"))
                {
                    Class = "wb-hint",
                    Style = "padding:3px 10px 4px 28px;font-size:11px;",
                });
            }
            else
            {
                for (int i = 0; i < commitFiles.Count; i++)
                    fileNodes.Add(BuildCommitFileRow(owner, commit, commitFiles[i]));
            }

            var filesContainer = new Div
            {
                Key = "commit-files:" + commit.Oid,
                Style = "display:flex;flex-direction:column;border-bottom:1px solid var(--wb-row-divider);padding:2px 0;",
                Children = fileNodes,
            };
            filesContainer.Attributes["data-slot"] = "scm-commit-files";
            filesContainer.Attributes["data-oid"] = commit.Oid;
            rowChildren.Add(filesContainer);
        }

        return new Div
        {
            Key = "commit:" + commit.Oid,
            Style = "display:flex;flex-direction:column;min-width:0;width:100%;",
            Children = rowChildren,
        };
    }

    internal static string ResolveCommitDiffAddedColor(BuiltInColorThemeDescriptor theme) =>
        theme.IsLight ? "#1a7f37" : theme.IsHighContrast ? "#89d185" : "#73c991";

    internal static string ResolveCommitDiffDeletedColor(BuiltInColorThemeDescriptor theme) =>
        theme.IsLight ? "#cf222e" : theme.IsHighContrast ? "#ff7b72" : "#f14c4c";

    private sealed partial class RecentCommitHoverStatsView(Workbench owner, string commitOid) : Component
    {
        private Workbench owner = owner;
        private string commitOid = commitOid;

        protected override bool CanAdoptProps(Component other) =>
            other is RecentCommitHoverStatsView v &&
            ReferenceEquals(owner, v.owner) &&
            string.Equals(commitOid, v.commitOid, StringComparison.Ordinal);

        protected override void AdoptProps(Component other)
        {
            var next = (RecentCommitHoverStatsView)other;
            owner = next.owner;
            commitOid = next.commitOid;
        }

        protected override Node Build()
        {
            _ = owner.RecentCommitStatsRevisionState.Value;
            _ = owner.AppearanceRevisionState.Value;
            _ = owner.SettingsUiRevisionState.Value;
            _ = owner.TransientPreviewColorThemeIdState.Value;

            var theme = BuiltInColorThemeCatalog.ResolveDescriptor(owner.ResolvedActiveColorThemeIdOnUi);
            var addedColor = ResolveCommitDiffAddedColor(theme);
            var deletedColor = ResolveCommitDiffDeletedColor(theme);
            var mutedColor = theme.IsLight ? "#59636e" : theme.IsHighContrast ? "#e5e5e5" : "#9d9d9d";

            var statsNodes = new NodeList(3);
            string stateTag;
            int insertions = 0;
            int deletions = 0;
            int filesChanged = 0;

            if (owner.TryGetRecentCommitStatsOnUi(commitOid, out var stats))
            {
                stateTag = "loaded";
                insertions = stats.Insertions;
                deletions = stats.Deletions;
                filesChanged = stats.FilesChanged;

                var insWrap = new Div
                {
                    Style = "display:inline-flex;align-items:center;height:18px;flex-shrink:0;",
                    Children =
                    [
                        new Text(string.Create(CultureInfo.InvariantCulture, $"+{stats.Insertions}"))
                        {
                            Style = $"font-family:monospace;font-size:11px;font-weight:600;line-height:1;color:{addedColor};",
                        },
                    ],
                };
                insWrap.Attributes["data-slot"] = "scm-commit-hover-insertions";

                var delWrap = new Div
                {
                    Style = "display:inline-flex;align-items:center;height:18px;flex-shrink:0;",
                    Children =
                    [
                        new Text(string.Create(CultureInfo.InvariantCulture, $"-{stats.Deletions}"))
                        {
                            Style = $"font-family:monospace;font-size:11px;font-weight:600;line-height:1;color:{deletedColor};",
                        },
                    ],
                };
                delWrap.Attributes["data-slot"] = "scm-commit-hover-deletions";

                var filesWrap = new Div
                {
                    Style = "display:inline-flex;align-items:center;height:18px;min-width:0;",
                    Children =
                    [
                        new Text(owner.L("scm.commitHover.filesChanged", stats.FilesChanged))
                        {
                            Style = $"font-size:11px;line-height:1;color:{mutedColor};",
                        },
                    ],
                };
                filesWrap.Attributes["data-slot"] = "scm-commit-hover-files-changed";

                statsNodes.Add(insWrap);
                statsNodes.Add(delWrap);
                statsNodes.Add(filesWrap);
            }
            else if (!owner.HasRecentCommitStatsLoadFailedOnUi(commitOid))
            {
                stateTag = "loading";
                var loadingWrap = new Div
                {
                    Style = "display:inline-flex;align-items:center;height:18px;",
                    Children =
                    [
                        new Text(owner.L("scm.commitHover.loadingStats"))
                        {
                            Style = $"font-size:11px;line-height:1;color:{mutedColor};",
                        },
                    ],
                };
                loadingWrap.Attributes["data-slot"] = "scm-commit-hover-stats-loading";
                statsNodes.Add(loadingWrap);
            }
            else
            {
                stateTag = "unavailable";
                statsNodes.Add(new Div { Style = "display:inline-flex;align-items:center;height:18px;" });
            }

            var statsRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;height:20px;min-height:20px;flex-shrink:0;",
                Children = statsNodes,
            };
            statsRow.Attributes["data-slot"] = "scm-commit-hover-stats";
            statsRow.Attributes["data-state"] = stateTag;
            if (stateTag == "loaded")
            {
                statsRow.Attributes["data-insertions"] = insertions.ToString(CultureInfo.InvariantCulture);
                statsRow.Attributes["data-deletions"] = deletions.ToString(CultureInfo.InvariantCulture);
                statsRow.Attributes["data-files-changed"] = filesChanged.ToString(CultureInfo.InvariantCulture);
            }
            return statsRow;
        }
    }

    private static Node BuildCommitHoverDetails(Workbench owner, GitCommitSummary commit, string timeText)
    {
        // HoverCardContent is portaled outside .wb-root, so resolve explicit theme colors directly
        // instead of relying on .wb-root-scoped CSS custom properties.
        var theme = BuiltInColorThemeCatalog.ResolveDescriptor(owner.ResolvedActiveColorThemeIdOnUi);
        var subjectColor = theme.IsLight ? "#1f2328" : "#ffffff";
        var bodyColor = theme.IsLight ? "#3b3b3b" : theme.IsHighContrast ? "#ffffff" : "#cccccc";
        var mutedColor = theme.IsLight ? "#59636e" : theme.IsHighContrast ? "#e5e5e5" : "#9d9d9d";
        var linkColor = theme.IsLight ? "#005fb8" : "#75beff";
        var borderColor = theme.IsLight ? "#d0d7de" : theme.IsHighContrast ? "#6fc3df" : "#3c3c3c";
        var buttonThemeStyle = theme.IsLight
            ? "height:22px;padding:0 7px;gap:4px;font-size:11px;flex-shrink:0;background:#ececec;border-color:#d0d0d0;color:#2b2b2b;"
            : "height:22px;padding:0 7px;gap:4px;font-size:11px;flex-shrink:0;";

        var details = new NodeList(6)
        {
            new Text(commit.Subject)
            {
                Style = $"font-size:12px;font-weight:600;color:{subjectColor};white-space:pre-wrap;word-break:break-word;line-height:1.4;flex-shrink:0;",
            },
        };

        if (!string.IsNullOrWhiteSpace(commit.Body))
        {
            // Keep scrolling on the single outer HoverCardContent container (avoid nested overflow-y:auto on Text)
            // and prevent flex-shrink from clipping the bottom lines mid-glyph.
            var bodyWrap = new Div
            {
                Style = "display:block;min-width:0;flex-shrink:0;",
                Children =
                [
                    new Text(commit.Body.Trim())
                    {
                        Style = $"font-size:11px;color:{bodyColor};white-space:pre-wrap;word-break:break-word;line-height:1.45;",
                    },
                ],
            };
            bodyWrap.Attributes["data-slot"] = "scm-commit-hover-body";
            details.Add(bodyWrap);
        }

        var authorLine = string.IsNullOrWhiteSpace(commit.AuthorEmail)
            ? commit.AuthorName
            : $"{commit.AuthorName} <{commit.AuthorEmail}>";
        if (!string.IsNullOrEmpty(timeText))
            authorLine = $"{authorLine} · {timeText}";

        details.Add(new Text(authorLine)
        {
            Style = $"font-size:11px;color:{mutedColor};white-space:pre-wrap;word-break:break-word;line-height:1.35;flex-shrink:0;",
        });

        // Diff line stats (+X / -Y) isolated in a fixed-height reactive child so loading stats
        // never triggers a full SourceControlView rebuild or changes popover height.
        details.Add(new RecentCommitHoverStatsView(owner, commit.Oid)
        {
            Key = "commit-hover-stats:" + commit.Oid,
        });

        var hashNode = new Text(commit.Oid)
        {
            Style = $"font-family:monospace;font-size:10.5px;color:{linkColor};word-break:break-all;line-height:1.35;flex-shrink:0;",
        };
        hashNode.Attributes["data-slot"] = "scm-commit-hover-hash";
        details.Add(hashNode);

        var capturedCommit = commit;
        var copyHashBtn = CreateActionButton(
            label: owner.L("scm.commitMenu.copyHash"),
            cls: "wb-ext-btn",
            onClick: () => owner.CopyCommitHashOnUi(capturedCommit, shortHash: false),
            disabled: false,
            Workbench.Glyph(ArcIcons.Copy, 12),
            new Text(owner.L("scm.commitHover.copyHash")));
        copyHashBtn.Style = buttonThemeStyle;
        copyHashBtn.Attributes["data-slot"] = "scm-commit-hover-copy-hash";

        var copyMsgBtn = CreateActionButton(
            label: owner.L("scm.commitMenu.copyMessage"),
            cls: "wb-ext-btn",
            onClick: () => owner.CopyCommitMessageOnUi(capturedCommit),
            disabled: false,
            Workbench.Glyph(ArcIcons.Copy, 12),
            new Text(owner.L("scm.commitHover.copyMessage")));
        copyMsgBtn.Style = buttonThemeStyle;
        copyMsgBtn.Attributes["data-slot"] = "scm-commit-hover-copy-message";

        var actionsRow = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:6px;padding-top:6px;border-top:1px solid {borderColor};flex-shrink:0;",
            Children = [copyHashBtn, copyMsgBtn],
        };
        details.Add(actionsRow);

        var card = new Div
        {
            Style = "display:flex;flex-direction:column;gap:6px;min-width:0;max-width:100%;flex-shrink:0;padding-bottom:4px;",
            Children = details,
        };
        card.Attributes["data-slot"] = "scm-commit-hover-card";
        card.Attributes["data-oid"] = commit.Oid;
        return card;
    }

    private static Node BuildCommitFileRow(Workbench owner, GitCommitSummary commit, GitCommitFileChange file)
    {
        var (fileName, dirPath) = SplitDisplayPath(file.RelativePath);
        var letter = FormatCommitFileLetter(file.Kind);
        var capturedCommit = commit;
        var capturedFile = file;

        var labelChildren = new NodeList
        {
            Workbench.FileIcon(fileName),
            new Text(fileName) { Class = "wb-truncate" },
        };
        if (!string.IsNullOrEmpty(dirPath))
            labelChildren.Add(new Text(dirPath) { Class = "wb-truncate", Style = "font-size:11px;color:var(--wb-muted);" });

        var tooltip = string.IsNullOrWhiteSpace(file.PreviousPath)
            ? $"{file.RelativePath} ({commit.ShortOid})"
            : $"{file.PreviousPath} → {file.RelativePath} ({commit.ShortOid})";

        var mainBtn = Workbench.ActionButton(
            tooltip,
            "wb-scm-row-main",
            () => owner.TriggerOpenRecentCommitFileDiffFromUi(capturedCommit, capturedFile),
            [.. labelChildren]);
        mainBtn.Style = "flex:1;min-width:0;height:22px;padding:0 4px 0 26px;gap:5px;";

        var statusNode = BuildStatusLetterNode(letter, file.Kind);
        var row = new Div
        {
            Key = $"commit-file:{commit.Oid}:{file.RelativePath}",
            Class = "wb-scm-row",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding-right:8px;gap:3px;min-width:0;",
            Children = [mainBtn, statusNode],
        };
        row.Attributes["data-slot"] = "scm-commit-file-item";
        row.Attributes["data-oid"] = commit.Oid;
        row.Attributes["data-path"] = file.RelativePath;
        row.Attributes["data-status-letter"] = letter;
        return row;
    }

    private static string FormatCommitFileLetter(GitFileChangeKind kind) => kind switch
    {
        GitFileChangeKind.Added => "A",
        GitFileChangeKind.Deleted => "D",
        GitFileChangeKind.Renamed => "R",
        GitFileChangeKind.Copied => "C",
        GitFileChangeKind.Untracked => "U",
        GitFileChangeKind.Unmerged => "U",
        _ => "M",
    };

    private static Node BuildGroupHeader(
        string slot,
        string title,
        int? count,
        bool expanded,
        string badgeClass,
        string badgeSlot,
        Action onToggle,
        params Node[] trailingActions)
    {
        var chevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(expanded, 14, ArcThemeManager.MotionLevel),
        };
        var toggleChildren = new NodeList
        {
            chevron,
            new Text(title) { Class = "wb-truncate", Style = "font-size:11px;font-weight:600;color:var(--wb-text);" },
        };

        if (count.HasValue)
        {
            var badge = new Div
            {
                Class = badgeClass,
                Children = [new Text(count.Value.ToString(CultureInfo.InvariantCulture))],
            };
            badge.Attributes["data-slot"] = badgeSlot;
            toggleChildren.Add(badge);
        }

        var toggleBtn = Workbench.ActionButton(
            title,
            "wb-scm-group-toggle",
            onToggle,
            [.. toggleChildren]);
        toggleBtn.Style = "flex:1;min-width:0;height:22px;padding:0 4px 0 6px;gap:4px;";
        toggleBtn.Attributes["aria-expanded"] = expanded ? "true" : "false";

        var children = new NodeList { toggleBtn };
        for (int i = 0; i < trailingActions.Length; i++)
            children.Add(trailingActions[i]);

        var header = new Div
        {
            Class = "wb-scm-group-header",
            Style = "display:flex;flex-direction:row;align-items:center;height:24px;padding-right:6px;margin-top:4px;border-top:1px solid var(--wb-border);min-width:0;",
            Children = children,
        };
        header.Attributes["data-slot"] = slot;
        header.Attributes["data-expanded"] = expanded ? "true" : "false";
        return header;
    }

    private static Node BuildInfoNotice(string slot, string title, string detail)
    {
        var box = new Div
        {
            Class = "wb-scm-empty-box",
            Style = "display:flex;flex-direction:column;gap:4px;margin:6px 10px 8px;padding:8px 10px;border-radius:4px;background:var(--wb-surface-subtle);border:1px solid var(--wb-border);",
            Children =
            [
                new Text(title) { Style = "font-size:12px;font-weight:600;color:var(--wb-text-bright);" },
                new Text(detail) { Style = "font-size:11px;color:var(--wb-muted);line-height:1.4;" },
            ],
        };
        box.Attributes["data-slot"] = slot;
        return box;
    }

    private static Button BuildScmDropdownMenuItem(string label, SvgDocument icon, string slot, bool disabled, Action onClick)
    {
        var btn = new Button
        {
            Class = "wb-menu-item",
            Disabled = disabled,
            OnClick = _ =>
            {
                if (!disabled)
                    onClick();
            },
            Children =
            [
                Workbench.Glyph(icon, 13),
                new Text(label) { Class = "wb-truncate", Style = "flex:1;min-width:0;text-align:left;" },
            ],
        };
        if (disabled)
            btn.Style = "opacity:0.45;cursor:default;";
        btn.Attributes["type"] = "button";
        btn.Attributes["role"] = "menuitem";
        btn.Attributes["data-slot"] = slot;
        if (disabled)
            btn.Attributes["aria-disabled"] = "true";
        return btn;
    }

    private static Node BuildFeedbackBanner(Workbench owner, GitFeedbackBanner feedback, Action? onDismiss)
    {
        var (style, icon) = feedback.Severity switch
        {
            GitFeedbackSeverity.Error => (
                "display:flex;flex-direction:row;align-items:center;gap:7px;margin:0 10px 6px;padding:6px 8px;border-radius:4px;background:var(--wb-danger-bg);border:1px solid var(--wb-danger-border);color:var(--wb-danger-fg);font-size:12px;line-height:1.4;",
                ArcIcons.CircleAlert),
            GitFeedbackSeverity.Warning => (
                "display:flex;flex-direction:row;align-items:center;gap:7px;margin:0 10px 6px;padding:6px 8px;border-radius:4px;background:var(--wb-warn-bg);border:1px solid var(--wb-warn-border);color:var(--wb-warn-fg);font-size:12px;line-height:1.4;",
                ArcIcons.TriangleAlert),
            _ => (
                "display:flex;flex-direction:row;align-items:center;gap:7px;margin:0 10px 6px;padding:6px 8px;border-radius:4px;background:var(--wb-info-bg);border:1px solid var(--wb-info-border);color:var(--wb-info-fg);font-size:12px;line-height:1.4;",
                ArcIcons.Info),
        };

        var children = new NodeList
        {
            Workbench.Glyph(icon, 14),
            new Text(feedback.Message) { Style = "flex:1;min-width:0;" },
        };
        if (onDismiss is not null)
        {
            var close = ScmMiniButton(owner.L("scm.closeNotice"), ArcIcons.X, onDismiss, "scm-feedback-dismiss");
            children.Add(close);
        }

        var banner = new Div
        {
            Class = "wb-scm-feedback",
            Style = style,
            Children = children,
        };
        banner.Attributes["data-slot"] = "scm-feedback";
        banner.Attributes["data-severity"] = feedback.Severity.ToString().ToLowerInvariant();
        return banner;
    }

    internal static Node BuildDiscardConfirmationDialog(Workbench owner, GitPendingDiscardTarget target, bool isBusy)
    {
        string promptText;
        if (target.IsBatch)
        {
            int trackedCount = 0;
            int untrackedCount = 0;
            var batch = target.BatchItems!;
            for (int i = 0; i < batch.Count; i++)
            {
                if (batch[i].Kind == GitFileChangeKind.Untracked)
                    untrackedCount++;
                else
                    trackedCount++;
            }

            var scope = target.SummaryLabel ?? owner.L("scm.selectedScope", batch.Count);
            promptText = trackedCount > 0 && untrackedCount > 0
                ? owner.L("scm.confirmDiscardBatch", scope, trackedCount, untrackedCount)
                : untrackedCount > 0
                    ? owner.L("scm.confirmDiscardBatchUntrackedOnly", scope)
                    : owner.L("scm.confirmDiscardBatchTrackedOnly", scope);
        }
        else
        {
            promptText = target.IsUntracked
                ? owner.L("scm.confirmDeleteUntracked", target.RelativePath)
                : owner.L("scm.confirmDiscardWorking", target.RelativePath);
        }

        string titleText = target.IsUntracked ? owner.L("scm.confirmDelete") : owner.L("scm.confirmDiscard");

        var contentChildren = new NodeList(4)
        {
            new DialogTitle { Children = [new Text(titleText)] },
            new DialogDescription { Children = [new Text(promptText)] },
        };

        if (target.HasDirtyBuffer)
        {
            contentChildren.Add(new Div
            {
                Style = "padding:8px 10px;border-radius:4px;background:var(--wb-warn-bg);border:1px solid var(--wb-warn-border);color:var(--wb-warn-fg);font-size:12px;line-height:1.4;",
                Children =
                [
                    new Text(target.IsBatch ? owner.L("scm.discardBatchBlockedDirty") : owner.L("scm.discardBlockedDirty")),
                ],
            });
        }

        var acceptBtn = CreateActionButton(
            label: titleText,
            cls: "wb-dialog-button wb-ext-btn-danger",
            onClick: owner.ConfirmPendingGitDiscard,
            disabled: isBusy,
            new Text(target.IsUntracked ? owner.L("scm.deleteShort") : owner.L("scm.discardShort")));
        acceptBtn.Attributes["data-slot"] = "scm-discard-confirm-accept";

        var cancelBtn = CreateActionButton(
            label: owner.L("scm.cancel"),
            cls: "wb-dialog-button",
            onClick: owner.CancelGitDiscardConfirmation,
            disabled: isBusy,
            new Text(owner.L("scm.cancel")));
        cancelBtn.Attributes["data-slot"] = "scm-discard-confirm-cancel";

        contentChildren.Add(new DialogFooter
        {
            Children = [acceptBtn, cancelBtn],
        });

        var wrapper = new Div
        {
            Class = "wb-scm-discard-confirm",
            Style = "display:flex;flex-direction:column;gap:12px;",
            Children = contentChildren,
        };
        wrapper.Attributes["data-slot"] = "scm-discard-confirm";
        wrapper.Attributes["data-path"] = target.RelativePath;
        if (target.IsBatch)
            wrapper.Attributes["data-batch-count"] = target.BatchItems!.Count.ToString(CultureInfo.InvariantCulture);

        return new Dialog
        {
            Key = "scm-discard-confirm-dialog",
            Open = true,
            OnOpenChange = open =>
            {
                if (!open && !isBusy)
                    owner.CancelGitDiscardConfirmation();
            },
            Children =
            [
                new DialogContent
                {
                    ShowCloseButton = false,
                    Children = [wrapper],
                },
            ],
        };
    }

    private static Node BuildStatusLetterNode(string letter, GitFileChangeKind kind)
    {
        var color = kind switch
        {
            GitFileChangeKind.Added or GitFileChangeKind.Untracked or GitFileChangeKind.Renamed or GitFileChangeKind.Copied => "var(--wb-git-added)",
            GitFileChangeKind.Deleted => "var(--wb-git-deleted)",
            GitFileChangeKind.Unmerged => "var(--wb-git-unmerged)",
            _ => "var(--wb-git-modified)",
        };

        return new Text(letter)
        {
            Style = $"width:14px;text-align:center;font-size:11px;font-weight:600;color:{color};flex-shrink:0;",
        };
    }

    private static SvgDocument ResolveScmExtensionActionIcon(string? rawIcon)
    {
        if (string.IsNullOrWhiteSpace(rawIcon))
            return ArcIcons.Sparkles;

        var trimmed = rawIcon.Trim();
        if (trimmed.StartsWith("$(", StringComparison.Ordinal) && trimmed.EndsWith(')') && trimmed.Length > 3)
            trimmed = trimmed[2..^1];
        int tilde = trimmed.IndexOf('~');
        if (tilde >= 0)
            trimmed = trimmed[..tilde];

        return trimmed.ToLowerInvariant() switch
        {
            "sparkle" or "sparkles" or "wand" or "copilot" or "hubot" => ArcIcons.Sparkles,
            "git-commit" or "git-branch" or "source-control" => ArcIcons.GitBranch,
            "git-merge" => GitMergeIcon,
            "cloud-upload" or "arrow-up" => ArcIcons.ArrowUp,
            "cloud-download" or "arrow-down" => ArcIcons.ArrowDown,
            "history" => ArcIcons.Clock,
            "diff" => ArcIcons.FileCode,
            "key" => ArcIcons.Key,
            "output" => ArcIcons.Terminal,
            _ => ExtensionIconResolver.ResolveThemeIcon(trimmed).Icon,
        };
    }

    private static Node ScmTool(string label, SvgDocument icon, Action click, string slot, bool disabled = false)
    {
        var btn = CreateActionButton(label, "wb-tool", click, disabled, Workbench.Glyph(icon));
        if (disabled)
            btn.Style = "opacity:0.45;cursor:default;";
        btn.Attributes["data-slot"] = slot;
        return new Tooltip
        {
            Key = slot,
            Content = label,
            Side = Side.Bottom,
            Children = [btn],
        };
    }

    private static Node ScmMiniTool(string label, SvgDocument icon, Action click, string slot, bool disabled = false)
    {
        var btn = ScmMiniButton(label, icon, click, slot, disabled);
        return new Tooltip
        {
            Key = slot,
            Content = label,
            Side = Side.Bottom,
            Children = [btn],
        };
    }

    private static Button ScmMiniButton(string label, SvgDocument icon, Action click, string slot, bool disabled = false)
    {
        var btn = CreateActionButton(label, "wb-tool", click, disabled, Workbench.Glyph(icon, 13));
        btn.Style = disabled
            ? "width:20px;height:20px;opacity:0.45;cursor:default;"
            : "width:20px;height:20px;";
        btn.Attributes["data-slot"] = slot;
        return btn;
    }

    private static Button CreateActionButton(string label, string cls, Action onClick, bool disabled, params Node[] children)
    {
        var button = new Button
        {
            Class = "wb-button " + cls,
            Disabled = disabled,
            OnClick = _ =>
            {
                if (!disabled)
                    onClick();
            },
            Children = [.. children],
        };
        button.Attributes["type"] = "button";
        button.Attributes["title"] = label;
        button.Attributes["aria-label"] = label;
        if (disabled)
            button.Attributes["aria-disabled"] = "true";
        return button;
    }

    private static (string FileName, string DirectoryPath) SplitDisplayPath(string relativePath)
    {
        var normalized = relativePath.Contains('\\') ? relativePath.Replace('\\', '/') : relativePath;
        var slash = normalized.LastIndexOf('/');
        if (slash < 0)
            return (normalized, string.Empty);

        return (normalized[(slash + 1)..], normalized[..slash]);
    }

    private static string FormatStagedLetter(GitFileChange change) => change.IndexCode switch
    {
        'A' => "A",
        'D' => "D",
        'R' => "R",
        'C' => "C",
        'M' or 'T' => "M",
        _ => change.Kind switch
        {
            GitFileChangeKind.Added => "A",
            GitFileChangeKind.Deleted => "D",
            GitFileChangeKind.Renamed => "R",
            GitFileChangeKind.Copied => "C",
            _ => "M",
        },
    };

    private static string FormatWorkingTreeLetter(GitFileChange change) => change.WorkTreeCode switch
    {
        'D' => "D",
        'A' => "A",
        'R' => "R",
        'M' or 'T' => "M",
        '?' => "U",
        _ => change.Kind switch
        {
            GitFileChangeKind.Deleted => "D",
            GitFileChangeKind.Untracked => "U",
            GitFileChangeKind.Added => "A",
            _ => "M",
        },
    };
}
