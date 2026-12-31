using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Motion;
using AwA.Code.Core.Git;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Svg = AwAUI.UI.Svg;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Full-stage interactive Git Graph visual commit history tree view.
/// Renders deterministic SVG branch/merge lane diagrams, colorful ref badges, live client-side search,
/// branch filtering, pagination, and a bottom commit detail &amp; changed-files inspector that opens
/// live side-by-side Commit Diff views. Theme-aware across all 9 built-in color themes and 100% AOT-safe.
/// </summary>
internal sealed partial class GitGraphView(Workbench owner) : Component
{
    private const int RowHeight = 26;
    private const int RowMidY = 13;
    private const int LaneSpacing = 14;
    private const int LaneStartX = 10;
    private const int MaxSvgCacheEntries = 512;

    private static readonly string[] DarkLanePalette =
    [
        "#4ea8ff",
        "#3fb950",
        "#c678dd",
        "#e5c07b",
        "#f7768e",
        "#56d4dd",
        "#ff9e64",
        "#a6e3a1",
    ];

    private static readonly string[] LightLanePalette =
    [
        "#0969da",
        "#1a7f37",
        "#8250df",
        "#bf3989",
        "#bc4c00",
        "#0598bc",
        "#cf222e",
        "#7d4e00",
    ];

    private static readonly string[] HighContrastLanePalette =
    [
        "#5c9eff",
        "#4ec9b0",
        "#d670d6",
        "#ffd866",
        "#ff7b72",
        "#39c5cf",
        "#9ece6a",
        "#f38518",
    ];

    private readonly record struct GraphThemePalette(
        string ThemeId,
        bool IsLight,
        bool IsHighContrast,
        string Bg,
        string Chrome,
        string Accent,
        string Fg,
        string FgMuted,
        string FgSubtle,
        string Border,
        string RowAltBg,
        string SelectedBg,
        string PillBg,
        string PillBorder,
        string ActivePillBg,
        string ActivePillFg,
        string ErrorBg,
        string ErrorBorder,
        string ErrorFg,
        string InspectorBg,
        string DotInnerFill,
        string DiffAdded,
        string DiffDeleted);

    private Workbench owner = owner;
    private readonly Dictionary<string, SvgDocument> svgCache = new(StringComparer.Ordinal);
    private readonly RowFlipAnimator rowFlip = new() { Spring = ArcMotionPresets.Smooth };
    private readonly Ref<Element> rootRef = new();
    private readonly Ref<Element> listRef = new();
    private readonly State<bool> inspectorSashDragging = new(false);
    private bool isInspectorSashPointerActive;
    private long inspectorSashPointerId;
    private double inspectorSashStartY;
    private double inspectorSashStartHeight;
    private long lastInspectorSashClickTicks;
    private string? cachedThemeKey;
    private string? lastRowOrderKey;
    private GitGraphRow? retainedSelectedRow;
    private IReadOnlyList<GitCommitFileChange> retainedSelectedFiles = Array.Empty<GitCommitFileChange>();
    private GitCommitStats? retainedSelectedStats;

    protected override bool CanAdoptProps(Component other) =>
        other is GitGraphView v && ReferenceEquals(owner, v.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((GitGraphView)other).owner;

    protected override void OnUnmount()
    {
        rowFlip.Cancel();
    }

    protected override Node Build()
    {
        _ = owner.AppearanceRevisionState.Value;
        _ = owner.SettingsUiRevisionState.Value;
        _ = owner.TransientPreviewColorThemeIdState.Value;

        var snapshot = owner.GitGraphSnapshotState.Value;
        var isLoading = owner.GitGraphLoadingState.Value;
        var selectedHash = owner.GitGraphSelectedHashState.Value;
        var selectedFiles = owner.GitGraphSelectedFilesState.Value;
        var selectedStats = owner.GitGraphSelectedStatsState.Value;
        var selectedFilesLoading = owner.GitGraphSelectedFilesLoadingState.Value;
        var branchFilter = owner.GitGraphBranchFilterState.Value;
        var searchQuery = owner.GitGraphSearchQueryState.Value;
        var errorMessage = owner.GitGraphErrorState.Value;
        var gitStatus = owner.GitStatusState.Value;

        var themeDescriptor = BuiltInColorThemeCatalog.ResolveDescriptor(owner.ResolvedActiveColorThemeIdOnUi);
        var palette = ResolvePalette(themeDescriptor);
        EnsureSvgCacheTheme(palette);

        List<GitGraphRow> visibleRows = FilterRows(snapshot.Rows, searchQuery);
        GitGraphRow? selectedRow = FindSelectedRow(snapshot.Rows, selectedHash);
        int graphWidth = ComputeGraphColumnWidth(snapshot.MaxLanes);

        if (selectedRow is not null)
        {
            retainedSelectedRow = selectedRow;
            retainedSelectedFiles = selectedFiles;
            retainedSelectedStats = selectedStats;
        }

        var rowOrderKey = BuildRowOrderKey(branchFilter, searchQuery, visibleRows);
        if (lastRowOrderKey is not null && !string.Equals(lastRowOrderKey, rowOrderKey, StringComparison.Ordinal))
        {
            rowFlip.CaptureBeforeReorder(listRef.Current, fadeNewRows: true);
        }
        lastRowOrderKey = rowOrderKey;

        string? currentBranch = gitStatus.IsRepository && !gitStatus.IsDetachedHead && !string.IsNullOrWhiteSpace(gitStatus.BranchName)
            ? gitStatus.BranchName
            : null;

        var rootChildren = new NodeList(6)
        {
            BuildHeader(palette, snapshot.Rows.Count, visibleRows.Count, branchFilter, currentBranch, searchQuery, isLoading),
        };

        if (isLoading)
            rootChildren.Add(WorkbenchMotion.BuildProgressBar("git-graph-progress", active: true));

        if (!string.IsNullOrWhiteSpace(errorMessage))
            rootChildren.Add(BuildErrorBanner(palette, errorMessage));

        rootChildren.Add(BuildTableHeader(palette, graphWidth));
        rootChildren.Add(BuildCommitList(palette, visibleRows, graphWidth, selectedHash, snapshot.HasMore, isLoading, searchQuery));

        var inspectorRow = selectedRow ?? retainedSelectedRow;
        var inspectorFiles = selectedRow is not null ? selectedFiles : retainedSelectedFiles;
        var inspectorStats = selectedRow is not null ? selectedStats : retainedSelectedStats;
        var inspectorHeightPx = owner.GitGraphInspectorHeightPxState.Value;
        var isSashDragging = inspectorSashDragging.Value;
        if (inspectorRow is not null)
        {
            var inspectorWrapChildren = new NodeList(2);
            if (selectedRow is not null)
            {
                var sash = new Div
                {
                    Key = "git-graph-inspector-sash",
                    Class = isSashDragging ? "wb-git-graph-sash wb-git-graph-sash-active" : "wb-git-graph-sash",
                    Style = $"height:5px;flex-shrink:0;cursor:ns-resize;background:{(isSashDragging ? palette.Accent : "transparent")};border-top:1px solid {palette.Border};",
                    OnPointerDown = OnInspectorSashPointerDown,
                    OnPointerMove = OnInspectorSashPointerMove,
                    OnPointerUp = OnInspectorSashPointerUp,
                    OnPointerCancel = OnInspectorSashPointerCancel,
                };
                sash.Attributes["data-slot"] = "git-graph-inspector-sash";
                sash.Attributes["aria-orientation"] = "horizontal";
                sash.Attributes["aria-label"] = "Resize commit details panel";
                inspectorWrapChildren.Add(sash);
            }

            inspectorWrapChildren.Add(
                new ArcSpringDisclosure
                {
                    Key = "git-graph-inspector-disclosure",
                    IsOpen = selectedRow is not null,
                    Spring = ArcSpring.Smooth,
                    Class = "shrink-0",
                    Children =
                    [
                        BuildCommitInspector(palette, inspectorRow, inspectorFiles, inspectorStats, selectedRow is not null && selectedFilesLoading, inspectorHeightPx),
                    ],
                });

            var inspectorWrap = new Div
            {
                Key = "git-graph-inspector-wrap",
                Style = "flex-shrink:0;max-height:75%;overflow:hidden;display:flex;flex-direction:column;",
                Children = inspectorWrapChildren,
            };
            rootChildren.Add(inspectorWrap);
        }

        var hoverBg = palette.IsLight ? "rgba(0, 0, 0, 0.045)" : "rgba(255, 255, 255, 0.065)";
        var selectedHoverBg = palette.IsLight ? "#cbe2fc" : "#064470";
        var root = new Div
        {
            Ref = rootRef,
            Class = "wb-git-graph-view",
            Style = $"display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;width:100%;height:100%;background:{palette.Bg};color:{palette.Fg};overflow:hidden;--wb-git-row-alt:{palette.RowAltBg};--wb-git-row-hover:{hoverBg};--wb-git-row-selected:{palette.SelectedBg};--wb-git-row-selected-hover:{selectedHoverBg};",
            Children = rootChildren,
        };
        root.Attributes["data-slot"] = "git-graph-view";
        root.Attributes["data-theme-id"] = palette.ThemeId;
        return root;
    }

    private static string BuildRowOrderKey(string? branchFilter, string searchQuery, List<GitGraphRow> visibleRows)
    {
        var first = visibleRows.Count > 0 ? visibleRows[0].Commit.ShortHash : string.Empty;
        var last = visibleRows.Count > 1 ? visibleRows[^1].Commit.ShortHash : first;
        return string.Create(CultureInfo.InvariantCulture, $"{branchFilter ?? "*"}|{searchQuery}|{visibleRows.Count}|{first}|{last}");
    }

    private Node BuildHeader(
        GraphThemePalette palette,
        int totalCount,
        int visibleCount,
        string? branchFilter,
        string? currentBranch,
        string searchQuery,
        bool isLoading)
    {
        var branchIcon = Workbench.Glyph(ArcIcons.GitBranch, 15);
        branchIcon.Style = $"width:15px;height:15px;flex-shrink:0;pointer-events:none;color:{palette.Accent};";

        var countDigits = visibleCount == totalCount
            ? visibleCount.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{visibleCount} / {totalCount}");

        var countPill = new Div
        {
            Style = $"display:inline-flex;align-items:center;gap:3px;height:20px;padding:0 7px;border-radius:10px;background:{palette.PillBg};border:1px solid {palette.PillBorder};color:{palette.FgMuted};font-size:11px;font-weight:500;flex-shrink:0;",
            Children =
            [
                new ArcRollingDigits { Key = "git-graph-count-digits", Text = countDigits },
                new Text(owner.L("gitGraph.commit")),
            ],
        };
        countPill.Attributes["data-slot"] = "git-graph-count-pill";

        bool isAllBranchesActive = string.IsNullOrWhiteSpace(branchFilter);
        var filterPills = new NodeList(3)
        {
            BuildFilterPill(
                palette,
                slot: "git-graph-filter-all",
                label: owner.L("gitGraph.allBranches"),
                active: isAllBranchesActive,
                onClick: () => owner.SetGitGraphBranchFilterOnUi(null)),
        };

        if (!string.IsNullOrWhiteSpace(currentBranch))
        {
            var capturedBranch = currentBranch;
            bool isCurrentBranchActive = string.Equals(branchFilter, capturedBranch, StringComparison.Ordinal);
            filterPills.Add(BuildFilterPill(
                palette,
                slot: "git-graph-filter-current",
                label: capturedBranch,
                active: isCurrentBranchActive,
                onClick: () => owner.SetGitGraphBranchFilterOnUi(capturedBranch)));
        }
        else if (!isAllBranchesActive)
        {
            var activeRef = branchFilter!;
            filterPills.Add(BuildFilterPill(
                palette,
                slot: "git-graph-filter-current",
                label: activeRef,
                active: true,
                onClick: () => owner.SetGitGraphBranchFilterOnUi(null)));
        }

        var filterGroup = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;",
            Children = filterPills,
        };
        filterGroup.Attributes["data-slot"] = "git-graph-branch-filter";

        var searchAttrs = new AttributeDictionary
        {
            ["data-slot"] = "git-graph-search",
            ["aria-label"] = owner.L("gitGraph.searchAria"),
        };
        var searchInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Value = searchQuery,
            Placeholder = owner.L("gitGraph.searchPlaceholder"),
            ValueChanged = owner.SetGitGraphSearchQueryOnUi,
            Rest = searchAttrs,
        };

        var searchChildren = new NodeList(3)
        {
            Workbench.Glyph(ArcIcons.Search, 13),
            new Div { Style = "flex:1;min-width:140px;", Children = [searchInput] },
        };
        if (!string.IsNullOrEmpty(searchQuery))
        {
            var clearSearchBtn = Workbench.ActionButton(
                owner.L("gitGraph.clearSearch"),
                "wb-tool",
                () => owner.SetGitGraphSearchQueryOnUi(string.Empty),
                Workbench.Glyph(ArcIcons.X, 12));
            clearSearchBtn.Attributes["data-slot"] = "git-graph-search-clear";
            searchChildren.Add(clearSearchBtn);
        }

        var searchWrap = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex:1;min-width:180px;max-width:360px;",
            Children = searchChildren,
        };

        var refreshGlyph = Workbench.Glyph(ArcIcons.RefreshCw, 14);
        if (isLoading)
            refreshGlyph.Class = "wb-spin";
        var refreshBtn = Workbench.ActionButton(
            owner.L("gitGraph.refresh"),
            "wb-tool",
            owner.TriggerRefreshGitGraphFromUi,
            refreshGlyph);
        refreshBtn.Disabled = isLoading;
        refreshBtn.Attributes["data-slot"] = "git-graph-refresh-btn";

        var closeBtn = Workbench.ActionButton(
            owner.L("gitGraph.close"),
            "wb-tool",
            owner.CloseGitGraphOnUi,
            Workbench.Glyph(ArcIcons.X, 14));
        closeBtn.Attributes["data-slot"] = "git-graph-close-btn";

        var header = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:10px;padding:8px 14px;background:{palette.Chrome};border-bottom:1px solid {palette.Border};flex-shrink:0;min-width:0;",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:7px;flex-shrink:0;",
                    Children =
                    [
                        branchIcon,
                        new Text(owner.L("gitGraph.title")) { Style = $"font-size:13px;font-weight:600;color:{palette.Fg};" },
                        countPill,
                    ],
                },
                filterGroup,
                new Div { Class = "wb-fill" },
                searchWrap,
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;",
                    Children = [refreshBtn, closeBtn],
                },
            ],
        };
        header.Attributes["data-slot"] = "git-graph-header";
        return header;
    }

    private static Node BuildFilterPill(
        GraphThemePalette palette,
        string slot,
        string label,
        bool active,
        Action onClick)
    {
        var bg = active ? palette.ActivePillBg : palette.PillBg;
        var border = active ? palette.Accent : palette.PillBorder;
        var fg = active ? palette.ActivePillFg : palette.FgMuted;

        var btn = new Button
        {
            Key = slot,
            Class = "wb-button wb-git-graph-filter-pill",
            Style = $"height:22px;padding:0 9px;border-radius:4px;font-size:11.5px;font-weight:{(active ? "600" : "400")};background:{bg};border:1px solid {border};color:{fg};",
            OnClick = _ => onClick(),
            Children = [new Text(label) { Class = "wb-truncate" }],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["data-active"] = active ? "true" : "false";
        btn.Attributes["aria-pressed"] = active ? "true" : "false";
        btn.Attributes["aria-label"] = label;
        return btn;
    }

    private static Node BuildErrorBanner(GraphThemePalette palette, string message)
    {
        var banner = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 14px;background:{palette.ErrorBg};border-bottom:1px solid {palette.ErrorBorder};color:{palette.ErrorFg};font-size:12px;flex-shrink:0;",
            Children =
            [
                Workbench.Glyph(ArcIcons.CircleAlert, 13),
                new Text(message) { Class = "wb-truncate", Style = "flex:1;min-width:0;" },
            ],
        };
        banner.Attributes["data-slot"] = "git-graph-error";
        return banner;
    }

    private Node BuildTableHeader(GraphThemePalette palette, int graphWidth)
    {
        var header = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:10px;height:26px;padding:0 14px;background:{palette.Chrome};border-bottom:1px solid {palette.Border};font-size:11px;font-weight:600;color:{palette.FgMuted};flex-shrink:0;",
            Children =
            [
                new Text(owner.L("gitGraph.graph")) { Style = string.Create(CultureInfo.InvariantCulture, $"width:{graphWidth}px;flex-shrink:0;") },
                new Text(owner.L("gitGraph.message")) { Style = "flex:1;min-width:180px;" },
                new Text(owner.L("gitGraph.author")) { Style = "width:130px;flex-shrink:0;" },
                new Text(owner.L("gitGraph.time")) { Style = "width:92px;flex-shrink:0;text-align:right;" },
                new Text(owner.L("gitGraph.commit")) { Style = "width:74px;flex-shrink:0;text-align:right;" },
            ],
        };
        header.Attributes["data-slot"] = "git-graph-table-header";
        return header;
    }

    private Node BuildCommitList(
        GraphThemePalette palette,
        List<GitGraphRow> visibleRows,
        int graphWidth,
        string? selectedHash,
        bool hasMore,
        bool isLoading,
        string searchQuery)
    {
        rowFlip.BeginBuild(isAbsolutePositioned: false);
        var rowNodes = new NodeList(visibleRows.Count + 2);

        if (visibleRows.Count == 0)
        {
            var emptyText = isLoading
                ? owner.L("gitGraph.loading")
                : !string.IsNullOrWhiteSpace(searchQuery)
                    ? owner.L("gitGraph.noMatches")
                    : owner.L("gitGraph.noCommits");

            var emptyState = new Div
            {
                Class = "wb-view-enter",
                Style = $"display:flex;flex-direction:column;align-items:center;justify-content:center;padding:36px 16px;gap:6px;color:{palette.FgMuted};font-size:12.5px;",
                Children = [new Text(emptyText)],
            };
            emptyState.Attributes["data-slot"] = "git-graph-empty";
            rowNodes.Add(emptyState);
        }
        else
        {
            for (int i = 0; i < visibleRows.Count; i++)
            {
                var row = visibleRows[i];
                rowFlip.RegisterRow(row.Commit.Hash, i * RowHeight);
                bool isSelected = !string.IsNullOrEmpty(selectedHash) &&
                                  string.Equals(row.Commit.Hash, selectedHash, StringComparison.Ordinal);
                rowNodes.Add(BuildCommitRow(palette, row, i, graphWidth, isSelected));
            }

            if (hasMore)
            {
                var loadMoreBtn = Workbench.ActionButton(
                    owner.L("gitGraph.loadMore"),
                    "wb-ext-btn",
                    owner.TriggerLoadMoreGitGraphCommitsFromUi,
                    Workbench.Glyph(ArcIcons.ChevronDown, 13),
                    new Text(owner.L("gitGraph.loadMore")));
                loadMoreBtn.Disabled = isLoading;
                loadMoreBtn.Attributes["data-slot"] = "git-graph-load-more-btn";

                rowNodes.Add(new Div
                {
                    Key = "git-graph-load-more-wrap",
                    Style = "display:flex;justify-content:center;padding:10px 14px;flex-shrink:0;",
                    Children = [loadMoreBtn],
                });
            }
        }

        rowFlip.EndBuild(Root, listRef.Current, ArcThemeManager.MotionLevel);

        var list = new Div
        {
            Ref = listRef,
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow-y:auto;overflow-x:hidden;",
            Children = rowNodes,
        };
        list.Attributes["data-slot"] = "git-graph-list";
        return list;
    }

    private Node BuildCommitRow(
        GraphThemePalette palette,
        GitGraphRow row,
        int index,
        int graphWidth,
        bool isSelected)
    {
        var commit = row.Commit;
        var svgDoc = GetOrCreateRowSvgDocument(row, graphWidth, palette);
        var laneSvg = new Svg(svgDoc)
        {
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"width:{graphWidth}px;height:{RowHeight}px;flex-shrink:0;pointer-events:none;"),
        };
        laneSvg.Attributes["data-slot"] = "git-graph-lane-svg";

        var subjectCellChildren = new NodeList(commit.Refs.Count + 1);
        for (int r = 0; r < commit.Refs.Count; r++)
        {
            subjectCellChildren.Add(BuildRefBadge(palette, commit.Refs[r]));
        }

        subjectCellChildren.Add(new Text(string.IsNullOrEmpty(commit.Subject) ? owner.L("gitGraph.noMessage") : commit.Subject)
        {
            Class = "wb-truncate",
            Style = $"font-size:12.5px;color:{palette.Fg};font-weight:{(HasCurrentHeadRef(commit.Refs) ? "600" : "400")};min-width:0;flex:1;",
        });

        var subjectCell = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:5px;flex:1;min-width:180px;overflow:hidden;",
            Children = subjectCellChildren,
        };

        var authorCell = new Text(commit.AuthorName)
        {
            Class = "wb-truncate",
            Style = $"width:130px;flex-shrink:0;font-size:12px;color:{palette.FgMuted};",
        };

        var dateCell = new Text(FormatGraphRelativeDate(commit.AuthoredAt))
        {
            Style = $"width:92px;flex-shrink:0;text-align:right;font-size:11.5px;color:{palette.FgSubtle};",
        };

        var hashCell = new Text(commit.ShortHash)
        {
            Style = $"width:74px;flex-shrink:0;text-align:right;font-size:11.5px;font-family:monospace;color:{palette.FgMuted};",
        };

        var leftAccent = isSelected ? palette.Accent : "transparent";

        var capturedHash = commit.Hash;
        var rowBtn = new Button
        {
            Key = "graph-row:" + commit.Hash,
            Ref = rowFlip.GetRowRef(commit.Hash),
            Class = "wb-button wb-git-graph-row",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"display:flex;flex-direction:row;align-items:center;gap:10px;height:{RowHeight}px;min-height:{RowHeight}px;padding:0 14px 0 12px;border-left:2px solid {leftAccent};border-bottom:1px solid {palette.Border};text-align:left;width:100%;flex-shrink:0;"),
            OnClick = _ => owner.TriggerSelectGitGraphCommitFromUi(capturedHash),
            Children = [laneSvg, subjectCell, authorCell, dateCell, hashCell],
        };
        rowBtn.Attributes["type"] = "button";
        rowBtn.Attributes["data-slot"] = "git-graph-row";
        rowBtn.Attributes["data-commit-hash"] = commit.Hash;
        rowBtn.Attributes["data-short-hash"] = commit.ShortHash;
        rowBtn.Attributes["data-alt"] = index % 2 == 1 ? "true" : "false";
        rowBtn.Attributes["data-selected"] = isSelected ? "true" : "false";
        rowBtn.Attributes["data-merge"] = row.IsMergeCommit ? "true" : "false";
        rowBtn.Attributes["data-column"] = row.Column.ToString(CultureInfo.InvariantCulture);
        rowBtn.Attributes["title"] = $"{commit.ShortHash} · {commit.Subject} ({commit.AuthorName})";
        return rowBtn;
    }

    private void OnInspectorSashPointerDown(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left)
            return;

        e.StopPropagation();
        long now = Environment.TickCount64;
        if (now - lastInspectorSashClickTicks <= 350)
        {
            lastInspectorSashClickTicks = 0;
            isInspectorSashPointerActive = false;
            inspectorSashDragging.Value = false;
            owner.ResetGitGraphInspectorHeightPxOnUi();
            return;
        }
        lastInspectorSashClickTicks = now;

        isInspectorSashPointerActive = true;
        inspectorSashPointerId = e.PointerId;
        inspectorSashStartY = e.Position.Y;
        inspectorSashStartHeight = owner.GitGraphInspectorHeightPx;
        inspectorSashDragging.Value = true;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    private void OnInspectorSashPointerMove(PointerEvent e)
    {
        if (!isInspectorSashPointerActive || e.PointerId != inspectorSashPointerId)
            return;

        // Dragging upward (smaller Y) increases the bottom inspector height.
        double deltaY = inspectorSashStartY - e.Position.Y;
        double maxAllowed = Workbench.MaxGitGraphInspectorHeightPx;
        if (rootRef.Current is { } rootEl)
        {
            var rootHeight = rootEl.GetBoundingClientRect().Height;
            if (rootHeight > 240f)
                maxAllowed = Math.Min(maxAllowed, Math.Max(Workbench.MinGitGraphInspectorHeightPx, rootHeight * 0.75));
        }
        owner.SetGitGraphInspectorHeightPxOnUi(Math.Clamp(inspectorSashStartHeight + deltaY, Workbench.MinGitGraphInspectorHeightPx, maxAllowed));
    }

    private void OnInspectorSashPointerUp(PointerEvent e)
    {
        if (!isInspectorSashPointerActive || e.PointerId != inspectorSashPointerId)
            return;

        isInspectorSashPointerActive = false;
        inspectorSashDragging.Value = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }

    private void OnInspectorSashPointerCancel(PointerEvent e)
    {
        if (!isInspectorSashPointerActive || e.PointerId != inspectorSashPointerId)
            return;

        isInspectorSashPointerActive = false;
        inspectorSashDragging.Value = false;
    }

    private Node BuildCommitInspector(
        GraphThemePalette palette,
        GitGraphRow selectedRow,
        IReadOnlyList<GitCommitFileChange> files,
        GitCommitStats? stats,
        bool filesLoading,
        double inspectorHeightPx)
    {
        var commit = selectedRow.Commit;

        var closeInspectorBtn = Workbench.ActionButton(
            owner.L("gitGraph.collapseDetails"),
            "wb-tool",
            owner.ClearGitGraphSelectionOnUi,
            Workbench.Glyph(ArcIcons.X, 13));
        closeInspectorBtn.Attributes["data-slot"] = "git-graph-inspector-close";

        var commitBodyText = commit.Body?.Trim() ?? string.Empty;
        var hasCommitBody = commitBodyText.Length > 0;

        var subjectTitle = new Div
        {
            Style = "flex:1;min-width:0;max-height:60px;overflow-y:auto;display:flex;align-items:flex-start;",
            Children =
            [
                new ArcBlurSwap
                {
                    Key = "git-graph-inspector-title-swap",
                    ContentKey = commit.Hash,
                    Mode = ArcSwapMode.BlurSwap,
                    Content = new Text(string.IsNullOrEmpty(commit.Subject) ? owner.L("gitGraph.noMessage") : commit.Subject)
                    {
                        Style = $"font-size:13px;font-weight:600;color:{palette.Fg};white-space:pre-wrap;word-break:break-word;line-height:1.35;",
                    },
                },
            ],
        };
        subjectTitle.Attributes["data-slot"] = "git-graph-inspector-subject";

        var headerRowChildren = new NodeList(commit.Refs.Count + 3)
        {
            subjectTitle,
        };
        for (int i = 0; i < commit.Refs.Count; i++)
            headerRowChildren.Add(BuildRefBadge(palette, commit.Refs[i]));
        headerRowChildren.Add(closeInspectorBtn);

        var parentSummary = FormatParentShortHashes(commit.ParentHashes);
        var formattedDate = commit.AuthoredAt != default
            ? commit.AuthoredAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : owner.L("gitGraph.unknownTime");
        var authorText = string.IsNullOrWhiteSpace(commit.AuthorEmail)
            ? commit.AuthorName
            : $"{commit.AuthorName} <{commit.AuthorEmail}>";

        var metaLine = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;flex-wrap:wrap;gap:12px;font-size:11.5px;color:{palette.FgMuted};",
            Children =
            [
                new Text(commit.Hash) { Style = $"font-family:monospace;color:{palette.Fg};" },
                new Text(owner.L("gitGraph.authorLine", authorText)),
                new Text(owner.L("gitGraph.timeLine", formattedDate)),
                new Text(owner.L("gitGraph.parentLine", parentSummary)) { Style = "font-family:monospace;" },
            ],
        };

        var fileNodes = new NodeList(files.Count + 1);
        if (filesLoading)
        {
            fileNodes.Add(new Text(owner.L("gitGraph.loadingFiles"))
            {
                Style = $"padding:8px 4px;font-size:12px;color:{palette.FgMuted};",
            });
        }
        else if (files.Count == 0)
        {
            fileNodes.Add(new Text(owner.L("gitGraph.noFiles"))
            {
                Style = $"padding:8px 4px;font-size:12px;color:{palette.FgMuted};",
            });
        }
        else
        {
            var capturedHash = commit.Hash;
            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                var (letter, badgeColor) = FormatChangeKindBadge(file.Kind, palette.IsLight);
                var displayPath = !string.IsNullOrWhiteSpace(file.PreviousPath)
                    ? $"{file.PreviousPath} → {file.RelativePath}"
                    : file.RelativePath;

                var statusBadge = new Div
                {
                    Style = $"display:inline-flex;align-items:center;justify-content:center;width:18px;height:18px;border-radius:3px;font-size:11px;font-weight:700;font-family:monospace;color:{badgeColor};background:{palette.PillBg};border:1px solid {palette.PillBorder};flex-shrink:0;",
                    Children = [new Text(letter)],
                };

                var capturedPath = file.RelativePath;
                var fileRow = new Button
                {
                    Key = $"graph-file:{commit.Hash}:{file.RelativePath}",
                    Class = "wb-button wb-git-graph-file-row",
                    Style = $"display:flex;flex-direction:row;align-items:center;gap:8px;height:26px;padding:0 8px;border-radius:3px;text-align:left;width:100%;color:{palette.Fg};flex-shrink:0;",
                    OnClick = _ => owner.TriggerOpenGitGraphFileDiffFromUi(capturedHash, capturedPath),
                    Children =
                    [
                        statusBadge,
                        Workbench.FileIcon(file.RelativePath),
                        new Text(displayPath) { Class = "wb-truncate", Style = "font-size:12px;flex:1;min-width:0;" },
                        new Text(owner.L("gitGraph.viewDiff")) { Style = $"font-size:11px;color:{palette.Accent};flex-shrink:0;" },
                    ],
                };
                fileRow.Attributes["type"] = "button";
                fileRow.Attributes["data-slot"] = "git-graph-file-row";
                fileRow.Attributes["data-path"] = file.RelativePath;
                fileRow.Attributes["data-change-kind"] = letter;
                fileRow.Attributes["title"] = owner.L("gitGraph.openDiff", displayPath, commit.ShortHash);
                fileNodes.Add(fileRow);
            }
        }

        var filesList = new Div
        {
            Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-height:64px;overflow-y:auto;overflow-x:hidden;",
            Children = fileNodes,
        };
        filesList.Attributes["data-slot"] = "git-graph-files-list";

        var inspectorBodyChildren = new NodeList(hasCommitBody ? 4 : 3)
        {
            metaLine,
        };
        if (hasCommitBody)
        {
            var bodyView = new Div
            {
                Key = "graph-commit-body:" + commit.Hash,
                Style = $"padding:6px 8px;border-radius:3px;background:{palette.PillBg};border:1px solid {palette.PillBorder};max-height:110px;overflow-y:auto;flex-shrink:0;",
                Children =
                [
                    new Text(commitBodyText)
                    {
                        Style = $"font-size:12px;color:{palette.Fg};white-space:pre-wrap;word-break:break-word;line-height:1.45;",
                    },
                ],
            };
            bodyView.Attributes["data-slot"] = "git-graph-commit-body";
            inspectorBodyChildren.Add(bodyView);
        }
        var filesHeaderChildren = new NodeList(2)
        {
            new Div
            {
                Style = $"display:inline-flex;flex-direction:row;align-items:center;gap:4px;height:18px;font-size:11.5px;font-weight:600;color:{palette.FgMuted};flex-shrink:0;",
                Children =
                [
                    new Text(owner.L("gitGraph.changedFiles")) { Style = "line-height:1;" },
                    new ArcRollingDigits { Key = "git-graph-files-count", Text = files.Count.ToString(CultureInfo.InvariantCulture) },
                    new Text(")") { Style = "line-height:1;" },
                ],
            },
        };

        if (stats is not null)
        {
            var insWrap = new Div
            {
                Style = "display:inline-flex;align-items:center;height:18px;flex-shrink:0;",
                Children =
                [
                    new Text(string.Create(CultureInfo.InvariantCulture, $"+{stats.Insertions}"))
                    {
                        Style = $"font-family:monospace;font-size:11.5px;font-weight:600;line-height:1;color:{palette.DiffAdded};",
                    },
                ],
            };
            insWrap.Attributes["data-slot"] = "git-graph-inspector-insertions";

            var delWrap = new Div
            {
                Style = "display:inline-flex;align-items:center;height:18px;flex-shrink:0;",
                Children =
                [
                    new Text(string.Create(CultureInfo.InvariantCulture, $"-{stats.Deletions}"))
                    {
                        Style = $"font-family:monospace;font-size:11.5px;font-weight:600;line-height:1;color:{palette.DiffDeleted};",
                    },
                ],
            };
            delWrap.Attributes["data-slot"] = "git-graph-inspector-deletions";

            var statsSummary = new Div
            {
                Style = "display:inline-flex;flex-direction:row;align-items:center;gap:8px;height:18px;flex-shrink:0;",
                Children = [insWrap, delWrap],
            };
            statsSummary.Attributes["data-slot"] = "git-graph-inspector-stats";
            statsSummary.Attributes["data-insertions"] = stats.Insertions.ToString(CultureInfo.InvariantCulture);
            statsSummary.Attributes["data-deletions"] = stats.Deletions.ToString(CultureInfo.InvariantCulture);
            statsSummary.Attributes["data-files-changed"] = stats.FilesChanged.ToString(CultureInfo.InvariantCulture);
            filesHeaderChildren.Add(statsSummary);
        }

        var filesHeaderRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;flex-wrap:wrap;gap:10px;min-height:18px;margin-top:2px;flex-shrink:0;",
            Children = filesHeaderChildren,
        };
        filesHeaderRow.Attributes["data-slot"] = "git-graph-inspector-files-header";
        inspectorBodyChildren.Add(filesHeaderRow);
        inspectorBodyChildren.Add(filesList);

        var inspectorBody = new Div
        {
            Key = "graph-inspector-body:" + commit.Hash,
            Class = "wb-view-enter",
            Style = "display:flex;flex-direction:column;gap:6px;flex:1;min-height:0;min-width:0;overflow:hidden;",
            Children = inspectorBodyChildren,
        };

        var inspectorHeightStyle = string.Create(
            CultureInfo.InvariantCulture,
            $"display:flex;flex-direction:column;gap:6px;height:{inspectorHeightPx:0.#}px;min-height:160px;padding:10px 14px;background:{palette.InspectorBg};flex-shrink:0;overflow:hidden;");
        var inspector = new Div
        {
            Style = inspectorHeightStyle,
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:flex-start;gap:8px;min-width:0;flex-shrink:0;",
                    Children = headerRowChildren,
                },
                inspectorBody,
            ],
        };
        inspector.Attributes["data-slot"] = "git-graph-inspector";
        inspector.Attributes["data-commit-hash"] = commit.Hash;
        inspector.Attributes["data-height"] = ((int)Math.Round(inspectorHeightPx)).ToString(CultureInfo.InvariantCulture);
        return inspector;
    }

    private static Node BuildRefBadge(GraphThemePalette palette, GitRefDecoration decoration)
    {
        var (label, bg, border, fg, kindTag) = ResolveRefBadgeStyle(palette, decoration);

        var badge = new Div
        {
            Style = $"display:inline-flex;align-items:center;height:18px;padding:0 6px;border-radius:3px;font-size:11px;font-weight:{(decoration.IsCurrentHead ? "700" : "500")};background:{bg};border:1px solid {border};color:{fg};flex-shrink:0;",
            Children = [new Text(label)],
        };
        badge.Attributes["data-slot"] = "git-graph-ref-badge";
        badge.Attributes["data-ref-kind"] = kindTag;
        badge.Attributes["data-ref-name"] = decoration.Name;
        if (decoration.IsCurrentHead)
            badge.Attributes["data-head"] = "true";
        return badge;
    }

    private static (string Label, string Bg, string Border, string Fg, string KindTag) ResolveRefBadgeStyle(
        GraphThemePalette palette,
        GitRefDecoration decoration)
    {
        if (decoration.IsCurrentHead)
        {
            var label = decoration.Kind == GitRefDecorationKind.LocalBranch
                ? $"HEAD → {decoration.Name}"
                : decoration.Name;
            return palette.IsLight
                ? (label, "#ddf4ff", "#0969da", "#0550ae", "head")
                : (label, "#113a5d", palette.Accent, "#8fd1ff", "head");
        }

        return decoration.Kind switch
        {
            GitRefDecorationKind.Tag => palette.IsLight
                ? ($"tag: {decoration.Name}", "#fff8c5", "#bf8700", "#7d4e00", "tag")
                : ($"tag: {decoration.Name}", "#3b2f13", "#a67c22", "#ffd866", "tag"),
            GitRefDecorationKind.RemoteBranch => palette.IsLight
                ? (decoration.Name, "#e6f6f9", "#1b7c83", "#115e67", "remote")
                : (decoration.Name, "#163038", "#2d6d7a", "#78dce8", "remote"),
            GitRefDecorationKind.Head => palette.IsLight
                ? (decoration.Name, "#ddf4ff", "#0969da", "#0550ae", "head")
                : (decoration.Name, "#113a5d", palette.Accent, "#8fd1ff", "head"),
            _ => palette.IsLight
                ? (decoration.Name, "#dafbe1", "#1a7f37", "#116329", "local")
                : (decoration.Name, "#143524", "#2ea043", "#7ee787", "local"),
        };
    }

    private SvgDocument GetOrCreateRowSvgDocument(GitGraphRow row, int width, GraphThemePalette palette)
    {
        var key = BuildSvgCacheKey(row, width);
        if (svgCache.TryGetValue(key, out var cached))
            return cached;

        if (svgCache.Count >= MaxSvgCacheEntries)
            svgCache.Clear();

        var markup = BuildLaneSvgMarkup(row, width, palette.IsLight, palette.IsHighContrast, palette.DotInnerFill);
        var doc = SvgDocument.Parse(markup);
        svgCache[key] = doc;
        return doc;
    }

    private void EnsureSvgCacheTheme(GraphThemePalette palette)
    {
        var themeKey = $"{palette.ThemeId}:{palette.DotInnerFill}";
        if (!string.Equals(cachedThemeKey, themeKey, StringComparison.Ordinal))
        {
            svgCache.Clear();
            cachedThemeKey = themeKey;
        }
    }

    /// <summary>
    /// Builds crisp, zero-reflection SVG markup for a single commit graph row's rails, Bezier edges, and commit dot.
    /// </summary>
    internal static string BuildLaneSvgMarkup(
        GitGraphRow row,
        int width,
        bool isLightTheme,
        bool isHighContrast,
        string dotInnerFill)
    {
        var colors = isHighContrast
            ? HighContrastLanePalette
            : isLightTheme ? LightLanePalette : DarkLanePalette;

        int estimatedCapacity = 220 +
            row.PassThroughLanes.Count * 88 +
            row.IncomingEdges.Count * 96 +
            row.OutgoingEdges.Count * 96;

        var sb = new StringBuilder(estimatedCapacity);
        sb.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{RowHeight}\" viewBox=\"0 0 {width} {RowHeight}\" fill=\"none\">");

        // 1. Continuous vertical pass-through rails (top to bottom).
        var passThrough = row.PassThroughLanes;
        for (int i = 0; i < passThrough.Count; i++)
        {
            int x = LaneCenterX(passThrough[i].Column);
            var stroke = ResolveLaneColor(colors, passThrough[i].ColorIndex);
            sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{x}\" y1=\"0\" x2=\"{x}\" y2=\"{RowHeight}\" stroke=\"{stroke}\" stroke-width=\"2\" stroke-linecap=\"round\"/>");
        }

        // 2. Incoming edges (y = 0 -> RowMidY).
        var incoming = row.IncomingEdges;
        for (int i = 0; i < incoming.Count; i++)
        {
            var edge = incoming[i];
            int x1 = LaneCenterX(edge.FromColumn);
            int x2 = LaneCenterX(edge.ToColumn);
            var stroke = ResolveLaneColor(colors, edge.ColorIndex);
            if (x1 == x2)
            {
                sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{x1}\" y1=\"0\" x2=\"{x2}\" y2=\"{RowMidY}\" stroke=\"{stroke}\" stroke-width=\"2\" stroke-linecap=\"round\"/>");
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture, $"<path d=\"M {x1} 0 C {x1} 7, {x2} 6, {x2} {RowMidY}\" stroke=\"{stroke}\" stroke-width=\"2\" fill=\"none\" stroke-linecap=\"round\"/>");
            }
        }

        // 3. Outgoing edges (y = RowMidY -> RowHeight).
        var outgoing = row.OutgoingEdges;
        for (int i = 0; i < outgoing.Count; i++)
        {
            var edge = outgoing[i];
            int x1 = LaneCenterX(edge.FromColumn);
            int x2 = LaneCenterX(edge.ToColumn);
            var stroke = ResolveLaneColor(colors, edge.ColorIndex);
            if (x1 == x2)
            {
                sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{x1}\" y1=\"{RowMidY}\" x2=\"{x2}\" y2=\"{RowHeight}\" stroke=\"{stroke}\" stroke-width=\"2\" stroke-linecap=\"round\"/>");
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture, $"<path d=\"M {x1} {RowMidY} C {x1} 20, {x2} 19, {x2} {RowHeight}\" stroke=\"{stroke}\" stroke-width=\"2\" fill=\"none\" stroke-linecap=\"round\"/>");
            }
        }

        // 4. Commit node circle (double-ring halo on HEAD; hollow ring for merge commits; filled circle otherwise).
        int cx = LaneCenterX(row.Column);
        var nodeColor = ResolveLaneColor(colors, row.ColorIndex);
        if (HasCurrentHeadRef(row.Commit.Refs))
        {
            sb.Append(CultureInfo.InvariantCulture, $"<circle cx=\"{cx}\" cy=\"{RowMidY}\" r=\"6.5\" fill=\"none\" stroke=\"{nodeColor}\" stroke-width=\"1.5\" stroke-opacity=\"0.65\"/>");
        }

        if (row.IsMergeCommit)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<circle cx=\"{cx}\" cy=\"{RowMidY}\" r=\"4\" fill=\"{dotInnerFill}\" stroke=\"{nodeColor}\" stroke-width=\"2.2\"/>");
        }
        else
        {
            sb.Append(CultureInfo.InvariantCulture, $"<circle cx=\"{cx}\" cy=\"{RowMidY}\" r=\"4\" fill=\"{nodeColor}\" stroke=\"{dotInnerFill}\" stroke-width=\"1.2\"/>");
        }

        sb.Append("</svg>");
        return sb.ToString();
    }

    internal static int ComputeGraphColumnWidth(int maxLanes) =>
        Math.Max(32, (Math.Max(1, maxLanes) + 1) * LaneSpacing);

    internal string FormatGraphRelativeDate(DateTimeOffset timestamp)
    {
        if (timestamp == default)
            return "—";

        var local = timestamp.ToLocalTime();
        var today = DateTimeOffset.Now.Date;
        int dayDiff = (today - local.Date).Days;

        if (dayDiff <= 0)
            return owner.L("gitGraph.today");
        if (dayDiff < 30)
            return owner.L("gitGraph.daysAgo", dayDiff);

        return local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string BuildSvgCacheKey(GitGraphRow row, int width)
    {
        var sb = new StringBuilder(64);
        sb.Append(CultureInfo.InvariantCulture, $"{width}|{row.Column}|{row.ColorIndex}|{(row.IsMergeCommit ? 1 : 0)}|{(HasCurrentHeadRef(row.Commit.Refs) ? 1 : 0)}|P:");
        for (int i = 0; i < row.PassThroughLanes.Count; i++)
            sb.Append(CultureInfo.InvariantCulture, $"{row.PassThroughLanes[i].Column}:{row.PassThroughLanes[i].ColorIndex},");
        sb.Append("|I:");
        for (int i = 0; i < row.IncomingEdges.Count; i++)
        {
            var e = row.IncomingEdges[i];
            sb.Append(CultureInfo.InvariantCulture, $"{e.FromColumn}>{e.ToColumn}:{e.ColorIndex},");
        }
        sb.Append("|O:");
        for (int i = 0; i < row.OutgoingEdges.Count; i++)
        {
            var e = row.OutgoingEdges[i];
            sb.Append(CultureInfo.InvariantCulture, $"{e.FromColumn}>{e.ToColumn}:{e.ColorIndex},");
        }
        return sb.ToString();
    }

    private static int LaneCenterX(int column) => LaneStartX + column * LaneSpacing;

    private static string ResolveLaneColor(string[] palette, int colorIndex)
    {
        int idx = ((colorIndex % palette.Length) + palette.Length) % palette.Length;
        return palette[idx];
    }

    private static bool HasCurrentHeadRef(IReadOnlyList<GitRefDecoration> refs)
    {
        for (int i = 0; i < refs.Count; i++)
        {
            if (refs[i].IsCurrentHead)
                return true;
        }
        return false;
    }

    private static List<GitGraphRow> FilterRows(IReadOnlyList<GitGraphRow> rows, string searchQuery)
    {
        List<GitGraphRow> result = [with(capacity: rows.Count)];
        if (string.IsNullOrWhiteSpace(searchQuery))
        {
            for (int i = 0; i < rows.Count; i++)
                result.Add(rows[i]);
            return result;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            if (GitGraphLayoutEngine.MatchesSearchQuery(rows[i].Commit, searchQuery))
                result.Add(rows[i]);
        }
        return result;
    }

    private static GitGraphRow? FindSelectedRow(IReadOnlyList<GitGraphRow> rows, string? selectedHash)
    {
        if (string.IsNullOrEmpty(selectedHash))
            return null;

        for (int i = 0; i < rows.Count; i++)
        {
            if (string.Equals(rows[i].Commit.Hash, selectedHash, StringComparison.Ordinal))
                return rows[i];
        }
        return null;
    }

    private string FormatParentShortHashes(IReadOnlyList<string> parents)
    {
        if (parents.Count == 0)
            return owner.L("gitGraph.initialCommit");

        if (parents.Count == 1)
            return parents[0].Length > 7 ? parents[0][..7] : parents[0];

        var sb = new StringBuilder(parents.Count * 9);
        for (int i = 0; i < parents.Count; i++)
        {
            if (i > 0)
                sb.Append(", ");
            var p = parents[i];
            sb.Append(p.Length > 7 ? p.AsSpan(0, 7) : p.AsSpan());
        }
        return sb.ToString();
    }

    private static (string Letter, string Color) FormatChangeKindBadge(GitFileChangeKind kind, bool isLight) => kind switch
    {
        GitFileChangeKind.Added => ("A", isLight ? "#1a7f37" : "#73c991"),
        GitFileChangeKind.Deleted => ("D", isLight ? "#cf222e" : "#f14c4c"),
        GitFileChangeKind.Renamed => ("R", isLight ? "#0598bc" : "#4ec9b0"),
        GitFileChangeKind.Copied => ("C", isLight ? "#8250df" : "#c678dd"),
        GitFileChangeKind.Unmerged => ("U", isLight ? "#bc4c00" : "#e5c07b"),
        _ => ("M", isLight ? "#9a6700" : "#e2c08d"),
    };

    private static GraphThemePalette ResolvePalette(BuiltInColorThemeDescriptor descriptor)
    {
        if (descriptor.IsLight)
        {
            return new GraphThemePalette(
                ThemeId: descriptor.Id,
                IsLight: true,
                IsHighContrast: false,
                Bg: descriptor.Bg,
                Chrome: descriptor.Chrome,
                Accent: descriptor.Accent,
                Fg: "#1f2328",
                FgMuted: "#59636e",
                FgSubtle: "#6e7781",
                Border: "#d0d7de",
                RowAltBg: "#f6f8fa",
                SelectedBg: "#ddf4ff",
                PillBg: "#eaeef2",
                PillBorder: "#d0d7de",
                ActivePillBg: "#ddf4ff",
                ActivePillFg: "#0550ae",
                ErrorBg: "#ffebe9",
                ErrorBorder: "#ff8182",
                ErrorFg: "#cf222e",
                InspectorBg: "#f6f8fa",
                DotInnerFill: descriptor.Bg,
                DiffAdded: "#1a7f37",
                DiffDeleted: "#cf222e");
        }

        if (descriptor.IsHighContrast)
        {
            return new GraphThemePalette(
                ThemeId: descriptor.Id,
                IsLight: false,
                IsHighContrast: true,
                Bg: descriptor.Bg,
                Chrome: descriptor.Chrome,
                Accent: descriptor.Accent,
                Fg: "#ffffff",
                FgMuted: "#e5e5e5",
                FgSubtle: "#c8c8c8",
                Border: "#6fc3df",
                RowAltBg: "#0d0d0d",
                SelectedBg: "#1b3454",
                PillBg: "#141414",
                PillBorder: "#6fc3df",
                ActivePillBg: "#264f78",
                ActivePillFg: "#ffffff",
                ErrorBg: "#3d0a0a",
                ErrorBorder: "#f14c4c",
                ErrorFg: "#ffffff",
                InspectorBg: "#0a0a0a",
                DotInnerFill: descriptor.Bg,
                DiffAdded: "#89d185",
                DiffDeleted: "#ff7b72");
        }

        return new GraphThemePalette(
            ThemeId: descriptor.Id,
            IsLight: false,
            IsHighContrast: false,
            Bg: descriptor.Bg,
            Chrome: descriptor.Chrome,
            Accent: descriptor.Accent,
            Fg: "#e6e6e6",
            FgMuted: "#9d9d9d",
            FgSubtle: "#7a7a7a",
            Border: "#2b2b2b",
            RowAltBg: descriptor.Chrome,
            SelectedBg: "#1c334a",
            PillBg: "#252526",
            PillBorder: "#3c3c3c",
            ActivePillBg: "#04395e",
            ActivePillFg: "#ffffff",
            ErrorBg: "#3e1f1e",
            ErrorBorder: "#7a3432",
            ErrorFg: "#ffb8b3",
            InspectorBg: descriptor.Chrome,
            DotInnerFill: descriptor.Bg,
            DiffAdded: "#73c991",
            DiffDeleted: "#f14c4c");
    }
}
