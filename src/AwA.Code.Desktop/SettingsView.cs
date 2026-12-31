using System.Globalization;
using System.Text.Json;
using AwA.Arc;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code 1.150.0-style centered floating modal Settings overlay rendered via
/// <see cref="Workbench.RenderSettingsModalOverlayOnUi"/>.
/// Supports backdrop click / Escape dismissal, maximize/restore, pop-out to full editor tab,
/// and direct jump to active scope <c>settings.json</c>.
/// </summary>
internal sealed partial class SettingsModalOverlay(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is SettingsModalOverlay ov && ReferenceEquals(owner, ov.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((SettingsModalOverlay)other).owner;

    private void OnKeyDownCapture(KeyEvent e)
    {
        if (e.IsRepeat)
            return;

        if (e.PhysicalKey == PhysicalKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            if (owner.SettingsFilterMenuOpenState.Peek())
                owner.CloseSettingsFilterMenuOnUi();
            else
                owner.CloseSettingsModalOnUi();
        }
    }

    protected override Node Build()
    {
        bool maximized = owner.SettingsModalMaximizedState.Value;
        var activeScope = owner.ResolveEffectiveSettingsScope(owner.SettingsScopeState.Value);

        var openJsonBtn = BuildTitleBarButton(
            activeScope == SettingsScope.Workspace ? owner.L("settings.openWorkspaceJson") : owner.L("settings.openUserJson"),
            ArcIcons.FileCode,
            "settings-modal-open-json",
            () =>
            {
                owner.CloseSettingsModalOnUi();
                owner.OpenSettingsJsonInEditorOnUi(workspaceScope: activeScope == SettingsScope.Workspace);
            });

        var popoutBtn = BuildTitleBarButton(
            owner.L("settings.openInEditor"),
            ArcIcons.ExternalLink,
            "settings-modal-popout",
            owner.PopOutSettingsToEditorTabOnUi);

        var maximizeBtn = BuildTitleBarButton(
            maximized ? owner.L("settings.restore") : owner.L("settings.maximize"),
            maximized ? ArcIcons.Minimize2 : ArcIcons.Maximize2,
            "settings-modal-maximize",
            owner.ToggleSettingsModalMaximizedOnUi);

        var closeBtn = BuildTitleBarButton(
            owner.L("settings.close"),
            ArcIcons.X,
            "settings-modal-close",
            owner.CloseSettingsModalOnUi);

        var titleBar = new Div
        {
            Class = "wb-settings-modal-titlebar",
            Style = "display:flex;flex-direction:row;align-items:center;height:36px;flex-shrink:0;padding:0 10px 0 14px;gap:6px;border-bottom:1px solid var(--wb-border);background:var(--wb-editor);",
            Children =
            [
                Workbench.Glyph(ArcIcons.SlidersHorizontal, 14),
                new Text(owner.L("settings.title")) { Style = "font-size:12px;font-weight:500;color:var(--wb-text);" },
                new Div { Class = "wb-fill" },
                openJsonBtn,
                popoutBtn,
                maximizeBtn,
                closeBtn,
            ],
        };
        titleBar.Attributes["data-slot"] = "settings-modal-titlebar";

        var sizeStyle = maximized
            ? "width:96vw;height:92vh;"
            : "width:min(1040px,86vw);height:min(700px,84vh);";

        var modalCard = new Div
        {
            Class = maximized ? "wb-settings-modal wb-settings-modal-maximized" : "wb-settings-modal",
            Style = sizeStyle + "background:var(--wb-editor);border:1px solid var(--wb-border-strong);border-radius:8px;box-shadow:var(--wb-modal-shadow);display:flex;flex-direction:column;overflow:hidden;color:var(--wb-text);",
            OnClick = e => e.StopPropagation(),
            Children =
            [
                titleBar,
                new SettingsView(owner, SettingsPresentationMode.Modal) { Key = "settings-modal-body" },
            ],
        };
        modalCard.Attributes["data-slot"] = "settings-modal";
        modalCard.Attributes["role"] = "dialog";
        modalCard.Attributes["aria-modal"] = "true";
        modalCard.Attributes["aria-label"] = owner.L("settings.title");
        modalCard.Attributes["data-maximized"] = maximized ? "true" : "false";

        var backdrop = new Div
        {
            Class = "wb-settings-modal-backdrop",
            Style = "position:fixed;inset:0;z-index:70;background:rgba(0,0,0,0.48);display:flex;align-items:center;justify-content:center;",
            OnClick = _ => owner.CloseSettingsModalOnUi(),
            OnKeyDownCapture = OnKeyDownCapture,
            Children = [modalCard],
        };
        backdrop.Attributes["data-slot"] = "settings-modal-backdrop";
        return backdrop;
    }

    private static Node BuildTitleBarButton(string tooltip, SvgDocument icon, string slot, Action onClick)
    {
        var btn = Workbench.ActionButton(tooltip, "wb-tool", onClick, Workbench.Glyph(icon, 14));
        btn.Style = "width:24px;height:24px;border-radius:4px;color:var(--wb-text);";
        btn.Attributes["data-slot"] = slot;
        return new Tooltip
        {
            Key = slot,
            Content = tooltip,
            Side = Side.Bottom,
            Children = [btn],
        };
    }
}

/// <summary>
/// VS Code-style visual Settings view supporting three presentation modes:
/// - <see cref="SettingsPresentationMode.Modal"/>: Official VS Code 1.150.0 two-column floating modal body.
/// - <see cref="SettingsPresentationMode.EditorTab"/>: Full-pane Settings Editor tab with TOC + top bar.
/// - <see cref="SettingsPresentationMode.Sidebar"/>: Compact sidebar panel (preserves Wave 7 API/tests).
/// </summary>
internal sealed partial class SettingsView(Workbench owner, SettingsPresentationMode mode = SettingsPresentationMode.Sidebar) : Component
{
    private Workbench owner = owner;
    private SettingsPresentationMode mode = mode;

    protected override bool CanAdoptProps(Component other) =>
        other is SettingsView sv && ReferenceEquals(owner, sv.owner) && mode == sv.mode;

    protected override void AdoptProps(Component other)
    {
        var sv = (SettingsView)other;
        owner = sv.owner;
        mode = sv.mode;
    }

    internal static void RenderHeadingTools(Workbench owner, NodeList heading)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(heading);

        var activeScope = owner.ResolveEffectiveSettingsScope(owner.SettingsScopeState.Value);
        bool openWorkspace = activeScope == SettingsScope.Workspace;

        heading.Add(BuildHeadingTool(
            openWorkspace ? owner.L("settings.openWorkspaceJson") : owner.L("settings.openUserJson"),
            ArcIcons.FileCode,
            () => owner.OpenSettingsJsonInEditorOnUi(workspaceScope: openWorkspace),
            slot: "settings-heading-open-json"));

        heading.Add(BuildHeadingTool(
            owner.L("settings.openKeybindings"),
            ArcIcons.Keyboard,
            owner.OpenKeybindingsJsonInEditorOnUi,
            slot: "settings-heading-open-keybindings"));

        heading.Add(BuildHeadingTool(
            owner.L("settings.reload"),
            ArcIcons.RefreshCw,
            owner.TriggerReloadSettingsFromUi,
            slot: "settings-heading-reload"));
    }

    protected override Node Build()
    {
        var requestedScope = owner.SettingsScopeState.Value;
        var searchQuery = owner.SettingsSearchQueryState.Value;
        _ = owner.SettingsUiRevisionState.Value;
        var feedback = owner.SettingsFeedbackState.Value;
        var isWriting = owner.SettingsWritingState.Value;
        var currentFolder = owner.ExplorerFolderState.Value;

        bool hasWorkspace = owner.HasWorkspaceSettingsScope;
        var activeScope = owner.ResolveEffectiveSettingsScope(requestedScope);

        if (mode == SettingsPresentationMode.Sidebar)
            return BuildCompactSidebarView(activeScope, hasWorkspace, currentFolder, searchQuery, feedback, isWriting);

        return BuildFullVsCodeView(activeScope, hasWorkspace, currentFolder, searchQuery, feedback, isWriting);
    }

    // =========================================================================
    // FULL VS CODE 1.150.0 LAYOUT (MODAL & EDITOR TAB MODES)
    // =========================================================================

    private Node BuildFullVsCodeView(
        SettingsScope activeScope,
        bool hasWorkspace,
        string currentFolder,
        string searchQuery,
        SettingsFeedbackBanner? feedback,
        bool isWriting)
    {
        var activeCategory = owner.SettingsActiveCategoryState.Value;
        var expandedToc = owner.SettingsExpandedTocNodesState.Value;
        bool filterMenuOpen = owner.SettingsFilterMenuOpenState.Value;

        var toc = owner.BuildSettingsTocTree();
        bool isSearching = !string.IsNullOrWhiteSpace(searchQuery);
        var items = owner.BuildSettingsItemViewModels(
            activeScope,
            searchQuery,
            categoryFilterId: isSearching ? null : activeCategory);
        bool showTrustCard = Workbench.MatchesWorkspaceTrustSearch(
            searchQuery,
            categoryFilterId: isSearching ? null : activeCategory);

        var rootChildren = new NodeList();

        if (mode == SettingsPresentationMode.EditorTab)
            rootChildren.Add(BuildEditorTabTopBar(activeScope));

        rootChildren.Add(BuildFullSearchRow(searchQuery, filterMenuOpen));
        rootChildren.Add(BuildFullScopeAndBackupBar(activeScope, hasWorkspace));
        if (activeScope == SettingsScope.User)
            rootChildren.Add(BuildDisplayLanguageRow(24));

        if (feedback is not null)
            rootChildren.Add(BuildFeedbackBanner(feedback, horizontalMargin: 24));
        else if (TryBuildScopeDiagnosticBanner(activeScope, horizontalMargin: 24) is { } diagBanner)
            rootChildren.Add(diagBanner);

        if (hasWorkspace && activeScope == SettingsScope.Workspace && !owner.IsWorkspaceTrusted)
        {
            var untrustedHint = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;margin:8px 24px 0;padding:6px 10px;border-radius:4px;background:var(--wb-warn-bg);border:1px solid var(--wb-warn-border);font-size:12px;color:var(--wb-warn-fg);flex-shrink:0;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Shield, 13),
                    new Text(owner.L("settings.restrictedHint"))
                    {
                        Style = "flex:1;min-width:0;white-space:normal;",
                    },
                ],
            };
            untrustedHint.Attributes["data-slot"] = "settings-workspace-untrusted-hint";
            rootChildren.Add(untrustedHint);
        }

        var twoColumnBody = new Div
        {
            Class = "wb-settings-full-body",
            Style = "display:flex;flex-direction:row;flex:1;min-height:0;min-width:0;overflow:hidden;",
            Children =
            [
                BuildTocTreePane(toc, activeCategory, expandedToc, isSearching),
                BuildFullSettingsContentPane(
                    toc,
                    activeCategory,
                    activeScope,
                    hasWorkspace,
                    currentFolder,
                    items,
                    showTrustCard,
                    isWriting,
                    isSearching,
                    searchQuery),
            ],
        };
        rootChildren.Add(twoColumnBody);

        var panel = new Div
        {
            Class = mode == SettingsPresentationMode.EditorTab
                ? "wb-settings-panel wb-settings-editor-page"
                : "wb-settings-panel wb-settings-modal-body",
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;width:100%;height:100%;background:var(--wb-editor);color:var(--wb-text);",
            Children = rootChildren,
        };
        panel.Attributes["data-slot"] = mode == SettingsPresentationMode.EditorTab
            ? "settings-editor-page"
            : "settings-modal-content";
        panel.Attributes["data-scope"] = activeScope == SettingsScope.Workspace ? "workspace" : "user";
        panel.Attributes["data-category"] = activeCategory;
        return panel;
    }

    private Node BuildEditorTabTopBar(SettingsScope activeScope)
    {
        var openJsonBtn = Workbench.ActionButton(
            activeScope == SettingsScope.Workspace ? owner.L("settings.openWorkspaceJson") : owner.L("settings.openUserJson"),
            "wb-tool",
            () => owner.OpenSettingsJsonInEditorOnUi(workspaceScope: activeScope == SettingsScope.Workspace),
            Workbench.Glyph(ArcIcons.FileCode, 14));
        openJsonBtn.Attributes["data-slot"] = "settings-tab-open-json";

        var openModalBtn = Workbench.ActionButton(
            owner.L("settings.openModal"),
            "wb-tool",
            () =>
            {
                owner.CloseSettingsEditorTabOnUi();
                owner.OpenSettingsModalOnUi();
            },
            Workbench.Glyph(ArcIcons.Maximize2, 14));
        openModalBtn.Attributes["data-slot"] = "settings-tab-open-modal";

        var closeTabBtn = Workbench.ActionButton(
            owner.L("settings.closeEditor"),
            "wb-tool",
            owner.CloseSettingsEditorTabOnUi,
            Workbench.Glyph(ArcIcons.X, 14));
        closeTabBtn.Attributes["data-slot"] = "settings-tab-close";

        var bar = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;height:36px;flex-shrink:0;padding:0 16px;gap:8px;border-bottom:1px solid var(--wb-border);background:var(--wb-chrome);",
            Children =
            [
                Workbench.Glyph(ArcIcons.SlidersHorizontal, 14),
                new Text(owner.L("settings.title")) { Style = "font-size:13px;font-weight:600;color:var(--wb-text-bright);" },
                new Div { Class = "wb-fill" },
                openJsonBtn,
                openModalBtn,
                closeTabBtn,
            ],
        };
        bar.Attributes["data-slot"] = "settings-editor-topbar";
        return bar;
    }

    private Node BuildFullSearchRow(string searchQuery, bool filterMenuOpen)
    {
        bool hasModifiedFilter = searchQuery.Contains("@modified", StringComparison.OrdinalIgnoreCase);

        var trailingButtons = new NodeList();
        if (!string.IsNullOrEmpty(searchQuery))
        {
            var clearBtn = Workbench.ActionButton(
                owner.L("settings.clearQuery"),
                "wb-problems-input-clear",
                () => owner.SetSettingsSearchQuery(""),
                Workbench.Glyph(ArcIcons.X, 13));
            clearBtn.Attributes["data-slot"] = "settings-search-clear";
            trailingButtons.Add(clearBtn);
        }

        var modifiedToggleBtn = Workbench.ActionButton(
            hasModifiedFilter ? owner.L("settings.hideModifiedFilter") : owner.L("settings.showModified"),
            "wb-tool",
            () => owner.AppendSettingsSearchFilterTokenOnUi("@modified"),
            Workbench.Glyph(ArcIcons.ListFilter, 14));
        modifiedToggleBtn.Style = hasModifiedFilter
            ? "width:22px;height:22px;border-radius:3px;background:var(--wb-selection-bg);color:var(--wb-selection-fg);"
            : "width:22px;height:22px;border-radius:3px;color:var(--wb-muted);";
        modifiedToggleBtn.Attributes["data-slot"] = "settings-filter-modified";
        modifiedToggleBtn.Attributes["data-active"] = hasModifiedFilter ? "true" : "false";
        trailingButtons.Add(modifiedToggleBtn);

        var filterMenuBtn = Workbench.ActionButton(
            owner.L("settings.filters"),
            "wb-tool",
            owner.ToggleSettingsFilterMenuOnUi,
            Workbench.Glyph(ArcIcons.Filter, 14));
        filterMenuBtn.Style = filterMenuOpen
            ? "width:22px;height:22px;border-radius:3px;background:var(--wb-surface-elevated);color:var(--wb-text-bright);"
            : "width:22px;height:22px;border-radius:3px;color:var(--wb-muted);";
        filterMenuBtn.Attributes["data-slot"] = "settings-filter-menu-btn";
        filterMenuBtn.Attributes["aria-expanded"] = filterMenuOpen ? "true" : "false";
        trailingButtons.Add(filterMenuBtn);

        var trailingWrap = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
            Children = trailingButtons,
        };

        var searchAttrs = new AttributeDictionary
        {
            ["data-slot"] = "settings-search-input",
            ["aria-label"] = owner.L("settings.search"),
        };

        var searchInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Value = searchQuery,
            Placeholder = owner.L("settings.search"),
            ValueChanged = owner.SetSettingsSearchQuery,
            Trailing = trailingWrap,
            Rest = searchAttrs,
        };

        var rowChildren = new NodeList
        {
            new Div { Style = "width:100%;min-width:0;", Children = [searchInput] },
        };

        if (filterMenuOpen)
        {
            rowChildren.Add(BuildFilterPresetMenu());
        }

        var row = new Div
        {
            Style = "display:flex;flex-direction:column;gap:6px;padding:12px 24px 8px;flex-shrink:0;min-width:0;",
            Children = rowChildren,
        };
        row.Attributes["data-slot"] = "settings-full-search-row";
        return row;
    }

    private Node BuildFilterPresetMenu()
    {
        (string Token, string Label, string Desc)[] presets =
        [
            ("@modified", "@modified", owner.L("settings.filter.modified")),
            ("@ext:", "@ext:", owner.L("settings.filter.extension")),
            ("@id:", "@id:", owner.L("settings.filter.key")),
            ("@feature:terminal", "@feature:terminal", owner.L("settings.filter.terminal")),
            ("@feature:debug", "@feature:debug", owner.L("settings.filter.debug")),
        ];

        var items = new NodeList();
        for (int i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            var btn = Workbench.ActionButton(
                $"{preset.Label} — {preset.Desc}",
                "wb-ext-btn",
                () => owner.AppendSettingsSearchFilterTokenOnUi(preset.Token),
                new Text(preset.Label) { Style = "font-size:11px;font-weight:600;color:var(--wb-link);" },
                new Text(preset.Desc) { Style = "font-size:11px;color:var(--wb-muted);" });
            btn.Style = "height:24px;padding:0 8px;gap:6px;border-radius:3px;";
            btn.Attributes["data-slot"] = "settings-filter-preset";
            btn.Attributes["data-filter-token"] = preset.Token;
            items.Add(btn);
        }

        var menu = new Div
        {
            Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;gap:6px;padding:6px 8px;border-radius:4px;background:var(--wb-surface);border:1px solid var(--wb-border-strong);",
            Children = items,
        };
        menu.Attributes["data-slot"] = "settings-filter-menu";
        return menu;
    }

    private Node BuildFullScopeAndBackupBar(SettingsScope activeScope, bool hasWorkspace)
    {
        bool userActive = activeScope == SettingsScope.User;
        bool wsActive = activeScope == SettingsScope.Workspace;

        var userTab = BuildFullScopeTabButton(
            label: owner.L("settings.user"),
            tooltip: owner.L("settings.userPath", owner.UserSettingsFilePath),
            slot: "settings-scope-user",
            active: userActive,
            disabled: false,
            onClick: () => owner.SetSettingsScope(SettingsScope.User));

        var workspaceTab = BuildFullScopeTabButton(
            label: owner.L("settings.workspace"),
            tooltip: hasWorkspace
                ? owner.L("settings.workspacePath", owner.WorkspaceSettingsFilePath)
                : owner.L("settings.noWorkspace"),
            slot: "settings-scope-workspace",
            active: wsActive,
            disabled: !hasWorkspace,
            onClick: () =>
            {
                if (hasWorkspace)
                    owner.SetSettingsScope(SettingsScope.Workspace);
            });

        var tabsChildren = new NodeList { userTab, workspaceTab };
        if (!hasWorkspace)
        {
            var disabledNote = new Text(owner.L("settings.noWorkspace"))
            {
                Style = "font-size:11px;color:var(--wb-subtle);margin-left:6px;",
            };
            disabledNote.Attributes["data-slot"] = "settings-workspace-disabled-reason";
            tabsChildren.Add(disabledNote);
        }

        var scopeTabs = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;min-width:0;",
            Children = tabsChildren,
        };
        scopeTabs.Attributes["data-slot"] = "settings-scope-bar";
        scopeTabs.Attributes["role"] = "tablist";

        var backupBtn = Workbench.ActionButton(
            owner.L("settings.backupHint"),
            "wb-dialog-button wb-primary",
            owner.TriggerExportSettingsBackupFromUi,
            new Text(owner.L("settings.backup")));
        backupBtn.Style = "background:var(--wb-accent);color:#ffffff;border-radius:3px;padding:4px 12px;font-size:12px;height:26px;justify-content:center;";
        backupBtn.Attributes["data-slot"] = "settings-backup-btn";

        var bar = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;padding:0 24px 10px;border-bottom:1px solid var(--wb-border);flex-shrink:0;",
            Children = [scopeTabs, backupBtn],
        };
        bar.Attributes["data-slot"] = "settings-scope-backup-bar";
        return bar;
    }

    private static Button BuildFullScopeTabButton(
        string label,
        string tooltip,
        string slot,
        bool active,
        bool disabled,
        Action onClick)
    {
        var btn = Workbench.ActionButton(tooltip, "", onClick, new Text(label));
        btn.Disabled = disabled;
        btn.Style = active
            ? "padding:4px 12px;height:26px;border-radius:3px 3px 0 0;background:var(--wb-surface-elevated);border-bottom:2px solid var(--wb-accent);color:var(--wb-text-bright);font-size:12px;font-weight:600;justify-content:center;"
            : disabled
                ? "padding:4px 12px;height:26px;border-radius:3px 3px 0 0;background:transparent;border-bottom:2px solid transparent;color:var(--wb-disabled);font-size:12px;opacity:0.55;justify-content:center;"
                : "padding:4px 12px;height:26px;border-radius:3px 3px 0 0;background:transparent;border-bottom:2px solid transparent;color:var(--wb-text);font-size:12px;justify-content:center;";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["role"] = "tab";
        btn.Attributes["aria-selected"] = active ? "true" : "false";
        btn.Attributes["data-active"] = active ? "true" : "false";
        btn.Attributes["data-disabled"] = disabled ? "true" : "false";
        return btn;
    }

    private Node BuildTocTreePane(
        IReadOnlyList<SettingsTocNode> toc,
        string activeCategory,
        HashSet<string> expandedToc,
        bool isSearching)
    {
        var rows = new NodeList();
        for (int i = 0; i < toc.Count; i++)
        {
            var node = toc[i];
            bool hasChildren = node.Children.Count > 0;
            bool isExpanded = hasChildren && expandedToc.Contains(node.Id);
            bool isActive = !isSearching && string.Equals(activeCategory, node.Id, StringComparison.Ordinal);

            rows.Add(BuildTocRow(node, depth: 0, hasChildren, isExpanded, isActive));

            if (isExpanded)
            {
                for (int j = 0; j < node.Children.Count; j++)
                {
                    var child = node.Children[j];
                    bool childActive = !isSearching && string.Equals(activeCategory, child.Id, StringComparison.Ordinal);
                    rows.Add(BuildTocRow(child, depth: 1, hasChildren: false, isExpanded: false, isActive: childActive));
                }
            }
        }

        var pane = new Div
        {
            Class = "wb-settings-toc",
            Style = "display:flex;flex-direction:column;width:220px;flex-shrink:0;border-right:1px solid var(--wb-border);overflow-y:auto;overflow-x:hidden;padding:10px 8px;gap:1px;background:var(--wb-editor);",
            Children = rows,
        };
        pane.Attributes["data-slot"] = "settings-toc";
        pane.Attributes["role"] = "tree";
        return pane;
    }

    private Node BuildTocRow(
        SettingsTocNode node,
        int depth,
        bool hasChildren,
        bool isExpanded,
        bool isActive)
    {
        var capturedId = node.Id;
        var rowChildren = new NodeList();

        if (depth == 0)
        {
            if (hasChildren)
            {
                var chevronBtn = Workbench.ActionButton(
                    isExpanded ? owner.L("settings.collapse", node.Label) : owner.L("settings.expand", node.Label),
                    "wb-tool",
                    () => owner.ToggleSettingsTocExpandOnUi(capturedId),
                    Workbench.Glyph(isExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight, 13));
                chevronBtn.Style = "width:18px;height:20px;color:var(--wb-muted);flex-shrink:0;";
                chevronBtn.Attributes["data-slot"] = "settings-toc-toggle";
                chevronBtn.Attributes["data-category-id"] = capturedId;
                chevronBtn.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
                rowChildren.Add(chevronBtn);
            }
            else
            {
                rowChildren.Add(new Div { Style = "width:18px;height:20px;flex-shrink:0;" });
            }
        }

        var selectBtn = Workbench.ActionButton(
            node.Label,
            "",
            () =>
            {
                if (!string.IsNullOrEmpty(owner.SettingsSearchQueryState.Peek()))
                    owner.SetSettingsSearchQuery("");
                owner.SelectSettingsCategoryOnUi(capturedId);
            },
            new Text(node.Label) { Class = "wb-truncate" });
        selectBtn.Style = isActive
            ? "flex:1;min-width:0;height:24px;padding:0 6px;font-size:13px;font-weight:600;color:var(--wb-selection-fg);background:transparent;"
            : "flex:1;min-width:0;height:24px;padding:0 6px;font-size:13px;font-weight:400;color:var(--wb-text);background:transparent;";
        selectBtn.Attributes["data-slot"] = "settings-toc-item";
        selectBtn.Attributes["data-category-id"] = capturedId;
        selectBtn.Attributes["data-active"] = isActive ? "true" : "false";
        rowChildren.Add(selectBtn);

        var padLeft = depth == 0 ? 4 : 26;
        var rowBg = isActive ? "var(--wb-selection-bg)" : "transparent";
        var rowBorder = isActive ? "1px solid var(--wb-accent)" : "1px solid transparent";

        var row = new Div
        {
            Key = $"toc:{node.Id}",
            Style = $"display:flex;flex-direction:row;align-items:center;height:26px;padding-left:{padLeft}px;padding-right:4px;border-radius:4px;background:{rowBg};border:{rowBorder};min-width:0;",
            Children = rowChildren,
        };
        row.Attributes["data-slot"] = "settings-toc-row";
        row.Attributes["data-category-id"] = capturedId;
        row.Attributes["data-active"] = isActive ? "true" : "false";
        return row;
    }

    private Node BuildFullSettingsContentPane(
        IReadOnlyList<SettingsTocNode> toc,
        string activeCategory,
        SettingsScope activeScope,
        bool hasWorkspace,
        string currentFolder,
        IReadOnlyList<SettingsItemViewModel> items,
        bool showTrustCard,
        bool isWriting,
        bool isSearching,
        string searchQuery)
    {
        var contentChildren = new NodeList();

        var headingText = isSearching
            ? owner.L("settings.results", items.Count)
            : owner.ResolveSettingsCategoryDisplayTitle(activeCategory, toc);

        var headingNode = new Div
        {
            Style = "font-size:20px;font-weight:600;color:var(--wb-text-bright);margin-bottom:14px;",
            Children = [new Text(headingText)],
        };
        headingNode.Attributes["data-slot"] = "settings-category-heading";
        contentChildren.Add(headingNode);

        if (items.Count == 0 && !showTrustCard)
        {
            var clearBtn = Workbench.ActionButton(
                owner.L("settings.clearSearchFilter"),
                "wb-ext-btn",
                () => owner.SetSettingsSearchQuery(""),
                new Text(owner.L("settings.clearSearch")));
            clearBtn.Attributes["data-slot"] = "settings-empty-clear";

            var empty = new Div
            {
                Style = "display:flex;flex-direction:column;align-items:flex-start;gap:10px;padding:12px 4px;color:var(--wb-muted);font-size:13px;",
                Children =
                [
                    new Text(isSearching
                        ? owner.L("settings.noResults", searchQuery.Trim())
                        : owner.L("settings.categoryEmpty")) { Style = "white-space:normal;" },
                    isSearching ? clearBtn : null,
                ],
            };
            empty.Attributes["data-slot"] = "settings-empty";
            contentChildren.Add(empty);
        }
        else
        {
            for (int i = 0; i < items.Count; i++)
            {
                contentChildren.Add(BuildFullSettingItemRow(items[i], activeScope, isWriting, isSearching));
            }

            if (showTrustCard)
            {
                contentChildren.Add(BuildWorkspaceTrustCard(hasWorkspace, currentFolder, fullMode: true));
            }
        }

        var scroll = new Div
        {
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow-y:auto;overflow-x:hidden;padding:16px 28px 28px;",
            Children = contentChildren,
        };
        scroll.Attributes["data-slot"] = "settings-list";
        return scroll;
    }

    private Node BuildFullSettingItemRow(
        SettingsItemViewModel vm,
        SettingsScope activeScope,
        bool isWriting,
        bool showPrefix)
    {
        var desc = vm.Descriptor;
        var key = desc.Key;
        bool controlDisabled = isWriting || vm.DisabledInCurrentScope;

        var titleChildren = new NodeList();
        if ((showPrefix || !string.IsNullOrWhiteSpace(desc.OwnerId)) && !string.IsNullOrWhiteSpace(desc.CategoryPrefix))
        {
            titleChildren.Add(new Text($"{desc.CategoryPrefix}: ")
            {
                Style = "font-size:13px;font-weight:400;color:var(--wb-muted);",
            });
        }

        titleChildren.Add(new Text(desc.Title)
        {
            Style = "font-size:13px;font-weight:600;color:var(--wb-text-bright);",
        });

        if (vm.IsModified)
        {
            var modifiedBadge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-ok",
                Children = [new Text(owner.L("settings.modified"))],
            };
            modifiedBadge.Attributes["data-slot"] = "settings-item-modified";
            modifiedBadge.Attributes["data-setting-key"] = key;
            titleChildren.Add(modifiedBadge);
        }
        else if (vm.InheritedFromUserOverride)
        {
            var inheritedBadge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-muted",
                Children = [new Text(owner.L("settings.inherited"))],
            };
            inheritedBadge.Attributes["data-slot"] = "settings-item-inherited";
            inheritedBadge.Attributes["data-setting-key"] = key;
            titleChildren.Add(inheritedBadge);
        }

        if (vm.DisabledInCurrentScope)
        {
            var userOnlyBadge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-muted",
                Children = [new Text(owner.L("settings.userOnly"))],
            };
            userOnlyBadge.Attributes["data-slot"] = "settings-item-user-only";
            titleChildren.Add(userOnlyBadge);
        }

        titleChildren.Add(new Div { Class = "wb-fill" });

        if (vm.HasScopeOverride)
        {
            var resetBtn = Workbench.ActionButton(
                owner.L("settings.reset", key),
                "wb-tool",
                () =>
                {
                    if (!isWriting)
                        owner.TriggerResetSettingFromUi(key, activeScope);
                },
                Workbench.Glyph(ArcIcons.RotateCcw, 13));
            resetBtn.Disabled = isWriting;
            resetBtn.Style = "width:22px;height:22px;color:var(--wb-text);";
            resetBtn.Attributes["data-slot"] = "settings-item-reset";
            resetBtn.Attributes["data-setting-key"] = key;
            titleChildren.Add(resetBtn);
        }

        var editJsonBtn = Workbench.ActionButton(
            owner.L("settings.editKeyJson", key),
            "wb-tool",
            () =>
            {
                if (mode == SettingsPresentationMode.Modal)
                    owner.CloseSettingsModalOnUi();
                owner.OpenSettingsJsonInEditorOnUi(workspaceScope: activeScope == SettingsScope.Workspace);
            },
            Workbench.Glyph(ArcIcons.FileCode, 13));
        editJsonBtn.Style = "width:22px;height:22px;color:var(--wb-subtle);";
        editJsonBtn.Attributes["data-slot"] = "settings-item-edit-json";
        editJsonBtn.Attributes["data-setting-key"] = key;
        titleChildren.Add(editJsonBtn);

        var titleRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;",
            Children = titleChildren,
        };

        var bodyChildren = new NodeList { titleRow };

        if (desc.ControlKind == SettingControlKind.Boolean)
        {
            bool currentVal = ReadBool(vm.EffectiveValue, ReadBool(vm.DefaultValue, fallback: false));
            var checkboxRest = new AttributeDictionary
            {
                ["data-setting-key"] = key,
                ["aria-label"] = $"{desc.Title} ({key})",
            };

            var checkbox = new Checkbox
            {
                Checked = currentVal,
                Disabled = controlDisabled,
                CheckedChanged = next =>
                {
                    if (next == currentVal)
                        return;
                    owner.TriggerUpdateSettingFromUi(key, AotJson.Element(next), activeScope);
                },
                Rest = checkboxRest,
            };

            var descText = new Text(desc.Description)
            {
                Style = "font-size:12.5px;color:var(--wb-text);line-height:1.5;white-space:normal;flex:1;min-width:0;",
                OnClick = _ =>
                {
                    if (!controlDisabled)
                        owner.TriggerUpdateSettingFromUi(key, AotJson.Element(!currentVal), activeScope);
                },
            };

            var boolRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:flex-start;gap:8px;margin-top:4px;min-width:0;",
                Children = [checkbox, descText],
            };
            boolRow.Attributes["data-slot"] = "settings-item-control";
            boolRow.Attributes["data-setting-key"] = key;
            bodyChildren.Add(boolRow);
        }
        else
        {
            bodyChildren.Add(new Text(desc.Description)
            {
                Style = "font-size:12.5px;color:var(--wb-text);line-height:1.5;white-space:normal;margin-top:2px;",
            });

            var controlNode = BuildFullNonBooleanControl(vm, activeScope, controlDisabled);
            var controlWrap = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;margin-top:6px;min-width:0;",
                Children = [controlNode],
            };
            controlWrap.Attributes["data-slot"] = "settings-item-control";
            controlWrap.Attributes["data-setting-key"] = key;
            bodyChildren.Add(controlWrap);
        }

        var leftBorderColor = vm.IsModified ? "var(--wb-accent)" : "transparent";
        var row = new Div
        {
            Key = $"full-setting:{activeScope}:{key}",
            Style = $"display:flex;flex-direction:column;gap:2px;padding:8px 12px 12px 12px;margin-bottom:6px;border-left:2px solid {leftBorderColor};border-radius:2px;background:transparent;",
            Children = bodyChildren,
        };
        row.Attributes["data-slot"] = "settings-item";
        row.Attributes["data-setting-key"] = key;
        row.Attributes["data-modified"] = vm.IsModified ? "true" : "false";
        row.Attributes["data-has-override"] = vm.HasScopeOverride ? "true" : "false";
        row.Attributes["data-disabled-in-scope"] = vm.DisabledInCurrentScope ? "true" : "false";
        return row;
    }

    private Node BuildFullNonBooleanControl(SettingsItemViewModel vm, SettingsScope activeScope, bool controlDisabled)
    {
        var desc = vm.Descriptor;
        var key = desc.Key;

        switch (desc.ControlKind)
        {
            case SettingControlKind.Number:
            {
                double defaultNum = ReadDouble(vm.DefaultValue, desc.Minimum ?? 0);
                double currentNum = ReadDouble(vm.EffectiveValue, defaultNum);
                var rest = new AttributeDictionary
                {
                    ["data-setting-key"] = key,
                    ["aria-label"] = $"{desc.Title} ({key})",
                };
                var numberField = new NumberField
                {
                    Value = currentNum,
                    DefaultValue = defaultNum,
                    Min = desc.Minimum,
                    Max = desc.Maximum,
                    Step = desc.Step,
                    Size = ControlSize.Small,
                    Disabled = controlDisabled,
                    ValueChanged = next =>
                    {
                        var serialized = SerializeNumericSetting(desc, next);
                        if (Workbench.JsonElementsEqual(serialized, vm.EffectiveValue))
                            return;
                        owner.TriggerUpdateSettingFromUi(key, serialized, activeScope);
                    },
                    Rest = rest,
                };
                return new Div
                {
                    Style = "width:240px;max-width:100%;",
                    Children = [numberField],
                };
            }

            case SettingControlKind.Enum:
            {
                var select = BuildEnumSelectControl(vm, activeScope, controlDisabled);
                return new Div
                {
                    Style = "width:240px;max-width:100%;",
                    Children = [select],
                };
            }

            case SettingControlKind.String:
            {
                string defaultStr = ReadString(vm.DefaultValue, string.Empty);
                string currentStr = ReadString(vm.EffectiveValue, defaultStr);
                if (desc.InputHint == SettingInputHint.FontFamily)
                {
                    return new Div
                    {
                        Style = "width:420px;max-width:100%;",
                        Children = [BuildFontFamilyInput(desc, currentStr, activeScope, controlDisabled, $"font-input:{activeScope}:{key}")],
                    };
                }
                return new Div
                {
                    Style = "width:380px;max-width:100%;",
                    Children =
                    [
                        new SettingsStringInput(
                            owner,
                            key,
                            desc.Title,
                            currentStr,
                            desc.Placeholder,
                            activeScope,
                            controlDisabled)
                        {
                            Key = $"str-input:{activeScope}:{key}",
                        },
                    ],
                };
            }

            default:
            {
                var rawPreview = vm.EffectiveValue is { } el ? el.GetRawText() : "{}";
                if (rawPreview.Length > 80)
                    rawPreview = rawPreview[..77] + "...";

                var openBtn = Workbench.ActionButton(
                    owner.L("settings.editKeyJson", key),
                    "wb-ext-btn",
                    () =>
                    {
                        if (mode == SettingsPresentationMode.Modal)
                            owner.CloseSettingsModalOnUi();
                        owner.OpenSettingsJsonInEditorOnUi(workspaceScope: activeScope == SettingsScope.Workspace);
                    },
                    Workbench.Glyph(ArcIcons.FileCode, 12),
                    new Text(owner.L("settings.editJson")));
                openBtn.Attributes["data-slot"] = "settings-item-json-btn";
                openBtn.Attributes["data-setting-key"] = key;

                return new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:8px;min-width:0;",
                    Children =
                    [
                        openBtn,
                        new Text(rawPreview) { Class = "wb-truncate", Style = "font-size:11px;color:var(--wb-subtle);" },
                    ],
                };
            }
        }
    }

    // =========================================================================
    // COMPACT SIDEBAR LAYOUT (WAVE 7 BACKWARD-COMPATIBLE MODE)
    // =========================================================================

    private Node BuildCompactSidebarView(
        SettingsScope activeScope,
        bool hasWorkspace,
        string currentFolder,
        string searchQuery,
        SettingsFeedbackBanner? feedback,
        bool isWriting)
    {
        var items = owner.BuildSettingsItemViewModels(activeScope, searchQuery);
        bool showTrustCard = Workbench.MatchesWorkspaceTrustSearch(searchQuery);

        var rootChildren = new NodeList
        {
            BuildSidebarHeaderArea(activeScope, hasWorkspace, searchQuery),
        };

        if (feedback is not null)
            rootChildren.Add(BuildFeedbackBanner(feedback, horizontalMargin: 8));
        else if (TryBuildScopeDiagnosticBanner(activeScope, horizontalMargin: 8) is { } diagBanner)
            rootChildren.Add(diagBanner);

        rootChildren.Add(BuildSidebarSettingsList(activeScope, hasWorkspace, currentFolder, items, showTrustCard, isWriting, searchQuery));

        var panel = new Div
        {
            Class = "wb-settings-panel",
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;width:100%;",
            Children = rootChildren,
        };
        panel.Attributes["data-slot"] = "settings-panel";
        panel.Attributes["data-scope"] = activeScope == SettingsScope.Workspace ? "workspace" : "user";
        return panel;
    }

    private Node BuildSidebarHeaderArea(SettingsScope activeScope, bool hasWorkspace, string searchQuery)
    {
        var searchAttrs = new AttributeDictionary
        {
            ["data-slot"] = "settings-search-input",
            ["aria-label"] = owner.L("settings.search"),
        };

        Node? clearBtn = null;
        if (!string.IsNullOrEmpty(searchQuery))
        {
            var btn = Workbench.ActionButton(
                owner.L("settings.clearSearchFilter"),
                "wb-problems-input-clear",
                () => owner.SetSettingsSearchQuery(""),
                Workbench.Glyph(ArcIcons.X, 12));
            btn.Attributes["data-slot"] = "settings-search-clear";
            clearBtn = btn;
        }

        var searchInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Value = searchQuery,
            Placeholder = owner.L("settings.searchHint"),
            ValueChanged = owner.SetSettingsSearchQuery,
            Leading = Workbench.Glyph(ArcIcons.Search, 13),
            Trailing = clearBtn,
            Rest = searchAttrs,
        };

        var userTab = BuildSidebarScopeButton(
            label: owner.L("settings.user"),
            tooltip: owner.L("settings.userPath", owner.UserSettingsFilePath),
            slot: "settings-scope-user",
            active: activeScope == SettingsScope.User,
            disabled: false,
            onClick: () => owner.SetSettingsScope(SettingsScope.User));

        var workspaceTab = BuildSidebarScopeButton(
            label: owner.L("settings.workspace"),
            tooltip: hasWorkspace
                ? owner.L("settings.workspacePath", owner.WorkspaceSettingsFilePath)
                : owner.L("settings.noWorkspace"),
            slot: "settings-scope-workspace",
            active: activeScope == SettingsScope.Workspace,
            disabled: !hasWorkspace,
            onClick: () =>
            {
                if (hasWorkspace)
                    owner.SetSettingsScope(SettingsScope.Workspace);
            });

        var scopeRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;min-width:0;",
            Children = [userTab, workspaceTab],
        };
        scopeRow.Attributes["data-slot"] = "settings-scope-bar";
        scopeRow.Attributes["role"] = "tablist";

        var openUserJsonBtn = Workbench.ActionButton(
            owner.L("settings.userJsonOpen"),
            "wb-ext-btn",
            () => owner.OpenSettingsJsonInEditorOnUi(workspaceScope: false),
            Workbench.Glyph(ArcIcons.FileCode, 12),
            new Text(owner.L("settings.userJson")));
        openUserJsonBtn.Attributes["data-slot"] = "settings-open-user-json";

        var openWsJsonBtn = Workbench.ActionButton(
            hasWorkspace ? owner.L("settings.workspaceJsonOpen") : owner.L("settings.workspaceJsonDisabled"),
            "wb-ext-btn",
            () =>
            {
                if (hasWorkspace)
                    owner.OpenSettingsJsonInEditorOnUi(workspaceScope: true);
            },
            Workbench.Glyph(ArcIcons.FolderOpen, 12),
            new Text(owner.L("settings.workspaceJson")));
        openWsJsonBtn.Disabled = !hasWorkspace;
        openWsJsonBtn.Style = hasWorkspace ? "" : "opacity:0.45;";
        openWsJsonBtn.Attributes["data-slot"] = "settings-open-workspace-json";
        openWsJsonBtn.Attributes["data-disabled"] = hasWorkspace ? "false" : "true";

        var openKeybindingsBtn = Workbench.ActionButton(
            owner.L("settings.keybindingsJsonOpen"),
            "wb-ext-btn",
            owner.OpenKeybindingsJsonInEditorOnUi,
            Workbench.Glyph(ArcIcons.Keyboard, 12),
            new Text(owner.L("settings.keybindingsJson")));
        openKeybindingsBtn.Attributes["data-slot"] = "settings-open-keybindings-json";

        var quickLinksRow = new Div
        {
            Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;gap:4px;min-width:0;",
            Children = [openUserJsonBtn, openWsJsonBtn, openKeybindingsBtn],
        };
        quickLinksRow.Attributes["data-slot"] = "settings-quick-links";

        var headerChildren = new NodeList
        {
            new Div { Style = "width:100%;min-width:0;", Children = [searchInput] },
            scopeRow,
            quickLinksRow,
        };
        if (activeScope == SettingsScope.User)
            headerChildren.Add(BuildDisplayLanguageRow(0));

        if (!hasWorkspace)
        {
            var disabledHint = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;padding:4px 6px;border-radius:3px;background:var(--wb-surface);border:1px solid var(--wb-border);font-size:11px;color:var(--wb-muted);",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Info, 12),
                    new Text(owner.L("settings.noWorkspace")) { Style = "flex:1;min-width:0;white-space:normal;" },
                ],
            };
            disabledHint.Attributes["data-slot"] = "settings-workspace-disabled-reason";
            headerChildren.Add(disabledHint);
        }
        else if (activeScope == SettingsScope.Workspace && !owner.IsWorkspaceTrusted)
        {
            var untrustedHint = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;padding:4px 6px;border-radius:3px;background:var(--wb-warn-bg);border:1px solid var(--wb-warn-border);font-size:11px;color:var(--wb-warn-fg);",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Shield, 12),
                    new Text(owner.L("settings.restrictedHint")) { Style = "flex:1;min-width:0;white-space:normal;" },
                ],
            };
            untrustedHint.Attributes["data-slot"] = "settings-workspace-untrusted-hint";
            headerChildren.Add(untrustedHint);
        }

        return new Div
        {
            Style = "display:flex;flex-direction:column;gap:6px;padding:6px 8px 8px;border-bottom:1px solid var(--wb-border);flex-shrink:0;min-width:0;",
            Children = headerChildren,
        };
    }

    private Node BuildDisplayLanguageRow(int horizontalMargin)
    {
        var button = Workbench.ActionButton(owner.L("locale.title"), "wb-ext-btn", owner.OpenDisplayLanguagePickerOnUi,
            new Text(owner.L("locale.title")));
        button.Attributes["data-slot"] = "settings-display-language";
        return new Div
        {
            Style = FormattableString.Invariant($"display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;gap:6px;margin:0 {horizontalMargin}px;flex-shrink:0;"),
            Children = [button, new Text(owner.DisplayLanguageStatus) { Class = "wb-hint" }],
        };
    }

    private Node BuildSidebarSettingsList(
        SettingsScope activeScope,
        bool hasWorkspace,
        string currentFolder,
        IReadOnlyList<SettingsItemViewModel> items,
        bool showTrustCard,
        bool isWriting,
        string searchQuery)
    {
        var listChildren = new NodeList();

        if (items.Count == 0 && !showTrustCard)
        {
            var clearBtn = Workbench.ActionButton(
                owner.L("settings.clearSearchFilter"),
                "wb-ext-btn",
                () => owner.SetSettingsSearchQuery(""),
                new Text(owner.L("settings.clearSearch")));
            clearBtn.Attributes["data-slot"] = "settings-empty-clear";

            var empty = new Div
            {
                Style = "display:flex;flex-direction:column;align-items:flex-start;gap:8px;padding:12px 10px;color:var(--wb-muted);font-size:12px;",
                Children =
                [
                    new Text(owner.L("settings.noResults", searchQuery.Trim())) { Style = "white-space:normal;" },
                    clearBtn,
                ],
            };
            empty.Attributes["data-slot"] = "settings-empty";
            listChildren.Add(empty);
        }
        else
        {
            string? lastCategory = null;
            for (int i = 0; i < items.Count; i++)
            {
                var vm = items[i];
                if (!string.Equals(lastCategory, vm.Descriptor.Category, StringComparison.Ordinal))
                {
                    lastCategory = vm.Descriptor.Category;
                    var catHeader = new Div
                    {
                        Key = $"settings-cat:{activeScope}:{lastCategory}",
                        Style = "padding:8px 10px 4px;font-size:11px;font-weight:600;color:var(--wb-subtle);border-top:1px solid var(--wb-border);",
                        Children = [new Text(lastCategory)],
                    };
                    catHeader.Attributes["data-slot"] = "settings-category";
                    listChildren.Add(catHeader);
                }

                listChildren.Add(BuildSidebarSettingCard(vm, activeScope, isWriting));
            }

            if (showTrustCard)
            {
                var securityHeader = new Div
                {
                    Key = "settings-cat:security",
                    Style = "padding:8px 10px 4px;font-size:11px;font-weight:600;color:var(--wb-subtle);border-top:1px solid var(--wb-border);flex-shrink:0;",
                    Children = [new Text(owner.L("settings.trustAndSecurity"))],
                };
                securityHeader.Attributes["data-slot"] = "settings-category";
                listChildren.Add(securityHeader);
                listChildren.Add(BuildWorkspaceTrustCard(hasWorkspace, currentFolder, fullMode: false));
            }
        }

        var scroll = new Div
        {
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow-y:auto;overflow-x:hidden;padding-bottom:10px;",
            Children = listChildren,
        };
        scroll.Attributes["data-slot"] = "settings-list";
        return scroll;
    }

    private Node BuildSidebarSettingCard(SettingsItemViewModel vm, SettingsScope activeScope, bool isWriting)
    {
        var desc = vm.Descriptor;
        var key = desc.Key;
        bool controlDisabled = isWriting || vm.DisabledInCurrentScope;

        var titleChildren = new NodeList
        {
            new Text(desc.Title)
            {
                Class = "wb-truncate",
                Style = "font-size:12px;font-weight:600;color:var(--wb-text-bright);",
            },
        };

        if (vm.IsModified)
        {
            var modifiedBadge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-ok",
                Children = [new Text(owner.L("settings.modified"))],
            };
            modifiedBadge.Attributes["data-slot"] = "settings-item-modified";
            modifiedBadge.Attributes["data-setting-key"] = key;
            titleChildren.Add(modifiedBadge);
        }
        else if (vm.InheritedFromUserOverride)
        {
            var inheritedBadge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-muted",
                Children = [new Text(owner.L("settings.inherited"))],
            };
            inheritedBadge.Attributes["data-slot"] = "settings-item-inherited";
            inheritedBadge.Attributes["data-setting-key"] = key;
            titleChildren.Add(inheritedBadge);
        }

        titleChildren.Add(new Div { Class = "wb-fill" });

        bool canReset = vm.HasScopeOverride && !isWriting;
        var resetBtn = Workbench.ActionButton(
            vm.HasScopeOverride ? owner.L("settings.reset", key) : owner.L("settings.noOverride", key),
            "wb-tool",
            () =>
            {
                if (canReset)
                    owner.TriggerResetSettingFromUi(key, activeScope);
            },
            Workbench.Glyph(ArcIcons.RotateCcw, 13));
        resetBtn.Disabled = !canReset;
        resetBtn.Style = canReset ? "width:20px;height:20px;" : "width:20px;height:20px;opacity:0.35;";
        resetBtn.Attributes["data-slot"] = "settings-item-reset";
        resetBtn.Attributes["data-setting-key"] = key;
        resetBtn.Attributes["data-disabled"] = canReset ? "false" : "true";
        titleChildren.Add(resetBtn);

        var titleRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:5px;min-width:0;",
            Children = titleChildren,
        };

        var keyLabel = new Text(key)
        {
            Class = "wb-truncate",
            Style = "font-size:11px;color:var(--wb-subtle);",
        };
        keyLabel.Attributes["data-slot"] = "settings-item-key";

        var descLabel = new Text(desc.Description)
        {
            Style = "font-size:11px;color:var(--wb-muted);line-height:1.35;white-space:normal;",
        };

        var controlNode = BuildSidebarSettingControl(vm, activeScope, controlDisabled);
        var controlWrap = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;margin-top:3px;min-width:0;",
            Children = [controlNode],
        };
        controlWrap.Attributes["data-slot"] = "settings-item-control";
        controlWrap.Attributes["data-setting-key"] = key;

        var leftBorderColor = vm.IsModified ? "var(--wb-accent)" : "transparent";
        var card = new Div
        {
            Key = $"setting:{activeScope}:{key}",
            Style = $"display:flex;flex-direction:column;gap:3px;padding:7px 8px 8px 8px;margin:0 4px 2px;border-left:2px solid {leftBorderColor};border-radius:3px;background:var(--wb-surface-subtle);",
            Children = [titleRow, keyLabel, descLabel, controlWrap],
        };
        card.Attributes["data-slot"] = "settings-item";
        card.Attributes["data-setting-key"] = key;
        card.Attributes["data-modified"] = vm.IsModified ? "true" : "false";
        card.Attributes["data-has-override"] = vm.HasScopeOverride ? "true" : "false";
        return card;
    }

    private Node BuildSidebarSettingControl(SettingsItemViewModel vm, SettingsScope activeScope, bool controlDisabled)
    {
        var desc = vm.Descriptor;
        var key = desc.Key;

        switch (desc.ControlKind)
        {
            case SettingControlKind.Boolean:
            {
                bool currentVal = ReadBool(vm.EffectiveValue, ReadBool(vm.DefaultValue, fallback: false));
                var rest = new AttributeDictionary
                {
                    ["data-setting-key"] = key,
                    ["aria-label"] = $"{desc.Title} ({key})",
                };
                var toggle = new Switch
                {
                    Checked = currentVal,
                    Disabled = controlDisabled,
                    CheckedChanged = next =>
                    {
                        if (next == currentVal)
                            return;
                        owner.TriggerUpdateSettingFromUi(key, AotJson.Element(next), activeScope);
                    },
                    Rest = rest,
                };
                return new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:8px;min-width:0;",
                    Children =
                    [
                        toggle,
                        new Text(currentVal ? owner.L("settings.on") : owner.L("settings.off"))
                        {
                            Style = "font-size:11px;color:var(--wb-text);",
                        },
                    ],
                };
            }

            case SettingControlKind.Number:
            {
                double defaultNum = ReadDouble(vm.DefaultValue, desc.Minimum ?? 0);
                double currentNum = ReadDouble(vm.EffectiveValue, defaultNum);
                var rest = new AttributeDictionary
                {
                    ["data-setting-key"] = key,
                    ["aria-label"] = $"{desc.Title} ({key})",
                };
                var numberField = new NumberField
                {
                    Value = currentNum,
                    DefaultValue = defaultNum,
                    Min = desc.Minimum,
                    Max = desc.Maximum,
                    Step = desc.Step,
                    Size = ControlSize.Small,
                    Disabled = controlDisabled,
                    ValueChanged = next =>
                    {
                        var serialized = SerializeNumericSetting(desc, next);
                        if (Workbench.JsonElementsEqual(serialized, vm.EffectiveValue))
                            return;
                        owner.TriggerUpdateSettingFromUi(key, serialized, activeScope);
                    },
                    Rest = rest,
                };
                return new Div
                {
                    Style = "width:136px;min-width:110px;",
                    Children = [numberField],
                };
            }

            case SettingControlKind.Enum:
            {
                return new Div
                {
                    Style = "flex:1;min-width:0;width:100%;",
                    Children = [BuildEnumSelectControl(vm, activeScope, controlDisabled)],
                };
            }

            case SettingControlKind.String:
            {
                string defaultStr = ReadString(vm.DefaultValue, string.Empty);
                string currentStr = ReadString(vm.EffectiveValue, defaultStr);
                if (desc.InputHint == SettingInputHint.FontFamily)
                {
                    return new Div
                    {
                        Style = "flex:1;min-width:0;width:100%;",
                        Children = [BuildFontFamilyInput(desc, currentStr, activeScope, controlDisabled, $"sidebar-font:{activeScope}:{key}")],
                    };
                }
                return new Div
                {
                    Style = "flex:1;min-width:0;width:100%;",
                    Children =
                    [
                        new SettingsStringInput(
                            owner,
                            key,
                            desc.Title,
                            currentStr,
                            desc.Placeholder,
                            activeScope,
                            controlDisabled)
                        {
                            Key = $"sidebar-str:{activeScope}:{key}",
                        },
                    ],
                };
            }

            default:
            {
                var openBtn = Workbench.ActionButton(
                    owner.L("settings.editKeyJson", key),
                    "wb-ext-btn",
                    () => owner.OpenSettingsJsonInEditorOnUi(workspaceScope: activeScope == SettingsScope.Workspace),
                    Workbench.Glyph(ArcIcons.FileCode, 12),
                    new Text(owner.L("settings.editJsonShort")));
                openBtn.Attributes["data-slot"] = "settings-item-json-btn";
                openBtn.Attributes["data-setting-key"] = key;
                return openBtn;
            }
        }
    }

    // =========================================================================
    // SHARED CONTROLS & BANNERS
    // =========================================================================

    private SettingsFontFamilyInput BuildFontFamilyInput(
        SettingItemDescriptor desc,
        string currentStr,
        SettingsScope activeScope,
        bool controlDisabled,
        string nodeKey) =>
        new(owner, desc.Key, desc.Title, currentStr, desc.Placeholder, activeScope, controlDisabled)
        {
            Key = nodeKey,
        };

    private Select BuildEnumSelectControl(SettingsItemViewModel vm, SettingsScope activeScope, bool controlDisabled)
    {
        var desc = vm.Descriptor;
        var key = desc.Key;
        string defaultStr = ReadString(vm.DefaultValue, desc.Options?.FirstOrDefault()?.Value ?? string.Empty);
        string currentStr = ReadString(vm.EffectiveValue, defaultStr);

        var options = new List<SelectOption>((desc.Options?.Count ?? 0) + 1);
        bool foundCurrent = false;
        if (desc.Options is not null)
        {
            for (int i = 0; i < desc.Options.Count; i++)
            {
                var opt = desc.Options[i];
                if (string.Equals(opt.Value, currentStr, StringComparison.Ordinal))
                    foundCurrent = true;
                options.Add(new SelectOption(opt.Value, opt.Label, opt.Description));
            }
        }
        if (!foundCurrent && !string.IsNullOrEmpty(currentStr))
        {
            options.Insert(0, new SelectOption(currentStr, owner.L("settings.custom", currentStr)));
        }

        var rest = new AttributeDictionary
        {
            ["data-setting-key"] = key,
            ["aria-label"] = $"{desc.Title} ({key})",
        };
        return new Select
        {
            Options = options,
            Value = currentStr,
            DefaultValue = defaultStr,
            Size = ControlSize.Small,
            Disabled = controlDisabled,
            ValueChanged = next =>
            {
                if (string.Equals(next, currentStr, StringComparison.Ordinal))
                    return;
                owner.TriggerUpdateSettingFromUi(key, AotJson.Element(next), activeScope);
            },
            Rest = rest,
        };
    }

    private Node BuildFeedbackBanner(SettingsFeedbackBanner feedback, int horizontalMargin)
    {
        var rowChildren = new NodeList
        {
            Workbench.Glyph(feedback.IsError ? ArcIcons.CircleAlert : ArcIcons.Info, 13),
            new Text(feedback.Message) { Class = "wb-qi-validation-text", Style = "white-space:normal;word-break:break-word;" },
            Workbench.ActionButton(
                owner.L("settings.dismiss"),
                "wb-close",
                owner.DismissSettingsFeedbackOnUi,
                Workbench.Glyph(ArcIcons.X, 12)),
        };

        var bannerChildren = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:flex-start;gap:6px;width:100%;min-width:0;",
                Children = rowChildren,
            },
        };

        if (feedback.OpenJsonScope is { } openScope)
        {
            var fixBtn = Workbench.ActionButton(
                owner.L("settings.fixJson"),
                "wb-ext-btn",
                () =>
                {
                    if (mode == SettingsPresentationMode.Modal)
                        owner.CloseSettingsModalOnUi();
                    owner.OpenSettingsJsonInEditorOnUi(workspaceScope: openScope == SettingsScope.Workspace);
                },
                Workbench.Glyph(ArcIcons.FileCode, 12),
                new Text(owner.L("settings.fixJson")));
            fixBtn.Attributes["data-slot"] = "settings-feedback-open-json";
            bannerChildren.Add(fixBtn);
        }

        var cls = feedback.IsError
            ? "wb-qi-validation wb-qi-validation-error"
            : "wb-qi-validation wb-qi-validation-info";

        var banner = new Div
        {
            Class = cls,
            Style = $"margin:6px {horizontalMargin}px 0;flex-direction:column;align-items:flex-start;gap:5px;flex-shrink:0;",
            Children = bannerChildren,
        };
        banner.Attributes["data-slot"] = "settings-feedback";
        banner.Attributes["data-error"] = feedback.IsError ? "true" : "false";
        return banner;
    }

    private Node? TryBuildScopeDiagnosticBanner(SettingsScope activeScope, int horizontalMargin)
    {
        var diagnostics = owner.ConfigurationDiagnostics;
        if (diagnostics.Count == 0)
            return null;

        ConfigurationDiagnostic? relevant = null;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            var diag = diagnostics[i];
            if (diag.Code is not (ConfigurationDiagnosticCode.JsoncSyntaxError or ConfigurationDiagnosticCode.UnexpectedRootKind))
                continue;

            bool matchesScope = activeScope == SettingsScope.User
                ? diag.Layer == ConfigurationLayer.User
                : diag.Layer is ConfigurationLayer.Workspace or ConfigurationLayer.WorkspaceFolder;

            if (matchesScope)
            {
                relevant = diag;
                break;
            }
        }

        if (relevant is null)
            return null;

        var openBtn = Workbench.ActionButton(
            owner.L("settings.fixJson"),
            "wb-ext-btn",
            () =>
            {
                if (mode == SettingsPresentationMode.Modal)
                    owner.CloseSettingsModalOnUi();
                owner.OpenSettingsJsonInEditorOnUi(workspaceScope: activeScope == SettingsScope.Workspace);
            },
            Workbench.Glyph(ArcIcons.FileCode, 12),
            new Text(owner.L("settings.openJson")));
        openBtn.Attributes["data-slot"] = "settings-diagnostic-open-json";

        var banner = new Div
        {
            Class = "wb-qi-validation wb-qi-validation-warning",
            Style = $"margin:6px {horizontalMargin}px 0;flex-direction:column;align-items:flex-start;gap:5px;flex-shrink:0;",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:flex-start;gap:6px;width:100%;min-width:0;",
                    Children =
                    [
                        Workbench.Glyph(ArcIcons.TriangleAlert, 13),
                        new Text(owner.L("settings.jsonSyntax", relevant.Line, relevant.Column))
                        {
                            Class = "wb-qi-validation-text",
                            Style = "white-space:normal;word-break:break-word;",
                        },
                    ],
                },
                openBtn,
            ],
        };
        banner.Attributes["data-slot"] = "settings-config-diagnostic";
        return banner;
    }

    private Node BuildWorkspaceTrustCard(bool hasWorkspace, string currentFolder, bool fullMode)
    {
        _ = owner.WorkspaceTrustRevisionState.Value;
        bool trusted = owner.IsWorkspaceTrusted;
        var trustingFolder = hasWorkspace && !string.IsNullOrWhiteSpace(currentFolder)
            ? owner.WorkspaceTrustStore.FindTrustingFolder(currentFolder)
            : null;
        string? canonicalCurrent = null;
        if (hasWorkspace && !string.IsNullOrWhiteSpace(currentFolder))
        {
            try { canonicalCurrent = AwA.Code.Core.Configuration.WorkspaceTrustStore.CanonicalizeFolderPath(currentFolder); }
            catch { canonicalCurrent = null; }
        }
        bool trustedViaParent = trusted &&
            !string.IsNullOrWhiteSpace(trustingFolder) &&
            !string.IsNullOrWhiteSpace(canonicalCurrent) &&
            !string.Equals(
                trustingFolder,
                canonicalCurrent,
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

        var badge = new Div
        {
            Class = trusted ? "wb-ext-badge wb-ext-badge-ok" : "wb-ext-badge wb-ext-badge-warn",
            Children = [new Text(trusted ? owner.L("settings.trusted") : owner.L("settings.restricted"))],
        };
        badge.Attributes["data-slot"] = "settings-trust-badge";
        badge.Attributes["data-trusted"] = trusted ? "true" : "false";

        var headerRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;",
            Children =
            [
                Workbench.Glyph(trusted ? ArcIcons.ShieldCheck : ArcIcons.Shield, 14),
                new Text(owner.L("settings.workspaceTrust")) { Style = "font-size:13px;font-weight:600;color:var(--wb-text-bright);" },
                new Div { Class = "wb-fill" },
                badge,
            ],
        };

        var folderSummary = hasWorkspace && !string.IsNullOrWhiteSpace(currentFolder)
            ? owner.L("settings.workspaceName", Path.GetFileName(currentFolder))
            : owner.L("settings.noWorkspaceSentence");

        var descText = trusted
            ? owner.L("settings.trustSummary", folderSummary)
            : owner.L("settings.restrictedSummary", folderSummary);

        var toggleBtn = Workbench.ActionButton(
            !hasWorkspace
                ? owner.L("settings.noWorkspaceShort")
                : trusted ? owner.L("settings.revokeTrust") : owner.L("settings.grantTrust"),
            trusted ? "wb-ext-btn" : "wb-ext-btn wb-ext-btn-primary",
            () =>
            {
                if (hasWorkspace)
                    owner.TriggerSetWorkspaceTrustedFromUi(!trusted);
            },
            Workbench.Glyph(trusted ? ArcIcons.Lock : ArcIcons.LockOpen, 12),
            new Text(!hasWorkspace ? owner.L("settings.noWorkspaceShort") : trusted ? owner.L("settings.switchToRestricted") : owner.L("settings.trustWorkspace")));
        toggleBtn.Disabled = !hasWorkspace;
        toggleBtn.Style = hasWorkspace ? "" : "opacity:0.45;";
        toggleBtn.Attributes["data-slot"] = "settings-trust-toggle";
        toggleBtn.Attributes["data-disabled"] = hasWorkspace ? "false" : "true";

        var cardChildren = new NodeList
        {
            headerRow,
            new Text("security.workspace.trust") { Style = "font-size:11px;color:var(--wb-subtle);" },
            new Text(descText) { Style = "font-size:12px;color:var(--wb-text);line-height:1.45;white-space:normal;" },
        };

        if (trustedViaParent)
        {
            var ancestorNote = new Text(owner.L("settings.inheritedTrust", trustingFolder))
            {
                Style = "font-size:11px;color:var(--wb-success-icon);line-height:1.4;white-space:normal;min-width:0;overflow-wrap:anywhere;",
            };
            ancestorNote.Attributes["data-slot"] = "settings-trust-ancestor-note";
            cardChildren.Add(ancestorNote);
        }

        cardChildren.Add(new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;margin-top:4px;",
            Children = [toggleBtn],
        });

        var trustedFolders = owner.WorkspaceTrustStore.GetTrustedFolders();
        if (trustedFolders.Count > 0)
        {
            var listRows = new NodeList(trustedFolders.Count + 1)
            {
                new Text(owner.L("settings.trustedFolders"))
                {
                    Style = "font-size:11px;font-weight:600;color:var(--wb-muted);margin-top:4px;",
                },
            };

            for (int i = 0; i < trustedFolders.Count; i++)
            {
                var path = trustedFolders[i];
                var capturedPath = path;
                var removeBtn = Workbench.ActionButton(
                    owner.L("settings.removeTrust", path),
                    "wb-tool",
                    () => owner.TriggerRemoveTrustedFolderFromUi(capturedPath),
                    Workbench.Glyph(ArcIcons.X, 12));
                removeBtn.Style = "width:20px;height:20px;flex-shrink:0;";
                removeBtn.Attributes["data-slot"] = "settings-trusted-folder-remove";

                var folderRow = new Div
                {
                    Key = $"trusted-folder:{path}",
                    Class = "wb-settings-trusted-row",
                    Children =
                    [
                        Workbench.Glyph(ArcIcons.Folder, 12),
                        new Div
                        {
                            Style = "flex:1;min-width:0;overflow:hidden;",
                            Children = [new Text(path) { Class = "wb-truncate", Style = "font-size:11px;color:var(--wb-text);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" }],
                        },
                        removeBtn,
                    ],
                };
                folderRow.Attributes["data-slot"] = "settings-trusted-folder-row";
                folderRow.Attributes["data-folder-path"] = path;
                listRows.Add(folderRow);
            }

            var listBox = new Div
            {
                Class = "wb-settings-trusted-list",
                Children = listRows,
            };
            listBox.Attributes["data-slot"] = "settings-trusted-folders-list";
            cardChildren.Add(listBox);
        }

        var marginStyle = fullMode ? "margin:10px 0 8px;padding:12px 14px;" : "margin:2px 4px 6px;padding:8px;";
        var card = new Div
        {
            Key = "settings-workspace-trust-card",
            Style = $"display:flex;flex-direction:column;gap:4px;min-width:0;flex-shrink:0;{marginStyle}border-radius:4px;background:var(--wb-surface);border:1px solid var(--wb-border-strong);",
            Children = cardChildren,
        };
        card.Attributes["data-slot"] = "settings-workspace-trust";
        card.Attributes["data-trusted"] = trusted ? "true" : "false";
        return card;
    }

    private static Button BuildSidebarScopeButton(
        string label,
        string tooltip,
        string slot,
        bool active,
        bool disabled,
        Action onClick)
    {
        var btn = Workbench.ActionButton(
            tooltip,
            "wb-ext-btn" + (active ? " wb-ext-btn-primary" : ""),
            onClick,
            new Text(label));
        btn.Disabled = disabled;
        btn.Style = disabled
            ? "flex:1;min-width:0;opacity:0.45;"
            : "flex:1;min-width:0;";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["role"] = "tab";
        btn.Attributes["aria-selected"] = active ? "true" : "false";
        btn.Attributes["data-active"] = active ? "true" : "false";
        btn.Attributes["data-disabled"] = disabled ? "true" : "false";
        return btn;
    }

    private static Node BuildHeadingTool(string label, SvgDocument icon, Action onClick, string slot)
    {
        var btn = Workbench.ActionButton(label, "wb-tool", onClick, Workbench.Glyph(icon, 15));
        btn.Attributes["data-slot"] = slot;
        return new Tooltip
        {
            Key = slot,
            Content = label,
            Side = Side.Bottom,
            Children = [btn],
        };
    }

    private static JsonElement SerializeNumericSetting(SettingItemDescriptor desc, double rawValue)
    {
        double clamped = rawValue;
        if (desc.Minimum.HasValue && clamped < desc.Minimum.Value)
            clamped = desc.Minimum.Value;
        if (desc.Maximum.HasValue && clamped > desc.Maximum.Value)
            clamped = desc.Maximum.Value;

        if (desc.IsInteger)
            return AotJson.Element((int)Math.Round(clamped, MidpointRounding.AwayFromZero));

        if (double.IsFinite(clamped) && Math.Truncate(clamped) == clamped &&
            clamped >= long.MinValue && clamped <= long.MaxValue)
        {
            return AotJson.Element((long)clamped);
        }

        return AotJson.Element(clamped);
    }

    private static bool ReadBool(JsonElement? element, bool fallback) =>
        element is { ValueKind: JsonValueKind.True }
            ? true
            : element is { ValueKind: JsonValueKind.False }
                ? false
                : fallback;

    private static double ReadDouble(JsonElement? element, double fallback)
    {
        if (element is { ValueKind: JsonValueKind.Number } el &&
            el.TryGetDouble(out var value) &&
            double.IsFinite(value))
        {
            return value;
        }
        return fallback;
    }

    private static string ReadString(JsonElement? element, string fallback) =>
        element is { ValueKind: JsonValueKind.String } el
            ? el.GetString() ?? fallback
            : fallback;
}

/// <summary>
/// Responsive draft-buffered string setting input that commits safely to <c>settings.json</c>
/// on Enter or blur (<c>OnChange</c>) without blocking intermediate typing.
/// </summary>
internal sealed class SettingsStringInput(
    Workbench owner,
    string settingKey,
    string title,
    string committedValue,
    string? placeholder,
    SettingsScope scope,
    bool disabled) : Component
{
    private Workbench owner = owner;
    private string settingKey = settingKey;
    private string title = title;
    private string committedValue = committedValue;
    private string? placeholder = placeholder;
    private SettingsScope scope = scope;
    private bool disabled = disabled;
    private readonly State<string?> draft = new((string?)null);

    protected override bool CanAdoptProps(Component other) =>
        other is SettingsStringInput s &&
        ReferenceEquals(owner, s.owner) &&
        string.Equals(settingKey, s.settingKey, StringComparison.Ordinal) &&
        scope == s.scope;

    // Constructor-supplied props are invisible to the default PropsEqual (always true), so compare them explicitly;
    // otherwise the reconciler skips this subtree and the field keeps a stale value after a reset or external edit.
    protected override bool PropsEqual(Component other) =>
        other is SettingsStringInput s &&
        string.Equals(committedValue, s.committedValue, StringComparison.Ordinal) &&
        string.Equals(title, s.title, StringComparison.Ordinal) &&
        string.Equals(placeholder, s.placeholder, StringComparison.Ordinal) &&
        disabled == s.disabled;

    protected override void AdoptProps(Component other)
    {
        var s = (SettingsStringInput)other;
        if (!string.Equals(committedValue, s.committedValue, StringComparison.Ordinal))
            draft.Value = null;
        owner = s.owner;
        title = s.title;
        committedValue = s.committedValue;
        placeholder = s.placeholder;
        scope = s.scope;
        disabled = s.disabled;
    }

    private void Commit(string candidate)
    {
        draft.Value = null;
        if (disabled || string.Equals(candidate, committedValue, StringComparison.Ordinal))
            return;
        owner.TriggerUpdateSettingFromUi(settingKey, AotJson.Element(candidate), scope);
    }

    protected override Node Build()
    {
        var displayed = draft.Value ?? committedValue;
        var rest = new AttributeDictionary
        {
            ["data-setting-key"] = settingKey,
            ["aria-label"] = $"{title} ({settingKey})",
        };

        return new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Value = displayed,
            Placeholder = placeholder,
            Disabled = disabled,
            ValueChanged = next => draft.Value = next,
            OnChange = e => Commit(e.Value),
            OnSubmit = e => Commit(e.Value),
            Rest = rest,
        };
    }
}

/// <summary>
/// Compact inline creation bar mounted at the top of the Explorer tree via
/// <see cref="Workbench.AppendExplorerCreationToolsOnUi"/> when creating a new workspace file or folder.
/// Supports Enter to confirm, Escape to cancel, and inline validation errors.
/// </summary>
internal sealed partial class ExplorerInlineCreateBar(Workbench owner, ExplorerInlineCreateSession session) : Component
{
    private Workbench owner = owner;
    private ExplorerInlineCreateSession session = session;
    private readonly Ref<Element> inputRef = new();

    protected override bool CanAdoptProps(Component other) =>
        other is ExplorerInlineCreateBar bar &&
        ReferenceEquals(owner, bar.owner) &&
        ReferenceEquals(session, bar.session);

    protected override void AdoptProps(Component other)
    {
        var bar = (ExplorerInlineCreateBar)other;
        owner = bar.owner;
        session = bar.session;
    }

    protected override void OnMount() => inputRef.Current?.Focus();

    private void OnKeyDownCapture(KeyEvent e)
    {
        if (e.IsRepeat)
            return;

        switch (e.PhysicalKey)
        {
            case PhysicalKey.Escape:
                e.PreventDefault();
                e.StopPropagation();
                owner.CancelInlineExplorerCreateOnUi();
                break;

            case PhysicalKey.Enter:
                e.PreventDefault();
                e.StopPropagation();
                owner.TriggerCommitInlineExplorerCreateOnUi();
                break;
        }
    }

    protected override Node Build()
    {
        var text = session.Text.Value;
        var err = session.InlineError.Value;
        var submitting = session.IsSubmitting.Value;
        bool isFolder = session.IsFolder;

        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "explorer-inline-create-input",
            ["aria-label"] = isFolder ? owner.L("explorer.createFolderPath") : owner.L("explorer.createFilePath"),
        };

        var input = new AwA.Arc.Input
        {
            Ref = inputRef,
            Size = ControlSize.Small,
            Value = text,
            Disabled = submitting,
            Invalid = !string.IsNullOrWhiteSpace(err),
            Placeholder = isFolder ? owner.L("explorer.createFolderHint") : owner.L("explorer.createFileHint"),
            ValueChanged = owner.SetInlineExplorerCreateText,
            OnSubmit = _ => owner.TriggerCommitInlineExplorerCreateOnUi(),
            Rest = inputAttrs,
        };

        var confirmBtn = Workbench.ActionButton(
            owner.L("explorer.confirmCreate"),
            "wb-tool",
            () =>
            {
                if (!submitting)
                    owner.TriggerCommitInlineExplorerCreateOnUi();
            },
            Workbench.Glyph(ArcIcons.Check, 13));
        confirmBtn.Disabled = submitting;
        confirmBtn.Attributes["data-slot"] = "explorer-inline-create-confirm";

        var cancelBtn = Workbench.ActionButton(
            owner.L("explorer.cancelCreate"),
            "wb-tool",
            owner.CancelInlineExplorerCreateOnUi,
            Workbench.Glyph(ArcIcons.X, 13));
        cancelBtn.Attributes["data-slot"] = "explorer-inline-create-cancel";

        var barChildren = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:4px;min-width:0;",
                Children =
                [
                    Workbench.Glyph(isFolder ? Workbench.FolderPlusIcon : ArcIcons.FilePlus, 13),
                    new Text(isFolder ? owner.L("explorer.createFolder") : owner.L("explorer.createFile"))
                    {
                        Style = "font-size:11px;font-weight:600;color:var(--wb-text);",
                    },
                    new Div { Class = "wb-fill" },
                    confirmBtn,
                    cancelBtn,
                ],
            },
            new Div { Style = "width:100%;min-width:0;", Children = [input] },
        };

        if (!string.IsNullOrWhiteSpace(err))
        {
            var errBox = new Div
            {
                Class = "wb-qi-validation wb-qi-validation-error",
                Style = "padding:4px 6px;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.CircleAlert, 12),
                    new Text(err!)
                    {
                        Class = "wb-qi-validation-text",
                        Style = "white-space:normal;word-break:break-word;",
                    },
                ],
            };
            errBox.Attributes["data-slot"] = "explorer-inline-create-error";
            barChildren.Add(errBox);
        }

        var container = new Div
        {
            Style = "display:flex;flex-direction:column;gap:4px;padding:6px 8px;margin:2px 4px 4px;border-radius:4px;background:var(--wb-surface);border:1px solid var(--wb-border-strong);flex-shrink:0;",
            OnKeyDownCapture = OnKeyDownCapture,
            Children = barChildren,
        };
        container.Attributes["data-slot"] = "explorer-inline-create-bar";
        container.Attributes["data-kind"] = isFolder ? "folder" : "file";
        return container;
    }
}
