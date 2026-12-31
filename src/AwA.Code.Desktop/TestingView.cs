using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Testing;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Wave 29 Track 29B VS Code-class Testing Explorer sidebar component rendering the unified
/// native + extension test tree, live summary counts, text/status filters, Restricted Mode
/// trust banner, inline run/go-to-source row actions, and clickable failure stack-frame panel.
/// Theme-aware across all 9 built-in Dark, Light, and High Contrast workbench themes.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
internal sealed partial class TestingSidebarHeaderActions(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is TestingSidebarHeaderActions h && ReferenceEquals(owner, h.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((TestingSidebarHeaderActions)other).owner;

    protected override Node Build()
    {
        var isDiscovering = owner.TestingDiscoveringState.Value;
        var isRunning = owner.TestingRunningState.Value;
        var isExplicitMultiSelect = owner.TestingMultiSelectModeState.Value;
        _ = owner.TestingSelectionRevisionState.Value;
        var selectedCount = owner.SelectedTestNodeCount;
        var isMultiSelectActive = isExplicitMultiSelect || selectedCount > 0;
        _ = owner.AppearanceRevisionState.Value;

        var themeDescriptor = BuiltInColorThemeCatalog.ResolveDescriptor(owner.ResolvedActiveColorThemeIdOnUi);
        var palette = TestingView.ResolvePalette(themeDescriptor);
        return TestingView.BuildActionCluster(owner, isDiscovering, isRunning, selectedCount, isMultiSelectActive, palette);
    }
}

internal sealed partial class TestingView(Workbench owner, bool includeToolbarActions = true) : Component
{
    internal readonly record struct TestingThemePalette(
        string SurfaceBg,
        string SubSurfaceBg,
        string BorderColor,
        string Foreground,
        string MutedForeground,
        string BrightForeground,
        string Accent,
        string SelectedBg,
        string SelectedBorder,
        string PassedColor,
        string FailedColor,
        string SkippedColor,
        string RunningColor,
        string IdleColor,
        string PillBg,
        string PillActiveBg,
        string PillActiveFg,
        string BannerBg,
        string BannerBorder,
        string FailurePanelBg,
        string FailureBorder,
        string CheckboxBg,
        string CheckboxBorder,
        string CheckboxHoverBorder,
        string CheckboxCheckedBg,
        string CheckboxCheckedFg,
        bool IsLight,
        bool IsHighContrast);

    private Workbench owner = owner;
    private bool includeToolbarActions = includeToolbarActions;

    protected override bool CanAdoptProps(Component other) =>
        other is TestingView tv && ReferenceEquals(owner, tv.owner);

    protected override void AdoptProps(Component other)
    {
        var tv = (TestingView)other;
        owner = tv.owner;
        includeToolbarActions = tv.includeToolbarActions;
    }

    protected override Node Build()
    {
        // Subscribe to all reactive state affecting the Testing Explorer.
        _ = owner.NativeTestSnapshotState.Value;
        _ = owner.ExtensionTestingRevisionState.Value;
        _ = owner.RegisteredExtensionTestControllersState.Value;
        var isDiscovering = owner.TestingDiscoveringState.Value;
        var isRunning = owner.TestingRunningState.Value;
        var filterText = owner.TestingFilterTextState.Value;
        var statusFilter = owner.TestingStatusFilterState.Value;
        var selectedNodeId = owner.SelectedTestNodeIdState.Value;
        var isExplicitMultiSelect = owner.TestingMultiSelectModeState.Value;
        _ = owner.TestingSelectionRevisionState.Value;
        var selectedCount = owner.SelectedTestNodeCount;
        var isMultiSelectActive = isExplicitMultiSelect || selectedCount > 0;
        _ = owner.TestingExpandedRevisionState.Value;
        var statusMessage = owner.TestingStatusMessageState.Value;
        _ = owner.AppearanceRevisionState.Value;
        _ = owner.WorkspaceTrustRevisionState.Value;
        _ = owner.WorkspaceFolderState.Value;

        var themeDescriptor = BuiltInColorThemeCatalog.ResolveDescriptor(owner.ResolvedActiveColorThemeIdOnUi);
        var palette = ResolvePalette(themeDescriptor);
        var snapshot = owner.GetUnifiedTestSnapshotOnUi();
        var summary = snapshot.Summary;
        var isTrusted = owner.IsWorkspaceTrusted;

        var trimmedQuery = filterText.Trim();
        var hasActiveFilter = trimmedQuery.Length > 0 || !string.Equals(statusFilter, "all", StringComparison.Ordinal);
        var filteredRoots = FilterNodes(snapshot.Roots, trimmedQuery, statusFilter, ancestorTextMatched: false);

        var rootChildren = new NodeList(8);
        if (includeToolbarActions)
        {
            rootChildren.Add(BuildToolbar(summary, isDiscovering, isRunning, selectedCount, isMultiSelectActive, palette));
        }

        if (isDiscovering || isRunning)
            rootChildren.Add(WorkbenchMotion.BuildProgressBar("testing-progress", active: true));

        rootChildren.Add(BuildFilterRow(filterText, statusFilter, palette));

        if (!includeToolbarActions)
        {
            rootChildren.Add(BuildCompactSummaryRow(summary, palette));
        }

        if (!isTrusted)
            rootChildren.Add(BuildRestrictedModeBanner(palette));

        if (!string.IsNullOrWhiteSpace(statusMessage))
            rootChildren.Add(BuildStatusMessageBar(statusMessage, palette));

        rootChildren.Add(BuildTreeSection(snapshot, filteredRoots, selectedNodeId, hasActiveFilter, isMultiSelectActive, palette));

        if (ResolveFailureDetailNode(snapshot.Roots, filteredRoots, selectedNodeId) is { } detailNode)
            rootChildren.Add(BuildFailureDetailPanel(detailNode, palette));

        var root = new Div
        {
            Key = "testing-view-root",
            Class = "wb-testing-view",
            Style = $"display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;height:100%;overflow:hidden;background:{palette.SurfaceBg};color:{palette.Foreground};--wb-testing-checkbox-bg:{palette.CheckboxBg};--wb-testing-checkbox-border:{palette.CheckboxBorder};--wb-testing-checkbox-hover-border:{palette.CheckboxHoverBorder};--wb-testing-checkbox-checked-bg:{palette.CheckboxCheckedBg};",
            Children = rootChildren,
        };
        root.Attributes["data-slot"] = "testing-view";
        root.Attributes["data-theme-id"] = themeDescriptor.Id;
        root.Attributes["data-testing-running"] = isRunning ? "true" : "false";
        root.Attributes["data-testing-discovering"] = isDiscovering ? "true" : "false";
        root.Attributes["data-multi-select"] = isMultiSelectActive ? "true" : "false";
        root.Attributes["data-checkbox-border"] = palette.CheckboxBorder;
        return root;
    }

    // ---- Toolbar & Summary Row ----

    internal static Node BuildActionCluster(
        Workbench owner,
        bool isDiscovering,
        bool isRunning,
        int selectedCount,
        bool isMultiSelectActive,
        TestingThemePalette palette)
    {
        var refreshIcon = Workbench.Glyph(isDiscovering ? ArcIcons.LoaderCircle : ArcIcons.RefreshCw, 14, spin: isDiscovering);
        var refreshBtn = Workbench.ActionButton(
            owner.L("testing.toolbar.refresh"),
            "wb-tool wb-testing-action",
            owner.TriggerRefreshWorkspaceTestsFromUi,
            refreshIcon);
        refreshBtn.Attributes["data-slot"] = "testing-refresh-btn";

        var runAllIcon = Workbench.Glyph(ArcIcons.Play, 14);
        runAllIcon.Style = $"width:14px;height:14px;flex-shrink:0;pointer-events:none;color:{palette.PassedColor};";
        var runAllBtn = Workbench.ActionButton(
            owner.L("testing.toolbar.runAll"),
            "wb-tool wb-testing-action",
            owner.TriggerRunAllWorkspaceTestsFromUi,
            runAllIcon);
        runAllBtn.Attributes["data-slot"] = "testing-run-all-btn";

        var runFailedIcon = Workbench.Glyph(ArcIcons.RotateCcw, 14);
        runFailedIcon.Style = $"width:14px;height:14px;flex-shrink:0;pointer-events:none;color:{palette.FailedColor};";
        var runFailedBtn = Workbench.ActionButton(
            owner.L("testing.toolbar.runFailed"),
            "wb-tool wb-testing-action",
            owner.TriggerRunFailedWorkspaceTestsFromUi,
            runFailedIcon);
        runFailedBtn.Attributes["data-slot"] = "testing-run-failed-btn";

        var multiSelectLabel = isMultiSelectActive
            ? owner.L("testing.toolbar.exitMultiSelect")
            : owner.L("testing.toolbar.multiSelect");
        var multiSelectIcon = Workbench.Glyph(ArcIcons.ListChecks, 14);
        multiSelectIcon.Style = $"width:14px;height:14px;flex-shrink:0;pointer-events:none;color:{(isMultiSelectActive ? palette.Accent : palette.MutedForeground)};";
        var multiSelectBtn = Workbench.ActionButton(
            multiSelectLabel,
            isMultiSelectActive ? "wb-tool wb-tool-active wb-testing-action" : "wb-tool wb-testing-action",
            owner.ToggleTestingMultiSelectModeOnUi,
            multiSelectIcon);
        multiSelectBtn.Attributes["data-slot"] = "testing-multiselect-toggle-btn";
        multiSelectBtn.Attributes["data-active"] = isMultiSelectActive ? "true" : "false";
        multiSelectBtn.Attributes["aria-pressed"] = isMultiSelectActive ? "true" : "false";

        NodeList actions =
        [
            with(capacity: isRunning ? 6 : 5),
            new Tooltip { Key = "testing-tip-refresh", Content = owner.L("testing.toolbar.refresh"), Side = Side.Bottom, Children = [refreshBtn] },
            new Tooltip { Key = "testing-tip-run-all", Content = owner.L("testing.toolbar.runAll"), Side = Side.Bottom, Children = [runAllBtn] },
            new Tooltip { Key = "testing-tip-run-failed", Content = owner.L("testing.toolbar.runFailed"), Side = Side.Bottom, Children = [runFailedBtn] },
            new Tooltip { Key = "testing-tip-multiselect", Content = multiSelectLabel, Side = Side.Bottom, Children = [multiSelectBtn] },
        ];

        if (selectedCount > 0)
        {
            var runSelectedLabel = selectedCount > 1
                ? owner.L("testing.toolbar.runSelectedCount", selectedCount)
                : owner.L("testing.toolbar.runSelected");
            var runSelectedIcon = Workbench.Glyph(ArcIcons.Play, 12);
            runSelectedIcon.Style = $"width:12px;height:12px;flex-shrink:0;pointer-events:none;color:{palette.Accent};";
            var runSelectedBtn = Workbench.ActionButton(
                runSelectedLabel,
                "wb-tool wb-testing-action",
                owner.TriggerRunSelectedWorkspaceTestsFromUi,
                runSelectedIcon,
                new Text(selectedCount.ToString(CultureInfo.InvariantCulture))
                {
                    Style = $"font-size:10px;font-weight:600;color:{palette.Accent};font-variant-numeric:tabular-nums;",
                });
            runSelectedBtn.Style = "height:22px;padding:0 5px;gap:3px;border-radius:3px;";
            runSelectedBtn.Attributes["data-slot"] = "testing-run-selected-btn";
            runSelectedBtn.Attributes["data-selected-count"] = selectedCount.ToString(CultureInfo.InvariantCulture);
            actions.Add(new Tooltip { Key = "testing-tip-run-selected", Content = runSelectedLabel, Side = Side.Bottom, Children = [runSelectedBtn] });
        }

        if (isRunning)
        {
            var stopIcon = Workbench.Glyph(ArcIcons.Square, 13);
            stopIcon.Style = $"width:13px;height:13px;flex-shrink:0;pointer-events:none;color:{palette.FailedColor};";
            var stopBtn = Workbench.ActionButton(
                owner.L("testing.toolbar.stop"),
                "wb-tool wb-testing-action",
                owner.CancelWorkspaceTestRunOnUi,
                stopIcon);
            stopBtn.Attributes["data-slot"] = "testing-stop-btn";
            actions.Add(new Tooltip { Key = "testing-tip-stop", Content = owner.L("testing.toolbar.stop"), Side = Side.Bottom, Children = [stopBtn] });
        }

        var actionCluster = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
            Children = actions,
        };
        actionCluster.Attributes["data-slot"] = "testing-heading-actions";
        return actionCluster;
    }

    private Node BuildSummaryBar(WorkspaceTestRunSummary summary, TestingThemePalette palette)
    {
        var passedStr = FormatCount(summary.Passed);
        var failedStr = FormatCount(summary.Failed);
        var skippedStr = FormatCount(summary.Skipped);
        var totalStr = FormatCount(summary.Total);

        var summaryBar = new Div
        {
            Class = "wb-testing-summary",
            Style = "display:flex;flex-direction:row;align-items:center;flex-wrap:wrap;gap:4px;min-width:0;",
            Children =
            [
                with(capacity: 4),
                BuildSummaryPill(owner.L("testing.summary.passed", passedStr), summary.Passed > 0 ? palette.PassedColor : palette.MutedForeground, palette, "testing-summary-passed"),
                BuildSummaryPill(owner.L("testing.summary.failed", failedStr), summary.Failed > 0 ? palette.FailedColor : palette.MutedForeground, palette, "testing-summary-failed"),
                BuildSummaryPill(owner.L("testing.summary.skipped", skippedStr), summary.Skipped > 0 ? palette.SkippedColor : palette.MutedForeground, palette, "testing-summary-skipped"),
                BuildSummaryPill(owner.L("testing.summary.total", totalStr), palette.MutedForeground, palette, "testing-summary-total"),
            ],
        };
        summaryBar.Attributes["data-slot"] = "testing-summary";
        summaryBar.Attributes["data-total"] = totalStr;
        summaryBar.Attributes["data-passed"] = passedStr;
        summaryBar.Attributes["data-failed"] = failedStr;
        summaryBar.Attributes["data-skipped"] = skippedStr;
        summaryBar.Attributes["data-running"] = FormatCount(summary.Running);
        return summaryBar;
    }

    private Node BuildCompactSummaryRow(WorkspaceTestRunSummary summary, TestingThemePalette palette)
    {
        var row = new Div
        {
            Class = "wb-testing-toolbar",
            Style = $"display:flex;flex-direction:row;align-items:center;padding:4px 8px;flex-shrink:0;border-bottom:1px solid {palette.BorderColor};",
            Children = [with(capacity: 1), BuildSummaryBar(summary, palette)],
        };
        row.Attributes["data-slot"] = "testing-toolbar";
        return row;
    }

    private Node BuildToolbar(
        WorkspaceTestRunSummary summary,
        bool isDiscovering,
        bool isRunning,
        int selectedCount,
        bool isMultiSelectActive,
        TestingThemePalette palette)
    {
        var actionCluster = BuildActionCluster(owner, isDiscovering, isRunning, selectedCount, isMultiSelectActive, palette);
        var summaryBar = BuildSummaryBar(summary, palette);

        var toolbar = new Div
        {
            Class = "wb-testing-toolbar",
            Style = $"display:flex;flex-direction:column;gap:5px;padding:6px 8px;flex-shrink:0;border-bottom:1px solid {palette.BorderColor};",
            Children =
            [
                with(capacity: 2),
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;",
                    Children =
                    [
                        with(capacity: 2),
                        actionCluster,
                        new Div { Class = "wb-fill" },
                    ],
                },
                summaryBar,
            ],
        };
        toolbar.Attributes["data-slot"] = "testing-toolbar";
        return toolbar;
    }

    private static Node BuildSummaryPill(string text, string color, TestingThemePalette palette, string slot)
    {
        var border = palette.IsHighContrast ? $"border:1px solid {palette.BorderColor};" : string.Empty;
        var pill = new Text(text)
        {
            Style = $"font-size:11px;line-height:16px;padding:0 5px;border-radius:4px;background:{palette.PillBg};color:{color};font-variant-numeric:tabular-nums;white-space:nowrap;{border}",
        };
        pill.Attributes["data-slot"] = slot;
        return pill;
    }

    // ---- Search & Status Filter Row ----

    private Node BuildFilterRow(string filterText, string statusFilter, TestingThemePalette palette)
    {
        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "testing-filter-input",
            ["aria-label"] = owner.L("testing.filter.aria"),
        };

        Node? clearTrailing = null;
        if (!string.IsNullOrEmpty(filterText))
        {
            var clearBtn = Workbench.ActionButton(
                owner.L("testing.filter.clearInput"),
                "wb-problems-input-clear",
                () => owner.SetTestingFilterTextOnUi(string.Empty),
                Workbench.Glyph(ArcIcons.X, 12));
            clearBtn.Attributes["data-slot"] = "testing-filter-clear";
            clearTrailing = clearBtn;
        }

        var filterInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Class = "wb-testing-filter-input",
            Value = filterText,
            Placeholder = owner.L("testing.filter.placeholder"),
            ValueChanged = owner.SetTestingFilterTextOnUi,
            Trailing = clearTrailing,
            Rest = inputAttrs,
        };

        var inputWrap = new Div
        {
            Style = "width:100%;min-width:0;",
            OnKeyDown = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape && !string.IsNullOrEmpty(owner.TestingFilterTextState.Peek()))
                {
                    owner.SetTestingFilterTextOnUi(string.Empty);
                    e.PreventDefault();
                    e.StopPropagation();
                }
            },
            Children = [with(capacity: 1), filterInput],
        };

        var pillsRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;",
            Children =
            [
                with(capacity: 3),
                BuildStatusFilterPill(owner.L("testing.filter.all"), "all", "testing-filter-all", string.Equals(statusFilter, "all", StringComparison.Ordinal), palette),
                BuildStatusFilterPill(owner.L("testing.filter.failed"), "failed", "testing-filter-failed", string.Equals(statusFilter, "failed", StringComparison.Ordinal), palette),
                BuildStatusFilterPill(owner.L("testing.filter.passed"), "passed", "testing-filter-passed", string.Equals(statusFilter, "passed", StringComparison.Ordinal), palette),
            ],
        };

        var filterRow = new Div
        {
            Class = "wb-testing-filter-row",
            Style = $"display:flex;flex-direction:column;gap:5px;padding:6px 8px;flex-shrink:0;border-bottom:1px solid {palette.BorderColor};",
            Children = [with(capacity: 2), inputWrap, pillsRow],
        };
        filterRow.Attributes["data-slot"] = "testing-filter-row";
        return filterRow;
    }

    private Node BuildStatusFilterPill(
        string label,
        string filterValue,
        string slot,
        bool isActive,
        TestingThemePalette palette)
    {
        var bg = isActive ? palette.PillActiveBg : palette.PillBg;
        var fg = isActive ? palette.PillActiveFg : palette.MutedForeground;
        var borderColor = isActive
            ? palette.Accent
            : (palette.IsHighContrast ? palette.BorderColor : "transparent");

        var btn = Workbench.ActionButton(
            owner.L("testing.filter.byStatus", label),
            isActive ? "wb-testing-filter-pill wb-testing-filter-pill-active" : "wb-testing-filter-pill",
            () => owner.SetTestingStatusFilterOnUi(filterValue),
            new Text(label));
        btn.Style = $"height:20px;padding:0 8px;border-radius:4px;font-size:11px;font-weight:{(isActive ? "600" : "400")};background:{bg};color:{fg};border:1px solid {borderColor};justify-content:center;";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["data-active"] = isActive ? "true" : "false";
        btn.Attributes["aria-pressed"] = isActive ? "true" : "false";
        return btn;
    }

    // ---- Restricted Mode Inline Banner & Status Bar ----

    private Node BuildRestrictedModeBanner(TestingThemePalette palette)
    {
        var shieldIcon = Workbench.Glyph(ArcIcons.Shield, 14);
        shieldIcon.Style = $"width:14px;height:14px;flex-shrink:0;pointer-events:none;color:{palette.SkippedColor};";

        var trustBtn = Workbench.ActionButton(
            owner.L("testing.restricted.trustWorkspace"),
            "wb-testing-trust-btn",
            () => owner.OpenWorkspaceTrustPromptOnUi(actionReason: owner.L("testing.restricted.reason")),
            new Text(owner.L("testing.restricted.trustWorkspace")));
        trustBtn.Style = $"height:22px;padding:0 8px;border-radius:4px;font-size:11px;font-weight:600;background:{palette.Accent};color:#ffffff;justify-content:center;flex-shrink:0;";
        trustBtn.Attributes["data-slot"] = "testing-trust-workspace-btn";

        var banner = new Div
        {
            Class = "wb-testing-restricted-banner",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 8px;margin:6px 8px 0 8px;border-radius:5px;background:{palette.BannerBg};border:1px solid {palette.BannerBorder};flex-shrink:0;",
            Children =
            [
                with(capacity: 3),
                shieldIcon,
                new Text(owner.L("testing.restricted.cannotRun")) { Class = "wb-truncate", Style = $"flex:1;font-size:11px;color:{palette.Foreground};" },
                trustBtn,
            ],
        };
        banner.Attributes["data-slot"] = "testing-restricted-banner";
        banner.Attributes["role"] = "region";
        banner.Attributes["aria-label"] = owner.L("testing.restricted.aria");
        return banner;
    }

    private static Node BuildStatusMessageBar(string message, TestingThemePalette palette)
    {
        var bar = new Div
        {
            Class = "wb-testing-status-message",
            Style = $"padding:4px 10px;font-size:11px;color:{palette.MutedForeground};border-bottom:1px solid {palette.BorderColor};flex-shrink:0;",
            Children = [with(capacity: 1), new Text(message) { Class = "wb-truncate" }],
        };
        bar.Attributes["data-slot"] = "testing-status-message";
        bar.Attributes["title"] = message;
        return bar;
    }

    // ---- Recursive Collapsible Tree Section ----

    private Node BuildTreeSection(
        WorkspaceTestSnapshot snapshot,
        IReadOnlyList<WorkspaceTestNode> filteredRoots,
        string? selectedNodeId,
        bool hasActiveFilter,
        bool isMultiSelectActive,
        TestingThemePalette palette)
    {
        if (snapshot.Roots.Count == 0 && snapshot.Summary.Total == 0)
        {
            var emptyIcon = Workbench.Glyph(ArcIcons.ListChecks, 24);
            emptyIcon.Style = $"width:24px;height:24px;flex-shrink:0;pointer-events:none;color:{palette.MutedForeground};opacity:0.75;";

            var rescanBtn = Workbench.ActionButton(
                owner.L("testing.empty.rescan"),
                "wb-testing-rescan-btn",
                owner.TriggerRefreshWorkspaceTestsFromUi,
                Workbench.Glyph(ArcIcons.RefreshCw, 12),
                new Text(owner.L("testing.empty.rescan")));
            rescanBtn.Style = $"height:26px;padding:0 12px;border-radius:4px;font-size:12px;font-weight:500;background:{palette.Accent};color:#ffffff;justify-content:center;gap:5px;";
            rescanBtn.Attributes["data-slot"] = "testing-empty-rescan-btn";

            var emptyState = new Div
            {
                Class = "wb-testing-empty",
                Style = $"flex:1;min-height:0;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:10px;padding:20px 14px;text-align:center;color:{palette.MutedForeground};",
                Children =
                [
                    with(capacity: 3),
                    emptyIcon,
                    new Text(owner.L("testing.empty.message"))
                    {
                        Style = "font-size:12px;line-height:1.5;",
                    },
                    rescanBtn,
                ],
            };
            emptyState.Attributes["data-slot"] = "testing-empty-state";

            var emptyTree = new Div
            {
                Class = "wb-testing-tree",
                Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow-y:auto;overflow-x:hidden;",
                Children = [with(capacity: 1), emptyState],
            };
            emptyTree.Attributes["data-slot"] = "testing-tree";
            return emptyTree;
        }

        if (filteredRoots.Count == 0)
        {
            var clearFilterBtn = Workbench.ActionButton(
                owner.L("testing.filtered.clear"),
                "wb-testing-clear-filter-btn",
                () =>
                {
                    owner.SetTestingFilterTextOnUi(string.Empty);
                    owner.SetTestingStatusFilterOnUi("all");
                },
                new Text(owner.L("testing.filtered.clear")));
            clearFilterBtn.Style = $"height:24px;padding:0 10px;border-radius:4px;font-size:11px;background:{palette.PillBg};color:{palette.Foreground};border:1px solid {palette.BorderColor};justify-content:center;";
            clearFilterBtn.Attributes["data-slot"] = "testing-clear-filter-btn";

            var filteredEmpty = new Div
            {
                Class = "wb-testing-empty",
                Style = $"flex:1;min-height:0;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;padding:18px 12px;text-align:center;color:{palette.MutedForeground};",
                Children =
                [
                    with(capacity: 2),
                    new Text(owner.L("testing.filtered.empty")) { Style = "font-size:12px;" },
                    clearFilterBtn,
                ],
            };
            filteredEmpty.Attributes["data-slot"] = "testing-filtered-empty";

            var emptyFilteredTree = new Div
            {
                Class = "wb-testing-tree",
                Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow-y:auto;overflow-x:hidden;",
                Children = [with(capacity: 1), filteredEmpty],
            };
            emptyFilteredTree.Attributes["data-slot"] = "testing-tree";
            return emptyFilteredTree;
        }

        var visibleOrderedIds = new List<string>(32);
        CollectVisibleNodeIds(filteredRoots, hasActiveFilter, visibleOrderedIds);

        var rows = new NodeList(32);
        AppendTreeRows(rows, filteredRoots, depth: 0, selectedNodeId, hasActiveFilter, isMultiSelectActive, visibleOrderedIds, palette);

        var tree = new Div
        {
            Class = isMultiSelectActive ? "wb-testing-tree wb-testing-tree-multiselect" : "wb-testing-tree",
            Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow-y:auto;overflow-x:hidden;padding:3px 0;",
            Children = rows,
        };
        tree.Attributes["data-slot"] = "testing-tree";
        tree.Attributes["role"] = "tree";
        tree.Attributes["aria-label"] = owner.L("testing.tree.aria");
        tree.Attributes["data-multi-select"] = isMultiSelectActive ? "true" : "false";
        return tree;
    }

    private void CollectVisibleNodeIds(
        IReadOnlyList<WorkspaceTestNode> nodes,
        bool hasActiveFilter,
        List<string> destination)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            destination.Add(node.Id);
            bool isCollapsed = node.IsContainer && !hasActiveFilter && owner.IsTestingNodeCollapsedOnUi(node.Id);
            if (node.IsContainer && !isCollapsed && node.Children.Count > 0)
                CollectVisibleNodeIds(node.Children, hasActiveFilter, destination);
        }
    }

    private void AppendTreeRows(
        NodeList target,
        IReadOnlyList<WorkspaceTestNode> nodes,
        int depth,
        string? selectedNodeId,
        bool hasActiveFilter,
        bool isMultiSelectActive,
        IReadOnlyList<string> visibleOrderedIds,
        TestingThemePalette palette)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            bool isCollapsed = node.IsContainer && !hasActiveFilter && owner.IsTestingNodeCollapsedOnUi(node.Id);
            target.Add(BuildTreeRow(node, depth, isCollapsed, selectedNodeId, isMultiSelectActive, visibleOrderedIds, palette));

            if (node.IsContainer && !isCollapsed && node.Children.Count > 0)
            {
                AppendTreeRows(target, node.Children, depth + 1, selectedNodeId, hasActiveFilter, isMultiSelectActive, visibleOrderedIds, palette);
            }
        }
    }

    private Node BuildTreeRow(
        WorkspaceTestNode node,
        int depth,
        bool isCollapsed,
        string? selectedNodeId,
        bool isMultiSelectActive,
        IReadOnlyList<string> visibleOrderedIds,
        TestingThemePalette palette)
    {
        var capturedId = node.Id;
        var capturedFilePath = node.FilePath;
        var capturedLine = Math.Max(1, node.LineNumber);
        var isContainer = node.IsContainer;
        bool isChecked = owner.IsTestingNodeSelectedOnUi(node.Id);
        bool isFocused = string.Equals(selectedNodeId, node.Id, StringComparison.Ordinal);
        bool isSelected = isChecked || isFocused;

        var checkBoxBorder = isChecked ? palette.CheckboxCheckedBg : palette.CheckboxBorder;
        var checkBoxClass = isMultiSelectActive
            ? (isChecked
                ? "wb-button wb-testing-node-checkbox wb-testing-node-checkbox-checked"
                : "wb-button wb-testing-node-checkbox wb-testing-node-checkbox-unchecked")
            : "wb-button wb-testing-node-checkbox wb-testing-node-checkbox-hover-only";
        var checkBoxPositionStyle = isMultiSelectActive
            ? string.Empty
            : "position:absolute;top:1px;left:1px;z-index:1;";
        var checkBoxStyle = isChecked
            ? $"{checkBoxPositionStyle}width:14px;height:14px;border-radius:3px;border:1px solid {palette.CheckboxCheckedBg};background:{palette.CheckboxCheckedBg};color:{palette.CheckboxCheckedFg};justify-content:center;flex-shrink:0;padding:0;"
            : $"{checkBoxPositionStyle}width:14px;height:14px;border-radius:3px;border:1px solid {palette.CheckboxBorder};background:{palette.CheckboxBg};color:transparent;justify-content:center;flex-shrink:0;padding:0;";

        var checkBox = new Button
        {
            Class = checkBoxClass,
            Style = checkBoxStyle,
            OnClick = e =>
            {
                e.StopPropagation();
                owner.ToggleTestingNodeSelectionOnUi(capturedId);
            },
            Children = isChecked
                ? [with(capacity: 1), Workbench.Glyph(ArcIcons.Check, 10)]
                : [],
        };
        checkBox.Attributes["type"] = "button";
        checkBox.Attributes["role"] = "checkbox";
        checkBox.Attributes["aria-checked"] = isChecked ? "true" : "false";
        checkBox.Attributes["aria-label"] = owner.L("testing.tree.toggleSelect", node.Label);
        checkBox.Attributes["data-slot"] = "testing-node-checkbox";
        checkBox.Attributes["data-test-id"] = node.Id;
        checkBox.Attributes["data-checkbox-visible"] = isMultiSelectActive ? "always" : "hover";
        checkBox.Attributes["data-checkbox-border"] = checkBoxBorder;

        Node leadingToggle;
        if (isContainer)
        {
            var chevron = Workbench.Glyph(isCollapsed ? ArcIcons.ChevronRight : ArcIcons.ChevronDown, 13);
            chevron.Style = $"width:13px;height:13px;flex-shrink:0;pointer-events:none;color:{palette.MutedForeground};";
            var toggleBtn = new Button
            {
                Class = "wb-button wb-testing-node-toggle",
                Style = "width:16px;height:18px;justify-content:center;border-radius:3px;flex-shrink:0;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    owner.ToggleTestingNodeExpandedOnUi(capturedId);
                },
                Children = [with(capacity: 1), chevron],
            };
            toggleBtn.Attributes["type"] = "button";
            toggleBtn.Attributes["aria-label"] = isCollapsed
                ? owner.L("testing.tree.expand", node.Label)
                : owner.L("testing.tree.collapse", node.Label);
            toggleBtn.Attributes["data-slot"] = "testing-node-toggle";
            leadingToggle = toggleBtn;
        }
        else
        {
            leadingToggle = new Div { Style = "width:16px;height:18px;flex-shrink:0;" };
        }

        // Unified 16x16 leading indicator slot:
        // - Default mode: displays only the test status icon; hovering the row smoothly swaps in the checkbox.
        // - Multi-select mode: displays only the selection checkbox in the leading slot; non-Idle status badges
        //   move cleanly to the trailing side so an unchecked square never sits beside a hollow circle.
        NodeList indicatorChildren;
        if (isMultiSelectActive)
        {
            indicatorChildren = [with(capacity: 1), checkBox];
        }
        else
        {
            var statusWrap = new Div
            {
                Class = "wb-testing-status-wrap",
                Style = "display:flex;align-items:center;justify-content:center;width:16px;height:16px;pointer-events:none;",
                Children = [with(capacity: 1), BuildStatusIcon(node.State, palette, placement: "leading")],
            };
            indicatorChildren = [with(capacity: 2), statusWrap, checkBox];
        }

        var indicatorSlot = new Div
        {
            Class = isMultiSelectActive
                ? "wb-testing-indicator-slot wb-testing-indicator-multiselect"
                : "wb-testing-indicator-slot",
            Style = "position:relative;width:16px;height:16px;display:flex;align-items:center;justify-content:center;flex-shrink:0;",
            Children = indicatorChildren,
        };
        indicatorSlot.Attributes["data-slot"] = "testing-node-indicator";

        var labelText = new Text(node.Label)
        {
            Class = "wb-truncate",
            Style = isContainer
                ? $"flex:1;min-width:0;font-size:12px;font-weight:600;color:{(isSelected ? palette.BrightForeground : palette.Foreground)};"
                : $"flex:1;min-width:0;font-size:12px;color:{(isSelected ? palette.BrightForeground : palette.Foreground)};",
        };

        var rowChildren = new NodeList(7)
        {
            leadingToggle,
            indicatorSlot,
            labelText,
        };

        if (isMultiSelectActive && node.State != WorkspaceTestRunState.Idle)
        {
            rowChildren.Add(BuildStatusIcon(node.State, palette, placement: "trailing"));
        }

        if (node.DurationMs is { } durationMs)
        {
            var durationBadge = new Text(FormatDurationMs(durationMs))
            {
                Style = $"font-size:10px;color:{palette.MutedForeground};flex-shrink:0;font-variant-numeric:tabular-nums;margin-left:2px;",
            };
            durationBadge.Attributes["data-slot"] = "testing-node-duration";
            rowChildren.Add(durationBadge);
        }

        var runIcon = Workbench.Glyph(ArcIcons.Play, 11);
        runIcon.Style = $"width:11px;height:11px;flex-shrink:0;pointer-events:none;color:{palette.PassedColor};";
        var runBtn = new Button
        {
            Class = "wb-button wb-tool wb-testing-node-action",
            Style = "width:18px;height:18px;justify-content:center;border-radius:3px;flex-shrink:0;",
            OnClick = e =>
            {
                e.StopPropagation();
                owner.TriggerRunWorkspaceTestNodeFromUi(capturedId);
            },
            Children = [with(capacity: 1), runIcon],
        };
        runBtn.Attributes["type"] = "button";
        runBtn.Attributes["title"] = owner.L("testing.tree.run", node.Label);
        runBtn.Attributes["aria-label"] = owner.L("testing.tree.run", node.Label);
        runBtn.Attributes["data-slot"] = "testing-node-run";
        rowChildren.Add(runBtn);

        if (!string.IsNullOrWhiteSpace(capturedFilePath))
        {
            var gotoIcon = Workbench.Glyph(ArcIcons.ExternalLink, 11);
            gotoIcon.Style = $"width:11px;height:11px;flex-shrink:0;pointer-events:none;color:{palette.MutedForeground};";
            var gotoBtn = new Button
            {
                Class = "wb-button wb-tool wb-testing-node-action",
                Style = "width:18px;height:18px;justify-content:center;border-radius:3px;flex-shrink:0;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    owner.TriggerNavigateToTestSourceFromUi(capturedFilePath!, capturedLine);
                },
                Children = [with(capacity: 1), gotoIcon],
            };
            gotoBtn.Attributes["type"] = "button";
            gotoBtn.Attributes["title"] = owner.L("testing.tree.gotoSource", Path.GetFileName(capturedFilePath), capturedLine);
            gotoBtn.Attributes["aria-label"] = owner.L("testing.tree.gotoSourceAria", node.Label);
            gotoBtn.Attributes["data-slot"] = "testing-node-goto";
            rowChildren.Add(gotoBtn);
        }

        int paddingLeft = 6 + (depth * 14);
        var bgStyle = isSelected ? $"background:{palette.SelectedBg};" : string.Empty;
        var borderStyle = isSelected && palette.IsHighContrast
            ? $"outline:1px solid {palette.SelectedBorder};outline-offset:-1px;"
            : string.Empty;

        var row = new Div
        {
            Key = "test-row:" + node.Id,
            Class = isSelected
                ? (isMultiSelectActive ? "wb-testing-node-row wb-testing-node-row-multiselect wb-current" : "wb-testing-node-row wb-current")
                : (isMultiSelectActive ? "wb-testing-node-row wb-testing-node-row-multiselect" : "wb-testing-node-row"),
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"display:flex;flex-direction:row;align-items:center;gap:4px;height:23px;flex-shrink:0;padding:0 6px 0 {paddingLeft}px;margin:0 4px;border-radius:4px;cursor:pointer;min-width:0;{bgStyle}{borderStyle}"),
            OnClick = e =>
            {
                bool hasToggleMod = (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
                bool hasRangeMod = (e.Modifiers & KeyModifiers.Shift) != 0;
                if (hasRangeMod)
                {
                    owner.SelectTestingNodeRangeOnUi(capturedId, visibleOrderedIds);
                    return;
                }
                if (hasToggleMod)
                {
                    owner.ToggleTestingNodeSelectionFromRowClickOnUi(capturedId);
                    return;
                }

                owner.SelectTestingNodeOnUi(capturedId);
                if (isContainer)
                {
                    owner.ToggleTestingNodeExpandedOnUi(capturedId);
                }
                else if (!string.IsNullOrWhiteSpace(capturedFilePath))
                {
                    owner.TriggerNavigateToTestSourceFromUi(capturedFilePath!, capturedLine);
                }
            },
            Children = rowChildren,
        };
        row.Attributes["role"] = "treeitem";
        row.Attributes["data-slot"] = "testing-node-row";
        row.Attributes["data-test-id"] = node.Id;
        row.Attributes["data-test-state"] = node.State.ToString();
        row.Attributes["data-test-kind"] = isContainer ? "container" : "leaf";
        row.Attributes["data-test-framework"] = node.Framework.ToString();
        row.Attributes["data-selected"] = isSelected ? "true" : "false";
        row.Attributes["data-checked"] = isChecked ? "true" : "false";
        row.Attributes["data-multiselect-active"] = isMultiSelectActive ? "true" : "false";
        row.Attributes["aria-selected"] = isSelected ? "true" : "false";
        if (isContainer)
            row.Attributes["aria-expanded"] = isCollapsed ? "false" : "true";
        if (!string.IsNullOrWhiteSpace(node.FullyQualifiedName))
            row.Attributes["title"] = node.FullyQualifiedName!;
        else
            row.Attributes["title"] = node.Label;
        return row;
    }

    private static Node BuildStatusIcon(WorkspaceTestRunState state, TestingThemePalette palette, string placement)
    {
        var (iconDoc, color) = state switch
        {
            WorkspaceTestRunState.Passed => (ArcIcons.CircleCheck, palette.PassedColor),
            WorkspaceTestRunState.Failed or WorkspaceTestRunState.Errored => (ArcIcons.CircleX, palette.FailedColor),
            WorkspaceTestRunState.Skipped => (ArcIcons.CircleAlert, palette.SkippedColor),
            WorkspaceTestRunState.Running or WorkspaceTestRunState.Queued => (ArcIcons.LoaderCircle, palette.RunningColor),
            _ => (ArcIcons.Circle, palette.IdleColor),
        };

        var glyph = Workbench.Glyph(iconDoc, 13, spin: state is WorkspaceTestRunState.Running or WorkspaceTestRunState.Queued);
        glyph.Style = $"width:13px;height:13px;flex-shrink:0;pointer-events:none;color:{color};";
        glyph.Attributes["data-slot"] = "testing-node-status-icon";
        glyph.Attributes["data-test-state"] = state.ToString();
        glyph.Attributes["data-status-placement"] = placement;
        return glyph;
    }

    // ---- Bottom Failure / Stack-Frame Detail Panel ----

    private Node BuildFailureDetailPanel(WorkspaceTestNode node, TestingThemePalette palette)
    {
        var headerIcon = Workbench.Glyph(ArcIcons.CircleX, 13);
        headerIcon.Style = $"width:13px;height:13px;flex-shrink:0;pointer-events:none;color:{palette.FailedColor};";

        var headerChildren = new NodeList(3)
        {
            headerIcon,
            new Text(node.Label)
            {
                Class = "wb-truncate",
                Style = $"flex:1;min-width:0;font-size:12px;font-weight:600;color:{palette.BrightForeground};",
            },
        };

        if (node.DurationMs is { } ms)
        {
            headerChildren.Add(new Text(FormatDurationMs(ms))
            {
                Style = $"font-size:10px;color:{palette.MutedForeground};flex-shrink:0;",
            });
        }

        var panelChildren = new NodeList(4)
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;",
                Children = headerChildren,
            },
        };

        if (!string.IsNullOrWhiteSpace(node.ErrorMessage))
        {
            var errText = new Text(node.ErrorMessage!)
            {
                Class = "wb-testing-failure-message",
                Style = $"font-size:11px;line-height:1.45;color:{palette.FailedColor};white-space:pre-wrap;word-break:break-word;",
            };
            errText.Attributes["data-slot"] = "testing-failure-message";
            panelChildren.Add(errText);
        }

        if (node.StackFrames is { Count: > 0 } frames)
        {
            var frameList = new NodeList(frames.Count);
            for (int i = 0; i < frames.Count; i++)
            {
                var frame = frames[i];
                var capturedFramePath = frame.FilePath;
                var capturedFrameLine = Math.Max(1, frame.LineNumber);
                var shortName = Path.GetFileName(capturedFramePath);
                if (string.IsNullOrWhiteSpace(shortName))
                    shortName = capturedFramePath;
                var locationText = string.Create(CultureInfo.InvariantCulture, $"{shortName}:{capturedFrameLine}");

                var frameIcon = Workbench.Glyph(ArcIcons.CornerDownRight, 11);
                frameIcon.Style = $"width:11px;height:11px;flex-shrink:0;pointer-events:none;color:{palette.Accent};";

                var frameBtn = new Button
                {
                    Key = $"frame:{i}:{capturedFramePath}:{capturedFrameLine}",
                    Class = "wb-button wb-testing-stack-frame",
                    Style = $"width:100%;padding:2px 4px;border-radius:3px;gap:5px;font-size:11px;color:{palette.Accent};text-align:left;min-width:0;",
                    OnClick = _ => owner.TriggerNavigateToTestSourceFromUi(capturedFramePath, capturedFrameLine),
                    Children =
                    [
                        with(capacity: 3),
                        frameIcon,
                        new Text(locationText) { Style = "font-weight:600;flex-shrink:0;" },
                        new Text(frame.DisplayText)
                        {
                            Class = "wb-truncate",
                            Style = $"flex:1;min-width:0;color:{palette.MutedForeground};",
                        },
                    ],
                };
                frameBtn.Attributes["type"] = "button";
                frameBtn.Attributes["title"] = $"{capturedFramePath}:{capturedFrameLine}";
                frameBtn.Attributes["data-slot"] = "testing-stack-frame";
                frameBtn.Attributes["data-file-path"] = capturedFramePath;
                frameBtn.Attributes["data-line-number"] = FormatCount(capturedFrameLine);
                frameList.Add(frameBtn);
            }

            panelChildren.Add(new Div
            {
                Style = "display:flex;flex-direction:column;gap:2px;min-width:0;",
                Children = frameList,
            });
        }

        var panel = new Div
        {
            Key = "testing-failure-panel",
            Class = "wb-testing-failure-panel",
            Style = $"display:flex;flex-direction:column;gap:6px;padding:8px;max-height:210px;overflow-y:auto;overflow-x:hidden;flex-shrink:0;background:{palette.FailurePanelBg};border-top:1px solid {palette.FailureBorder};",
            Children = panelChildren,
        };
        panel.Attributes["data-slot"] = "testing-failure-panel";
        panel.Attributes["data-test-id"] = node.Id;
        panel.Attributes["role"] = "region";
        panel.Attributes["aria-label"] = owner.L("testing.failure.aria");
        return panel;
    }

    // ---- Filtering & Selection Helpers ----

    private static IReadOnlyList<WorkspaceTestNode> FilterNodes(
        IReadOnlyList<WorkspaceTestNode> nodes,
        string trimmedQuery,
        string statusFilter,
        bool ancestorTextMatched)
    {
        bool hasQuery = trimmedQuery.Length > 0;
        bool hasStatusFilter = !string.Equals(statusFilter, "all", StringComparison.Ordinal);
        if (!hasQuery && !hasStatusFilter)
            return nodes;

        List<WorkspaceTestNode> result = [];
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            bool selfTextMatches = !hasQuery || ancestorTextMatched || MatchesSearchQuery(node, trimmedQuery);

            if (node.IsContainer)
            {
                var filteredChildren = node.Children.Count > 0
                    ? FilterNodes(node.Children, trimmedQuery, statusFilter, ancestorTextMatched: selfTextMatches)
                    : [];

                if (filteredChildren.Count > 0)
                {
                    result.Add(node with { Children = filteredChildren });
                }
                else if (!hasStatusFilter && node.Children.Count == 0 && selfTextMatches)
                {
                    result.Add(node);
                }

                continue;
            }

            if (selfTextMatches && MatchesStatusFilter(node.State, statusFilter))
                result.Add(node);
        }

        return result;
    }

    private static bool MatchesSearchQuery(WorkspaceTestNode node, string query) =>
        node.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (node.FullyQualifiedName is { Length: > 0 } fqn && fqn.Contains(query, StringComparison.OrdinalIgnoreCase))
        || (node.Detail is { Length: > 0 } detail && detail.Contains(query, StringComparison.OrdinalIgnoreCase))
        || (node.FilePath is { Length: > 0 } path && path.Contains(query, StringComparison.OrdinalIgnoreCase))
        || (node.ErrorMessage is { Length: > 0 } err && err.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesStatusFilter(WorkspaceTestRunState state, string statusFilter) => statusFilter switch
    {
        "failed" => state is WorkspaceTestRunState.Failed or WorkspaceTestRunState.Errored,
        "passed" => state == WorkspaceTestRunState.Passed,
        _ => true,
    };

    private static WorkspaceTestNode? ResolveFailureDetailNode(
        IReadOnlyList<WorkspaceTestNode> allRoots,
        IReadOnlyList<WorkspaceTestNode> filteredRoots,
        string? selectedNodeId)
    {
        if (!string.IsNullOrWhiteSpace(selectedNodeId))
        {
            var selected = FindNodeById(allRoots, selectedNodeId);
            if (selected is not null)
                return HasFailureDetails(selected) ? selected : null;
        }

        // If no node is explicitly selected, automatically display the first failed test with details.
        return FindFirstFailedLeaf(filteredRoots) ?? FindFirstFailedLeaf(allRoots);
    }

    private static bool HasFailureDetails(WorkspaceTestNode node) =>
        !string.IsNullOrWhiteSpace(node.ErrorMessage) || node.StackFrames is { Count: > 0 };

    private static WorkspaceTestNode? FindNodeById(IReadOnlyList<WorkspaceTestNode> nodes, string id)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (string.Equals(node.Id, id, StringComparison.Ordinal))
                return node;
            if (node.Children.Count > 0 && FindNodeById(node.Children, id) is { } found)
                return found;
        }

        return null;
    }

    private static WorkspaceTestNode? FindFirstFailedLeaf(IReadOnlyList<WorkspaceTestNode> nodes)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsContainer)
            {
                if (node.Children.Count > 0 && FindFirstFailedLeaf(node.Children) is { } found)
                    return found;
                continue;
            }

            if ((node.State is WorkspaceTestRunState.Failed or WorkspaceTestRunState.Errored) || HasFailureDetails(node))
                return node;
        }

        return null;
    }

    // ---- Formatting & Theme Resolution ----

    private static string FormatCount(int value) =>
        value.ToString(CultureInfo.InvariantCulture);

    private static string FormatDurationMs(double durationMs)
    {
        if (durationMs < 0)
            durationMs = 0;
        if (durationMs >= 1000.0)
            return string.Create(CultureInfo.InvariantCulture, $"{durationMs / 1000.0:0.00} s");
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(durationMs):0} ms");
    }

    internal static TestingThemePalette ResolvePalette(BuiltInColorThemeDescriptor theme)
    {
        bool isLight = theme.IsLight;
        bool isHc = theme.IsHighContrast;
        string checkboxCheckedFg = isHc || IsBrightAccentHex(theme.Accent) ? "#1f1f1f" : "#ffffff";

        return new TestingThemePalette(
            SurfaceBg: isHc ? "#000000" : theme.Chrome,
            SubSurfaceBg: isHc ? "#000000" : theme.Bg,
            BorderColor: isHc ? "#6fc3df" : (isLight ? "#e0e0e0" : "#2b2b2b"),
            Foreground: isHc ? "#ffffff" : (isLight ? "#24292f" : "#cccccc"),
            MutedForeground: isHc ? "#d4d4d4" : (isLight ? "#656d76" : "#8c8c8c"),
            BrightForeground: isHc ? "#ffffff" : (isLight ? "#1f2328" : "#ffffff"),
            Accent: theme.Accent,
            SelectedBg: isHc ? "#000000" : (isLight ? "rgba(0,95,184,0.12)" : "rgba(255,255,255,0.10)"),
            SelectedBorder: isHc ? theme.Accent : "transparent",
            PassedColor: isHc ? "#89d185" : (isLight ? "#388a34" : "#73c991"),
            FailedColor: isHc ? "#ff6b6b" : (isLight ? "#d32f2f" : "#f14c4c"),
            SkippedColor: isHc ? "#ffd866" : (isLight ? "#9a6700" : "#cca700"),
            RunningColor: theme.Accent,
            IdleColor: isHc ? "#b8b8b8" : (isLight ? "#6e7781" : "#858585"),
            PillBg: isHc ? "#000000" : (isLight ? "rgba(0,0,0,0.05)" : "rgba(255,255,255,0.06)"),
            PillActiveBg: isHc ? theme.Accent : (isLight ? "rgba(0,95,184,0.14)" : "rgba(0,120,212,0.24)"),
            PillActiveFg: isHc ? "#000000" : (isLight ? "#005fb8" : "#ffffff"),
            BannerBg: isHc ? "#000000" : (isLight ? "rgba(154,103,0,0.09)" : "rgba(204,167,0,0.12)"),
            BannerBorder: isHc ? "#ffd866" : (isLight ? "rgba(154,103,0,0.32)" : "rgba(204,167,0,0.35)"),
            FailurePanelBg: isHc ? "#000000" : (isLight ? "rgba(211,47,47,0.05)" : "rgba(241,76,76,0.07)"),
            FailureBorder: isHc ? "#ff6b6b" : (isLight ? "rgba(211,47,47,0.28)" : "rgba(241,76,76,0.32)"),
            CheckboxBg: isHc ? "#000000" : (isLight ? "#ffffff" : "rgba(255,255,255,0.05)"),
            CheckboxBorder: isHc ? "#6fc3df" : (isLight ? "#6e7781" : "#8b949e"),
            CheckboxHoverBorder: isHc ? "#ffffff" : (isLight ? theme.Accent : "#c9d1d9"),
            CheckboxCheckedBg: theme.Accent,
            CheckboxCheckedFg: checkboxCheckedFg,
            IsLight: isLight,
            IsHighContrast: isHc);
    }

    private static bool IsBrightAccentHex(string hex)
    {
        if (hex.Length != 7 || hex[0] != '#')
            return false;

        if (!byte.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            || !byte.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            || !byte.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return false;
        }

        double luminance = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
        return luminance >= 0.65;
    }
}
