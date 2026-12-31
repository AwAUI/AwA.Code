using System.Globalization;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using AwAUI;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code-style collapsible "大纲 (OUTLINE)" section mounted at the bottom of the Explorer sidebar
/// via <see cref="Workbench.BuildOutlineSectionOnUi"/>.
/// </summary>
internal sealed partial class OutlineView(Workbench owner, bool enableDrag = true) : Component
{
    private Workbench owner = owner;
    private bool enableDrag = enableDrag;

    protected override bool CanAdoptProps(Component other) =>
        other is OutlineView ov && ReferenceEquals(owner, ov.owner) && enableDrag == ov.enableDrag;

    protected override void AdoptProps(Component other)
    {
        owner = ((OutlineView)other).owner;
        enableDrag = ((OutlineView)other).enableDrag;
    }

    protected override Node Build()
    {
        var activeTab = owner.ActiveTabState.Value;
        var symbols = owner.OutlineSymbolsState.Value;
        var isLoading = owner.OutlineLoadingState.Value;
        var isExpanded = owner.OutlineExpandedState.Value;
        var collapsedKeys = owner.OutlineCollapsedSymbolKeysState.Value;
        var selectedKey = owner.OutlineSelectedSymbolKeyState.Value;
        var motionLevel = ArcThemeManager.MotionLevel;
        bool isDragSource = enableDrag && owner.IsExplorerViewDragSourceOnUi(Workbench.ExplorerOutlineViewId);
        bool dropBefore = enableDrag && owner.TryGetExplorerViewDropTargetOnUi(Workbench.ExplorerOutlineViewId, out bool dropAfter) && !dropAfter;
        bool dropAfterTarget = enableDrag && owner.TryGetExplorerViewDropTargetOnUi(Workbench.ExplorerOutlineViewId, out bool after) && after;

        UseEffect(() =>
        {
            owner.NotifyOutlineActiveTabChangedOnUi(activeTab);
            return null;
        }, activeTab?.EditorId, activeTab?.Session.CanonicalUri);

        var headerChevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(isExpanded, 14, motionLevel),
        };

        var headerToggleBtn = new Button
        {
            Class = "wb-button wb-folder wb-outline-toggle" +
                (enableDrag ? " wb-explorer-view-drag-handle" : string.Empty),
            Style = "flex:1;min-width:0;height:22px;padding-left:4px;gap:3px;font-size:11px;font-weight:600;",
            OnClick = _ =>
            {
                if (enableDrag)
                {
                    owner.HandleExplorerViewHeaderClickOnUi(
                        Workbench.ExplorerOutlineViewId,
                        () => owner.SetOutlineSectionExpanded(!owner.IsOutlineSectionExpanded));
                }
                else
                {
                    owner.SetOutlineSectionExpanded(!owner.IsOutlineSectionExpanded);
                }
            },
            OnPointerDown = enableDrag ? e => owner.StartExplorerViewDragOnUi(Workbench.ExplorerOutlineViewId, e) : null,
            OnPointerMove = enableDrag ? owner.MoveExplorerViewDragOnUi : null,
            OnPointerUp = enableDrag ? e => owner.EndExplorerViewDragOnUi(e, cancel: false) : null,
            OnPointerCancel = enableDrag ? e => owner.EndExplorerViewDragOnUi(e, cancel: true) : null,
            Children =
            [
                headerChevron,
                new Text(owner.L("outline.title")) { Class = "wb-truncate" },
            ],
        };
        headerToggleBtn.Attributes["type"] = "button";
        headerToggleBtn.Attributes["title"] = isExpanded ? owner.L("outline.collapse") : owner.L("outline.expand");
        headerToggleBtn.Attributes["aria-label"] = owner.L("outline.title");
        headerToggleBtn.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
        headerToggleBtn.Attributes["aria-grabbed"] = isDragSource ? "true" : "false";
        headerToggleBtn.Attributes["data-slot"] = "outline-header";
        if (enableDrag)
            headerToggleBtn.Attributes["data-explorer-view-drag-handle"] = "true";

        var refreshBtn = Workbench.ActionButton(
            owner.L("outline.refresh"),
            "wb-tool",
            owner.TriggerRefreshOutlineFromUi,
            Workbench.Glyph(ArcIcons.RefreshCw, 13));
        refreshBtn.Style = "width:20px;height:20px;";
        refreshBtn.Attributes["data-slot"] = "outline-refresh";

        var collapseBtn = Workbench.ActionButton(
            owner.L("outline.collapseAll"),
            "wb-tool",
            owner.CollapseAllOutlineSymbols,
            Workbench.Glyph(ArcIcons.ChevronsDownUp, 13));
        collapseBtn.Style = "width:20px;height:20px;";
        collapseBtn.Attributes["data-slot"] = "outline-collapse-all";

        var header = new Div
        {
            Class = "wb-outline-header",
            Style = "display:flex;flex-direction:row;align-items:center;height:22px;flex-shrink:0;padding-right:4px;border-top:1px solid var(--wb-border);background:var(--wb-chrome);",
            Children = [headerToggleBtn, refreshBtn, collapseBtn],
        };

        var sectionChildren = new NodeList();
        if (enableDrag && isExpanded)
            sectionChildren.Add(owner.BuildExplorerSectionSashOnUi(Workbench.ExplorerOutlineViewId, growsDown: false));
        sectionChildren.Add(header);

        if (isExpanded)
        {
            if (isLoading)
                sectionChildren.Add(WorkbenchMotion.BuildProgressBar("outline-progress", active: true));

            var bodyRows = new NodeList();
            if (activeTab is null || activeTab.Session.IsDisposed)
            {
                var empty = new Text(owner.L("outline.noEditor")) { Class = "wb-hint", Style = "padding:6px 14px;font-size:12px;" };
                empty.Attributes["data-slot"] = "outline-empty";
                bodyRows.Add(empty);
            }
            else if (isLoading && symbols.Count == 0)
            {
                var loading = new Div
                {
                    Class = "wb-qp-loading",
                    Style = "padding:6px 14px;font-size:12px;",
                    Children = [Workbench.Glyph(ArcIcons.LoaderCircle, 13, spin: true), new Text(owner.L("outline.loading"))],
                };
                loading.Attributes["data-slot"] = "outline-loading";
                bodyRows.Add(loading);
            }
            else if (symbols.Count == 0)
            {
                var empty = new Text(owner.L("outline.empty")) { Class = "wb-hint", Style = "padding:6px 14px;font-size:12px;" };
                empty.Attributes["data-slot"] = "outline-empty";
                bodyRows.Add(empty);
            }
            else
            {
                AppendSymbolRows(bodyRows, symbols, parentPath: "", depth: 0, collapsedKeys, selectedKey);
            }

            double? customOutlineHeight = enableDrag
                ? owner.GetExplorerSectionBodyHeightOnUi(Workbench.ExplorerOutlineViewId)
                : null;
            string outlineTreeStyle = customOutlineHeight is { } h
                ? FormattableString.Invariant($"display:flex;flex-direction:column;height:{h:0.#}px;min-height:56px;max-height:none;overflow-y:auto;overflow-x:hidden;padding:2px 0 4px;")
                : "display:flex;flex-direction:column;max-height:240px;min-height:48px;overflow-y:auto;overflow-x:hidden;padding:2px 0 4px;";

            var tree = new Div
            {
                Ref = enableDrag ? owner.GetExplorerSectionBodyRef(Workbench.ExplorerOutlineViewId) : null,
                Class = "wb-outline-tree",
                Style = outlineTreeStyle,
                Children = bodyRows,
            };
            tree.Attributes["data-slot"] = "outline-tree";
            tree.Attributes["role"] = "tree";
            sectionChildren.Add(tree);
        }

        if (Workbench.BuildExplorerViewDropOverlayOnUi(dropBefore, dropAfterTarget) is { } dropOverlay)
            sectionChildren.Add(dropOverlay);

        var section = new Div
        {
            Class = BuildSectionClass(),
            Style = "display:flex;flex-direction:column;flex-shrink:0;min-width:0;",
            Children = sectionChildren,
        };
        section.Attributes["data-slot"] = "outline-section";
        section.Attributes["data-explorer-view-id"] = Workbench.ExplorerOutlineViewId;
        section.Attributes["data-expanded"] = isExpanded ? "true" : "false";
        section.Attributes["data-drag-source"] = isDragSource ? "true" : "false";
        return section;

        string BuildSectionClass()
        {
            string className = "wb-outline-section wb-explorer-view-section";
            if (isDragSource)
                className += " wb-explorer-view-drag-source";
            if (dropBefore)
                className += " wb-explorer-view-drop-before";
            else if (dropAfterTarget)
                className += " wb-explorer-view-drop-after";
            return className;
        }
    }

    private void AppendSymbolRows(
        NodeList rows,
        IReadOnlyList<LanguageClientDocumentSymbol> symbols,
        string parentPath,
        int depth,
        HashSet<string> collapsedKeys,
        string? selectedKey)
    {
        for (int i = 0; i < symbols.Count; i++)
        {
            var symbol = symbols[i];
            var symbolKey = DocumentSymbolDisplay.BuildSymbolKey(symbol, parentPath, i);
            bool hasChildren = symbol.Children.Count > 0;
            bool isCollapsed = hasChildren && collapsedKeys.Contains(symbolKey);
            bool isSelected = string.Equals(selectedKey, symbolKey, StringComparison.Ordinal);

            var (badge, color, groupTitle, _) = DocumentSymbolDisplay.DescribeKind(symbol.Kind, owner.L);
            int targetLine = symbol.SelectionStartLineNumber > 0 ? symbol.SelectionStartLineNumber : Math.Max(1, symbol.StartLineNumber);
            int targetCol = symbol.SelectionStartColumn > 0 ? symbol.SelectionStartColumn : Math.Max(1, symbol.StartColumn);

            var rowChildren = new NodeList();
            if (hasChildren)
            {
                var capturedKey = symbolKey;
                var twistieChevron = new Svg(ArcIcons.ChevronRight)
                {
                    Style = WorkbenchMotion.ChevronStyle(!isCollapsed, 12, ArcThemeManager.MotionLevel),
                };
                var twistie = new Button
                {
                    Class = "wb-button wb-outline-node-toggle",
                    Style = "width:16px;height:16px;justify-content:center;flex-shrink:0;",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        owner.ToggleOutlineSymbolCollapsed(capturedKey);
                    },
                    Children = [twistieChevron],
                };
                twistie.Attributes["type"] = "button";
                twistie.Attributes["title"] = isCollapsed ? owner.L("outline.expandSymbol") : owner.L("outline.collapseSymbol");
                twistie.Attributes["aria-expanded"] = isCollapsed ? "false" : "true";
                twistie.Attributes["data-slot"] = "outline-node-toggle";
                rowChildren.Add(twistie);
            }
            else
            {
                rowChildren.Add(new Div { Style = "width:16px;height:16px;flex-shrink:0;" });
            }

            var kindBadge = new Div
            {
                Class = "wb-symbol-badge",
                Style = $"width:15px;height:15px;display:flex;align-items:center;justify-content:center;flex-shrink:0;font-size:10px;font-weight:700;border-radius:3px;background:#2a2d2e;color:{color};",
                Children = [new Text(badge)],
            };
            kindBadge.Attributes["data-slot"] = "outline-symbol-badge";
            kindBadge.Attributes["data-kind"] = badge;
            rowChildren.Add(kindBadge);

            rowChildren.Add(new Text(symbol.Name)
            {
                Class = "wb-truncate",
                Style = "font-size:12px;color:inherit;flex:0 1 auto;",
            });

            if (!string.IsNullOrWhiteSpace(symbol.Detail))
            {
                rowChildren.Add(new Text(symbol.Detail)
                {
                    Class = "wb-truncate",
                    Style = "font-size:11px;color:#8c8c8c;flex:0 1 auto;",
                });
            }

            rowChildren.Add(new Text(targetLine.ToString(CultureInfo.InvariantCulture))
            {
                Style = "margin-left:auto;padding-left:6px;font-size:11px;color:#8c8c8c;flex-shrink:0;",
            });

            var capturedSymbol = symbol;
            var capturedSymbolKey = symbolKey;
            var row = new Button
            {
                Key = "out:" + symbolKey,
                Class = isSelected ? "wb-button wb-file wb-current wb-outline-item" : "wb-button wb-file wb-outline-item",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"height:22px;width:100%;padding-left:{6 + depth * 12}px;padding-right:8px;gap:4px;"),
                OnClick = _ => owner.TriggerNavigateToOutlineSymbolFromUi(capturedSymbol, capturedSymbolKey),
                Children = rowChildren,
            };
            row.Attributes["type"] = "button";
            row.Attributes["role"] = "treeitem";
            row.Attributes["title"] = owner.L("outline.location", groupTitle, symbol.Name, targetLine, targetCol);
            row.Attributes["aria-label"] = owner.L("outline.line", groupTitle, symbol.Name, targetLine);
            row.Attributes["data-slot"] = "outline-item";
            row.Attributes["data-symbol-name"] = symbol.Name;
            row.Attributes["data-line"] = targetLine.ToString(CultureInfo.InvariantCulture);
            row.Attributes["data-column"] = targetCol.ToString(CultureInfo.InvariantCulture);
            row.Attributes["data-depth"] = depth.ToString(CultureInfo.InvariantCulture);
            rows.Add(row);

            if (hasChildren && !isCollapsed)
                AppendSymbolRows(rows, symbol.Children, symbolKey, depth + 1, collapsedKeys, selectedKey);
        }
    }
}
