using System.Globalization;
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

internal sealed class StatusBarProblemsButton(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is StatusBarProblemsButton b && ReferenceEquals(owner, b.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((StatusBarProblemsButton)other).owner;

    protected override Node Build()
    {
        var counts = owner.ProblemCountsState.Value;
        var errorText = counts.Errors.ToString(CultureInfo.InvariantCulture);
        var warningText = counts.Warnings.ToString(CultureInfo.InvariantCulture);
        var label = $"问题: {errorText} 个错误，{warningText} 个警告";

        var errorPair = new Div
        {
            Class = counts.Errors > 0 ? "wb-status-problem-pair wb-sev-error" : "wb-status-problem-pair",
            Children =
            [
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

internal sealed class BottomPanelHost(Workbench owner) : Component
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
        sash.Attributes["aria-label"] = "调整底部面板高度";
        sash.Attributes["data-slot"] = "panel-sash";

        var tabButtons = new NodeList();
        foreach (var tab in owner.BottomPanelTabs)
        {
            bool isActive = string.Equals(activeTabId, tab.Id, StringComparison.Ordinal);
            var tabChildren = new NodeList { new Text(tab.Title) };
            if (string.Equals(tab.Id, Workbench.ProblemsBottomPanelTabId, StringComparison.Ordinal))
            {
                var badge = new Div
                {
                    Class = "wb-panel-badge",
                    Children = [new Text(counts.Total.ToString(CultureInfo.InvariantCulture))],
                };
                badge.Attributes["data-slot"] = "problems-total-badge";
                tabChildren.Add(badge);
            }
            else if (string.Equals(tab.Id, Workbench.ReferencesBottomPanelTabId, StringComparison.Ordinal) &&
                     activeReferences is { TotalCount: > 0 })
            {
                var badge = new Div
                {
                    Class = "wb-panel-badge",
                    Children = [new Text(activeReferences.TotalCount.ToString(CultureInfo.InvariantCulture))],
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

        var controls = new NodeList();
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

        var maxLabel = maximized ? "还原面板大小" : "最大化面板大小";
        var maxButton = Workbench.ActionButton(
            maxLabel,
            "wb-tool",
            owner.ToggleBottomPanelMaximized,
            Workbench.Glyph(maximized ? ArcIcons.ChevronDown : ArcIcons.ChevronUp, 15));
        maxButton.Attributes["data-slot"] = "panel-maximize";

        var closeButton = Workbench.ActionButton(
            "关闭面板",
            "wb-tool",
            owner.CloseBottomPanel,
            Workbench.Glyph(ArcIcons.X, 15));
        closeButton.Attributes["data-slot"] = "panel-close";

        var actions = new Div
        {
            Class = "wb-panel-actions",
            Children =
            [
                new Tooltip { Key = "panel-max", Content = maxLabel, Side = Side.Top, Children = [maxButton] },
                new Tooltip { Key = "panel-close", Content = "关闭面板", Side = Side.Top, Children = [closeButton] },
            ],
        };
        controls.Add(actions);

        var header = new Div
        {
            Class = "wb-panel-header",
            Children =
            [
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
                Children = [new Text("终端服务正在初始化或当前不可用。")],
            },
            _ => new Div
            {
                Class = "wb-problems-empty",
                Children = [new Text("暂无内容。")],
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
            Class = bodyClass,
            Children = [bodyContent],
        };
        body.Attributes["data-slot"] = "bottom-panel-body";

        var panel = new Div
        {
            Ref = owner.BottomPanelRef,
            Class = "wb-panel",
            Style = $"height:{height.ToString("0", CultureInfo.InvariantCulture)}px",
            Children = [sash, header, body],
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
            ["aria-label"] = "筛选问题",
        };

        Node? clearTrailing = null;
        if (!string.IsNullOrEmpty(filterText))
        {
            var clearBtn = Workbench.ActionButton(
                "清除筛选文本",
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
            Placeholder = "筛选问题 (例如: text, ts2322)",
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
            Children = [filterInput],
        };

        int infoAndHintCount = counts.Information + counts.Hints;

        var severityButtons = new NodeList
        {
            BuildSeverityToggle(
                slot: "problems-filter-errors",
                label: "筛选错误",
                pillTitle: "错误",
                icon: ArcIcons.CircleX,
                severityClass: "wb-sev-error",
                count: counts.Errors,
                active: showErrors,
                onToggle: () => owner.SetProblemsSeverityFilter(errors: !owner.ProblemsShowErrorsState.Peek())),
            BuildSeverityToggle(
                slot: "problems-filter-warnings",
                label: "筛选警告",
                pillTitle: "警告",
                icon: ArcIcons.TriangleAlert,
                severityClass: "wb-sev-warning",
                count: counts.Warnings,
                active: showWarnings,
                onToggle: () => owner.SetProblemsSeverityFilter(warnings: !owner.ProblemsShowWarningsState.Peek())),
            BuildSeverityToggle(
                slot: "problems-filter-info",
                label: "筛选信息与提示",
                pillTitle: "信息",
                icon: ArcIcons.Info,
                severityClass: "wb-sev-info",
                count: infoAndHintCount,
                active: showInfo,
                onToggle: () =>
                {
                    bool nextInfo = !owner.ProblemsShowInformationState.Peek();
                    owner.SetProblemsSeverityFilter(information: nextInfo, hints: nextInfo);
                }),
        };

        var activeFileBtn = Workbench.ActionButton(
            "仅活动文件",
            currentFileOnly ? "wb-problems-sev-btn wb-problems-toggle-active" : "wb-problems-sev-btn",
            () => owner.SetProblemsCurrentFileOnly(!owner.ProblemsCurrentFileOnlyState.Peek()),
            Workbench.Glyph(ArcIcons.FileCode, 12),
            new Text("仅活动文件"));
        activeFileBtn.Style = "white-space:nowrap;flex-shrink:0;";
        activeFileBtn.Attributes["data-slot"] = "problems-toggle-active-file";
        activeFileBtn.Attributes["data-active"] = currentFileOnly ? "true" : "false";
        activeFileBtn.Attributes["aria-pressed"] = currentFileOnly ? "true" : "false";

        // Preserve legacy problems-filter-current-file slot for backward compatibility with existing tests.
        var activeFileCompatWrap = new Div
        {
            Style = "display:inline-flex;align-items:center;flex-shrink:0;",
            Children = [activeFileBtn],
        };
        activeFileCompatWrap.Attributes["data-slot"] = "problems-filter-current-file";
        activeFileCompatWrap.Attributes["data-active"] = currentFileOnly ? "true" : "false";
        activeFileCompatWrap.Attributes["aria-pressed"] = currentFileOnly ? "true" : "false";

        var viewModeLabel = flatView ? "切换为按文件分组视图" : "切换为平铺列表视图";
        var viewModeBtn = Workbench.ActionButton(
            viewModeLabel,
            flatView ? "wb-tool wb-problems-toggle-active" : "wb-tool",
            owner.ToggleProblemsFlatView,
            Workbench.Glyph(flatView ? ArcIcons.Folder : ArcIcons.List, 14));
        viewModeBtn.Attributes["data-slot"] = "problems-toggle-view-mode";
        viewModeBtn.Attributes["data-view-mode"] = flatView ? "flat" : "tree";
        viewModeBtn.Attributes["data-active"] = flatView ? "true" : "false";
        viewModeBtn.Attributes["aria-pressed"] = flatView ? "true" : "false";

        var toolbarChildren = new NodeList
        {
            filterWrap,
            new Div { Class = "wb-problems-sev-group", Children = severityButtons },
            new Tooltip
            {
                Key = "problems-current-file",
                Content = "仅显示当前活动文件的问题",
                Side = Side.Top,
                Children = [activeFileCompatWrap],
            },
            new Tooltip
            {
                Key = "problems-view-mode",
                Content = viewModeLabel,
                Side = Side.Top,
                Children = [viewModeBtn],
            },
        };

        if (!flatView)
        {
            bool allCollapsed = owner.AreAllProblemFileGroupsCollapsed();
            var collapseLabel = allCollapsed ? "全部展开" : "全部折叠";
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
                Children = [collapseAllBtn],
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
            Children = [Workbench.Glyph(icon, 12)],
        };
        var countText = count.ToString(CultureInfo.InvariantCulture);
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

internal sealed class ProblemsPanel(Workbench owner) : Component
{
    private Workbench owner = owner;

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
                Children = [new Text("工作区中未检测到问题。")],
            };
            empty.Attributes["data-slot"] = "problems-empty";
            return empty;
        }

        if (snapshot.FileGroups.Count == 0 || snapshot.FlatItems.Count == 0)
        {
            var clearBtn = Workbench.ActionButton(
                "清除筛选",
                "wb-problems-clear-btn",
                owner.ClearProblemsFilters,
                new Text("清除筛选"));
            clearBtn.Attributes["data-slot"] = "problems-clear-filters";

            var filteredEmpty = new Div
            {
                Class = "wb-problems-empty",
                Children =
                [
                    new Text("没有符合当前筛选条件的问题。"),
                    clearBtn,
                ],
            };
            filteredEmpty.Attributes["data-slot"] = "problems-empty-filtered";
            return filteredEmpty;
        }

        var rows = new NodeList();
        if (flatView)
        {
            for (int i = 0; i < snapshot.FlatItems.Count; i++)
            {
                var item = snapshot.FlatItems[i];
                var fileDisplay = Workbench.FormatDiagnosticFileDisplay(item.DocumentUri, workspaceRoot);
                rows.Add(BuildProblemRow(item, i, fileDisplay, selectedKey, isFlat: true));
            }
        }
        else
        {
            for (int g = 0; g < snapshot.FileGroups.Count; g++)
            {
                var group = snapshot.FileGroups[g];
                bool isCollapsed = collapsed.Contains(group.CanonicalUriKey);
                var (fileName, secondaryPath) = FormatFileGroupLabel(group.DocumentUri, workspaceRoot);

                var groupChildren = new NodeList
                {
                    Workbench.Glyph(isCollapsed ? ArcIcons.ChevronRight : ArcIcons.ChevronDown, 14),
                    Workbench.FileIcon(fileName),
                    new Text(fileName) { Class = "wb-problem-file-name" },
                };
                if (!string.IsNullOrEmpty(secondaryPath))
                {
                    groupChildren.Add(new Text(secondaryPath) { Class = "wb-problem-file-path wb-truncate" });
                }

                var groupBadge = new Div
                {
                    Class = "wb-problem-count-badge",
                    Children = [new Text(group.Items.Count.ToString(CultureInfo.InvariantCulture))],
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
                groupRow.Attributes["aria-label"] = $"{fileName} ({group.Items.Count} 个问题)";
                groupRow.Attributes["aria-expanded"] = isCollapsed ? "false" : "true";
                groupRow.Attributes["data-slot"] = "problem-file-group";
                groupRow.Attributes["data-uri-key"] = uriKey;
                rows.Add(groupRow);

                if (isCollapsed)
                    continue;

                for (int i = 0; i < group.Items.Count; i++)
                {
                    rows.Add(BuildProblemRow(group.Items[i], i, fileName, selectedKey, isFlat: false));
                }
            }
        }

        var list = new Div
        {
            Class = "wb-problems-list",
            Children = rows,
        };
        list.Attributes["data-slot"] = "problems-list";
        list.Attributes["data-view-mode"] = flatView ? "flat" : "tree";
        return list;
    }

    private Node BuildProblemRow(
        WorkspaceDiagnosticItem item,
        int ordinal,
        string fileDisplay,
        string? selectedKey,
        bool isFlat)
    {
        var itemBaseKey = Workbench.BuildProblemItemKey(item);
        var uniqueKey = Workbench.BuildProblemItemKey(item, ordinal);
        bool isSelected = string.Equals(selectedKey, itemBaseKey, StringComparison.Ordinal);

        var (severityIcon, severityClass) = GetSeverityVisual(item.Severity);
        var iconWrap = new Div
        {
            Class = "wb-sev-icon " + severityClass,
            Children = [Workbench.Glyph(severityIcon, 14)],
        };

        var sourceAndCode = FormatSourceAndCode(item);
        var locationText = isFlat
            ? $"{fileDisplay}:{item.StartLineNumber}:{item.StartColumn}"
            : $"[Ln {item.StartLineNumber}, Col {item.StartColumn}]";

        var itemChildren = new NodeList
        {
            iconWrap,
            new Text(item.Message) { Class = "wb-problem-message wb-truncate" },
        };
        if (!string.IsNullOrEmpty(sourceAndCode))
        {
            itemChildren.Add(new Text(sourceAndCode) { Class = "wb-problem-source" });
        }
        itemChildren.Add(new Text(locationText) { Class = "wb-problem-location" });

        var capturedItem = item;
        var lineText = item.StartLineNumber.ToString(CultureInfo.InvariantCulture);
        var colText = item.StartColumn.ToString(CultureInfo.InvariantCulture);
        var severityAttr = item.Severity.ToString().ToLowerInvariant();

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
            "快速修复",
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
            "复制消息",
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
            Children = [quickFixBtn, itemBtn, copyBtn],
        };
        row.Attributes["data-slot"] = "problem-row";
        row.Attributes["data-view-mode"] = isFlat ? "flat" : "tree";
        row.Attributes["data-severity"] = severityAttr;
        row.Attributes["data-uri-key"] = item.CanonicalUriKey;
        row.Attributes["data-line"] = lineText;
        row.Attributes["data-column"] = colText;
        return row;
    }

    internal static string FormatSourceAndCode(WorkspaceDiagnosticItem item)
    {
        var source = string.IsNullOrWhiteSpace(item.Source) ? null : item.Source.Trim();
        var code = string.IsNullOrWhiteSpace(item.Code) ? null : item.Code.Trim();
        if (source is not null && code is not null)
            return $"{source}({code})";
        if (source is not null)
            return source;
        if (code is not null)
            return code;
        return string.IsNullOrWhiteSpace(item.ProviderId) ? "" : item.ProviderId.Trim();
    }

    private static (SvgDocument Icon, string CssClass) GetSeverityVisual(WorkspaceDiagnosticSeverity severity) =>
        severity switch
        {
            WorkspaceDiagnosticSeverity.Error => (ArcIcons.CircleX, "wb-sev-error"),
            WorkspaceDiagnosticSeverity.Warning => (ArcIcons.TriangleAlert, "wb-sev-warning"),
            WorkspaceDiagnosticSeverity.Information => (ArcIcons.Info, "wb-sev-info"),
            _ => (ArcIcons.Lightbulb, "wb-sev-hint"),
        };

    private static (string FileName, string SecondaryPath) FormatFileGroupLabel(Uri documentUri, string workspaceRoot)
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
            var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
            var realDir = LanguageServerConfigParser.NormalizePathWithRealTarget(directory);
            var realRel = Path.GetRelativePath(realRoot, realDir);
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

    private static string BuildProblemAriaLabel(
        WorkspaceDiagnosticItem item,
        string fileName,
        string sourceAndCode,
        string locationText)
    {
        var severityLabel = item.Severity switch
        {
            WorkspaceDiagnosticSeverity.Error => "错误",
            WorkspaceDiagnosticSeverity.Warning => "警告",
            WorkspaceDiagnosticSeverity.Information => "信息",
            _ => "提示",
        };
        return string.IsNullOrEmpty(sourceAndCode)
            ? $"{severityLabel}: {item.Message} {fileName} {locationText}"
            : $"{severityLabel}: {item.Message} {sourceAndCode} {fileName} {locationText}";
    }
}
