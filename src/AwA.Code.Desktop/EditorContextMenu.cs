using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal sealed record EditorContextMenuEntry(
    string Id,
    string Label,
    string Group,
    bool IsSeparator = false,
    bool IsSubmenu = false,
    bool IsDisabled = false,
    string? DisabledReason = null,
    string? ShortcutText = null,
    IReadOnlyList<EditorContextMenuEntry>? Children = null,
    Action? Invoke = null)
{
    public IReadOnlyList<EditorContextMenuEntry> Items { get; } = Children ?? [];
    public bool IsSelectable => !IsSeparator && !IsDisabled;

    public static EditorContextMenuEntry Separator(string key) =>
        new(key, "", "", IsSeparator: true);
}

internal sealed record EditorContextMenuSession(
    string TargetEditorId,
    long TargetSessionId,
    Uri TargetUri,
    Point Anchor,
    Element? PreviousFocus,
    IReadOnlyList<EditorContextMenuEntry> Entries);

public sealed partial class Workbench
{
    private readonly State<EditorContextMenuSession?> contextMenu = new((EditorContextMenuSession?)null);
    private readonly State<string?> activeContextSubmenuId = new((string?)null);

    public bool IsEditorContextMenuOpen => contextMenu.Peek() is not null;
    public string? ActiveContextMenuTargetEditorId => contextMenu.Peek()?.TargetEditorId;
    public string? ActiveContextSubmenuId => activeContextSubmenuId.Peek();

    internal void CloseEditorContextMenu(bool restoreFocus = true)
    {
        var currentMenu = contextMenu.Peek();
        if (currentMenu is null)
            return;

        contextMenu.Value = null;
        activeContextSubmenuId.Value = null;
        if (restoreFocus &&
            prompt.Peek() is null &&
            trustPrompt.Peek() is null &&
            !IsWorkspaceTrustPromptOpenOnUi &&
            quickPick.Peek() is null &&
            !palette.Peek())
        {
            if (currentMenu.PreviousFocus is { IsAttached: true } previous)
                previous.Focus();
            else
                ActiveEditor?.FocusEditor();
        }
    }

    private sealed class EditorContextMenuOverlay(Workbench owner, EditorContextMenuSession session) : Component
    {
        private readonly Ref<Element> rootMenuRef = new();
        private readonly State<int> rootActive = new(FirstSelectableIndex(session.Entries));
        private readonly State<int?> openSubmenuIndex = new((int?)null);
        private readonly State<int> submenuActive = new(-1);
        private readonly State<bool> focusInSubmenu = new(false);

        protected override void OnMount() => rootMenuRef.Current?.Focus();

        protected override void OnUnmount()
        {
            if (ReferenceEquals(owner.contextMenu.Peek(), session))
                owner.activeContextSubmenuId.Value = null;
        }

        private static int FirstSelectableIndex(IReadOnlyList<EditorContextMenuEntry> entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].IsSelectable)
                    return i;
            }
            return -1;
        }

        private static int MoveSelectable(IReadOnlyList<EditorContextMenuEntry> entries, int current, int delta)
        {
            if (entries.Count == 0)
                return -1;

            int start = current < 0 || current >= entries.Count
                ? (delta > 0 ? -1 : 0)
                : current;

            for (int step = 1; step <= entries.Count; step++)
            {
                int next = ((start + step * delta) % entries.Count + entries.Count) % entries.Count;
                if (entries[next].IsSelectable)
                    return next;
            }

            return -1;
        }

        private void OpenSubmenu(int index, bool moveFocusInside)
        {
            if (index < 0 || index >= session.Entries.Count)
                return;

            var entry = session.Entries[index];
            if (!entry.IsSubmenu || entry.IsDisabled || entry.Items.Count == 0)
                return;

            rootActive.Value = index;
            openSubmenuIndex.Value = index;
            submenuActive.Value = FirstSelectableIndex(entry.Items);
            focusInSubmenu.Value = moveFocusInside;
            owner.activeContextSubmenuId.Value = entry.Id;
        }

        private void CollapseSubmenu()
        {
            openSubmenuIndex.Value = null;
            submenuActive.Value = -1;
            focusInSubmenu.Value = false;
            owner.activeContextSubmenuId.Value = null;
        }

        private void ActivateEntry(EditorContextMenuEntry entry, int index, bool fromSubmenu)
        {
            if (entry.IsSeparator || entry.IsDisabled)
                return;

            if (!fromSubmenu && entry.IsSubmenu)
            {
                OpenSubmenu(index, moveFocusInside: true);
                return;
            }

            owner.CloseEditorContextMenu(restoreFocus: false);
            entry.Invoke?.Invoke();
        }

        private void OnKeyDown(KeyEvent e)
        {
            if (e.IsRepeat)
            {
                e.PreventDefault();
                e.StopPropagation();
                return;
            }

            bool inSub = focusInSubmenu.Peek() && openSubmenuIndex.Peek() is int openIdx &&
                         openIdx >= 0 && openIdx < session.Entries.Count;
            var currentSubEntries = inSub
                ? session.Entries[openSubmenuIndex.Peek()!.Value].Items
                : [];

            switch (e.PhysicalKey)
            {
                case PhysicalKey.Escape:
                    if (openSubmenuIndex.Peek() is not null)
                        CollapseSubmenu();
                    else
                        owner.CloseEditorContextMenu(restoreFocus: true);
                    break;

                case PhysicalKey.ArrowDown:
                    if (inSub)
                    {
                        submenuActive.Value = MoveSelectable(currentSubEntries, submenuActive.Peek(), +1);
                    }
                    else
                    {
                        int next = MoveSelectable(session.Entries, rootActive.Peek(), +1);
                        rootActive.Value = next;
                        if (openSubmenuIndex.Peek() is int prevOpen && prevOpen != next)
                            CollapseSubmenu();
                    }
                    break;

                case PhysicalKey.ArrowUp:
                    if (inSub)
                    {
                        submenuActive.Value = MoveSelectable(currentSubEntries, submenuActive.Peek(), -1);
                    }
                    else
                    {
                        int prev = MoveSelectable(session.Entries, rootActive.Peek(), -1);
                        rootActive.Value = prev;
                        if (openSubmenuIndex.Peek() is int prevOpen && prevOpen != prev)
                            CollapseSubmenu();
                    }
                    break;

                case PhysicalKey.ArrowRight:
                    if (!inSub && rootActive.Peek() is int rIdx && rIdx >= 0 && rIdx < session.Entries.Count)
                    {
                        var item = session.Entries[rIdx];
                        if (item.IsSubmenu && !item.IsDisabled && item.Items.Count > 0)
                            OpenSubmenu(rIdx, moveFocusInside: true);
                    }
                    break;

                case PhysicalKey.ArrowLeft:
                    if (openSubmenuIndex.Peek() is not null)
                        CollapseSubmenu();
                    break;

                case PhysicalKey.Enter:
                case PhysicalKey.Space:
                    if (inSub)
                    {
                        int sIdx = submenuActive.Peek();
                        if (sIdx >= 0 && sIdx < currentSubEntries.Count)
                            ActivateEntry(currentSubEntries[sIdx], sIdx, fromSubmenu: true);
                    }
                    else
                    {
                        int enterRootIdx = rootActive.Peek();
                        if (enterRootIdx >= 0 && enterRootIdx < session.Entries.Count)
                            ActivateEntry(session.Entries[enterRootIdx], enterRootIdx, fromSubmenu: false);
                    }
                    break;

                case PhysicalKey.Tab:
                    break;

                default:
                    return;
            }

            e.PreventDefault();
            e.StopPropagation();
        }

        private Node BuildRow(
            EditorContextMenuEntry entry,
            int index,
            bool isActive,
            bool isExpanded,
            bool fromSubmenu)
        {
            if (entry.IsSeparator)
            {
                var sep = new Div { Key = entry.Id, Class = "wb-ctx-sep" };
                sep.Attributes["data-slot"] = "context-menu-separator";
                sep.Attributes["role"] = "separator";
                return sep;
            }

            var children = new NodeList
            {
                new Text(entry.Label) { Class = "wb-truncate wb-ctx-label" },
            };

            if (!string.IsNullOrWhiteSpace(entry.ShortcutText))
            {
                var shortcut = new Text(entry.ShortcutText!) { Class = "wb-ctx-shortcut" };
                shortcut.Attributes["data-slot"] = "context-menu-shortcut";
                children.Add(shortcut);
            }

            if (entry.IsSubmenu)
            {
                children.Add(Glyph(ArcIcons.ChevronRight, 13));
            }

            var cls = "wb-button wb-ctx-item" +
                      (entry.IsDisabled ? " wb-ctx-item-disabled" : isActive ? " wb-ctx-item-active" : "");

            var button = new Button
            {
                Key = $"{(fromSubmenu ? "sub" : "root")}:{entry.Id}:{index}",
                Class = cls,
                OnPointerEnter = _ =>
                {
                    if (entry.IsDisabled)
                        return;

                    if (fromSubmenu)
                    {
                        submenuActive.Value = index;
                        focusInSubmenu.Value = true;
                    }
                    else
                    {
                        rootActive.Value = index;
                        focusInSubmenu.Value = false;
                        if (entry.IsSubmenu && entry.Items.Count > 0)
                            OpenSubmenu(index, moveFocusInside: false);
                        else if (openSubmenuIndex.Peek() is not null)
                            CollapseSubmenu();
                    }
                },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (entry.IsDisabled)
                        return;
                    ActivateEntry(entry, index, fromSubmenu);
                },
                Children = children,
            };

            button.Attributes["type"] = "button";
            button.Attributes["role"] = "menuitem";
            button.Attributes["aria-label"] = entry.Label;
            button.Attributes["title"] = string.IsNullOrWhiteSpace(entry.DisabledReason)
                ? entry.Label
                : $"{entry.Label} ({entry.DisabledReason})";
            button.Attributes["data-group"] = entry.Group;
            button.Attributes["data-disabled"] = entry.IsDisabled ? "true" : "false";
            button.Attributes["data-active"] = isActive && !entry.IsDisabled ? "true" : "false";

            if (entry.IsSubmenu)
            {
                button.Attributes["data-slot"] = "context-menu-submenu";
                button.Attributes["data-submenu-id"] = entry.Id;
                button.Attributes["data-expanded"] = isExpanded ? "true" : "false";
            }
            else
            {
                button.Attributes["data-slot"] = "context-menu-item";
                button.Attributes["data-command-id"] = entry.Id;
            }

            return button;
        }

        protected override Node Build()
        {
            var rootRect = owner.Root?.RootElement?.GetBoundingClientRect();
            double viewWidth = rootRect is { Width: > 0 } r1 ? r1.Width : 1360;
            double viewHeight = rootRect is { Height: > 0 } r2 ? r2.Height : 814;
            double rootWidth = 224;
            double estimatedHeight = Math.Min(Math.Min(560, Math.Max(120, viewHeight - 16)), Math.Max(48, session.Entries.Count * 25 + 12));
            double left = Math.Clamp(session.Anchor.X, 6, Math.Max(6, viewWidth - rootWidth - 8));
            double top = Math.Clamp(session.Anchor.Y, 6, Math.Max(6, viewHeight - estimatedHeight - 8));

            int currentRootActive = rootActive.Value;
            int? currentOpenSub = openSubmenuIndex.Value;
            int currentSubActive = submenuActive.Value;
            bool inSub = focusInSubmenu.Value;

            var rootRows = new NodeList();
            for (int i = 0; i < session.Entries.Count; i++)
            {
                var entry = session.Entries[i];
                bool isExpanded = currentOpenSub == i;
                bool isActive = i == currentRootActive && (!inSub || isExpanded);
                rootRows.Add(BuildRow(entry, i, isActive, isExpanded, fromSubmenu: false));
            }

            var rootMenu = new Div
            {
                Ref = rootMenuRef,
                TabIndex = 0,
                Class = "wb-ctx-menu",
                Style = string.Create(CultureInfo.InvariantCulture, $"left:{left:0.#}px;top:{top:0.#}px"),
                OnClick = e => e.StopPropagation(),
                OnPointerDown = e => e.StopPropagation(),
                Children = rootRows,
            };
            rootMenu.Attributes["data-slot"] = "editor-context-menu";
            rootMenu.Attributes["role"] = "menu";
            rootMenu.Attributes["data-target-editor-id"] = session.TargetEditorId;

            var overlayChildren = new NodeList { rootMenu };

            if (currentOpenSub is int subIdx &&
                subIdx >= 0 &&
                subIdx < session.Entries.Count &&
                session.Entries[subIdx] is { IsSubmenu: true, IsDisabled: false } parentEntry &&
                parentEntry.Items.Count > 0)
            {
                double subWidth = 240;
                double subHeight = Math.Min(440, Math.Max(48, parentEntry.Items.Count * 26 + 12));
                double subLeft = left + rootWidth - 2;
                if (subLeft + subWidth > viewWidth - 6)
                    subLeft = Math.Max(6, left - subWidth + 2);
                double subTop = Math.Clamp(top + subIdx * 24, 6, Math.Max(6, viewHeight - subHeight - 8));

                var subRows = new NodeList();
                for (int j = 0; j < parentEntry.Items.Count; j++)
                {
                    var child = parentEntry.Items[j];
                    subRows.Add(BuildRow(child, j, isActive: j == currentSubActive, isExpanded: false, fromSubmenu: true));
                }

                var submenu = new Div
                {
                    Key = $"submenu:{parentEntry.Id}",
                    Class = "wb-ctx-menu wb-ctx-submenu",
                    Style = string.Create(CultureInfo.InvariantCulture, $"left:{subLeft:0.#}px;top:{subTop:0.#}px"),
                    OnClick = e => e.StopPropagation(),
                    OnPointerDown = e => e.StopPropagation(),
                    Children = subRows,
                };
                submenu.Attributes["data-slot"] = "editor-context-submenu";
                submenu.Attributes["role"] = "menu";
                submenu.Attributes["data-submenu-id"] = parentEntry.Id;
                overlayChildren.Add(submenu);
            }

            var overlay = new Div
            {
                Class = "wb-ctx-overlay",
                OnClick = _ => owner.CloseEditorContextMenu(restoreFocus: true),
                OnPointerDown = e =>
                {
                    if (e.Button == PointerButtons.Right)
                    {
                        e.PreventDefault();
                        e.StopPropagation();
                        owner.CloseEditorContextMenu(restoreFocus: true);
                    }
                },
                OnKeyDownCapture = OnKeyDown,
                Children = overlayChildren,
            };
            overlay.Attributes["data-slot"] = "editor-context-menu-overlay";
            return overlay;
        }
    }
}
