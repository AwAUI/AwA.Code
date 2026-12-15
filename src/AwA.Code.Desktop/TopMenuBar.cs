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
            compactBtn.Attributes["title"] = "应用程序菜单";
            compactBtn.Attributes["aria-label"] = "应用程序菜单";
            compactBtn.Attributes["aria-haspopup"] = "menu";
            compactBtn.Attributes["aria-expanded"] = isOpen ? "true" : "false";
            compactBtn.Attributes["data-slot"] = "top-menubar-compact-btn";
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
                Children = [with(capacity: 1), new Text(category.Label)],
            };
            btn.Attributes["type"] = "button";
            btn.Attributes["role"] = "menuitem";
            btn.Attributes["title"] = category.Label;
            btn.Attributes["aria-label"] = category.Label;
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
        bar.Attributes["aria-label"] = "主菜单";
        bar.Attributes["data-slot"] = "top-menubar";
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
        var msg = nextValue == "afterDelay" ? "已开启自动保存（延迟保存）" : "已关闭自动保存";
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
                                result.ErrorMessage ?? $"更新设置 {key} 失败。",
                                source: "设置");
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
            "请通过“打开工作区文件 (.code-workspace)”或工作区管理器添加多根文件夹。",
            source: "工作区",
            actions:
            [
                new WorkbenchNotificationAction(
                    Label: "打开工作区文件",
                    IsPrimary: true,
                    OnInvoke: () => DispatchUiCommand("workbench.action.openWorkspaceFile", CommandOrigin.Menu)),
            ]);
    }

    private void TriggerSaveWorkspaceAsFromTopMenuOnUi()
    {
        ShowNotificationOnUi(
            NotificationSeverity.Info,
            "可使用 .code-workspace 清单保存和管理多根工作区配置。",
            source: "工作区");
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
                        new ExtensionQuickPickItem(1, "资源管理器", Description: "主侧栏"),
                        new ExtensionQuickPickItem(2, "搜索", Description: "主侧栏"),
                        new ExtensionQuickPickItem(3, "源代码管理", Description: "主侧栏"),
                        new ExtensionQuickPickItem(4, "运行和调试", Description: "主侧栏"),
                        new ExtensionQuickPickItem(5, "扩展", Description: "主侧栏"),
                        new ExtensionQuickPickItem(6, "大纲", Description: "辅助侧栏"),
                        new ExtensionQuickPickItem(7, "时间线", Description: "辅助侧栏"),
                        new ExtensionQuickPickItem(8, "问题", Description: "面板"),
                        new ExtensionQuickPickItem(9, "输出", Description: "面板"),
                        new ExtensionQuickPickItem(10, "调试控制台", Description: "面板"),
                        new ExtensionQuickPickItem(11, "终端", Description: "面板"),
                    ];

                    var pick = await ShowQuickPickAsync(
                        new ExtensionQuickPickOptions(
                            Title: "打开视图",
                            PlaceHolder: "选择要聚焦的视图"),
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
                "欢迎使用 AwA.Code（关闭全部编辑器可返回欢迎页）。",
                source: "欢迎",
                actions:
                [
                    new WorkbenchNotificationAction(
                        Label: "关闭所有编辑器",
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

        return
        [
            new TopMenuCategory(
                Id: "file",
                Label: "文件",
                Items:
                [
                    new TopMenuActionItem("file.newFile", "新建文件", Mod("⌘N", "Ctrl+N"), "workbench.action.files.newUntitledFile"),
                    new TopMenuActionItem("file.newWindow", "新建窗口", Mod("⇧⌘N", "Ctrl+Shift+N"), "workbench.action.newWindow",
                        DirectAction: static w => _ = w.OpenNewWindowAsync()),
                    sep,
                    new TopMenuActionItem("file.openFile", "打开文件...", Mod("⌘O", "Ctrl+O"), "workbench.action.files.openFile"),
                    new TopMenuActionItem("file.openFolder", "打开文件夹...", Mod("⌘K ⌘O", "Ctrl+K Ctrl+O"), "workbench.action.files.openFolder"),
                    new TopMenuActionItem("file.openWorkspace", "打开工作区文件 (.code-workspace)...", null, "workbench.action.openWorkspaceFile"),
                    new TopMenuActionItem("file.openRecent", "打开最近使用的内容...", Mod("⌃R", "Ctrl+R"), "workbench.action.openRecent"),
                    sep,
                    new TopMenuActionItem("file.addFolderToWorkspace", "将文件夹添加到工作区...", null, "workbench.action.addRootFolder",
                        DirectAction: static w => w.TriggerAddFolderToWorkspaceFromTopMenuOnUi()),
                    new TopMenuActionItem("file.saveWorkspaceAs", "将工作区另存为...", null, "workbench.action.saveWorkspaceAs",
                        DirectAction: static w => w.TriggerSaveWorkspaceAsFromTopMenuOnUi()),
                    sep,
                    new TopMenuActionItem("file.save", "保存", Mod("⌘S", "Ctrl+S"), "workbench.action.files.save",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("file.saveAll", "全部保存", Mod("⌥⌘S", "Ctrl+K S"), "workbench.action.files.saveAll",
                        IsEnabled: HasDirty),
                    new TopMenuActionItem("file.revert", "还原文件", null, "workbench.action.files.revert",
                        IsEnabled: HasActive),
                    sep,
                    new TopMenuActionItem("file.autoSave", "自动保存", null, "workbench.action.toggleAutoSave",
                        DirectAction: static w => w.ToggleAutoSaveFromTopMenuOnUi(),
                        IsChecked: static w => w.IsAutoSaveEnabledOnUi()),
                    new TopMenuActionItem("file.settings", "首选项: 设置", Mod("⌘,", "Ctrl+,"), "workbench.action.openSettings"),
                    new TopMenuActionItem("file.keybindings", "键盘快捷方式", Mod("⌘K ⌘S", "Ctrl+K Ctrl+S"), "workbench.action.openGlobalKeybindings"),
                    new TopMenuActionItem("file.importVsCode", "从 VS Code / Cursor 等导入配置...", null, "workbench.action.importVsCodeConfig",
                        DirectAction: static w => w.OpenVsCodeImportDialogOnUi()),
                    sep,
                    new TopMenuActionItem("file.closeEditor", "关闭编辑器", Mod("⌘W", "Ctrl+W"), "workbench.action.closeActiveEditor",
                        IsEnabled: HasActive),
                    new TopMenuActionItem("file.closeAllEditors", "关闭所有编辑器", Mod("⌘K ⌘W", "Ctrl+K Ctrl+W"), "workbench.action.closeAllEditors",
                        DirectAction: static w => w.CloseAllOpenEditorsOnUi(),
                        IsEnabled: static w => w.TabCount > 0),
                ]),

            new TopMenuCategory(
                Id: "edit",
                Label: "编辑",
                Items:
                [
                    new TopMenuActionItem("edit.undo", "撤销", Mod("⌘Z", "Ctrl+Z"), "undo", IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.redo", "重做", Mod("⇧⌘Z", "Ctrl+Y"), "redo", IsEnabled: HasWritable),
                    sep,
                    new TopMenuActionItem("edit.cut", "剪切", Mod("⌘X", "Ctrl+X"), "editor.action.clipboardCutAction",
                        DirectAction: static w => w.RunActiveEditorCommandFromTopMenuOnUi("editor.action.clipboardCutAction", requiresWritable: true),
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.copy", "复制", Mod("⌘C", "Ctrl+C"), "editor.action.clipboardCopyAction",
                        DirectAction: static w => w.RunActiveEditorCommandFromTopMenuOnUi("editor.action.clipboardCopyAction", requiresWritable: false),
                        IsEnabled: HasActive),
                    new TopMenuActionItem("edit.paste", "粘贴", Mod("⌘V", "Ctrl+V"), "editor.action.clipboardPasteAction",
                        DirectAction: static w => w.RunActiveEditorCommandFromTopMenuOnUi("editor.action.clipboardPasteAction", requiresWritable: true),
                        IsEnabled: HasWritable),
                    sep,
                    new TopMenuActionItem("edit.find", "查找", Mod("⌘F", "Ctrl+F"), "actions.find", IsEnabled: HasActive),
                    new TopMenuActionItem("edit.replace", "替换", Mod("⌥⌘F", "Ctrl+H"), "editor.action.startFindReplaceAction",
                        DirectAction: static w => w.ShowFindReplaceFromTopMenuOnUi(),
                        IsEnabled: HasWritable),
                    sep,
                    new TopMenuActionItem("edit.findInFiles", "在文件中查找", Mod("⇧⌘F", "Ctrl+Shift+F"), "workbench.action.findInFiles"),
                    new TopMenuActionItem("edit.replaceInFiles", "在文件中替换", Mod("⇧⌘H", "Ctrl+Shift+H"), "workbench.action.replaceInFiles"),
                    sep,
                    new TopMenuActionItem("edit.toggleLineComment", "切换行注释", Mod("⌘/", "Ctrl+/"), "editor.action.commentLine",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.formatDocument", "格式化文档", Mod("⇧⌥F", "Shift+Alt+F"), "editor.action.formatDocument",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.emmetExpand", "Emmet: 展开缩写", "Tab", "editor.emmet.action.expandAbbreviation",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.emmetWrap", "Emmet: 使用缩写包裹...", null, "editor.emmet.action.wrapWithAbbreviation",
                        IsEnabled: HasWritable),
                    sep,
                    new TopMenuActionItem("edit.sortLinesAsc", "按升序排列行", null, "editor.action.sortLinesAscending",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.sortLinesDesc", "按降序排列行", null, "editor.action.sortLinesDescending",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.deleteDuplicateLines", "删除重复行", null, "editor.action.deleteDuplicateLines",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.joinLines", "合并行", null, "editor.action.joinLines",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.transformUppercase", "转换为大写", null, "editor.action.transformToUppercase",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("edit.transformLowercase", "转换为小写", null, "editor.action.transformToLowercase",
                        IsEnabled: HasWritable),
                    sep,
                    new TopMenuActionItem("edit.compareWithClipboard", "将活动文件与剪贴板比较", Mod("⌘K C", "Ctrl+K C"), "workbench.files.action.compareWithClipboard",
                        IsEnabled: HasActive),
                ]),

            new TopMenuCategory(
                Id: "selection",
                Label: "选择",
                Items:
                [
                    new TopMenuActionItem("selection.selectAll", "全选", Mod("⌘A", "Ctrl+A"), "editor.action.selectAll",
                        DirectAction: static w => w.RunActiveEditorCommandFromTopMenuOnUi("editor.action.selectAll", requiresWritable: false),
                        IsEnabled: HasActive),
                    sep,
                    new TopMenuActionItem("selection.copyLineUp", "向上复制行", Mod("⇧⌥↑", "Shift+Alt+Up"), "editor.action.copyLinesUpAction",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("selection.copyLineDown", "向下复制行", Mod("⇧⌥↓", "Shift+Alt+Down"), "editor.action.copyLinesDownAction",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("selection.moveLineUp", "向上移动行", Mod("⌥↑", "Alt+Up"), "editor.action.moveLinesUpAction",
                        IsEnabled: HasWritable),
                    new TopMenuActionItem("selection.moveLineDown", "向下移动行", Mod("⌥↓", "Alt+Down"), "editor.action.moveLinesDownAction",
                        IsEnabled: HasWritable),
                    sep,
                    new TopMenuActionItem("selection.addNextMatch", "将下一个匹配项添加到选择", Mod("⌘D", "Ctrl+D"), "editor.action.addSelectionToNextFindMatch",
                        IsEnabled: HasActive),
                    new TopMenuActionItem("selection.selectAllMatches", "选择所有匹配项", Mod("⇧⌘L", "Ctrl+Shift+L"), "editor.action.selectHighlights",
                        IsEnabled: HasActive),
                    new TopMenuActionItem("selection.addCursorAbove", "在上面添加光标", Mod("⌥⌘↑", "Ctrl+Alt+Up"), "editor.action.insertCursorAbove",
                        IsEnabled: HasActive),
                    new TopMenuActionItem("selection.addCursorBelow", "在下面添加光标", Mod("⌥⌘↓", "Ctrl+Alt+Down"), "editor.action.insertCursorBelow",
                        IsEnabled: HasActive),
                ]),

            new TopMenuCategory(
                Id: "view",
                Label: "查看",
                Items:
                [
                    new TopMenuActionItem("view.commandPalette", "命令面板...", Mod("⇧⌘P", "Ctrl+Shift+P"), "workbench.action.showCommands"),
                    new TopMenuActionItem("view.openView", "打开视图...", null, "workbench.action.openView",
                        DirectAction: static w => w.OpenViewQuickPickFromTopMenuOnUi()),
                    sep,
                    new TopMenuActionItem("view.togglePrimarySideBar", "外观: 切换主侧栏", Mod("⌘B", "Ctrl+B"), "workbench.action.toggleSidebarVisibility",
                        IsChecked: static w => w.IsPrimarySideBarOpenForTopMenuOnUi()),
                    new TopMenuActionItem("view.toggleSecondarySideBar", "切换辅助侧栏", Mod("⌃⌥B", "Ctrl+Alt+B"), "workbench.action.toggleAuxiliaryBar",
                        DirectAction: static w => w.ToggleSecondarySideBarOnUi(),
                        IsChecked: static w => w.IsSecondarySideBarVisible),
                    new TopMenuActionItem("view.togglePanel", "切换面板", Mod("⌘J", "Ctrl+J"), "workbench.action.togglePanel",
                        IsChecked: static w => w.IsBottomPanelOpen),
                    new TopMenuActionItem("view.toggleWordWrap", "切换自动换行", Mod("⌥Z", "Alt+Z"), "editor.action.toggleWordWrap",
                        IsChecked: static w => w.IsWordWrapEnabledForTopMenuOnUi()),
                    new TopMenuActionItem("view.toggleMinimap", "切换缩略图", null, "editor.action.toggleMinimap",
                        IsChecked: static w => w.IsMinimapEnabledForTopMenuOnUi()),
                    new TopMenuActionItem("view.toggleBreadcrumbs", "切换痕迹导航", null, "breadcrumbs.toggle",
                        DirectAction: static w => w.ToggleBooleanUserSettingFromTopMenuOnUi("breadcrumbs.enabled", w.CurrentBreadcrumbsEnabled),
                        IsChecked: static w => w.CurrentBreadcrumbsEnabled),
                    new TopMenuActionItem("view.toggleStatusBar", "切换状态栏", null, "workbench.action.toggleStatusbarVisibility",
                        DirectAction: static w => w.ToggleBooleanUserSettingFromTopMenuOnUi("workbench.statusBar.visible", w.CurrentStatusBarVisible),
                        IsChecked: static w => w.CurrentStatusBarVisible),
                    new TopMenuActionItem("view.toggleZenMode", "禅模式", Mod("⌘K Z", "Ctrl+K Z"), "workbench.action.toggleZenMode",
                        IsChecked: static w => w.IsZenModeActive),
                    new TopMenuActionItem("view.toggleCenteredLayout", "居中布局", null, "workbench.action.toggleCenteredLayout",
                        IsChecked: static w => w.IsCenteredEditorLayout),
                    new TopMenuActionItem("view.selectTheme", "颜色主题...", Mod("⌘K ⌘T", "Ctrl+K Ctrl+T"), "workbench.action.selectTheme"),
                    sep,
                    new TopMenuActionItem("view.zoomIn", "放大", Mod("⌘=", "Ctrl+="), "workbench.action.zoomIn"),
                    new TopMenuActionItem("view.zoomOut", "缩小", Mod("⌘-", "Ctrl+-"), "workbench.action.zoomOut"),
                    new TopMenuActionItem("view.zoomReset", "重置缩放", Mod("⌘0", "Ctrl+0"), "workbench.action.zoomReset"),
                    sep,
                    new TopMenuActionItem("view.explorer", "资源管理器", Mod("⇧⌘E", "Ctrl+Shift+E"), "workbench.view.explorer",
                        DirectAction: static w =>
                        {
                            w.ClearCustomActivityContainerOnUi();
                            w.sidebar.Value = View.Files;
                        }),
                    new TopMenuActionItem("view.search", "搜索", Mod("⇧⌘F", "Ctrl+Shift+F"), "workbench.action.findInFiles"),
                    new TopMenuActionItem("view.scm", "源代码管理", Mod("⌃⇧G", "Ctrl+Shift+G"), "workbench.view.scm"),
                    new TopMenuActionItem("view.gitGraph", "Git 提交历史图 (Git Graph)", null, "git.viewGraph"),
                    new TopMenuActionItem("view.debug", "运行和调试", Mod("⇧⌘D", "Ctrl+Shift+D"), "workbench.view.debug"),
                    new TopMenuActionItem("view.testing", "测试", null, "workbench.view.testing"),
                    new TopMenuActionItem("view.extensions", "扩展", Mod("⇧⌘X", "Ctrl+Shift+X"), "workbench.view.extensions"),
                    new TopMenuActionItem("view.problems", "问题", Mod("⇧⌘M", "Ctrl+Shift+M"), "workbench.actions.view.problems"),
                    new TopMenuActionItem("view.output", "输出", Mod("⇧⌘U", "Ctrl+Shift+U"), "workbench.action.output.toggleOutput"),
                    new TopMenuActionItem("view.debugConsole", "调试控制台", Mod("⇧⌘Y", "Ctrl+Shift+Y"), "workbench.debug.action.toggleRepl"),
                    new TopMenuActionItem("view.terminal", "终端", Mod("⌃`", "Ctrl+`"), "workbench.action.terminal.toggleTerminal"),
                ]),

            new TopMenuCategory(
                Id: "go",
                Label: "转到",
                Items:
                [
                    new TopMenuActionItem("go.back", "后退", Mod("⌃-", "Alt+Left"), "workbench.action.navigateBack",
                        IsEnabled: static w => w.CanNavigateBack),
                    new TopMenuActionItem("go.forward", "前进", Mod("⌃⇧-", "Alt+Right"), "workbench.action.navigateForward",
                        IsEnabled: static w => w.CanNavigateForward),
                    sep,
                    new TopMenuActionItem("go.file", "转到文件...", Mod("⌘P", "Ctrl+P"), "workbench.action.quickOpen"),
                    new TopMenuActionItem("go.workspaceSymbol", "转到工作区中的符号...", Mod("⌘T", "Ctrl+T"), "workbench.action.showAllSymbols"),
                    new TopMenuActionItem("go.editorSymbol", "转到编辑器中的符号...", Mod("⇧⌘O", "Ctrl+Shift+O"), "workbench.action.gotoSymbol"),
                    new TopMenuActionItem("go.line", "转到行/列...", Mod("⌃G", "Ctrl+G"), "workbench.action.gotoLine"),
                    sep,
                    new TopMenuActionItem("go.definition", "转到定义", "F12", "editor.action.revealDefinition", IsEnabled: HasActive),
                    new TopMenuActionItem("go.typeDefinition", "转到类型定义", null, "editor.action.goToTypeDefinition", IsEnabled: HasActive),
                    new TopMenuActionItem("go.implementation", "转到实现", Mod("⌘F12", "Ctrl+F12"), "editor.action.goToImplementation", IsEnabled: HasActive),
                    new TopMenuActionItem("go.references", "查看引用", Mod("⇧F12", "Shift+F12"), "editor.action.referenceSearch.trigger", IsEnabled: HasActive),
                    new TopMenuActionItem("go.callHierarchy", "查看调用层次结构", Mod("⇧⌥H", "Shift+Alt+H"), "editor.showCallHierarchy", IsEnabled: HasActive),
                    new TopMenuActionItem("go.typeHierarchy", "查看类型层次结构", null, "editor.showTypeHierarchy", IsEnabled: HasActive),
                    sep,
                    new TopMenuActionItem("go.nextProblem", "下一个问题", "F8", "editor.action.marker.next"),
                    new TopMenuActionItem("go.prevProblem", "上一个问题", Mod("⇧F8", "Shift+F8"), "editor.action.marker.prev"),
                ]),

            new TopMenuCategory(
                Id: "run",
                Label: "运行",
                Items:
                [
                    new TopMenuActionItem("run.startDebugging", "启动调试", "F5", "workbench.action.debug.start"),
                    new TopMenuActionItem("run.stopDebugging", "停止调试", Mod("⇧F5", "Shift+F5"), "workbench.action.debug.stop",
                        IsEnabled: IsDebugActive),
                    new TopMenuActionItem("run.restartDebugging", "重启调试", Mod("⇧⌘F5", "Ctrl+Shift+F5"), "workbench.action.debug.restart",
                        IsEnabled: IsDebugActive),
                    sep,
                    new TopMenuActionItem("run.stepOver", "单步跳过", "F10", "workbench.action.debug.stepOver", IsEnabled: IsDebugStopped),
                    new TopMenuActionItem("run.stepInto", "单步调试", "F11", "workbench.action.debug.stepInto", IsEnabled: IsDebugStopped),
                    new TopMenuActionItem("run.stepOut", "单步跳出", Mod("⇧F11", "Shift+F11"), "workbench.action.debug.stepOut", IsEnabled: IsDebugStopped),
                    new TopMenuActionItem("run.continue", "继续", "F5", "workbench.action.debug.start",
                        DirectAction: static w => w.TriggerContinueDebugFromUi(),
                        IsEnabled: IsDebugStopped),
                    sep,
                    new TopMenuActionItem("run.toggleBreakpoint", "切换断点", "F9", "editor.debug.action.toggleBreakpoint", IsEnabled: HasActive),
                    new TopMenuActionItem("run.conditionalBreakpoint", "添加/编辑条件断点...", null, "editor.debug.action.conditionalBreakpoint", IsEnabled: HasActive),
                    new TopMenuActionItem("run.addLogPoint", "添加日志点 (Logpoint)...", null, "editor.debug.action.addLogPoint", IsEnabled: HasActive),
                    new TopMenuActionItem("run.openLaunchJson", "打开 launch.json", null, "workbench.action.debug.configure"),
                    new TopMenuActionItem("run.buildTask", "运行默认生成任务", Mod("⇧⌘B", "Ctrl+Shift+B"), "workbench.action.tasks.build"),
                    new TopMenuActionItem("run.runTask", "运行任务...", null, "workbench.action.tasks.runTask"),
                ]),

            new TopMenuCategory(
                Id: "terminal",
                Label: "终端",
                Items:
                [
                    new TopMenuActionItem("terminal.new", "新建终端", Mod("⌃⇧`", "Ctrl+Shift+`"), "workbench.action.terminal.new"),
                    new TopMenuActionItem("terminal.split", "拆分终端", Mod("⌃⇧5", "Ctrl+Shift+5"), "workbench.action.terminal.split",
                        DirectAction: static w => w.NewTerminalFromCommandOnUi()),
                    sep,
                    new TopMenuActionItem("terminal.runTask", "运行任务...", null, "workbench.action.tasks.runTask"),
                    new TopMenuActionItem("terminal.buildTask", "运行默认生成任务", Mod("⇧⌘B", "Ctrl+Shift+B"), "workbench.action.tasks.build"),
                    sep,
                    new TopMenuActionItem("terminal.clear", "清空终端", null, "workbench.action.terminal.clear",
                        DirectAction: static w => w.ClearActiveTerminal()),
                ]),

            new TopMenuCategory(
                Id: "help",
                Label: "帮助",
                Items:
                [
                    new TopMenuActionItem("help.welcome", "欢迎使用", null, "workbench.action.showWelcomePage",
                        DirectAction: static w => w.ShowWelcomeFromTopMenuOnUi()),
                    new TopMenuActionItem("help.keybindingsRef", "快捷键参考", Mod("⌘K ⌘S", "Ctrl+K Ctrl+S"), "workbench.action.openGlobalKeybindings"),
                    new TopMenuActionItem("help.openSettings", "打开设置", Mod("⌘,", "Ctrl+,"), "workbench.action.openSettings"),
                    sep,
                    new TopMenuActionItem("help.memoryStatus", "开发者: 内存使用情况", null, "workbench.action.developer.showMemoryStatus"),
                    new TopMenuActionItem("help.trimMemory", "开发者: 回收内存缓存", null, "workbench.action.developer.trimMemory"),
                    new TopMenuActionItem("help.manageTrust", "管理工作区信任", null, "workbench.action.manageTrust"),
                    new TopMenuActionItem("help.checkExtUpdates", "检查扩展更新...", null, "workbench.extensions.action.checkForUpdates"),
                    sep,
                    new TopMenuActionItem("help.checkForUpdates", "检查更新...", null, "update.checkForUpdates",
                        DirectAction: static w => w.TriggerPrimaryUpdateActionFromUi()),
                    new TopMenuActionItem("help.releaseNotes", "发行说明", null, "update.showCurrentReleaseNotes",
                        DirectAction: static w => w.ShowReleaseNotesOnUi()),
                    new TopMenuActionItem("help.about", "关于 AwA Code", null, "workbench.action.showAboutDialog",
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
            Style = "position:fixed;inset:0;z-index:70;background:transparent;",
            OnPointerMove = e =>
            {
                if (owner.OpenTopMenuIdState.Peek() is not null &&
                    owner.TryHitTestTopMenuTriggerOnUi(e.Position) is { } hoveredId)
                {
                    owner.SwitchTopMenuOnHoverOnUi(hoveredId);
                }
            },
            OnClick = _ => owner.CloseTopMenuOnUi(),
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
                    new Text(cat.Label) { Class = "wb-menu-label wb-truncate" },
                    chevron,
                ],
            };
            rowBtn.Attributes["type"] = "button";
            rowBtn.Attributes["role"] = "menuitem";
            rowBtn.Attributes["aria-haspopup"] = "menu";
            rowBtn.Attributes["aria-expanded"] = isOpen ? "true" : "false";
            rowBtn.Attributes["aria-label"] = cat.Label;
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
                $"position:fixed;left:{leftPx:0}px;top:{topPx:0}px;z-index:71;min-width:196px;padding:4px;background:{panelBg};border:1px solid {panelBorder};color:{panelText};border-radius:6px;display:flex;flex-direction:column;gap:1px;outline:none;"),
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = rows,
        };
        card.Attributes["data-slot"] = "top-menu-compact-list";
        card.Attributes["role"] = "menu";
        card.Attributes["aria-label"] = "应用程序菜单";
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
                $"position:fixed;left:{leftPx:0}px;top:{topPx:0}px;z-index:72;min-width:256px;max-width:340px;padding:4px;background:{panelBg};border:1px solid {panelBorder};color:{panelText};border-radius:6px;display:flex;flex-direction:column;gap:1px;outline:none;"),
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = itemNodes,
        };
        dropdown.Attributes["data-slot"] = "top-menu-dropdown";
        dropdown.Attributes["data-menu-id"] = category.Id;
        dropdown.Attributes["role"] = "menu";
        dropdown.Attributes["aria-label"] = category.Label;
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
        NodeList rowChildren = [with(capacity: hasShortcut ? 3 : 2), checkSlot, new Text(action.Label) { Class = "wb-menu-label wb-truncate", Style = "flex:1;min-width:0;text-align:left;" }];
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
        btn.Attributes["aria-label"] = action.Label;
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
