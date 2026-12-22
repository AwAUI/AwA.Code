using System.Globalization;
using System.Text.Json;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Foundation;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Svg = AwAUI.UI.Svg;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Exhaustive C# 15 closed hierarchy representing an entry inside a VS Code top-level menu dropdown.
/// </summary>
public closed record class TopMenuEntry;

/// <summary>
/// Interactive action item inside a top-level menu dropdown.
/// </summary>
public sealed record class TopMenuActionItem(
    string Id,
    string Label,
    string? Shortcut,
    string? CommandId,
    Action<Workbench>? DirectAction = null,
    Func<Workbench, bool>? IsEnabled = null,
    Func<Workbench, bool>? IsChecked = null) : TopMenuEntry;

/// <summary>
/// Visual divider between grouped action items inside a top-level menu dropdown.
/// </summary>
public sealed record class TopMenuSeparator() : TopMenuEntry;

/// <summary>
/// Top-level VS Code menu category (e.g. 文件, 编辑, 选择, 查看, 转到, 运行, 终端, 帮助).
/// </summary>
public sealed record class TopMenuCategory(
    string Id,
    string Label,
    IReadOnlyList<TopMenuEntry> Items);

public sealed partial class Workbench
{
    private static readonly SvgDocument TopMenuHamburgerIcon = SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"16\" height=\"16\" viewBox=\"0 0 16 16\" " +
        "fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.45\" stroke-linecap=\"round\">" +
        "<path d=\"M2.5 4.25H13.5M2.5 8H13.5M2.5 11.75H13.5\"/></svg>");

    private static readonly TopMenuSeparator SharedMenuSeparator = new();
    private static readonly TopMenuCategory[] BuiltInTopMenuCategories = BuildBuiltInTopMenuCategories();

    private readonly State<string?> openTopMenuId = new((string?)null);
    private readonly State<int> topMenuFocusedIndex = new(-1);
    private readonly State<bool> topMenuCompactOpen = new(false);
    private readonly Dictionary<string, Ref<Element>> topMenuTriggerRefs = [with(capacity: 8, StringComparer.Ordinal)];
    private readonly Ref<Element> topMenuCompactButtonRef = new();

    /// <summary>All 8 official VS Code top-level menu categories in display order.</summary>
    public static IReadOnlyList<TopMenuCategory> TopMenuCategories => BuiltInTopMenuCategories;

    /// <summary>True when any top-level menu dropdown or compact hamburger menu is currently open.</summary>
    public bool IsTopMenuOpenOnUi => openTopMenuId.Peek() is not null || topMenuCompactOpen.Peek();

    /// <summary>Currently open top-level menu category ID (e.g. <c>file</c>, <c>edit</c>), or <see langword="null"/>.</summary>
    public string? OpenTopMenuId => openTopMenuId.Peek();

    /// <summary>Currently keyboard-focused index in the open top-level menu (or compact category list), or -1.</summary>
    public int TopMenuFocusedIndex => topMenuFocusedIndex.Peek();

    /// <summary>True while the compact hamburger menu root list is open.</summary>
    public bool IsTopMenuCompactOpen => topMenuCompactOpen.Peek();

    internal State<string?> OpenTopMenuIdState => openTopMenuId;
    internal State<int> TopMenuFocusedIndexState => topMenuFocusedIndex;
    internal State<bool> TopMenuCompactOpenState => topMenuCompactOpen;

    /// <summary>
    /// Reads <c>window.menuBarVisibility</c> from effective configuration (<c>classic</c>, <c>compact</c>, or <c>hidden</c>).
    /// </summary>
    public string GetEffectiveMenuBarVisibilityOnUi()
    {
        var raw = ConfigurationSnapshot.Get<string>("window.menuBarVisibility", fallback: "classic");
        if (string.IsNullOrWhiteSpace(raw))
            return "classic";

        var trimmed = raw.AsSpan().Trim();
        if (trimmed.Equals("compact", StringComparison.OrdinalIgnoreCase))
            return "compact";
        if (trimmed.Equals("hidden", StringComparison.OrdinalIgnoreCase))
            return "hidden";
        return "classic";
    }

    /// <summary>Opens the specified top-level menu dropdown (e.g. <c>file</c>, <c>edit</c>, <c>view</c>).</summary>
    public void OpenTopMenuOnUi(string menuId)
    {
        if (string.IsNullOrWhiteSpace(menuId))
            return;

        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => OpenTopMenuOnUi(menuId));
            return;
        }

        if (!TryFindTopMenuCategory(menuId, out var category, out _))
            return;

        CloseCompetingPopoversForTopMenuOnUi();
        topMenuCompactOpen.Value = false;
        openTopMenuId.Value = category.Id;
        topMenuFocusedIndex.Value = FindFirstFocusableTopMenuIndex(category.Items);
    }

    /// <summary>Toggles the specified top-level menu dropdown open or closed.</summary>
    public void ToggleTopMenuOnUi(string menuId)
    {
        if (string.IsNullOrWhiteSpace(menuId))
            return;

        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => ToggleTopMenuOnUi(menuId));
            return;
        }

        if (string.Equals(openTopMenuId.Peek(), menuId, StringComparison.OrdinalIgnoreCase) && !topMenuCompactOpen.Peek())
            CloseTopMenuOnUi();
        else
            OpenTopMenuOnUi(menuId);
    }

    /// <summary>Toggles the compact hamburger menu root list open or closed.</summary>
    public void ToggleTopMenuCompactOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleTopMenuCompactOnUi);
            return;
        }

        if (topMenuCompactOpen.Peek() || openTopMenuId.Peek() is not null)
        {
            CloseTopMenuOnUi();
            return;
        }

        CloseCompetingPopoversForTopMenuOnUi();
        openTopMenuId.Value = null;
        topMenuCompactOpen.Value = true;
        topMenuFocusedIndex.Value = 0;
    }

    /// <summary>Closes any open top-level menu dropdown or compact menu.</summary>
    public void CloseTopMenuOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(CloseTopMenuOnUi);
            return;
        }

        if (openTopMenuId.Peek() is null && !topMenuCompactOpen.Peek() && topMenuFocusedIndex.Peek() == -1)
            return;

        openTopMenuId.Value = null;
        topMenuCompactOpen.Value = false;
        topMenuFocusedIndex.Value = -1;
    }

    /// <summary>
    /// Switches to <paramref name="menuId"/> on pointer hover ONLY when another top-level menu is already open,
    /// matching native VS Code menu bar hover-scrubbing semantics.
    /// </summary>
    public void SwitchTopMenuOnHoverOnUi(string menuId)
    {
        if (string.IsNullOrWhiteSpace(menuId))
            return;

        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => SwitchTopMenuOnHoverOnUi(menuId));
            return;
        }

        var currentOpen = openTopMenuId.Peek();
        if (currentOpen is null)
            return;

        if (string.Equals(currentOpen, menuId, StringComparison.OrdinalIgnoreCase))
            return;

        if (!TryFindTopMenuCategory(menuId, out var category, out _))
            return;

        openTopMenuId.Value = category.Id;
        topMenuFocusedIndex.Value = FindFirstFocusableTopMenuIndex(category.Items);
    }

    internal void OpenTopMenuSubmenuFromCompactOnUi(string menuId)
    {
        if (!TryFindTopMenuCategory(menuId, out var category, out _))
            return;

        openTopMenuId.Value = category.Id;
        topMenuFocusedIndex.Value = FindFirstFocusableTopMenuIndex(category.Items);
    }

    internal void SetTopMenuFocusedIndexOnUi(int index)
    {
        if (topMenuFocusedIndex.Peek() != index)
            topMenuFocusedIndex.Value = index;
    }

    /// <summary>
    /// Handles keyboard navigation while any top-level menu is open:
    /// <c>Escape</c> closes, <c>ArrowLeft</c>/<c>ArrowRight</c> switch adjacent categories,
    /// <c>ArrowDown</c>/<c>ArrowUp</c> move focused items skipping separators, and <c>Enter</c> executes and closes.
    /// </summary>
    public bool HandleTopMenuKeyDownOnUi(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (!IsTopMenuOpenOnUi)
            return false;

        var activeId = openTopMenuId.Peek();
        bool compactOpen = topMenuCompactOpen.Peek();

        if (e.PhysicalKey == PhysicalKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            if (compactOpen && activeId is not null)
            {
                int catIdx = FindTopMenuCategoryIndex(activeId);
                openTopMenuId.Value = null;
                topMenuFocusedIndex.Value = catIdx >= 0 ? catIdx : 0;
            }
            else
            {
                CloseTopMenuOnUi();
            }
            return true;
        }

        if (activeId is not null && TryFindTopMenuCategory(activeId, out var category, out int categoryIndex))
        {
            switch (e.PhysicalKey)
            {
                case PhysicalKey.ArrowRight:
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    int nextCategoryIndex = (categoryIndex + 1) % BuiltInTopMenuCategories.Length;
                    var nextCategory = BuiltInTopMenuCategories[nextCategoryIndex];
                    openTopMenuId.Value = nextCategory.Id;
                    topMenuFocusedIndex.Value = FindFirstFocusableTopMenuIndex(nextCategory.Items);
                    return true;
                }
                case PhysicalKey.ArrowLeft:
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    if (compactOpen)
                    {
                        openTopMenuId.Value = null;
                        topMenuFocusedIndex.Value = categoryIndex;
                    }
                    else
                    {
                        int prevCategoryIndex = (categoryIndex - 1 + BuiltInTopMenuCategories.Length) % BuiltInTopMenuCategories.Length;
                        var prevCategory = BuiltInTopMenuCategories[prevCategoryIndex];
                        openTopMenuId.Value = prevCategory.Id;
                        topMenuFocusedIndex.Value = FindFirstFocusableTopMenuIndex(prevCategory.Items);
                    }
                    return true;
                }
                case PhysicalKey.ArrowDown:
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    topMenuFocusedIndex.Value = StepTopMenuActionIndex(category.Items, topMenuFocusedIndex.Peek(), delta: +1);
                    return true;
                }
                case PhysicalKey.ArrowUp:
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    topMenuFocusedIndex.Value = StepTopMenuActionIndex(category.Items, topMenuFocusedIndex.Peek(), delta: -1);
                    return true;
                }
                case PhysicalKey.Home:
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    topMenuFocusedIndex.Value = FindFirstFocusableTopMenuIndex(category.Items);
                    return true;
                }
                case PhysicalKey.End:
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    topMenuFocusedIndex.Value = FindLastFocusableTopMenuIndex(category.Items);
                    return true;
                }
                case PhysicalKey.Enter:
                case PhysicalKey.Space:
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    int focused = topMenuFocusedIndex.Peek();
                    if ((uint)focused < (uint)category.Items.Count &&
                        category.Items[focused] is TopMenuActionItem actionItem &&
                        IsTopMenuActionEnabled(actionItem))
                    {
                        ExecuteTopMenuActionOnUi(actionItem);
                    }
                    return true;
                }
            }

            return false;
        }

        if (compactOpen)
        {
            int count = BuiltInTopMenuCategories.Length;
            int currentIdx = topMenuFocusedIndex.Peek();
            switch (e.PhysicalKey)
            {
                case PhysicalKey.ArrowDown:
                    e.PreventDefault();
                    e.StopPropagation();
                    topMenuFocusedIndex.Value = currentIdx < 0 ? 0 : (currentIdx + 1) % count;
                    return true;

                case PhysicalKey.ArrowUp:
                    e.PreventDefault();
                    e.StopPropagation();
                    topMenuFocusedIndex.Value = currentIdx <= 0 ? count - 1 : currentIdx - 1;
                    return true;

                case PhysicalKey.ArrowRight:
                case PhysicalKey.Enter:
                case PhysicalKey.Space:
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    int targetIdx = (uint)currentIdx < (uint)count ? currentIdx : 0;
                    OpenTopMenuSubmenuFromCompactOnUi(BuiltInTopMenuCategories[targetIdx].Id);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Builds the VS Code top menu bar node for the title bar:
    /// returns <see langword="null"/> when <c>hidden</c>, a single hamburger button when <c>compact</c>,
    /// or the horizontal 8-category menu bar when <c>classic</c>.
    /// </summary>
    public Node? BuildTopMenuBarOnUi()
    {
        _ = SettingsUiRevisionState.Value;
        _ = appearanceRevision.Value;

        var visibility = GetEffectiveMenuBarVisibilityOnUi();
        if (string.Equals(visibility, "hidden", StringComparison.Ordinal))
            return null;

        var activeId = openTopMenuId.Value;
        bool compactOpen = topMenuCompactOpen.Value;

        if (string.Equals(visibility, "compact", StringComparison.Ordinal))
        {
            bool isOpen = compactOpen || activeId is not null;
            var icon = new Svg(TopMenuHamburgerIcon)
            {
                Style = "width:15px;height:15px;flex-shrink:0;pointer-events:none;",
            };
            var compactBtn = new Button
            {
                Key = "top-menubar-compact-btn",
                Ref = topMenuCompactButtonRef,
                Class = isOpen
                    ? "wb-button wb-tool wb-menubar-compact-btn wb-menu-trigger-open"
                    : "wb-button wb-tool wb-menubar-compact-btn",
                Style = "position:relative;z-index:73;height:22px;width:24px;min-width:24px;padding:0;justify-content:center;border-radius:4px;",
                OnPointerDown = StopTitleBarDrag,
                OnClick = e =>
                {
                    e.StopPropagation();
                    ToggleTopMenuCompactOnUi();
                },
                Children = [with(capacity: 1), icon],
            };
            compactBtn.Attributes["type"] = "button";
            compactBtn.Attributes["title"] = L("topMenu.appMenu");
            compactBtn.Attributes["aria-label"] = L("topMenu.appMenu");
            compactBtn.Attributes["aria-haspopup"] = "menu";
            compactBtn.Attributes["aria-expanded"] = isOpen ? "true" : "false";
            compactBtn.Attributes["data-slot"] = "top-menubar-compact-btn";
            compactBtn.Attributes["data-window-region"] = "client";
            compactBtn.Attributes["data-open"] = isOpen ? "true" : "false";
            return compactBtn;
        }

        NodeList triggerNodes = [with(capacity: BuiltInTopMenuCategories.Length)];
        for (int i = 0; i < BuiltInTopMenuCategories.Length; i++)
        {
            var category = BuiltInTopMenuCategories[i];
            var capturedId = category.Id;
            bool isOpen = string.Equals(activeId, category.Id, StringComparison.Ordinal);

            var triggerRef = GetOrCreateTopMenuTriggerRef(category.Id);
            string label = L("topMenu." + category.Id);
            var btn = new Button
            {
                Key = "top-menu-trigger:" + category.Id,
                Ref = triggerRef,
                Class = isOpen
                    ? "wb-button wb-menu-trigger wb-menu-trigger-open"
                    : "wb-button wb-menu-trigger",
                Style = "height:22px;padding:0 7px;border-radius:4px;font-size:12px;line-height:22px;white-space:nowrap;flex-shrink:0;",
                OnPointerDown = StopTitleBarDrag,
                OnClick = e =>
                {
                    e.StopPropagation();
                    ToggleTopMenuOnUi(capturedId);
                },
                OnPointerEnter = _ => SwitchTopMenuOnHoverOnUi(capturedId),
                Children = [with(capacity: 1), new Text(label)],
            };
            btn.Attributes["type"] = "button";
            btn.Attributes["role"] = "menuitem";
            btn.Attributes["title"] = label;
            btn.Attributes["aria-label"] = label;
            btn.Attributes["aria-haspopup"] = "menu";
            btn.Attributes["aria-expanded"] = isOpen ? "true" : "false";
            btn.Attributes["data-slot"] = "top-menu-trigger";
            btn.Attributes["data-menu-id"] = category.Id;
            btn.Attributes["data-open"] = isOpen ? "true" : "false";
            triggerNodes.Add(btn);
        }

        var bar = new Div
        {
            Key = "top-menubar",
            Class = "wb-menubar",
            Style = "position:relative;z-index:73;display:flex;flex-direction:row;align-items:center;gap:1px;flex-shrink:0;",
            OnPointerDown = StopTitleBarDrag,
            Children = triggerNodes,
        };
        bar.Attributes["role"] = "menubar";
        bar.Attributes["aria-label"] = L("topMenu.aria");
        bar.Attributes["data-slot"] = "top-menubar";
        bar.Attributes["data-window-region"] = "client";
        return bar;
    }

    /// <summary>
    /// Builds the root-level overlay backdrop and dropdown card when any top-level menu or compact menu is open.
    /// Returns <see langword="null"/> when closed so idle workbench frames incur zero overhead.
    /// </summary>
    public Node? BuildTopMenuDropdownOverlayOnUi()
    {
        if (openTopMenuId.Value is null && !topMenuCompactOpen.Value)
            return null;

        return new TopMenuDropdownOverlay(this) { Key = "top-menu-dropdown-overlay" };
    }

    internal bool IsTopMenuActionEnabled(TopMenuActionItem item) =>
        item.IsEnabled is null || item.IsEnabled(this);

    internal bool IsTopMenuActionChecked(TopMenuActionItem item) =>
        item.IsChecked is not null && item.IsChecked(this);

    internal void ExecuteTopMenuActionOnUi(TopMenuActionItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!IsTopMenuActionEnabled(item))
            return;

        CloseTopMenuOnUi();

        if (!string.IsNullOrWhiteSpace(item.CommandId) &&
            CommandService.Commands.TryGetDescriptor(item.CommandId, out _))
        {
            DispatchUiCommand(
                item.CommandId,
                CommandOrigin.Menu,
                CaptureTabTarget(current.Peek()));
            return;
        }

        item.DirectAction?.Invoke(this);
    }

    internal (double Left, double Top) ResolveTopMenuDropdownAnchorOnUi(string menuId, bool compactOpen)
    {
        if (compactOpen)
        {
            if (topMenuCompactButtonRef.Current is { IsAttached: true } compactBtn)
            {
                var compactRect = compactBtn.GetBoundingClientRect();
                if (compactRect.Width > 0)
                    return (Math.Max(8.0, compactRect.X + 206.0), Math.Max(30.0, compactRect.Y + compactRect.Height + 2.0));
            }
            return (224.0, 34.0);
        }

        if (topMenuTriggerRefs.TryGetValue(menuId, out var triggerRef) &&
            triggerRef.Current is { IsAttached: true } triggerEl)
        {
            var rect = triggerEl.GetBoundingClientRect();
            if (rect.Width > 0)
                return (Math.Max(8.0, rect.X), Math.Max(30.0, rect.Y + rect.Height + 2.0));
        }

        int idx = FindTopMenuCategoryIndex(menuId);
        return (48.0 + Math.Max(0, idx) * 44.0, 34.0);
    }

    internal string? TryHitTestTopMenuTriggerOnUi(Point position)
    {
        foreach (var entry in topMenuTriggerRefs)
        {
            if (entry.Value.Current is not { IsAttached: true } el)
                continue;
            var rect = el.GetBoundingClientRect();
            if (rect.Width <= 0 || rect.Height <= 0)
                continue;
            if (position.X >= rect.X && position.X <= rect.X + rect.Width &&
                position.Y >= rect.Y && position.Y <= rect.Y + rect.Height)
            {
                return entry.Key;
            }
        }
        return null;
    }

    internal (double Left, double Top) ResolveTopMenuCompactAnchorOnUi()
    {
        if (topMenuCompactButtonRef.Current is { IsAttached: true } compactBtn)
        {
            var rect = compactBtn.GetBoundingClientRect();
            if (rect.Width > 0)
                return (Math.Max(8.0, rect.X), Math.Max(30.0, rect.Y + rect.Height + 2.0));
        }
        return (16.0, 34.0);
    }

    internal bool HasActiveEditorForTopMenuOnUi() =>
        current.Peek() is { Session.IsDisposed: false } tab && comparison.Peek()?.Tab != tab;

    internal bool HasOpenWorkspaceForTopMenuOnUi() =>
        folder.Peek().Length > 0 ||
        workspaceRoots.Peek().Count > 0 ||
        CurrentCodeWorkspace is not null ||
        !string.IsNullOrWhiteSpace(WorkspaceScope?.WorkspaceRootPath);

    internal bool HasWritableActiveEditorForTopMenuOnUi() =>
        current.Peek() is { Session.IsDisposed: false } tab &&
        comparison.Peek()?.Tab != tab &&
        !IsTabReadOnlyOnUi(tab);

    internal bool HasDirtyOpenTabsForTopMenuOnUi()
    {
        var openTabs = tabs.Peek();
        for (int i = 0; i < openTabs.Length; i++)
        {
            var tab = openTabs[i];
            if (!tab.Session.IsDisposed && tab.Dirty.Peek())
                return true;
        }
        return false;
    }

    internal bool IsAutoSaveEnabledOnUi()
    {
        var mode = ConfigurationSnapshot.Get<string>("files.autoSave", fallback: "off");
        return !string.IsNullOrWhiteSpace(mode) &&
               !string.Equals(mode.Trim(), "off", StringComparison.OrdinalIgnoreCase);
    }

    internal bool IsPrimarySideBarOpenForTopMenuOnUi() =>
        sidebar.Peek() is not null || activeCustomActivityContainerId.Peek() is not null;

    internal bool IsWordWrapEnabledForTopMenuOnUi() => wrap.Peek();
    internal bool IsMinimapEnabledForTopMenuOnUi() => minimap.Peek();

    private void CloseCompetingPopoversForTopMenuOnUi()
    {
        CloseManageMenuOnUi();
        CloseEditorContextMenu(restoreFocus: false);
        CloseExplorerOrTabContextMenuOnUi();
        if (notificationDrawerOpen.Peek())
            notificationDrawerOpen.Value = false;
    }

    private Ref<Element> GetOrCreateTopMenuTriggerRef(string menuId)
    {
        if (!topMenuTriggerRefs.TryGetValue(menuId, out var r))
        {
            r = new Ref<Element>();
            topMenuTriggerRefs[menuId] = r;
        }
        return r;
    }

    private static bool TryFindTopMenuCategory(string menuId, out TopMenuCategory category, out int index)
    {
        for (int i = 0; i < BuiltInTopMenuCategories.Length; i++)
        {
            if (string.Equals(BuiltInTopMenuCategories[i].Id, menuId, StringComparison.OrdinalIgnoreCase))
            {
                category = BuiltInTopMenuCategories[i];
                index = i;
                return true;
            }
        }

        category = null!;
        index = -1;
        return false;
    }

    private static int FindTopMenuCategoryIndex(string menuId)
    {
        for (int i = 0; i < BuiltInTopMenuCategories.Length; i++)
        {
            if (string.Equals(BuiltInTopMenuCategories[i].Id, menuId, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private int FindFirstFocusableTopMenuIndex(IReadOnlyList<TopMenuEntry> items)
    {
        int firstAnyAction = -1;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is TopMenuActionItem action)
            {
                if (firstAnyAction < 0)
                    firstAnyAction = i;
                if (IsTopMenuActionEnabled(action))
                    return i;
            }
        }
        return firstAnyAction;
    }

    private int FindLastFocusableTopMenuIndex(IReadOnlyList<TopMenuEntry> items)
    {
        int lastAnyAction = -1;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is TopMenuActionItem action)
            {
                if (lastAnyAction < 0)
                    lastAnyAction = i;
                if (IsTopMenuActionEnabled(action))
                    return i;
            }
        }
        return lastAnyAction;
    }

    private int StepTopMenuActionIndex(IReadOnlyList<TopMenuEntry> items, int currentIndex, int delta)
    {
        int count = items.Count;
        if (count == 0)
            return -1;

        if ((uint)currentIndex >= (uint)count)
            return delta > 0 ? FindFirstFocusableTopMenuIndex(items) : FindLastFocusableTopMenuIndex(items);

        int idx = currentIndex;
        for (int step = 0; step < count; step++)
        {
            idx = (idx + delta + count) % count;
            if (items[idx] is TopMenuActionItem action && IsTopMenuActionEnabled(action))
                return idx;
        }

        // Fall back to stepping across any non-separator action item when all items are disabled.
        idx = currentIndex;
        for (int step = 0; step < count; step++)
        {
            idx = (idx + delta + count) % count;
            if (items[idx] is TopMenuActionItem)
                return idx;
        }

        return -1;
    }

    // ---- Direct fallback actions for top-menu items not yet backed by standalone registered commands ----

    private void RunActiveEditorCommandFromTopMenuOnUi(string editorCommandId, bool requiresWritable)
    {
        var tab = current.Peek();
        if (tab is null || tab.Session.IsDisposed || comparison.Peek()?.Tab == tab)
            return;
        if (requiresWritable && IsTabReadOnlyOnUi(tab))
            return;
        if (tab.View is { } editor)
            _ = editor.ExecuteCommand(editorCommandId);
    }

    private void ShowFindReplaceFromTopMenuOnUi()
    {
        var tab = current.Peek();
        if (tab is null || tab.Session.IsDisposed || comparison.Peek()?.Tab == tab)
            return;
        tab.View?.HideSuggest();
        tab.View?.HideHover();
        tab.View?.ShowFindReplace();
    }

    private void ToggleAutoSaveFromTopMenuOnUi()
    {
        var nextValue = IsAutoSaveEnabledOnUi() ? "off" : "afterDelay";
        var msg = nextValue == "afterDelay" ? L("topMenu.autosaveOn") : L("topMenu.autosaveOff");
        PersistUserSettingFromShellOnUi("files.autoSave", nextValue, msg);
    }

    private void ToggleBooleanUserSettingFromTopMenuOnUi(string key, bool currentValue)
    {
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        var nextVal = AotJson.Element(!currentValue);
        Tasks.Run(
            DiagnosticCategories.Workspace,
            $"top_menu.persist.{key}",
            async ct =>
            {
                var result = await UpdateSettingValueAsync(key, nextVal, SettingsScope.User, ct).ConfigureAwait(false);
                if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
                    return;

                PostForEpoch(
                    capturedUiEpoch,
                    () =>
                    {
                        if (!result.Succeeded)
                        {
                            ShowNotificationOnUi(
                                NotificationSeverity.Error,
                                result.ErrorMessage ?? L("topMenu.updateSettingFailed", key),
                                source: L("settings.title"));
                            return;
                        }
                        appearanceRevision.Value = appearanceRevision.Peek() + 1;
                        BumpSettingsUiRevision();
                    },
                    DiagnosticCategories.Workspace,
                    $"top_menu.persist_done.{key}");
            },
            epoch: WindowEpoch);
    }

    private void TriggerAddFolderToWorkspaceFromTopMenuOnUi()
    {
        ShowNotificationOnUi(
            NotificationSeverity.Info,
            L("topMenu.addMultiRoot"),
            source: L("workbench.workspace"),
            actions:
            [
                new WorkbenchNotificationAction(
                    Label: L("topMenu.openWorkspaceFile"),
                    IsPrimary: true,
                    OnInvoke: () => DispatchUiCommand("workbench.action.openWorkspaceFile", CommandOrigin.Menu)),
            ]);
    }

    private void TriggerSaveWorkspaceAsFromTopMenuOnUi()
    {
        ShowNotificationOnUi(
            NotificationSeverity.Info,
            L("topMenu.workspaceConfigHelp"),
            source: L("workbench.workspace"));
    }

    private void OpenViewQuickPickFromTopMenuOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "top_menu.open_view_quickpick",
            async ct =>
            {
                try
                {
                    IReadOnlyList<ExtensionQuickPickItem> items =
                    [
                        new ExtensionQuickPickItem(1, L("topMenu.explorer"), Description: L("topMenu.primarySidebar")),
                        new ExtensionQuickPickItem(2, L("workbench.search"), Description: L("topMenu.primarySidebar")),
                        new ExtensionQuickPickItem(3, L("workbench.scm"), Description: L("topMenu.primarySidebar")),
                        new ExtensionQuickPickItem(4, L("workbench.debug"), Description: L("topMenu.primarySidebar")),
                        new ExtensionQuickPickItem(5, L("workbench.extensions"), Description: L("topMenu.primarySidebar")),
                        new ExtensionQuickPickItem(6, L("secondary.outline"), Description: L("topMenu.secondarySidebar")),
                        new ExtensionQuickPickItem(7, L("secondary.timeline"), Description: L("topMenu.secondarySidebar")),
                        new ExtensionQuickPickItem(8, L("panel.problems"), Description: L("topMenu.panel")),
                        new ExtensionQuickPickItem(9, L("panel.output"), Description: L("topMenu.panel")),
                        new ExtensionQuickPickItem(10, L("panel.debugConsole"), Description: L("topMenu.panel")),
                        new ExtensionQuickPickItem(11, L("panel.terminal"), Description: L("topMenu.panel")),
                    ];

                    var pick = await ShowQuickPickAsync(
                        new ExtensionQuickPickOptions(
                            Title: L("topMenu.openView"),
                            PlaceHolder: L("topMenu.chooseView")),
                        Task.FromResult(items),
                        ct).ConfigureAwait(false);

                    if (!pick.Accepted || pick.SelectedHandle is not { } handle || !WindowScope.IsActive)
                        return;

                    Post(() =>
                    {
                        switch (handle)
                        {
                            case 1:
                                ClearCustomActivityContainerOnUi();
                                sidebar.Value = View.Files;
                                break;
                            case 2:
                                OpenSearchSidebarFromCommandOnUi(expandReplace: false);
                                break;
                            case 3:
                                OpenSourceControlSidebarFromCommandOnUi();
                                break;
                            case 4:
                                OpenDebugSidebarFromCommandOnUi();
                                break;
                            case 5:
                                ShowExtensionsSidebarFromCommandOnUi();
                                break;
                            case 6:
                                SetSecondarySideBarVisibleOnUi(true);
                                SelectSecondarySideBarViewOnUi(SecondarySideBarView.Outline);
                                break;
                            case 7:
                                SetSecondarySideBarVisibleOnUi(true);
                                SelectSecondarySideBarViewOnUi(SecondarySideBarView.Timeline);
                                break;
                            case 8:
                                OpenProblemsPanel();
                                break;
                            case 9:
                                OpenBottomPanelTab(OutputBottomPanelTabId);
                                break;
                            case 10:
                                OpenBottomPanelTab(DebugConsoleBottomPanelTabId);
                                break;
                            case 11:
                                OpenBottomPanelTab(TerminalBottomPanelTabId);
                                break;
                        }
                    });
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            },
            epoch: WindowEpoch);
    }

    private void ShowWelcomeFromTopMenuOnUi()
    {
        CloseSettingsModalOnUi();
        CloseSettingsEditorTabOnUi();
        CloseKeybindingsEditorTabOnUi();
        CloseGitGraphOnUi();
        CloseExtensionDetailTabOnUi();
        if (gitDiff.Peek() is not null)
            CloseGitDiff();

        if (TabCount > 0)
        {
            ShowNotificationOnUi(
                NotificationSeverity.Info,
                L("topMenu.welcome"),
                source: L("topMenu.welcomeSource"),
                actions:
                [
                    new WorkbenchNotificationAction(
                        Label: L("topMenu.closeAllEditors"),
                        IsPrimary: false,
                        OnInvoke: CloseAllOpenEditorsOnUi),
                ]);
        }
    }

    private static TopMenuCategory[] BuildBuiltInTopMenuCategories()
    {
        static string Mod(string mac, string nonMac) => OperatingSystem.IsMacOS() ? mac : nonMac;

        static bool HasActive(Workbench w) => w.HasActiveEditorForTopMenuOnUi();
        static bool HasWritable(Workbench w) => w.HasWritableActiveEditorForTopMenuOnUi();
        static bool HasDirty(Workbench w) => w.HasDirtyOpenTabsForTopMenuOnUi();
        static bool IsDebugActive(Workbench w) =>
            w.DebugState is Core.Debug.DebugSessionState.Initializing or Core.Debug.DebugSessionState.Running or Core.Debug.DebugSessionState.Stopped;
        static bool IsDebugStopped(Workbench w) => w.DebugState == Core.Debug.DebugSessionState.Stopped;

        var sep = SharedMenuSeparator;

        static string CatalogLabel(string id) => BuiltInMessage("en", "topMenu." + id, []);
        static TopMenuCategory Category(string id, IReadOnlyList<TopMenuEntry> items) => new(id, CatalogLabel(id), items);
        static TopMenuActionItem MenuItem(string id, string? shortcut, string? commandId,
            Action<Workbench>? DirectAction = null, Func<Workbench, bool>? IsEnabled = null, Func<Workbench, bool>? IsChecked = null) =>
            new(id, CatalogLabel(id), shortcut, commandId, DirectAction, IsEnabled, IsChecked);

        return
        [
            Category("file",
                items:
                [
                    MenuItem("file.newFile", Mod("⌘N", "Ctrl+N"), "workbench.action.files.newUntitledFile"),
                    MenuItem("file.newWindow", Mod("⇧⌘N", "Ctrl+Shift+N"), "workbench.action.newWindow",
                        DirectAction: static w => _ = w.OpenNewWindowAsync()),
                    sep,
                    MenuItem("file.openFile", Mod("⌘O", "Ctrl+O"), "workbench.action.files.openFile"),
                    MenuItem("file.openFolder", Mod("⌘K ⌘O", "Ctrl+K Ctrl+O"), "workbench.action.files.openFolder"),
                    MenuItem("file.openWorkspace", null, "workbench.action.openWorkspaceFile"),
                    MenuItem("file.openRecent", Mod("⌃R", "Ctrl+R"), "workbench.action.openRecent"),
                    sep,
                    MenuItem("file.addFolderToWorkspace", null, "workbench.action.addRootFolder",
                        DirectAction: static w => w.TriggerAddFolderToWorkspaceFromTopMenuOnUi()),
                    MenuItem("file.saveWorkspaceAs", null, "workbench.action.saveWorkspaceAs",
                        DirectAction: static w => w.TriggerSaveWorkspaceAsFromTopMenuOnUi()),
                    sep,
                    MenuItem("file.save", Mod("⌘S", "Ctrl+S"), "workbench.action.files.save",
                        IsEnabled: HasWritable),
                    MenuItem("file.saveAll", Mod("⌥⌘S", "Ctrl+K S"), "workbench.action.files.saveAll",
                        IsEnabled: HasDirty),
                    MenuItem("file.revert", null, "workbench.action.files.revert",
                        IsEnabled: HasActive),
                    sep,
                    MenuItem("file.autoSave", null, "workbench.action.toggleAutoSave",
                        DirectAction: static w => w.ToggleAutoSaveFromTopMenuOnUi(),
                        IsChecked: static w => w.IsAutoSaveEnabledOnUi()),
                    MenuItem("file.settings", Mod("⌘,", "Ctrl+,"), "workbench.action.openSettings"),
                    MenuItem("file.keybindings", Mod("⌘K ⌘S", "Ctrl+K Ctrl+S"), "workbench.action.openGlobalKeybindings"),
                    MenuItem("file.importVsCode", null, "workbench.action.importVsCodeConfig",
                        DirectAction: static w => w.OpenVsCodeImportDialogOnUi()),
                    sep,
                    MenuItem("file.closeEditor", Mod("⌘W", "Ctrl+W"), "workbench.action.closeActiveEditor",
                        IsEnabled: HasActive),
                    MenuItem("file.closeAllEditors", Mod("⌘K ⌘W", "Ctrl+K Ctrl+W"), "workbench.action.closeAllEditors",
                        DirectAction: static w => w.CloseAllOpenEditorsOnUi(),
                        IsEnabled: static w => w.TabCount > 0),
                    MenuItem("file.closeFolder", Mod("⌘K F", "Ctrl+K F"), "workbench.action.closeFolder",
                        IsEnabled: static w => w.HasOpenWorkspaceForTopMenuOnUi()),
                ]),

            Category("edit",
                items:
                [
                    MenuItem("edit.undo", Mod("⌘Z", "Ctrl+Z"), "undo", IsEnabled: HasWritable),
                    MenuItem("edit.redo", Mod("⇧⌘Z", "Ctrl+Y"), "redo", IsEnabled: HasWritable),
                    sep,
                    MenuItem("edit.cut", Mod("⌘X", "Ctrl+X"), "editor.action.clipboardCutAction",
                        DirectAction: static w => w.RunActiveEditorCommandFromTopMenuOnUi("editor.action.clipboardCutAction", requiresWritable: true),
                        IsEnabled: HasWritable),
                    MenuItem("edit.copy", Mod("⌘C", "Ctrl+C"), "editor.action.clipboardCopyAction",
                        DirectAction: static w => w.RunActiveEditorCommandFromTopMenuOnUi("editor.action.clipboardCopyAction", requiresWritable: false),
                        IsEnabled: HasActive),
                    MenuItem("edit.paste", Mod("⌘V", "Ctrl+V"), "editor.action.clipboardPasteAction",
                        DirectAction: static w => w.RunActiveEditorCommandFromTopMenuOnUi("editor.action.clipboardPasteAction", requiresWritable: true),
                        IsEnabled: HasWritable),
                    sep,
                    MenuItem("edit.find", Mod("⌘F", "Ctrl+F"), "actions.find", IsEnabled: HasActive),
                    MenuItem("edit.replace", Mod("⌥⌘F", "Ctrl+H"), "editor.action.startFindReplaceAction",
                        DirectAction: static w => w.ShowFindReplaceFromTopMenuOnUi(),
                        IsEnabled: HasWritable),
                    sep,
                    MenuItem("edit.findInFiles", Mod("⇧⌘F", "Ctrl+Shift+F"), "workbench.action.findInFiles"),
                    MenuItem("edit.replaceInFiles", Mod("⇧⌘H", "Ctrl+Shift+H"), "workbench.action.replaceInFiles"),
                    sep,
                    MenuItem("edit.toggleLineComment", Mod("⌘/", "Ctrl+/"), "editor.action.commentLine",
                        IsEnabled: HasWritable),
                    MenuItem("edit.formatDocument", Mod("⇧⌥F", "Shift+Alt+F"), "editor.action.formatDocument",
                        IsEnabled: HasWritable),
                    MenuItem("edit.emmetExpand", "Tab", "editor.emmet.action.expandAbbreviation",
                        IsEnabled: HasWritable),
                    MenuItem("edit.emmetWrap", null, "editor.emmet.action.wrapWithAbbreviation",
                        IsEnabled: HasWritable),
                    sep,
                    MenuItem("edit.sortLinesAsc", null, "editor.action.sortLinesAscending",
                        IsEnabled: HasWritable),
                    MenuItem("edit.sortLinesDesc", null, "editor.action.sortLinesDescending",
                        IsEnabled: HasWritable),
                    MenuItem("edit.deleteDuplicateLines", null, "editor.action.deleteDuplicateLines",
                        IsEnabled: HasWritable),
                    MenuItem("edit.joinLines", null, "editor.action.joinLines",
                        IsEnabled: HasWritable),
                    MenuItem("edit.transformUppercase", null, "editor.action.transformToUppercase",
                        IsEnabled: HasWritable),
                    MenuItem("edit.transformLowercase", null, "editor.action.transformToLowercase",
                        IsEnabled: HasWritable),
                    sep,
                    MenuItem("edit.compareWithClipboard", Mod("⌘K C", "Ctrl+K C"), "workbench.files.action.compareWithClipboard",
                        IsEnabled: HasActive),
                ]),

            Category("selection",
                items:
                [
                    MenuItem("selection.selectAll", Mod("⌘A", "Ctrl+A"), "editor.action.selectAll",
                        DirectAction: static w => w.RunActiveEditorCommandFromTopMenuOnUi("editor.action.selectAll", requiresWritable: false),
                        IsEnabled: HasActive),
                    sep,
                    MenuItem("selection.copyLineUp", Mod("⇧⌥↑", "Shift+Alt+Up"), "editor.action.copyLinesUpAction",
                        IsEnabled: HasWritable),
                    MenuItem("selection.copyLineDown", Mod("⇧⌥↓", "Shift+Alt+Down"), "editor.action.copyLinesDownAction",
                        IsEnabled: HasWritable),
                    MenuItem("selection.moveLineUp", Mod("⌥↑", "Alt+Up"), "editor.action.moveLinesUpAction",
                        IsEnabled: HasWritable),
                    MenuItem("selection.moveLineDown", Mod("⌥↓", "Alt+Down"), "editor.action.moveLinesDownAction",
                        IsEnabled: HasWritable),
                    sep,
                    MenuItem("selection.addNextMatch", Mod("⌘D", "Ctrl+D"), "editor.action.addSelectionToNextFindMatch",
                        IsEnabled: HasActive),
                    MenuItem("selection.selectAllMatches", Mod("⇧⌘L", "Ctrl+Shift+L"), "editor.action.selectHighlights",
                        IsEnabled: HasActive),
                    MenuItem("selection.addCursorAbove", Mod("⌥⌘↑", "Ctrl+Alt+Up"), "editor.action.insertCursorAbove",
                        IsEnabled: HasActive),
                    MenuItem("selection.addCursorBelow", Mod("⌥⌘↓", "Ctrl+Alt+Down"), "editor.action.insertCursorBelow",
                        IsEnabled: HasActive),
                ]),

            Category("view",
                items:
                [
                    MenuItem("view.commandPalette", Mod("⇧⌘P", "Ctrl+Shift+P"), "workbench.action.showCommands"),
                    MenuItem("view.openView", null, "workbench.action.openView",
                        DirectAction: static w => w.OpenViewQuickPickFromTopMenuOnUi()),
                    sep,
                    MenuItem("view.togglePrimarySideBar", Mod("⌘B", "Ctrl+B"), "workbench.action.toggleSidebarVisibility",
                        IsChecked: static w => w.IsPrimarySideBarOpenForTopMenuOnUi()),
                    MenuItem("view.toggleSecondarySideBar", Mod("⌃⌥B", "Ctrl+Alt+B"), "workbench.action.toggleAuxiliaryBar",
                        DirectAction: static w => w.ToggleSecondarySideBarOnUi(),
                        IsChecked: static w => w.IsSecondarySideBarVisible),
                    MenuItem("view.togglePanel", Mod("⌘J", "Ctrl+J"), "workbench.action.togglePanel",
                        IsChecked: static w => w.IsBottomPanelOpen),
                    MenuItem("view.toggleWordWrap", Mod("⌥Z", "Alt+Z"), "editor.action.toggleWordWrap",
                        IsChecked: static w => w.IsWordWrapEnabledForTopMenuOnUi()),
                    MenuItem("view.toggleMinimap", null, "editor.action.toggleMinimap",
                        IsChecked: static w => w.IsMinimapEnabledForTopMenuOnUi()),
                    MenuItem("view.toggleBreadcrumbs", null, "breadcrumbs.toggle",
                        DirectAction: static w => w.ToggleBooleanUserSettingFromTopMenuOnUi("breadcrumbs.enabled", w.CurrentBreadcrumbsEnabled),
                        IsChecked: static w => w.CurrentBreadcrumbsEnabled),
                    MenuItem("view.toggleStatusBar", null, "workbench.action.toggleStatusbarVisibility",
                        DirectAction: static w => w.ToggleBooleanUserSettingFromTopMenuOnUi("workbench.statusBar.visible", w.CurrentStatusBarVisible),
                        IsChecked: static w => w.CurrentStatusBarVisible),
                    MenuItem("view.toggleZenMode", Mod("⌘K Z", "Ctrl+K Z"), "workbench.action.toggleZenMode",
                        IsChecked: static w => w.IsZenModeActive),
                    MenuItem("view.toggleCenteredLayout", null, "workbench.action.toggleCenteredLayout",
                        IsChecked: static w => w.IsCenteredEditorLayout),
                    MenuItem("view.selectTheme", Mod("⌘K ⌘T", "Ctrl+K Ctrl+T"), "workbench.action.selectTheme"),
                    sep,
                    MenuItem("view.zoomIn", Mod("⌘=", "Ctrl+="), "workbench.action.zoomIn"),
                    MenuItem("view.zoomOut", Mod("⌘-", "Ctrl+-"), "workbench.action.zoomOut"),
                    MenuItem("view.zoomReset", Mod("⌘0", "Ctrl+0"), "workbench.action.zoomReset"),
                    sep,
                    MenuItem("view.explorer", Mod("⇧⌘E", "Ctrl+Shift+E"), "workbench.view.explorer",
                        DirectAction: static w =>
                        {
                            w.ClearCustomActivityContainerOnUi();
                            w.sidebar.Value = View.Files;
                        }),
                    MenuItem("view.search", Mod("⇧⌘F", "Ctrl+Shift+F"), "workbench.action.findInFiles"),
                    MenuItem("view.scm", Mod("⌃⇧G", "Ctrl+Shift+G"), "workbench.view.scm"),
                    MenuItem("view.gitGraph", null, "git.viewGraph"),
                    MenuItem("view.debug", Mod("⇧⌘D", "Ctrl+Shift+D"), "workbench.view.debug"),
                    MenuItem("view.testing", null, "workbench.view.testing"),
                    MenuItem("view.extensions", Mod("⇧⌘X", "Ctrl+Shift+X"), "workbench.view.extensions"),
                    MenuItem("view.problems", Mod("⇧⌘M", "Ctrl+Shift+M"), "workbench.actions.view.problems"),
                    MenuItem("view.output", Mod("⇧⌘U", "Ctrl+Shift+U"), "workbench.action.output.toggleOutput"),
                    MenuItem("view.debugConsole", Mod("⇧⌘Y", "Ctrl+Shift+Y"), "workbench.debug.action.toggleRepl"),
                    MenuItem("view.terminal", Mod("⌃`", "Ctrl+`"), "workbench.action.terminal.toggleTerminal"),
                ]),

            Category("go",
                items:
                [
                    MenuItem("go.back", Mod("⌃-", "Alt+Left"), "workbench.action.navigateBack",
                        IsEnabled: static w => w.CanNavigateBack),
                    MenuItem("go.forward", Mod("⌃⇧-", "Alt+Right"), "workbench.action.navigateForward",
                        IsEnabled: static w => w.CanNavigateForward),
                    sep,
                    MenuItem("go.file", Mod("⌘P", "Ctrl+P"), "workbench.action.quickOpen"),
                    MenuItem("go.workspaceSymbol", Mod("⌘T", "Ctrl+T"), "workbench.action.showAllSymbols"),
                    MenuItem("go.editorSymbol", Mod("⇧⌘O", "Ctrl+Shift+O"), "workbench.action.gotoSymbol"),
                    MenuItem("go.line", Mod("⌃G", "Ctrl+G"), "workbench.action.gotoLine"),
                    sep,
                    MenuItem("go.definition", "F12", "editor.action.revealDefinition", IsEnabled: HasActive),
                    MenuItem("go.typeDefinition", null, "editor.action.goToTypeDefinition", IsEnabled: HasActive),
                    MenuItem("go.implementation", Mod("⌘F12", "Ctrl+F12"), "editor.action.goToImplementation", IsEnabled: HasActive),
                    MenuItem("go.references", Mod("⇧F12", "Shift+F12"), "editor.action.referenceSearch.trigger", IsEnabled: HasActive),
                    MenuItem("go.callHierarchy", Mod("⇧⌥H", "Shift+Alt+H"), "editor.showCallHierarchy", IsEnabled: HasActive),
                    MenuItem("go.typeHierarchy", null, "editor.showTypeHierarchy", IsEnabled: HasActive),
                    sep,
                    MenuItem("go.nextProblem", "F8", "editor.action.marker.next"),
                    MenuItem("go.prevProblem", Mod("⇧F8", "Shift+F8"), "editor.action.marker.prev"),
                ]),

            Category("run",
                items:
                [
                    MenuItem("run.startDebugging", "F5", "workbench.action.debug.start"),
                    MenuItem("run.stopDebugging", Mod("⇧F5", "Shift+F5"), "workbench.action.debug.stop",
                        IsEnabled: IsDebugActive),
                    MenuItem("run.restartDebugging", Mod("⇧⌘F5", "Ctrl+Shift+F5"), "workbench.action.debug.restart",
                        IsEnabled: IsDebugActive),
                    sep,
                    MenuItem("run.stepOver", "F10", "workbench.action.debug.stepOver", IsEnabled: IsDebugStopped),
                    MenuItem("run.stepInto", "F11", "workbench.action.debug.stepInto", IsEnabled: IsDebugStopped),
                    MenuItem("run.stepOut", Mod("⇧F11", "Shift+F11"), "workbench.action.debug.stepOut", IsEnabled: IsDebugStopped),
                    MenuItem("run.continue", "F5", "workbench.action.debug.start",
                        DirectAction: static w => w.TriggerContinueDebugFromUi(),
                        IsEnabled: IsDebugStopped),
                    sep,
                    MenuItem("run.toggleBreakpoint", "F9", "editor.debug.action.toggleBreakpoint", IsEnabled: HasActive),
                    MenuItem("run.conditionalBreakpoint", null, "editor.debug.action.conditionalBreakpoint", IsEnabled: HasActive),
                    MenuItem("run.addLogPoint", null, "editor.debug.action.addLogPoint", IsEnabled: HasActive),
                    MenuItem("run.openLaunchJson", null, "workbench.action.debug.configure"),
                    MenuItem("run.buildTask", Mod("⇧⌘B", "Ctrl+Shift+B"), "workbench.action.tasks.build"),
                    MenuItem("run.runTask", null, "workbench.action.tasks.runTask"),
                ]),

            Category("terminal",
                items:
                [
                    MenuItem("terminal.new", Mod("⌃⇧`", "Ctrl+Shift+`"), "workbench.action.terminal.new"),
                    MenuItem("terminal.split", Mod("⌃⇧5", "Ctrl+Shift+5"), "workbench.action.terminal.split",
                        DirectAction: static w => w.NewTerminalFromCommandOnUi()),
                    sep,
                    MenuItem("terminal.runTask", null, "workbench.action.tasks.runTask"),
                    MenuItem("terminal.buildTask", Mod("⇧⌘B", "Ctrl+Shift+B"), "workbench.action.tasks.build"),
                    sep,
                    MenuItem("terminal.clear", null, "workbench.action.terminal.clear",
                        DirectAction: static w => w.ClearActiveTerminal()),
                ]),

            Category("help",
                items:
                [
                    MenuItem("help.welcome", null, "workbench.action.showWelcomePage",
                        DirectAction: static w => w.ShowWelcomeFromTopMenuOnUi()),
                    MenuItem("help.keybindingsRef", Mod("⌘K ⌘S", "Ctrl+K Ctrl+S"), "workbench.action.openGlobalKeybindings"),
                    MenuItem("help.openSettings", Mod("⌘,", "Ctrl+,"), "workbench.action.openSettings"),
                    MenuItem("help.displayLanguage", null, ConfigureLocaleCommand),
                    sep,
                    MenuItem("help.memoryStatus", null, "workbench.action.developer.showMemoryStatus"),
                    MenuItem("help.trimMemory", null, "workbench.action.developer.trimMemory"),
                    MenuItem("help.manageTrust", null, "workbench.action.manageTrust"),
                    MenuItem("help.checkExtUpdates", null, "workbench.extensions.action.checkForUpdates"),
                    sep,
                    MenuItem("help.checkForUpdates", null, "update.checkForUpdates",
                        DirectAction: static w => w.TriggerPrimaryUpdateActionFromUi()),
                    MenuItem("help.releaseNotes", null, "update.showCurrentReleaseNotes",
                        DirectAction: static w => w.ShowReleaseNotesOnUi()),
                    MenuItem("help.about", null, "workbench.action.showAboutDialog",
                        DirectAction: static w => w.OpenAboutDialogOnUi()),
                ]),
        ];
    }
}

/// <summary>
/// Root-mounted overlay presenting the active VS Code top-level menu dropdown (and optional compact category list)
/// with click-outside backdrop dismissal and full keyboard navigation.
/// </summary>
internal sealed class TopMenuDropdownOverlay(Workbench owner) : Component
{
    private readonly Ref<Element> activeMenuRef = new();
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is TopMenuDropdownOverlay o && ReferenceEquals(owner, o.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((TopMenuDropdownOverlay)other).owner;

    protected override void OnMount() => activeMenuRef.Current?.Focus();

    private void OnKeyDownCapture(KeyEvent e)
    {
        if (e.IsRepeat)
            return;
        owner.HandleTopMenuKeyDownOnUi(e);
    }

    protected override Node Build()
    {
        var activeMenuId = owner.OpenTopMenuIdState.Value;
        var focusedIndex = owner.TopMenuFocusedIndexState.Value;
        var compactOpen = owner.TopMenuCompactOpenState.Value;

        // Subscribe to relevant live workbench states so checkmarks and enabled flags stay accurate while open.
        _ = owner.SettingsUiRevisionState.Value;
        _ = owner.AppearanceRevisionState.Value;
        _ = owner.ActiveTabState.Value;
        _ = owner.WorkspaceFolderState.Value;
        _ = owner.WorkspaceRootsState.Value;
        _ = owner.CurrentCodeWorkspaceState.Value;
        _ = owner.NavHistoryRevisionState.Value;
        _ = owner.DebugSessionState.Value;
        _ = owner.AppUpdateStateState.Value;
        _ = owner.SecondarySideBarVisibleState.Value;

        UseEffect(() =>
        {
            activeMenuRef.Current?.Focus();
            return null;
        }, activeMenuId, compactOpen);

        bool isLight = owner.IsLightColorThemeOnUi;
        var panelBg = isLight ? "#f3f3f3" : "#252526";
        var panelBorder = isLight ? "#d0d0d0" : "#454545";
        var panelText = isLight ? "#1f1f1f" : "#cccccc";

        NodeList overlayChildren = [with(capacity: 2)];

        if (compactOpen)
        {
            overlayChildren.Add(BuildCompactCategoryList(
                activeMenuId,
                activeMenuId is null ? focusedIndex : -1,
                panelBg,
                panelBorder,
                panelText));
        }

        if (activeMenuId is not null && TryFindCategory(activeMenuId, out var category))
        {
            overlayChildren.Add(BuildCategoryDropdown(
                category,
                focusedIndex,
                compactOpen,
                panelBg,
                panelBorder,
                panelText));
        }

        var backdrop = new Div
        {
            Class = "wb-top-menu-backdrop",
            Style = "position:fixed;inset:0;z-index:70;background:transparent;pointer-events:none;",
            OnKeyDownCapture = OnKeyDownCapture,
            Children = overlayChildren,
        };
        backdrop.Attributes["data-slot"] = "top-menu-backdrop";
        return backdrop;
    }

    private Node BuildCompactCategoryList(
        string? activeSubmenuId,
        int focusedIndex,
        string panelBg,
        string panelBorder,
        string panelText)
    {
        var categories = Workbench.TopMenuCategories;
        NodeList rows = [with(capacity: categories.Count)];

        for (int i = 0; i < categories.Count; i++)
        {
            var cat = categories[i];
            var capturedId = cat.Id;
            var capturedIdx = i;
            bool isOpen = string.Equals(activeSubmenuId, cat.Id, StringComparison.Ordinal);
            bool isFocused = isOpen || focusedIndex == i;

            var chevron = Workbench.Glyph(ArcIcons.ChevronRight, 13);
            chevron.Style = "width:13px;height:13px;flex-shrink:0;pointer-events:none;opacity:0.8;";

            var rowBtn = new Button
            {
                Key = "compact-cat:" + cat.Id,
                Class = isFocused ? "wb-button wb-menu-item wb-menu-item-focused" : "wb-button wb-menu-item",
                Style = "height:26px;width:100%;padding:0 10px;border-radius:4px;justify-content:space-between;gap:12px;font-size:12px;",
                OnPointerEnter = _ =>
                {
                    if (activeSubmenuId is not null)
                        owner.OpenTopMenuSubmenuFromCompactOnUi(capturedId);
                    else
                        owner.SetTopMenuFocusedIndexOnUi(capturedIdx);
                },
                OnClick = e =>
                {
                    e.StopPropagation();
                    owner.OpenTopMenuSubmenuFromCompactOnUi(capturedId);
                },
                Children =
                [
                    with(capacity: 2),
                    new Text(owner.L("topMenu." + cat.Id)) { Class = "wb-menu-label wb-truncate" },
                    chevron,
                ],
            };
            rowBtn.Attributes["type"] = "button";
            rowBtn.Attributes["role"] = "menuitem";
            rowBtn.Attributes["aria-haspopup"] = "menu";
            rowBtn.Attributes["aria-expanded"] = isOpen ? "true" : "false";
            rowBtn.Attributes["aria-label"] = owner.L("topMenu." + cat.Id);
            rowBtn.Attributes["data-slot"] = "top-menu-compact-item";
            rowBtn.Attributes["data-menu-id"] = cat.Id;
            rowBtn.Attributes["data-focused"] = isFocused ? "true" : "false";
            rows.Add(rowBtn);
        }

        var (leftPx, topPx) = owner.ResolveTopMenuCompactAnchorOnUi();
        var card = new Div
        {
            Key = "top-menu-compact-list",
            Ref = activeSubmenuId is null ? activeMenuRef : null,
            TabIndex = 0,
            Class = "wb-menu-dropdown wb-top-menu-compact wb-popover-enter",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"position:fixed;left:{leftPx:0}px;top:{topPx:0}px;z-index:71;min-width:196px;padding:4px;background:{panelBg};border:1px solid {panelBorder};color:{panelText};border-radius:6px;display:flex;flex-direction:column;gap:1px;outline:none;pointer-events:auto;"),
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = rows,
        };
        card.Attributes["data-slot"] = "top-menu-compact-list";
        card.Attributes["role"] = "menu";
        card.Attributes["aria-label"] = owner.L("topMenu.appMenu");
        return card;
    }

    private Node BuildCategoryDropdown(
        TopMenuCategory category,
        int focusedIndex,
        bool compactOpen,
        string panelBg,
        string panelBorder,
        string panelText)
    {
        var entries = category.Items;
        NodeList itemNodes = [with(capacity: entries.Count)];

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            int capturedIndex = i;

            // Exhaustive C# 15 closed-hierarchy switch (no wildcard required).
            Node node = entry switch
            {
                TopMenuSeparator => BuildSeparatorNode(category.Id, capturedIndex),
                TopMenuActionItem action => BuildActionItemNode(category.Id, action, capturedIndex, focusedIndex == capturedIndex),
            };
            itemNodes.Add(node);
        }

        var (leftPx, topPx) = owner.ResolveTopMenuDropdownAnchorOnUi(category.Id, compactOpen);
        var dropdown = new Div
        {
            Key = "top-menu-dropdown:" + category.Id,
            Ref = activeMenuRef,
            TabIndex = 0,
            Class = "wb-menu-dropdown wb-popover-enter",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"position:fixed;left:{leftPx:0}px;top:{topPx:0}px;z-index:72;min-width:256px;max-width:340px;padding:4px;background:{panelBg};border:1px solid {panelBorder};color:{panelText};border-radius:6px;display:flex;flex-direction:column;gap:1px;outline:none;pointer-events:auto;"),
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = itemNodes,
        };
        dropdown.Attributes["data-slot"] = "top-menu-dropdown";
        dropdown.Attributes["data-menu-id"] = category.Id;
        dropdown.Attributes["role"] = "menu";
        dropdown.Attributes["aria-label"] = owner.L("topMenu." + category.Id);
        return dropdown;
    }

    private Node BuildActionItemNode(string menuId, TopMenuActionItem action, int index, bool isFocused)
    {
        bool enabled = owner.IsTopMenuActionEnabled(action);
        bool isChecked = owner.IsTopMenuActionChecked(action);

        Node checkSlot = isChecked
            ? Workbench.Glyph(ArcIcons.Check, 12)
            : new Div { Style = "width:12px;height:12px;flex-shrink:0;" };

        bool hasShortcut = !string.IsNullOrEmpty(action.Shortcut);
        string label = owner.L("topMenu." + action.Id);
        NodeList rowChildren = [with(capacity: hasShortcut ? 3 : 2), checkSlot, new Text(label) { Class = "wb-menu-label wb-truncate", Style = "flex:1;min-width:0;text-align:left;" }];
        if (hasShortcut)
        {
            var shortcutNode = new Text(action.Shortcut!)
            {
                Class = "wb-menu-kbd",
                Style = "font-size:11px;opacity:0.75;flex-shrink:0;margin-left:16px;",
            };
            shortcutNode.Attributes["data-slot"] = "top-menu-shortcut";
            rowChildren.Add(shortcutNode);
        }

        string itemClass = !enabled
            ? "wb-button wb-menu-item wb-menu-item-disabled"
            : isFocused
                ? "wb-button wb-menu-item wb-menu-item-focused"
                : "wb-button wb-menu-item";

        var capturedAction = action;
        int capturedIndex = index;
        var btn = new Button
        {
            Key = $"{menuId}:{action.Id}",
            Class = itemClass,
            Disabled = !enabled,
            Style = enabled
                ? "height:26px;width:100%;padding:0 10px;border-radius:4px;justify-content:flex-start;gap:8px;font-size:12px;"
                : "height:26px;width:100%;padding:0 10px;border-radius:4px;justify-content:flex-start;gap:8px;font-size:12px;opacity:0.45;",
            OnPointerEnter = _ =>
            {
                if (enabled)
                    owner.SetTopMenuFocusedIndexOnUi(capturedIndex);
            },
            OnClick = e =>
            {
                e.StopPropagation();
                if (enabled)
                    owner.ExecuteTopMenuActionOnUi(capturedAction);
            },
            Children = rowChildren,
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["role"] = "menuitem";
        btn.Attributes["aria-label"] = label;
        btn.Attributes["data-slot"] = "top-menu-item";
        btn.Attributes["data-menu-id"] = menuId;
        btn.Attributes["data-item-id"] = action.Id;
        if (!string.IsNullOrEmpty(action.CommandId))
            btn.Attributes["data-command-id"] = action.CommandId!;
        btn.Attributes["data-focused"] = isFocused && enabled ? "true" : "false";
        btn.Attributes["data-disabled"] = enabled ? "false" : "true";
        btn.Attributes["data-checked"] = isChecked ? "true" : "false";
        if (!enabled)
            btn.Attributes["aria-disabled"] = "true";
        return btn;
    }

    private static Node BuildSeparatorNode(string menuId, int index)
    {
        // Intentionally omit role="separator" so WorkbenchTests editor-split separator queries remain unaffected.
        var sep = new Div
        {
            Key = $"{menuId}:sep:{index}",
            Class = "wb-menu-sep",
            Style = "height:1px;margin:4px 8px;background:rgba(128,128,128,0.28);flex-shrink:0;",
        };
        sep.Attributes["data-slot"] = "top-menu-separator";
        return sep;
    }

    private static bool TryFindCategory(string menuId, out TopMenuCategory category)
    {
        var categories = Workbench.TopMenuCategories;
        for (int i = 0; i < categories.Count; i++)
        {
            if (string.Equals(categories[i].Id, menuId, StringComparison.OrdinalIgnoreCase))
            {
                category = categories[i];
                return true;
            }
        }
        category = null!;
        return false;
    }
}
