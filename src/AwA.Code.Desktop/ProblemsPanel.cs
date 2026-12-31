using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AwA.Arc;
using AwA.Code.Core.LanguageServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal sealed partial class StatusBarProblemsButton(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is StatusBarProblemsButton b && ReferenceEquals(owner, b.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((StatusBarProblemsButton)other).owner;

    protected override Node Build()
    {
        var counts = owner.ProblemCountsState.Value;
        var errorText = ProblemsPanel.FormatNonNegativeInt(counts.Errors);
        var warningText = ProblemsPanel.FormatNonNegativeInt(counts.Warnings);
        var label = owner.L("problems.status", errorText, warningText);

        var errorPair = new Div
        {
            Class = counts.Errors > 0 ? "wb-status-problem-pair wb-sev-error" : "wb-status-problem-pair",
            Children =
            [
                with(capacity: 2),
                Workbench.Glyph(ArcIcons.CircleX, 13),
                new Text(errorText) { Class = "wb-status-problem-count" },
            ],
        };
        errorPair.Attributes["data-slot"] = "status-problems-errors";

        var warningPair = new Div
        {
            Class = counts.Warnings > 0 ? "wb-status-problem-pair wb-sev-warning" : "wb-status-problem-pair",
            Children =
            [
                with(capacity: 2),
                Workbench.Glyph(ArcIcons.TriangleAlert, 13),
                new Text(warningText) { Class = "wb-status-problem-count" },
            ],
        };
        warningPair.Attributes["data-slot"] = "status-problems-warnings";

        var button = Workbench.ActionButton(
            label,
            "wb-status-problems",
            owner.ToggleProblemsPanelFromStatusBar,
            errorPair,
            warningPair);
        button.Attributes["data-slot"] = "status-problems";
        button.Attributes["data-errors"] = errorText;
        button.Attributes["data-warnings"] = warningText;
        return button;
    }
}

internal sealed partial class BottomPanelHost(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is BottomPanelHost h && ReferenceEquals(owner, h.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((BottomPanelHost)other).owner;

    protected override Node Build()
    {
        var height = Math.Clamp(
            owner.BottomPanelHeightState.Value,
            Workbench.MinBottomPanelHeight,
            Workbench.MaxBottomPanelHeight);
        var activeTabId = owner.ActiveBottomPanelTabState.Value;
        var maximized = owner.BottomPanelMaximizedState.Value;
        var dragging = owner.PanelSashDraggingState.Value;
        var counts = owner.ProblemCountsState.Value;
        var activeReferences = owner.ActiveReferencesResultState.Value;
        if (activeReferences is not null && activeReferences.WorkspaceEpoch != owner.WorkspaceEpoch)
            activeReferences = null;

        var sash = new Div
        {
            Key = "panel-sash",
            Class = dragging ? "wb-panel-sash wb-panel-sash-active" : "wb-panel-sash",
            OnPointerDown = owner.StartBottomPanelResize,
            OnPointerMove = owner.MoveBottomPanelResize,
            OnPointerUp = owner.EndBottomPanelResize,
            OnPointerCancel = owner.EndBottomPanelResize,
        };
        sash.Attributes["role"] = "separator";
        sash.Attributes["aria-label"] = owner.L("problems.resizeAria");
        sash.Attributes["data-slot"] = "panel-sash";

        var bottomTabs = owner.BottomPanelTabs;
        NodeList tabButtons = [with(capacity: bottomTabs.Count)];
        for (int i = 0; i < bottomTabs.Count; i++)
        {
            var tab = bottomTabs[i];
            bool isActive = string.Equals(activeTabId, tab.Id, StringComparison.Ordinal);
            bool isProblemsTab = string.Equals(tab.Id, Workbench.ProblemsBottomPanelTabId, StringComparison.Ordinal);
            bool hasReferencesBadge = !isProblemsTab &&
                string.Equals(tab.Id, Workbench.ReferencesBottomPanelTabId, StringComparison.Ordinal) &&
                activeReferences is { TotalCount: > 0 };

            NodeList tabChildren = [with(capacity: isProblemsTab || hasReferencesBadge ? 2 : 1), new Text(tab.Title)];
            if (isProblemsTab)
            {
                var badge = new Div
                {
                    Class = "wb-panel-badge",
                    Children = [with(capacity: 1), new Text(ProblemsPanel.FormatNonNegativeInt(counts.Total))],
                };
                badge.Attributes["data-slot"] = "problems-total-badge";
                tabChildren.Add(badge);
            }
            else if (hasReferencesBadge)
            {
                var badge = new Div
                {
                    Class = "wb-panel-badge",
                    Children = [with(capacity: 1), new Text(ProblemsPanel.FormatNonNegativeInt(activeReferences!.TotalCount))],
                };
                badge.Attributes["data-slot"] = "references-total-badge";
                tabChildren.Add(badge);
            }

            var capturedId = tab.Id;
            var tabBtn = new Button
            {
                Key = tab.Id,
                Class = isActive ? "wb-button wb-panel-tab wb-panel-tab-active" : "wb-button wb-panel-tab",
                OnClick = _ => owner.SelectBottomPanelTab(capturedId),
                Children = tabChildren,
            };
            tabBtn.Attributes["type"] = "button";
            tabBtn.Attributes["title"] = tab.Title;
            tabBtn.Attributes["aria-label"] = tab.AriaLabel;
            tabBtn.Attributes["aria-selected"] = isActive ? "true" : "false";
            tabBtn.Attributes["data-slot"] = "panel-tab";
            tabBtn.Attributes["data-panel-tab"] = tab.Id;
            tabButtons.Add(tabBtn);
        }

        NodeList controls = [with(capacity: 2)];
        if (string.Equals(activeTabId, Workbench.ProblemsBottomPanelTabId, StringComparison.Ordinal))
        {
            controls.Add(BuildProblemsFilterBar(counts));
        }
        else if (string.Equals(activeTabId, Workbench.OutputBottomPanelTabId, StringComparison.Ordinal))
        {
            controls.Add(owner.BuildOutputPanelHeaderActionsOnUi());
        }
        else if (string.Equals(activeTabId, Workbench.DebugConsoleBottomPanelTabId, StringComparison.Ordinal))
        {
            if (owner.BuildDebugConsoleHeaderActionsOnUi() is { } debugConsoleActions)
                controls.Add(debugConsoleActions);
        }
        else if (string.Equals(activeTabId, Workbench.ReferencesBottomPanelTabId, StringComparison.Ordinal))
        {
            controls.Add(owner.BuildReferencesPanelHeaderActionsOnUi());
        }
        else if (string.Equals(activeTabId, Workbench.TerminalBottomPanelTabId, StringComparison.Ordinal))
        {
            if (owner.GetTerminalPanelHeaderActionsOnUi() is { } terminalActions)
                controls.Add(terminalActions);
        }

        var maxLabel = maximized ? owner.L("problems.restorePanel") : owner.L("problems.maximizePanel");
        var maxButton = Workbench.ActionButton(
            maxLabel,
            "wb-tool",
            owner.ToggleBottomPanelMaximized,
            Workbench.Glyph(maximized ? ArcIcons.ChevronDown : ArcIcons.ChevronUp, 15));
        maxButton.Attributes["data-slot"] = "panel-maximize";

        var closeButton = Workbench.ActionButton(
            owner.L("problems.closePanel"),
            "wb-tool",
            owner.CloseBottomPanel,
            Workbench.Glyph(ArcIcons.X, 15));
        closeButton.Attributes["data-slot"] = "panel-close";

        var actions = new Div
        {
            Class = "wb-panel-actions",
            Children =
            [
                with(capacity: 2),
                new Tooltip { Key = "panel-max", Content = maxLabel, Side = Side.Top, Children = [with(capacity: 1), maxButton] },
                new Tooltip { Key = "panel-close", Content = owner.L("problems.closePanel"), Side = Side.Top, Children = [with(capacity: 1), closeButton] },
            ],
        };
        controls.Add(actions);

        var header = new Div
        {
            Class = "wb-panel-header",
            Children =
            [
                with(capacity: 3),
                new Div { Class = "wb-panel-tabs", Children = tabButtons },
                new Div { Class = "wb-fill" },
                new Div { Class = "wb-panel-controls", Children = controls },
            ],
        };
        header.Attributes["data-slot"] = "bottom-panel-header";

        Node bodyContent = activeTabId switch
        {
            Workbench.ProblemsBottomPanelTabId => new ProblemsPanel(owner),
            Workbench.OutputBottomPanelTabId => owner.BuildOutputPanelBodyOnUi(),
            Workbench.DebugConsoleBottomPanelTabId => owner.BuildDebugConsolePanelBodyOnUi(),
            Workbench.ReferencesBottomPanelTabId => owner.BuildReferencesPanelBodyOnUi(),
            Workbench.TerminalBottomPanelTabId => owner.GetTerminalPanelBodyOnUi() ?? new Div
            {
                Class = "wb-problems-empty",
                Children = [with(capacity: 1), new Text(owner.L("problems.terminalUnavailable"))],
            },
            _ => new Div
            {
                Class = "wb-problems-empty",
                Children = [with(capacity: 1), new Text(owner.L("problems.noContent"))],
            },
        };

        var bodyClass = activeTabId switch
        {
            Workbench.TerminalBottomPanelTabId => "wb-panel-body wb-panel-body-terminal",
            Workbench.DebugConsoleBottomPanelTabId => "wb-panel-body wb-panel-body-debug-console",
            _ => "wb-panel-body",
        };

        var body = new Div
        {
            Key = "panel-body:" + activeTabId,
            Class = bodyClass + " wb-view-enter",
            Children = [with(capacity: 1), bodyContent],
        };
        body.Attributes["data-slot"] = "bottom-panel-body";

        var panel = new Div
        {
            Ref = owner.BottomPanelRef,
            Class = "wb-panel",
            Style = string.Create(CultureInfo.InvariantCulture, $"height:{height:0}px"),
            Children = [with(capacity: 3), sash, header, body],
        };
        panel.Attributes["data-slot"] = "bottom-panel";
        panel.Attributes["data-active-tab"] = activeTabId;
        panel.Attributes["data-maximized"] = maximized ? "true" : "false";
        return panel;
    }

    private Node BuildProblemsFilterBar(WorkspaceDiagnosticCounts counts)
    {
        var filterText = owner.ProblemsFilterTextState.Value;
        var showErrors = owner.ProblemsShowErrorsState.Value;
        var showWarnings = owner.ProblemsShowWarningsState.Value;
        var showInfo = owner.ProblemsShowInformationState.Value;
        _ = owner.ProblemsShowHintsState.Value;
        var currentFileOnly = owner.ProblemsCurrentFileOnlyState.Value;
        var flatView = owner.ProblemsFlatViewState.Value;
        _ = owner.CollapsedProblemFileGroupsState.Value;
        _ = owner.ProblemsStoreRevisionState.Value;

        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "problems-filter-input",
            ["aria-label"] = owner.L("problems.filterAria"),
        };

        Node? clearTrailing = null;
        if (!string.IsNullOrEmpty(filterText))
        {
            var clearBtn = Workbench.ActionButton(
                owner.L("problems.clearFilterText"),
                "wb-problems-input-clear",
                () => owner.SetProblemsFilterText(""),
                Workbench.Glyph(ArcIcons.X, 12));
            clearBtn.Attributes["data-slot"] = "problems-filter-clear-text";
            clearTrailing = clearBtn;
        }

        var filterInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Class = "wb-problems-filter-input",
            Value = filterText,
            Placeholder = owner.L("problems.filterPlaceholder"),
            ValueChanged = owner.SetProblemsFilterText,
            Trailing = clearTrailing,
            Rest = inputAttrs,
        };

        var filterWrap = new Div
        {
            Class = "wb-problems-filter-wrap",
            Style = "width:150px;min-width:90px;",
            OnKeyDown = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape && !string.IsNullOrEmpty(owner.ProblemsFilterTextState.Peek()))
                {
                    owner.SetProblemsFilterText("");
                    e.PreventDefault();
                    e.StopPropagation();
                }
            },
            Children = [with(capacity: 1), filterInput],
        };

        int infoAndHintCount = counts.Information + counts.Hints;

        NodeList severityButtons =
        [
            with(capacity: 3),
            BuildSeverityToggle(
                slot: "problems-filter-errors",
                label: owner.L("problems.filterErrors"),
                pillTitle: owner.L("problems.errors"),
                icon: ArcIcons.CircleX,
                severityClass: "wb-sev-error",
                count: counts.Errors,
                active: showErrors,
                onToggle: () => owner.SetProblemsSeverityFilter(errors: !owner.ProblemsShowErrorsState.Peek())),
            BuildSeverityToggle(
                slot: "problems-filter-warnings",
                label: owner.L("problems.filterWarnings"),
                pillTitle: owner.L("problems.warnings"),
                icon: ArcIcons.TriangleAlert,
                severityClass: "wb-sev-warning",
                count: counts.Warnings,
                active: showWarnings,
                onToggle: () => owner.SetProblemsSeverityFilter(warnings: !owner.ProblemsShowWarningsState.Peek())),
            BuildSeverityToggle(
                slot: "problems-filter-info",
                label: owner.L("problems.filterInfo"),
                pillTitle: owner.L("problems.info"),
                icon: ArcIcons.Info,
                severityClass: "wb-sev-info",
                count: infoAndHintCount,
                active: showInfo,
                onToggle: () =>
                {
                    bool nextInfo = !owner.ProblemsShowInformationState.Peek();
                    owner.SetProblemsSeverityFilter(information: nextInfo, hints: nextInfo);
                }),
        ];

        var activeFileBtn = Workbench.ActionButton(
            owner.L("problems.activeFile"),
            currentFileOnly ? "wb-problems-sev-btn wb-problems-toggle-active" : "wb-problems-sev-btn",
            () => owner.SetProblemsCurrentFileOnly(!owner.ProblemsCurrentFileOnlyState.Peek()),
            Workbench.Glyph(ArcIcons.FileCode, 12),
            new Text(owner.L("problems.activeFile")));
        activeFileBtn.Style = "white-space:nowrap;flex-shrink:0;";
        activeFileBtn.Attributes["data-slot"] = "problems-toggle-active-file";
        activeFileBtn.Attributes["data-active"] = currentFileOnly ? "true" : "false";
        activeFileBtn.Attributes["aria-pressed"] = currentFileOnly ? "true" : "false";

        // Preserve legacy problems-filter-current-file slot for backward compatibility with existing tests.
        var activeFileCompatWrap = new Div
        {
            Style = "display:inline-flex;align-items:center;flex-shrink:0;",
            Children = [with(capacity: 1), activeFileBtn],
        };
        activeFileCompatWrap.Attributes["data-slot"] = "problems-filter-current-file";
        activeFileCompatWrap.Attributes["data-active"] = currentFileOnly ? "true" : "false";
        activeFileCompatWrap.Attributes["aria-pressed"] = currentFileOnly ? "true" : "false";

        var viewModeLabel = flatView ? owner.L("problems.groupedView") : owner.L("problems.flatView");
        var viewModeBtn = Workbench.ActionButton(
            viewModeLabel,
            flatView ? "wb-tool wb-problems-toggle-active" : "wb-tool",
            owner.ToggleProblemsFlatView,
            Workbench.Glyph(flatView ? ArcIcons.Folder : ArcIcons.List, 14));
        viewModeBtn.Attributes["data-slot"] = "problems-toggle-view-mode";
        viewModeBtn.Attributes["data-view-mode"] = flatView ? "flat" : "tree";
        viewModeBtn.Attributes["data-active"] = flatView ? "true" : "false";
        viewModeBtn.Attributes["aria-pressed"] = flatView ? "true" : "false";

        NodeList toolbarChildren =
        [
            with(capacity: flatView ? 4 : 5),
            filterWrap,
            new Div { Class = "wb-problems-sev-group", Children = severityButtons },
            new Tooltip
            {
                Key = "problems-current-file",
                Content = owner.L("problems.activeFileTooltip"),
                Side = Side.Top,
                Children = [with(capacity: 1), activeFileCompatWrap],
            },
            new Tooltip
            {
                Key = "problems-view-mode",
                Content = viewModeLabel,
                Side = Side.Top,
                Children = [with(capacity: 1), viewModeBtn],
            },
        ];

        if (!flatView)
        {
            bool allCollapsed = owner.AreAllProblemFileGroupsCollapsed();
            var collapseLabel = allCollapsed ? owner.L("problems.expandAll") : owner.L("problems.collapseAll");
            var collapseAllBtn = Workbench.ActionButton(
                collapseLabel,
                allCollapsed ? "wb-tool wb-problems-toggle-active" : "wb-tool",
                owner.ToggleCollapseAllProblemFileGroups,
                Workbench.Glyph(ArcIcons.ChevronsDownUp, 14));
            collapseAllBtn.Attributes["data-slot"] = "problems-toggle-collapse-all";
            collapseAllBtn.Attributes["data-collapsed-all"] = allCollapsed ? "true" : "false";
            collapseAllBtn.Attributes["aria-pressed"] = allCollapsed ? "true" : "false";

            toolbarChildren.Add(new Tooltip
            {
                Key = "problems-collapse-all",
                Content = collapseLabel,
                Side = Side.Top,
                Children = [with(capacity: 1), collapseAllBtn],
            });
        }

        return new Div
        {
            Class = "wb-problems-toolbar",
            Children = toolbarChildren,
        };
    }

    private static Node BuildSeverityToggle(
        string slot,
        string label,
        string pillTitle,
        SvgDocument icon,
        string severityClass,
        int count,
        bool active,
        Action onToggle)
    {
        var iconWrap = new Div
        {
            Class = "wb-sev-icon " + severityClass,
            Children = [with(capacity: 1), Workbench.Glyph(icon, 12)],
        };
        var countText = ProblemsPanel.FormatNonNegativeInt(count);
        var button = Workbench.ActionButton(
            $"{label} ({pillTitle} {countText})",
            active ? "wb-problems-sev-btn wb-problems-sev-btn-active" : "wb-problems-sev-btn",
            onToggle,
            iconWrap,
            new Text($"{pillTitle} {countText}"));
        button.Style = "white-space:nowrap;flex-shrink:0;";
        button.Attributes["data-slot"] = slot;
        button.Attributes["data-active"] = active ? "true" : "false";
        button.Attributes["data-count"] = countText;
        button.Attributes["aria-pressed"] = active ? "true" : "false";
        return button;
    }
}

internal readonly record struct ProblemGroupRowData(
    WorkspaceDiagnosticFileGroup Group,
    bool IsCollapsed);

internal readonly record struct ProblemItemRowData(
    WorkspaceDiagnosticItem Item,
    int Ordinal,
    bool IsFlat);

/// <summary>
/// Zero-boxing C# 15 union representing a flattened visible row in <see cref="ProblemsPanel"/>.
/// </summary>
[Union]
internal readonly struct ProblemsVirtualRow : IUnion
{
    private const byte TagNone = 0;
    private const byte TagGroup = 1;
    private const byte TagItem = 2;

    private readonly byte tag;
    private readonly ProblemGroupRowData group;
    private readonly ProblemItemRowData item;

    public ProblemsVirtualRow(ProblemGroupRowData group)
    {
        tag = TagGroup;
        this.group = group;
        item = default;
    }

    public ProblemsVirtualRow(ProblemItemRowData item)
    {
        tag = TagItem;
        group = default;
        this.item = item;
    }

    public object? Value => tag switch
    {
        TagGroup => group,
        TagItem => item,
        _ => null,
    };

    public bool HasValue => tag != TagNone;

    public bool TryGetValue(out ProblemGroupRowData value)
    {
        value = group;
        return tag == TagGroup;
    }

    public bool TryGetValue(out ProblemItemRowData value)
    {
        value = item;
        return tag == TagItem;
    }

    public static implicit operator ProblemsVirtualRow(ProblemGroupRowData value) => new(value);
    public static implicit operator ProblemsVirtualRow(ProblemItemRowData value) => new(value);
}

internal sealed partial class ProblemsPanel(Workbench owner) : Component
{
    internal const int VirtualizationThreshold = 150;
    private const double VirtualRowHeightPx = 22.0;
    private const double DefaultViewportHeightPx = 360.0;
    private const int OverscanRows = 16;

    private static readonly string[] SmallNonNegativeIntStrings = CreateSmallIntStrings(513);

    private Workbench owner = owner;
    private readonly ScrollController scrollController = new();
    private readonly State<double> scrollTopPx = new(0.0);

    private void HandleScroll(ScrollEvent e)
    {
        double nextY = Math.Max(0.0, e.Offset.Y);
        double currentY = scrollTopPx.Peek();
        if (Math.Abs(nextY - currentY) >= VirtualRowHeightPx * 2.0 ||
            (nextY <= 1.0 && currentY > 1.0))
        {
            scrollTopPx.Value = nextY;
        }
    }

    private static string[] CreateSmallIntStrings(int length)
    {
        var values = new string[length];
        for (int i = 0; i < length; i++)
            values[i] = i.ToString(CultureInfo.InvariantCulture);
        return values;
    }

    internal static string FormatNonNegativeInt(int value) =>
        (uint)value < (uint)SmallNonNegativeIntStrings.Length
            ? SmallNonNegativeIntStrings[value]
            : value.ToString(CultureInfo.InvariantCulture);

    protected override bool CanAdoptProps(Component other) =>
        other is ProblemsPanel p && ReferenceEquals(owner, p.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((ProblemsPanel)other).owner;

    protected override Node Build()
    {
        // Subscribe to all reactive state affecting the rendered problems view.
        _ = owner.ProblemsStoreRevisionState.Value;
        _ = owner.ProblemsFilterTextState.Value;
        _ = owner.ProblemsShowErrorsState.Value;
        _ = owner.ProblemsShowWarningsState.Value;
        _ = owner.ProblemsShowInformationState.Value;
        _ = owner.ProblemsShowHintsState.Value;
        var currentFileOnly = owner.ProblemsCurrentFileOnlyState.Value;
        if (currentFileOnly)
            _ = owner.ActiveTabState.Value;

        var flatView = owner.ProblemsFlatViewState.Value;
        var collapsed = owner.CollapsedProblemFileGroupsState.Value;
        var selectedKey = owner.SelectedProblemItemKeyState.Value;
        var workspaceRoot = owner.WorkspaceFolderState.Value;
        var snapshot = owner.GetProblemsSnapshot();

        if (snapshot.TotalCounts.Total == 0)
        {
            var empty = new Div
            {
                Class = "wb-problems-empty",
                Children = [with(capacity: 1), new Text(owner.L("problems.noWorkspaceProblems"))],
            };
            empty.Attributes["data-slot"] = "problems-empty";
            return empty;
        }

        if (snapshot.FileGroups.Count == 0 || snapshot.FlatItems.Count == 0)
        {
            var clearBtn = Workbench.ActionButton(
                owner.L("problems.clearFilters"),
                "wb-problems-clear-btn",
                owner.ClearProblemsFilters,
                new Text(owner.L("problems.clearFilters")));
            clearBtn.Attributes["data-slot"] = "problems-clear-filters";

            var filteredEmpty = new Div
            {
                Class = "wb-problems-empty",
                Children =
                [
                    with(capacity: 2),
                    new Text(owner.L("problems.noFilteredProblems")),
                    clearBtn,
                ],
            };
            filteredEmpty.Attributes["data-slot"] = "problems-empty-filtered";
            return filteredEmpty;
        }

        List<ProblemsVirtualRow> flatRows;
        if (flatView)
        {
            int flatCount = snapshot.FlatItems.Count;
            flatRows = [with(capacity: flatCount)];
            for (int i = 0; i < flatCount; i++)
                flatRows.Add(new ProblemItemRowData(snapshot.FlatItems[i], i, IsFlat: true));
        }
        else
        {
            int visibleRowCount = CountVisibleGroupedRows(snapshot.FileGroups, collapsed);
            flatRows = [with(capacity: visibleRowCount)];
            fileGroupsLoop: for (int g = 0; g < snapshot.FileGroups.Count; g++)
            {
                var group = snapshot.FileGroups[g];
                bool isCollapsed = collapsed.Contains(group.CanonicalUriKey);
                flatRows.Add(new ProblemGroupRowData(group, isCollapsed));
                if (isCollapsed)
                    continue fileGroupsLoop;

                var groupItems = group.Items;
                for (int i = 0; i < groupItems.Count; i++)
                    flatRows.Add(new ProblemItemRowData(groupItems[i], i, IsFlat: false));
            }
        }

        int totalRows = flatRows.Count;
        bool virtualize = totalRows > VirtualizationThreshold;
        int firstIdx = 0;
        int lastIdx = totalRows;

        if (virtualize)
        {
            double scrollTop = scrollTopPx.Value;
            double viewportH = scrollController.ViewportSize.Height > 1.0
                ? scrollController.ViewportSize.Height
                : DefaultViewportHeightPx;
            int visibleCount = Math.Max(1, (int)Math.Ceiling(viewportH / VirtualRowHeightPx));
            firstIdx = Math.Clamp((int)Math.Floor(scrollTop / VirtualRowHeightPx) - OverscanRows, 0, Math.Max(0, totalRows - 1));
            lastIdx = Math.Min(totalRows, firstIdx + visibleCount + OverscanRows * 2);
        }

        int renderCapacity = (lastIdx - firstIdx) + (virtualize ? 2 : 0);
        NodeList rows = [with(capacity: Math.Max(1, renderCapacity))];

        if (virtualize && firstIdx > 0)
        {
            double topHeight = firstIdx * VirtualRowHeightPx;
            var topSpacer = new Div
            {
                Key = "problems-spacer-top",
                Style = string.Create(CultureInfo.InvariantCulture, $"height:{topHeight:0}px;flex-shrink:0;"),
            };
            topSpacer.Attributes["data-slot"] = "problems-spacer-top";
            rows.Add(topSpacer);
        }

        Dictionary<string, string>? fileDisplayCache = flatView && (lastIdx - firstIdx) > 1
            ? new Dictionary<string, string>(Math.Max(1, Math.Min(snapshot.FileGroups.Count, lastIdx - firstIdx)), StringComparer.Ordinal)
            : null;
        string? cachedRealWorkspaceRoot = null;

        for (int idx = firstIdx; idx < lastIdx; idx++)
        {
            var entry = flatRows[idx];
            switch (entry)
            {
                case ProblemGroupRowData groupRowData:
                {
                    var group = groupRowData.Group;
                    bool isCollapsed = groupRowData.IsCollapsed;
                    var (fileName, secondaryPath) = FormatFileGroupLabel(group.DocumentUri, workspaceRoot, ref cachedRealWorkspaceRoot);

                    NodeList groupChildren =
                    [
                        with(capacity: string.IsNullOrEmpty(secondaryPath) ? 4 : 5),
                        Workbench.Glyph(isCollapsed ? ArcIcons.ChevronRight : ArcIcons.ChevronDown, 14),
                        Workbench.FileIcon(fileName),
                        new Text(fileName) { Class = "wb-problem-file-name" },
                    ];
                    if (!string.IsNullOrEmpty(secondaryPath))
                    {
                        groupChildren.Add(new Text(secondaryPath) { Class = "wb-problem-file-path wb-truncate" });
                    }

                    var groupCountText = FormatNonNegativeInt(group.Items.Count);
                    var groupBadge = new Div
                    {
                        Class = "wb-problem-count-badge",
                        Children = [with(capacity: 1), new Text(groupCountText)],
                    };
                    groupBadge.Attributes["data-slot"] = "problem-group-count";
                    groupChildren.Add(groupBadge);

                    var uriKey = group.CanonicalUriKey;
                    var groupTitle = string.IsNullOrEmpty(secondaryPath) ? fileName : $"{fileName} ({secondaryPath})";
                    var groupRow = new Button
                    {
                        Key = "group:" + uriKey,
                        Class = "wb-button wb-problem-group",
                        OnClick = _ => owner.ToggleProblemsFileGroupCollapsed(uriKey),
                        Children = groupChildren,
                    };
                    groupRow.Attributes["type"] = "button";
                    groupRow.Attributes["title"] = groupTitle;
                    groupRow.Attributes["aria-label"] = owner.L("problems.fileGroupAria", fileName, groupCountText);
                    groupRow.Attributes["aria-expanded"] = isCollapsed ? "false" : "true";
                    groupRow.Attributes["data-slot"] = "problem-file-group";
                    groupRow.Attributes["data-uri-key"] = uriKey;
                    rows.Add(groupRow);
                    break;
                }
                case ProblemItemRowData itemRowData:
                {
                    var item = itemRowData.Item;
                    string fileDisplay;
                    if (itemRowData.IsFlat)
                    {
                        if (fileDisplayCache is not null)
                        {
                            ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(
                                fileDisplayCache,
                                item.CanonicalUriKey,
                                out bool exists);
                            if (!exists || cached is null)
                                cached = Workbench.FormatDiagnosticFileDisplay(item.DocumentUri, workspaceRoot);
                            fileDisplay = cached;
                        }
                        else
                        {
                            fileDisplay = Workbench.FormatDiagnosticFileDisplay(item.DocumentUri, workspaceRoot);
                        }
                    }
                    else
                    {
                        fileDisplay = item.DocumentUri.IsFile
                            ? (Path.GetFileName(item.DocumentUri.LocalPath) is { Length: > 0 } name ? name : item.DocumentUri.LocalPath)
                            : item.DocumentUri.ToString();
                    }

                    rows.Add(BuildProblemRow(item, itemRowData.Ordinal, fileDisplay, selectedKey, itemRowData.IsFlat));
                    break;
                }
                case null:
                    break;
            }
        }

        if (virtualize && lastIdx < totalRows)
        {
            double bottomHeight = (totalRows - lastIdx) * VirtualRowHeightPx;
            var bottomSpacer = new Div
            {
                Key = "problems-spacer-bottom",
                Style = string.Create(CultureInfo.InvariantCulture, $"height:{bottomHeight:0}px;flex-shrink:0;"),
            };
            bottomSpacer.Attributes["data-slot"] = "problems-spacer-bottom";
            rows.Add(bottomSpacer);
        }

        var list = new Div
        {
            Class = "wb-problems-list",
            Style = virtualize ? "flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;" : null,
            ScrollController = virtualize ? scrollController : null,
            OnScroll = virtualize ? HandleScroll : null,
            Children = rows,
        };
        list.Attributes["data-slot"] = "problems-list";
        list.Attributes["data-view-mode"] = flatView ? "flat" : "tree";
        list.Attributes["data-total-rows"] = FormatNonNegativeInt(totalRows);
        if (virtualize)
            list.Attributes["data-virtualized"] = "true";
        return list;
    }

    private Node BuildProblemRow(
        WorkspaceDiagnosticItem item,
        int ordinal,
        string fileDisplay,
        string? selectedKey,
        bool isFlat)
    {
        bool isSelected = MatchesProblemBaseKey(selectedKey, item);
        var uniqueKey = Workbench.BuildProblemItemKey(item, ordinal);

        var (severityIcon, severityClass) = GetSeverityVisual(item.Severity);
        var iconWrap = new Div
        {
            Class = "wb-sev-icon " + severityClass,
            Children = [with(capacity: 1), Workbench.Glyph(severityIcon, 14)],
        };

        var sourceAndCode = FormatSourceAndCode(item);
        var lineText = FormatNonNegativeInt(item.StartLineNumber);
        var colText = FormatNonNegativeInt(item.StartColumn);
        var locationText = isFlat
            ? $"{fileDisplay}:{lineText}:{colText}"
            : $"[Ln {lineText}, Col {colText}]";

        NodeList itemChildren =
        [
            with(capacity: string.IsNullOrEmpty(sourceAndCode) ? 3 : 4),
            iconWrap,
            new Text(item.Message) { Class = "wb-problem-message wb-truncate" },
        ];
        if (!string.IsNullOrEmpty(sourceAndCode))
        {
            itemChildren.Add(new Text(sourceAndCode) { Class = "wb-problem-source" });
        }
        itemChildren.Add(new Text(locationText) { Class = "wb-problem-location" });

        var capturedItem = item;
        var severityAttr = GetSeverityAttributeValue(item.Severity);

        var itemBtn = new Button
        {
            Key = "item:" + uniqueKey,
            Class = isSelected ? "wb-button wb-problem-item wb-problem-item-selected" : "wb-button wb-problem-item",
            Style = "flex:1;min-width:0;width:auto;height:22px;padding:0 6px 0 4px;",
            OnClick = _ => owner.TriggerNavigateToProblem(capturedItem),
            Children = itemChildren,
        };
        itemBtn.Attributes["type"] = "button";
        itemBtn.Attributes["title"] = BuildProblemTooltip(item, sourceAndCode, locationText);
        itemBtn.Attributes["aria-label"] = BuildProblemAriaLabel(item, fileDisplay, sourceAndCode, locationText);
        itemBtn.Attributes["data-slot"] = "problem-item";
        itemBtn.Attributes["data-severity"] = severityAttr;
        itemBtn.Attributes["data-uri-key"] = item.CanonicalUriKey;
        itemBtn.Attributes["data-line"] = lineText;
        itemBtn.Attributes["data-column"] = colText;

        var quickFixBtn = Workbench.ActionButton(
            owner.L("problems.quickFix"),
            "wb-tool",
            () => owner.TriggerQuickFixProblem(capturedItem),
            Workbench.Glyph(ArcIcons.Lightbulb, 12));
        quickFixBtn.Key = "qf:" + uniqueKey;
        quickFixBtn.Style = isFlat
            ? "width:20px;height:20px;min-width:20px;padding:0;margin-left:6px;justify-content:center;border-radius:3px;color:#cca700;flex-shrink:0;"
            : "width:20px;height:20px;min-width:20px;padding:0;margin-left:8px;justify-content:center;border-radius:3px;color:#cca700;flex-shrink:0;";
        quickFixBtn.Attributes["data-slot"] = "problem-row-quickfix";
        quickFixBtn.Attributes["data-uri-key"] = item.CanonicalUriKey;
        quickFixBtn.Attributes["data-line"] = lineText;
        quickFixBtn.Attributes["data-column"] = colText;

        var copyBtn = Workbench.ActionButton(
            owner.L("problems.copyMessage"),
            "wb-tool",
            () => owner.CopyProblemMessageOnUi(capturedItem),
            Workbench.Glyph(ArcIcons.Copy, 12));
        copyBtn.Key = "copy:" + uniqueKey;
        copyBtn.Style = "width:20px;height:20px;min-width:20px;padding:0;margin-right:8px;justify-content:center;border-radius:3px;color:#9d9d9d;flex-shrink:0;";
        copyBtn.Attributes["data-slot"] = "problem-row-copy";
        copyBtn.Attributes["data-uri-key"] = item.CanonicalUriKey;
        copyBtn.Attributes["data-line"] = lineText;
        copyBtn.Attributes["data-column"] = colText;

        var row = new Div
        {
            Key = "row:" + uniqueKey,
            Style = isSelected
                ? "display:flex;flex-direction:row;align-items:center;height:22px;width:100%;min-width:0;background:#37373d;"
                : "display:flex;flex-direction:row;align-items:center;height:22px;width:100%;min-width:0;",
            Children = [with(capacity: 3), quickFixBtn, itemBtn, copyBtn],
        };
        row.Attributes["data-slot"] = "problem-row";
        row.Attributes["data-view-mode"] = isFlat ? "flat" : "tree";
        row.Attributes["data-severity"] = severityAttr;
        row.Attributes["data-uri-key"] = item.CanonicalUriKey;
        row.Attributes["data-line"] = lineText;
        row.Attributes["data-column"] = colText;
        return row;
    }

    /// <summary>
    /// Single-pass, zero-LINQ diagnostic filtering, severity counting, active-file filtering, and
    /// file-group aggregation using <see cref="CollectionsMarshal.GetValueRefOrAddDefault"/> and
    /// span-based case-insensitive substring matching (zero <c>ToLowerInvariant</c> allocations).
    /// </summary>
    internal static WorkspaceDiagnosticSnapshot AggregateDiagnostics(
        IReadOnlyList<WorkspaceDiagnosticItem> diagnostics,
        WorkspaceDiagnosticFilter? filter = null,
        long revision = 0)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        int count = diagnostics.Count;
        if (count == 0)
        {
            return new WorkspaceDiagnosticSnapshot(
                Revision: revision,
                TotalCounts: WorkspaceDiagnosticCounts.Empty,
                FilteredCounts: WorkspaceDiagnosticCounts.Empty,
                FileGroups: [],
                FlatItems: []);
        }

        bool includeErrors = filter?.IncludeErrors ?? true;
        bool includeWarnings = filter?.IncludeWarnings ?? true;
        bool includeInfo = filter?.IncludeInformation ?? true;
        bool includeHints = filter?.IncludeHints ?? true;

        string? currentFileOnlyKey = filter?.CurrentFileOnlyUri is not null
            ? WorkspaceDiagnosticStore.NormalizeUriKey(filter.CurrentFileOnlyUri)
            : null;
        ReadOnlySpan<char> currentFileSpan = currentFileOnlyKey.AsSpan();
        ReadOnlySpan<char> querySpan = (filter?.SearchText).AsSpan().Trim();

        int estimatedGroups = currentFileOnlyKey is not null ? 1 : Math.Clamp(count / 4, 4, 128);
        var groupsByKey = new Dictionary<string, FileGroupAccumulator>(estimatedGroups, StringComparer.Ordinal);
        List<string> orderedKeys = [with(capacity: estimatedGroups)];

        int totalErrors = 0, totalWarnings = 0, totalInfo = 0, totalHints = 0;
        int filteredErrors = 0, filteredWarnings = 0, filteredInfo = 0, filteredHints = 0;
        int filteredTotal = 0;

        diagnosticsLoop: for (int i = 0; i < count; i++)
        {
            var item = diagnostics[i];
            switch (item.Severity)
            {
                case WorkspaceDiagnosticSeverity.Error:
                    totalErrors++;
                    if (!includeErrors) continue diagnosticsLoop;
                    break;
                case WorkspaceDiagnosticSeverity.Warning:
                    totalWarnings++;
                    if (!includeWarnings) continue diagnosticsLoop;
                    break;
                case WorkspaceDiagnosticSeverity.Information:
                    totalInfo++;
                    if (!includeInfo) continue diagnosticsLoop;
                    break;
                case WorkspaceDiagnosticSeverity.Hint:
                    totalHints++;
                    if (!includeHints) continue diagnosticsLoop;
                    break;
            }

            if (!currentFileSpan.IsEmpty &&
                !item.CanonicalUriKey.AsSpan().Equals(currentFileSpan, StringComparison.Ordinal))
            {
                continue;
            }

            if (!querySpan.IsEmpty && !MatchesSearchSpan(item, querySpan))
                continue;

            ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(
                groupsByKey,
                item.CanonicalUriKey,
                out bool exists);

            if (!exists)
            {
                bucket = new FileGroupAccumulator(item.DocumentUri, [with(capacity: 4)]);
                orderedKeys.Add(item.CanonicalUriKey);
            }

            bucket.Items.Add(item);
            filteredTotal++;

            switch (item.Severity)
            {
                case WorkspaceDiagnosticSeverity.Error:
                    bucket.Errors++;
                    filteredErrors++;
                    break;
                case WorkspaceDiagnosticSeverity.Warning:
                    bucket.Warnings++;
                    filteredWarnings++;
                    break;
                case WorkspaceDiagnosticSeverity.Information:
                    bucket.Information++;
                    filteredInfo++;
                    break;
                case WorkspaceDiagnosticSeverity.Hint:
                    bucket.Hints++;
                    filteredHints++;
                    break;
            }
        }

        var totalCounts = BuildCounts(totalErrors, totalWarnings, totalInfo, totalHints);
        if (filteredTotal == 0)
        {
            return new WorkspaceDiagnosticSnapshot(
                Revision: revision,
                TotalCounts: totalCounts,
                FilteredCounts: WorkspaceDiagnosticCounts.Empty,
                FileGroups: [],
                FlatItems: []);
        }

        if (orderedKeys.Count > 1)
            CollectionsMarshal.AsSpan(orderedKeys).Sort(StringComparer.Ordinal);

        var fileGroups = new WorkspaceDiagnosticFileGroup[orderedKeys.Count];
        List<WorkspaceDiagnosticItem> flatItems = [with(capacity: filteredTotal)];

        for (int g = 0; g < orderedKeys.Count; g++)
        {
            var uriKey = orderedKeys[g];
            ref var bucket = ref CollectionsMarshal.GetValueRefOrNullRef(groupsByKey, uriKey);
            var items = bucket.Items;
            if (items.Count > 1)
                CollectionsMarshal.AsSpan(items).Sort(DiagnosticItemComparer.Instance);

            var groupCounts = BuildCounts(bucket.Errors, bucket.Warnings, bucket.Information, bucket.Hints);
            fileGroups[g] = new WorkspaceDiagnosticFileGroup(bucket.DocumentUri, uriKey, items, groupCounts);
            flatItems.AddRange(items);
        }

        return new WorkspaceDiagnosticSnapshot(
            Revision: revision,
            TotalCounts: totalCounts,
            FilteredCounts: BuildCounts(filteredErrors, filteredWarnings, filteredInfo, filteredHints),
            FileGroups: fileGroups,
            FlatItems: flatItems);
    }

    internal static bool MatchesSearchSpan(WorkspaceDiagnosticItem item, ReadOnlySpan<char> querySpan)
    {
        if (querySpan.IsEmpty)
            return true;

        return item.Message.AsSpan().Contains(querySpan, StringComparison.OrdinalIgnoreCase)
            || (item.Source is not null && item.Source.AsSpan().Contains(querySpan, StringComparison.OrdinalIgnoreCase))
            || (item.Code is not null && item.Code.AsSpan().Contains(querySpan, StringComparison.OrdinalIgnoreCase))
            || item.ProviderId.AsSpan().Contains(querySpan, StringComparison.OrdinalIgnoreCase)
            || item.CanonicalUriKey.AsSpan().Contains(querySpan, StringComparison.OrdinalIgnoreCase);
    }

    internal static int CountVisibleGroupedRows(
        IReadOnlyList<WorkspaceDiagnosticFileGroup> fileGroups,
        IReadOnlySet<string> collapsedGroups)
    {
        int totalRows = 0;
        for (int g = 0; g < fileGroups.Count; g++)
        {
            var group = fileGroups[g];
            totalRows++;
            if (!collapsedGroups.Contains(group.CanonicalUriKey))
                totalRows += group.Items.Count;
        }
        return totalRows;
    }

    internal static string FormatSourceAndCode(WorkspaceDiagnosticItem item)
    {
        var source = item.Source.AsSpan().Trim();
        var code = item.Code.AsSpan().Trim();
        if (!source.IsEmpty && !code.IsEmpty)
            return $"{source}({code})";
        if (!source.IsEmpty)
            return source.Length == item.Source!.Length ? item.Source : source.ToString();
        if (!code.IsEmpty)
            return code.Length == item.Code!.Length ? item.Code : code.ToString();

        var provider = item.ProviderId.AsSpan().Trim();
        if (provider.IsEmpty)
            return string.Empty;
        return provider.Length == item.ProviderId.Length ? item.ProviderId : provider.ToString();
    }

    internal static string GetSeverityAttributeValue(WorkspaceDiagnosticSeverity severity) =>
        severity switch
        {
            WorkspaceDiagnosticSeverity.Error => "error",
            WorkspaceDiagnosticSeverity.Warning => "warning",
            WorkspaceDiagnosticSeverity.Information => "information",
            WorkspaceDiagnosticSeverity.Hint => "hint",
            _ => "hint",
        };

    private static WorkspaceDiagnosticCounts BuildCounts(int errors, int warnings, int info, int hints) =>
        errors == 0 && warnings == 0 && info == 0 && hints == 0
            ? WorkspaceDiagnosticCounts.Empty
            : new WorkspaceDiagnosticCounts(errors, warnings, info, hints);

    private static bool MatchesProblemBaseKey(string? selectedKey, WorkspaceDiagnosticItem item)
    {
        if (string.IsNullOrEmpty(selectedKey))
            return false;

        var span = selectedKey.AsSpan();
        if (!ConsumeExact(ref span, item.CanonicalUriKey) || !ConsumeChar(ref span, '|'))
            return false;
        if (!ConsumeExact(ref span, item.ProviderId) || !ConsumeChar(ref span, '|'))
            return false;
        if (!ConsumeInt(ref span, item.StartLineNumber) || !ConsumeChar(ref span, ':'))
            return false;
        if (!ConsumeInt(ref span, item.StartColumn) || !ConsumeChar(ref span, '-'))
            return false;
        if (!ConsumeInt(ref span, item.EndLineNumber) || !ConsumeChar(ref span, ':'))
            return false;
        if (!ConsumeInt(ref span, item.EndColumn) || !ConsumeChar(ref span, '|'))
            return false;
        if (!ConsumeInt(ref span, (int)item.Severity) || !ConsumeChar(ref span, '|'))
            return false;
        if (!ConsumeExact(ref span, item.Code) || !ConsumeChar(ref span, '|'))
            return false;
        return span.SequenceEqual(item.Message.AsSpan());
    }

    private static bool ConsumeExact(ref ReadOnlySpan<char> span, string? expected)
    {
        if (string.IsNullOrEmpty(expected))
            return true;
        var expectedSpan = expected.AsSpan();
        if (!span.StartsWith(expectedSpan, StringComparison.Ordinal))
            return false;
        span = span[expectedSpan.Length..];
        return true;
    }

    private static bool ConsumeChar(ref ReadOnlySpan<char> span, char ch)
    {
        if (span.IsEmpty || span[0] != ch)
            return false;
        span = span[1..];
        return true;
    }

    private static bool ConsumeInt(ref ReadOnlySpan<char> span, int expected)
    {
        Span<char> buf = stackalloc char[16];
        if (!expected.TryFormat(buf, out int written, provider: CultureInfo.InvariantCulture))
            return false;
        var expectedSpan = buf[..written];
        if (!span.StartsWith(expectedSpan, StringComparison.Ordinal))
            return false;
        span = span[written..];
        return true;
    }

    private static (SvgDocument Icon, string CssClass) GetSeverityVisual(WorkspaceDiagnosticSeverity severity) =>
        severity switch
        {
            WorkspaceDiagnosticSeverity.Error => (ArcIcons.CircleX, "wb-sev-error"),
            WorkspaceDiagnosticSeverity.Warning => (ArcIcons.TriangleAlert, "wb-sev-warning"),
            WorkspaceDiagnosticSeverity.Information => (ArcIcons.Info, "wb-sev-info"),
            _ => (ArcIcons.Lightbulb, "wb-sev-hint"),
        };

    private static (string FileName, string SecondaryPath) FormatFileGroupLabel(
        Uri documentUri,
        string workspaceRoot,
        ref string? cachedRealWorkspaceRoot)
    {
        if (!documentUri.IsFile)
            return (documentUri.ToString(), "");

        var localPath = documentUri.LocalPath;
        var fileName = Path.GetFileName(localPath);
        if (string.IsNullOrEmpty(fileName))
            fileName = localPath;

        var directory = Path.GetDirectoryName(localPath) ?? "";
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(directory))
            return (fileName, directory);

        var relDir = Path.GetRelativePath(workspaceRoot, directory);
        if (relDir == ".")
            return (fileName, "");

        if (relDir.StartsWith("..", StringComparison.Ordinal))
        {
            cachedRealWorkspaceRoot ??= LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
            var realDir = LanguageServerConfigParser.NormalizePathWithRealTarget(directory);
            var realRel = Path.GetRelativePath(cachedRealWorkspaceRoot, realDir);
            if (realRel == ".")
                return (fileName, "");
            if (!realRel.StartsWith("..", StringComparison.Ordinal))
                return (fileName, realRel);
            return (fileName, directory);
        }

        return (fileName, relDir);
    }

    private static string BuildProblemTooltip(WorkspaceDiagnosticItem item, string sourceAndCode, string locationText) =>
        string.IsNullOrEmpty(sourceAndCode)
            ? $"{item.Message} {locationText}"
            : $"{item.Message} ({sourceAndCode}) {locationText}";

    private string BuildProblemAriaLabel(
        WorkspaceDiagnosticItem item,
        string fileName,
        string sourceAndCode,
        string locationText)
    {
        var severityLabel = item.Severity switch
        {
            WorkspaceDiagnosticSeverity.Error => owner.L("problems.errors"),
            WorkspaceDiagnosticSeverity.Warning => owner.L("problems.warnings"),
            WorkspaceDiagnosticSeverity.Information => owner.L("problems.info"),
            _ => owner.L("problems.hint"),
        };
        return string.IsNullOrEmpty(sourceAndCode)
            ? $"{severityLabel}: {item.Message} {fileName} {locationText}"
            : $"{severityLabel}: {item.Message} {sourceAndCode} {fileName} {locationText}";
    }

    private struct FileGroupAccumulator(Uri documentUri, List<WorkspaceDiagnosticItem> items)
    {
        public Uri DocumentUri = documentUri;
        public List<WorkspaceDiagnosticItem> Items = items;
        public int Errors;
        public int Warnings;
        public int Information;
        public int Hints;
    }

    private sealed class DiagnosticItemComparer : IComparer<WorkspaceDiagnosticItem>
    {
        public static readonly DiagnosticItemComparer Instance = new();

        public int Compare(WorkspaceDiagnosticItem? a, WorkspaceDiagnosticItem? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return -1;
            if (b is null) return 1;

            int cmp = a.StartLineNumber.CompareTo(b.StartLineNumber);
            if (cmp != 0) return cmp;

            cmp = a.StartColumn.CompareTo(b.StartColumn);
            if (cmp != 0) return cmp;

            cmp = ((int)a.Severity).CompareTo((int)b.Severity);
            if (cmp != 0) return cmp;

            cmp = StringComparer.Ordinal.Compare(a.Message, b.Message);
            if (cmp != 0) return cmp;

            cmp = a.EndLineNumber.CompareTo(b.EndLineNumber);
            if (cmp != 0) return cmp;

            cmp = a.EndColumn.CompareTo(b.EndColumn);
            if (cmp != 0) return cmp;

            cmp = StringComparer.Ordinal.Compare(a.Source, b.Source);
            if (cmp != 0) return cmp;

            cmp = StringComparer.Ordinal.Compare(a.Code, b.Code);
            if (cmp != 0) return cmp;

            return StringComparer.Ordinal.Compare(a.ProviderId, b.ProviderId);
        }
    }
}
