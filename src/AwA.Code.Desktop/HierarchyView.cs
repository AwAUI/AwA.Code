using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.LanguageServices;
using AwAUI;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Wave 30 Track 30B Call Hierarchy &amp; Type Hierarchy panel component rendering the mode/direction toolbar,
/// recursive lazy-expanding symbol tree with ancestor-path cycle guards, symbol kind icons,
/// call-site count pills, inheritance/implementation badges, and click-to-navigate editor jumps.
/// Theme-aware across all 9 built-in Dark, Light, and High Contrast workbench themes.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
internal sealed partial class HierarchyView(Workbench owner) : Component
{
    private const int MaxRenderDepth = 16;

    private readonly record struct HierarchyThemePalette(
        string SurfaceBg,
        string BorderColor,
        string Foreground,
        string MutedForeground,
        string BrightForeground,
        string Accent,
        string SelectedBg,
        string SelectedBorder,
        string PillBg,
        string PillActiveBg,
        string PillActiveFg,
        string MethodColor,
        string ClassColor,
        string InterfaceColor,
        string StructColor,
        string EnumColor,
        string CycleBadgeBg,
        string CycleBadgeFg,
        bool IsLight,
        bool IsHighContrast);

    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is HierarchyView hv && ReferenceEquals(owner, hv.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((HierarchyView)other).owner;

    protected override Node Build()
    {
        // Subscribe to all reactive hierarchy & theme states.
        _ = owner.HierarchyOpenState.Value;
        var kind = owner.HierarchyKindState.Value;
        var direction = owner.HierarchyDirectionState.Value;
        var root = owner.HierarchyRootState.Value;
        var isLoading = owner.HierarchyLoadingState.Value;
        var statusMessage = owner.HierarchyStatusMessageState.Value;
        _ = owner.HierarchyRevisionState.Value;
        var selectedNodeKey = owner.HierarchySelectedNodeKeyState.Value;
        _ = owner.AppearanceRevisionState.Value;
        _ = owner.WorkspaceFolderState.Value;

        var themeDescriptor = BuiltInColorThemeCatalog.ResolveDescriptor(owner.ResolvedActiveColorThemeIdOnUi);
        var palette = ResolvePalette(themeDescriptor);

        var rootChildren = new NodeList(4)
        {
            BuildHeaderToolbar(kind, direction, isLoading, palette),
        };

        if (isLoading)
            rootChildren.Add(WorkbenchMotion.BuildProgressBar("hierarchy-progress", active: true));

        if (!string.IsNullOrWhiteSpace(statusMessage))
            rootChildren.Add(BuildStatusBar(statusMessage, palette));

        rootChildren.Add(BuildTreeBody(kind, direction, root, isLoading, selectedNodeKey, palette));

        var container = new Div
        {
            Key = "hierarchy-view-root",
            Class = "wb-hierarchy-view",
            Style = $"display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;height:100%;overflow:hidden;background:{palette.SurfaceBg};color:{palette.Foreground};",
            Children = rootChildren,
        };
        container.Attributes["data-slot"] = "hierarchy-view";
        container.Attributes["data-theme-id"] = themeDescriptor.Id;
        container.Attributes["data-hierarchy-kind"] = kind == HierarchyKind.CallHierarchy ? "call" : "type";
        container.Attributes["data-hierarchy-direction"] = FormatDirectionAttr(direction);
        container.Attributes["data-hierarchy-loading"] = isLoading ? "true" : "false";
        return container;
    }

    // ---- Header Toolbar ----

    private Node BuildHeaderToolbar(
        HierarchyKind kind,
        HierarchyDirection direction,
        bool isLoading,
        HierarchyThemePalette palette)
    {
        bool isCall = kind == HierarchyKind.CallHierarchy;
        var modeIconDoc = isCall ? ArcIcons.GitCompareArrows : ArcIcons.Layers;
        var modeIcon = Workbench.Glyph(modeIconDoc, 14);
        modeIcon.Style = $"width:14px;height:14px;flex-shrink:0;pointer-events:none;color:{palette.Accent};";

        var titleText = isCall ? owner.L("hierarchy.callTitle") : owner.L("hierarchy.typeTitle");
        var titleCluster = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:5px;min-width:0;flex:1;",
            Children =
            [
                with(capacity: 2),
                modeIcon,
                new Text(titleText)
                {
                    Class = "wb-truncate",
                    Style = $"font-size:12px;font-weight:600;color:{palette.BrightForeground};",
                },
            ],
        };

        var refreshIcon = Workbench.Glyph(isLoading ? ArcIcons.LoaderCircle : ArcIcons.RefreshCw, 13, spin: isLoading);
        var refreshBtn = Workbench.ActionButton(
            owner.L("hierarchy.refresh"),
            "wb-tool wb-hierarchy-action",
            owner.TriggerRefreshHierarchyFromUi,
            refreshIcon);
        refreshBtn.Attributes["data-slot"] = "hierarchy-refresh-btn";

        var closeBtn = Workbench.ActionButton(
            owner.L("hierarchy.close"),
            "wb-tool wb-hierarchy-action",
            owner.CloseHierarchyViewOnUi,
            Workbench.Glyph(ArcIcons.X, 13));
        closeBtn.Attributes["data-slot"] = "hierarchy-close-btn";

        var utilityCluster = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
            Children =
            [
                with(capacity: 2),
                new Tooltip { Key = "hierarchy-tip-refresh", Content = owner.L("hierarchy.refreshShort"), Side = Side.Bottom, Children = [refreshBtn] },
                new Tooltip { Key = "hierarchy-tip-close", Content = owner.L("hierarchy.closeShort"), Side = Side.Bottom, Children = [closeBtn] },
            ],
        };

        var topRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;min-width:0;",
            Children = [with(capacity: 2), titleCluster, utilityCluster],
        };

        var primaryDir = isCall ? HierarchyDirection.Incoming : HierarchyDirection.Supertypes;
        var secondaryDir = isCall ? HierarchyDirection.Outgoing : HierarchyDirection.Subtypes;
        var primaryLabel = isCall ? owner.L("hierarchy.incoming") : owner.L("hierarchy.supertypes");
        var secondaryLabel = isCall ? owner.L("hierarchy.outgoing") : owner.L("hierarchy.subtypes");

        var dirRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;",
            Children =
            [
                with(capacity: 2),
                BuildDirectionButton(primaryLabel, primaryDir, "hierarchy-dir-primary", direction == primaryDir, palette),
                BuildDirectionButton(secondaryLabel, secondaryDir, "hierarchy-dir-secondary", direction == secondaryDir, palette),
            ],
        };

        var header = new Div
        {
            Class = "wb-hierarchy-header",
            Style = $"display:flex;flex-direction:column;gap:5px;padding:6px 8px;flex-shrink:0;border-bottom:1px solid {palette.BorderColor};",
            Children = [with(capacity: 2), topRow, dirRow],
        };
        header.Attributes["data-slot"] = "hierarchy-header";
        return header;
    }

    private Node BuildDirectionButton(
        string label,
        HierarchyDirection targetDirection,
        string slot,
        bool isActive,
        HierarchyThemePalette palette)
    {
        var bg = isActive ? palette.PillActiveBg : palette.PillBg;
        var fg = isActive ? palette.PillActiveFg : palette.MutedForeground;
        var borderColor = isActive
            ? palette.Accent
            : (palette.IsHighContrast ? palette.BorderColor : "transparent");

        var btn = Workbench.ActionButton(
            owner.L("hierarchy.switchDirection", label),
            isActive ? "wb-hierarchy-dir-btn wb-hierarchy-dir-active" : "wb-hierarchy-dir-btn",
            () => owner.TriggerSwitchHierarchyDirectionFromUi(targetDirection),
            new Text(label));
        btn.Style = $"height:20px;padding:0 8px;border-radius:4px;font-size:11px;font-weight:{(isActive ? "600" : "400")};background:{bg};color:{fg};border:1px solid {borderColor};justify-content:center;";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["data-direction"] = FormatDirectionAttr(targetDirection);
        btn.Attributes["data-active"] = isActive ? "true" : "false";
        btn.Attributes["aria-pressed"] = isActive ? "true" : "false";
        return btn;
    }

    private static Node BuildStatusBar(string message, HierarchyThemePalette palette)
    {
        var bar = new Div
        {
            Class = "wb-hierarchy-status",
            Style = $"padding:4px 10px;font-size:11px;color:{palette.MutedForeground};border-bottom:1px solid {palette.BorderColor};flex-shrink:0;",
            Children = [with(capacity: 1), new Text(message) { Class = "wb-truncate" }],
        };
        bar.Attributes["data-slot"] = "hierarchy-status-message";
        bar.Attributes["title"] = message;
        return bar;
    }

    // ---- Tree Body ----

    private Node BuildTreeBody(
        HierarchyKind kind,
        HierarchyDirection direction,
        HierarchyItem? root,
        bool isLoading,
        string? selectedNodeKey,
        HierarchyThemePalette palette)
    {
        if (root is null)
        {
            var emptyIcon = Workbench.Glyph(kind == HierarchyKind.CallHierarchy ? ArcIcons.GitCompareArrows : ArcIcons.Layers, 24);
            emptyIcon.Style = $"width:24px;height:24px;flex-shrink:0;pointer-events:none;color:{palette.MutedForeground};opacity:0.75;";

            var emptyState = new Div
            {
                Class = "wb-hierarchy-empty",
                Style = $"flex:1;min-height:0;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:10px;padding:20px 14px;text-align:center;color:{palette.MutedForeground};",
                Children =
                [
                    with(capacity: 2),
                    emptyIcon,
                    new Text(owner.L("hierarchy.empty"))
                    {
                        Style = "font-size:12px;line-height:1.5;",
                    },
                ],
            };
            emptyState.Attributes["data-slot"] = "hierarchy-empty-state";

            var emptyTree = new Div
            {
                Class = "wb-hierarchy-tree",
                Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow-y:auto;overflow-x:hidden;",
                Children = [with(capacity: 1), emptyState],
            };
            emptyTree.Attributes["data-slot"] = "hierarchy-tree";
            return emptyTree;
        }

        var rows = new NodeList(24);
        HashSet<string> ancestorIds = [with(StringComparer.Ordinal)];
        var rootKey = Workbench.BuildHierarchyRootNodeKey(root);

        AppendNodeAndDescendants(
            rows,
            nodeKey: rootKey,
            item: root,
            edge: null,
            depth: 0,
            kind: kind,
            direction: direction,
            isRootLoading: isLoading,
            selectedNodeKey: selectedNodeKey,
            ancestorIds: ancestorIds,
            palette: palette);

        var tree = new Div
        {
            Class = "wb-hierarchy-tree",
            Style = "flex:1;min-height:0;display:flex;flex-direction:column;overflow-y:auto;overflow-x:hidden;padding:3px 0;",
            Children = rows,
        };
        tree.Attributes["data-slot"] = "hierarchy-tree";
        tree.Attributes["role"] = "tree";
        tree.Attributes["aria-label"] = kind == HierarchyKind.CallHierarchy ? owner.L("hierarchy.callTreeAria") : owner.L("hierarchy.typeTreeAria");
        return tree;
    }

    private void AppendNodeAndDescendants(
        NodeList rows,
        string nodeKey,
        HierarchyItem item,
        HierarchyEdge? edge,
        int depth,
        HierarchyKind kind,
        HierarchyDirection direction,
        bool isRootLoading,
        string? selectedNodeKey,
        HashSet<string> ancestorIds,
        HierarchyThemePalette palette)
    {
        bool isCycleLeaf = depth > 0 && ancestorIds.Contains(item.Id);
        bool isExternalItem = string.IsNullOrWhiteSpace(item.FilePath);
        var loadedChildren = isCycleLeaf || isExternalItem
            ? null
            : owner.TryGetLoadedHierarchyChildrenOnUi(item.Id);
        bool isNodeLoading = owner.IsHierarchyItemLoadingOnUi(item.Id) || (depth == 0 && isRootLoading);
        bool isExpanded = !isCycleLeaf && !isExternalItem && owner.IsHierarchyNodeExpandedOnUi(nodeKey);

        // Expandable if not a cycle leaf, not external, within depth limit, and either not yet loaded or has children.
        bool canExpand = !isCycleLeaf
            && !isExternalItem
            && depth < MaxRenderDepth
            && (loadedChildren is null || loadedChildren.Count > 0 || isNodeLoading);

        rows.Add(BuildNodeRow(
            nodeKey,
            item,
            edge,
            depth,
            kind,
            direction,
            canExpand,
            isExpanded,
            isNodeLoading,
            isCycleLeaf,
            selectedNodeKey,
            palette));

        if (!isExpanded || isCycleLeaf || isExternalItem || depth >= MaxRenderDepth)
            return;

        if (loadedChildren is null)
            return;

        if (loadedChildren.Count == 0 && depth == 0 && !isNodeLoading)
        {
            var noResultsMsg = (kind, direction) switch
            {
                (HierarchyKind.CallHierarchy, HierarchyDirection.Incoming) => owner.L("hierarchy.noIncoming"),
                (HierarchyKind.CallHierarchy, HierarchyDirection.Outgoing) => owner.L("hierarchy.noOutgoing"),
                (HierarchyKind.TypeHierarchy, HierarchyDirection.Supertypes) => owner.L("hierarchy.noSupertypes"),
                _ => owner.L("hierarchy.noSubtypes"),
            };

            var emptyHint = new Div
            {
                Key = $"hierarchy-empty:{nodeKey}",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"padding:4px 8px 4px {24 + ((depth + 1) * 14)}px;font-size:11px;color:{palette.MutedForeground};"),
                Children = [with(capacity: 1), new Text(noResultsMsg)],
            };
            emptyHint.Attributes["data-slot"] = "hierarchy-no-results";
            rows.Add(emptyHint);
            return;
        }

        if (loadedChildren.Count == 0)
            return;

        ancestorIds.Add(item.Id);
        try
        {
            for (int i = 0; i < loadedChildren.Count; i++)
            {
                var childEdge = loadedChildren[i];
                var childKey = Workbench.BuildHierarchyChildNodeKey(nodeKey, childEdge.Target);
                AppendNodeAndDescendants(
                    rows,
                    nodeKey: childKey,
                    item: childEdge.Target,
                    edge: childEdge,
                    depth: depth + 1,
                    kind: kind,
                    direction: direction,
                    isRootLoading: false,
                    selectedNodeKey: selectedNodeKey,
                    ancestorIds: ancestorIds,
                    palette: palette);
            }
        }
        finally
        {
            ancestorIds.Remove(item.Id);
        }
    }

    private Node BuildNodeRow(
        string nodeKey,
        HierarchyItem item,
        HierarchyEdge? edge,
        int depth,
        HierarchyKind kind,
        HierarchyDirection direction,
        bool canExpand,
        bool isExpanded,
        bool isNodeLoading,
        bool isCycleLeaf,
        string? selectedNodeKey,
        HierarchyThemePalette palette)
    {
        bool isSelected = string.Equals(selectedNodeKey, nodeKey, StringComparison.Ordinal);
        var capturedKey = nodeKey;
        var capturedItem = item;

        // For Incoming Calls, edge.CallSites holds the exact lines inside the caller (`item.FilePath`).
        // For Outgoing Calls & Type Hierarchy, navigate to `item`'s own declaration line/column.
        HierarchyLocation? navigationCallSite = kind == HierarchyKind.CallHierarchy
            && direction == HierarchyDirection.Incoming
            && edge is { CallSites.Count: > 0 }
                ? edge.CallSites[0]
                : null;

        Node leadingToggle;
        if (canExpand)
        {
            var chevronIconDoc = isNodeLoading
                ? ArcIcons.LoaderCircle
                : (isExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight);
            var chevron = Workbench.Glyph(chevronIconDoc, 13, spin: isNodeLoading);
            chevron.Style = $"width:13px;height:13px;flex-shrink:0;pointer-events:none;color:{palette.MutedForeground};";

            var toggleBtn = new Button
            {
                Class = "wb-button wb-hierarchy-node-toggle",
                Style = "width:16px;height:18px;justify-content:center;border-radius:3px;flex-shrink:0;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    owner.TriggerToggleOrExpandHierarchyNodeFromUi(capturedKey, capturedItem);
                },
                Children = [with(capacity: 1), chevron],
            };
            toggleBtn.Attributes["type"] = "button";
            toggleBtn.Attributes["aria-label"] = isExpanded ? owner.L("hierarchy.collapse", item.Name) : owner.L("hierarchy.expand", item.Name);
            toggleBtn.Attributes["data-slot"] = "hierarchy-node-toggle";
            leadingToggle = toggleBtn;
        }
        else
        {
            leadingToggle = new Div { Style = "width:16px;height:18px;flex-shrink:0;" };
        }

        var kindIcon = BuildSymbolKindIcon(item.SymbolKind, palette);

        var nameText = new Text(item.Name)
        {
            Style = depth == 0
                ? $"font-size:12px;font-weight:600;color:{(isSelected ? palette.BrightForeground : palette.Foreground)};white-space:nowrap;flex-shrink:0;"
                : $"font-size:12px;color:{(isSelected ? palette.BrightForeground : palette.Foreground)};white-space:nowrap;flex-shrink:0;",
        };

        var detailLabel = BuildRowDetailLabel(item, navigationCallSite);
        var rowChildren = new NodeList(5)
        {
            leadingToggle,
            kindIcon,
            nameText,
        };

        if (!string.IsNullOrEmpty(detailLabel))
        {
            rowChildren.Add(new Text(detailLabel)
            {
                Class = "wb-truncate",
                Style = $"flex:1;min-width:0;font-size:11px;color:{palette.MutedForeground};margin-left:4px;",
            });
        }
        else
        {
            rowChildren.Add(new Div { Style = "flex:1;min-width:0;" });
        }

        if (isCycleLeaf)
        {
            var cycleBadge = new Text(owner.L("hierarchy.cycle"))
            {
                Style = $"font-size:10px;line-height:15px;padding:0 5px;border-radius:4px;background:{palette.CycleBadgeBg};color:{palette.CycleBadgeFg};flex-shrink:0;white-space:nowrap;",
            };
            cycleBadge.Attributes["data-slot"] = "hierarchy-cycle-badge";
            rowChildren.Add(cycleBadge);
        }
        else if (kind == HierarchyKind.CallHierarchy && edge is { CallSites.Count: > 0 })
        {
            var pillText = owner.L("hierarchy.callSites", edge.CallSites.Count);
            var pill = new Text(pillText)
            {
                Style = $"font-size:10px;line-height:15px;padding:0 5px;border-radius:4px;background:{palette.PillBg};color:{palette.MutedForeground};font-variant-numeric:tabular-nums;flex-shrink:0;white-space:nowrap;",
            };
            pill.Attributes["data-slot"] = "hierarchy-callsite-badge";
            rowChildren.Add(pill);
        }
        else if (edge is { RelationLabel.Length: > 0 })
        {
            var relBadge = new Text(edge.RelationLabel!)
            {
                Style = $"font-size:10px;line-height:15px;padding:0 5px;border-radius:4px;background:{palette.PillBg};color:{palette.MutedForeground};flex-shrink:0;white-space:nowrap;",
            };
            relBadge.Attributes["data-slot"] = "hierarchy-relation-badge";
            rowChildren.Add(relBadge);
        }

        int paddingLeft = 6 + (depth * 14);
        var bgStyle = isSelected ? $"background:{palette.SelectedBg};" : string.Empty;
        var borderStyle = isSelected && palette.IsHighContrast
            ? $"outline:1px solid {palette.SelectedBorder};outline-offset:-1px;"
            : string.Empty;

        var row = new Div
        {
            Key = "hier-row:" + nodeKey,
            Class = isSelected ? "wb-hierarchy-node-row wb-current" : "wb-hierarchy-node-row",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"display:flex;flex-direction:row;align-items:center;gap:4px;height:23px;flex-shrink:0;padding:0 6px 0 {paddingLeft}px;margin:0 4px;border-radius:4px;cursor:pointer;min-width:0;{bgStyle}{borderStyle}"),
            OnClick = _ => owner.TriggerNavigateToHierarchyItemFromUi(capturedKey, capturedItem, navigationCallSite),
            Children = rowChildren,
        };
        row.Attributes["role"] = "treeitem";
        row.Attributes["data-slot"] = "hierarchy-node-row";
        row.Attributes["data-symbol-name"] = item.Name;
        row.Attributes["data-symbol-kind"] = item.SymbolKind;
        row.Attributes["data-node-key"] = nodeKey;
        row.Attributes["data-depth"] = depth.ToString(CultureInfo.InvariantCulture);
        row.Attributes["data-selected"] = isSelected ? "true" : "false";
        row.Attributes["aria-selected"] = isSelected ? "true" : "false";
        if (isCycleLeaf)
            row.Attributes["data-cycle"] = "true";
        if (canExpand)
            row.Attributes["aria-expanded"] = isExpanded ? "true" : "false";

        var displayLine = navigationCallSite?.LineNumber ?? item.LineNumber;
        row.Attributes["title"] = string.IsNullOrWhiteSpace(item.FilePath)
            ? owner.L("hierarchy.externalWithName", item.Name)
            : string.Create(CultureInfo.InvariantCulture, $"{item.Name} — {item.FilePath}:{displayLine}");

        return row;
    }

    private string BuildRowDetailLabel(HierarchyItem item, HierarchyLocation? callSite)
    {
        if (string.IsNullOrWhiteSpace(item.FilePath))
            return string.IsNullOrWhiteSpace(item.Detail) ? owner.L("hierarchy.external") : item.Detail!;

        var relPath = owner.FormatHierarchyRelativePathOnUi(item.FilePath);
        int displayLine = callSite?.LineNumber ?? item.LineNumber;
        var locPart = string.Create(CultureInfo.InvariantCulture, $"{relPath}:{displayLine}");

        if (!string.IsNullOrWhiteSpace(item.ContainerName)
            && !string.Equals(item.ContainerName, relPath, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(item.ContainerName, Path.GetFileName(item.FilePath), StringComparison.OrdinalIgnoreCase))
        {
            return $"{item.ContainerName} · {locPart}";
        }

        return locPart;
    }

    private static Node BuildSymbolKindIcon(string symbolKind, HierarchyThemePalette palette)
    {
        var normalized = string.IsNullOrWhiteSpace(symbolKind)
            ? "symbol"
            : symbolKind.Trim().ToLowerInvariant();

        var (iconDoc, color) = normalized switch
        {
            "method" or "function" or "constructor" => (ArcIcons.Zap, palette.MethodColor),
            "class" => (ArcIcons.Box, palette.ClassColor),
            "interface" or "trait" => (ArcIcons.CircleDot, palette.InterfaceColor),
            "struct" => (ArcIcons.Layers, palette.StructColor),
            "enum" or "enummember" => (ArcIcons.List, palette.EnumColor),
            "type" => (ArcIcons.Box, palette.InterfaceColor),
            "module" or "file" or "namespace" => (ArcIcons.FileCode, palette.MutedForeground),
            _ => (ArcIcons.Code, palette.MutedForeground),
        };

        var glyph = Workbench.Glyph(iconDoc, 13);
        glyph.Style = $"width:13px;height:13px;flex-shrink:0;pointer-events:none;color:{color};";
        glyph.Attributes["data-slot"] = "hierarchy-node-icon";
        glyph.Attributes["data-symbol-kind"] = normalized;
        return glyph;
    }

    private static string FormatDirectionAttr(HierarchyDirection direction) => direction switch
    {
        HierarchyDirection.Incoming => "incoming",
        HierarchyDirection.Outgoing => "outgoing",
        HierarchyDirection.Supertypes => "supertypes",
        HierarchyDirection.Subtypes => "subtypes",
        _ => "incoming",
    };

    private static HierarchyThemePalette ResolvePalette(BuiltInColorThemeDescriptor theme)
    {
        bool isLight = theme.IsLight;
        bool isHc = theme.IsHighContrast;

        return new HierarchyThemePalette(
            SurfaceBg: isHc ? "#000000" : theme.Chrome,
            BorderColor: isHc ? "#6fc3df" : (isLight ? "#e0e0e0" : "#2b2b2b"),
            Foreground: isHc ? "#ffffff" : (isLight ? "#24292f" : "#cccccc"),
            MutedForeground: isHc ? "#d4d4d4" : (isLight ? "#656d76" : "#8c8c8c"),
            BrightForeground: isHc ? "#ffffff" : (isLight ? "#1f2328" : "#ffffff"),
            Accent: theme.Accent,
            SelectedBg: isHc ? "#000000" : (isLight ? "rgba(0,95,184,0.12)" : "rgba(255,255,255,0.10)"),
            SelectedBorder: isHc ? theme.Accent : "transparent",
            PillBg: isHc ? "#000000" : (isLight ? "rgba(0,0,0,0.05)" : "rgba(255,255,255,0.06)"),
            PillActiveBg: isHc ? theme.Accent : (isLight ? "rgba(0,95,184,0.14)" : "rgba(0,120,212,0.24)"),
            PillActiveFg: isHc ? "#000000" : (isLight ? "#005fb8" : "#ffffff"),
            MethodColor: isHc ? "#d69dff" : (isLight ? "#6f42c1" : "#b180d7"),
            ClassColor: isHc ? "#ffd866" : (isLight ? "#b35900" : "#ee9d28"),
            InterfaceColor: isHc ? "#75beff" : (isLight ? "#005fb8" : "#75beff"),
            StructColor: isHc ? "#73e6cb" : (isLight ? "#007e6e" : "#4ec9b0"),
            EnumColor: isHc ? "#ffe57f" : (isLight ? "#9a6700" : "#dcdcaa"),
            CycleBadgeBg: isHc ? "#000000" : (isLight ? "rgba(154,103,0,0.12)" : "rgba(204,167,0,0.18)"),
            CycleBadgeFg: isHc ? "#ffd866" : (isLight ? "#9a6700" : "#e5c07b"),
            IsLight: isLight,
            IsHighContrast: isHc);
    }
}
