using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Search;
using AwA.Code.Desktop.Commanding;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code-style floating centered Quick Open overlay supporting seamless prefix switching:
/// files (default / <c>file:line:col</c>), go-to-line (<c>:</c>), document symbols (<c>@</c> / <c>@:</c>),
/// and command palette (<c>&gt;</c>).
/// Mounted via <see cref="Workbench.AppendQuickOpenOverlayOnUi"/>.
/// </summary>
internal sealed partial class QuickOpenOverlay(Workbench owner, Workbench.QuickOpenSession session) : Component
{
    private Workbench owner = owner;
    private Workbench.QuickOpenSession session = session;
    private readonly Ref<Element> inputRef = new();

    protected override bool CanAdoptProps(Component other) =>
        other is QuickOpenOverlay qo && ReferenceEquals(owner, qo.owner) && ReferenceEquals(session, qo.session);

    protected override void AdoptProps(Component other)
    {
        var next = (QuickOpenOverlay)other;
        owner = next.owner;
        session = next.session;
    }

    protected override void OnMount() => inputRef.Current?.Focus();

    private void OnKeyDown(KeyEvent e)
    {
        if (DesktopKeyMapper.IsImeOrDeadKey(e) ||
            (inputRef.Current is InputElement ie && ie.IsComposing))
        {
            return;
        }

        switch (e.PhysicalKey)
        {
            case PhysicalKey.Escape:
                owner.CloseQuickOpen(restoreFocus: true);
                break;

            case PhysicalKey.ArrowDown:
                owner.MoveQuickOpenSelectionOnUi(session, +1);
                break;

            case PhysicalKey.ArrowUp:
                owner.MoveQuickOpenSelectionOnUi(session, -1);
                break;

            case PhysicalKey.PageDown:
                owner.MoveQuickOpenSelectionOnUi(session, +8);
                break;

            case PhysicalKey.PageUp:
                owner.MoveQuickOpenSelectionOnUi(session, -8);
                break;

            case PhysicalKey.Enter:
                if (!e.IsRepeat)
                    owner.TriggerAcceptQuickOpenFromUi();
                break;

            default:
                return;
        }

        e.PreventDefault();
        e.StopPropagation();
    }

    protected override Node Build()
    {
        var inputText = session.InputText.Value;
        var mode = session.Mode.Value;
        var entries = session.Entries.Value;
        var isLoading = session.IsLoading.Value;
        var statusMessage = session.StatusMessage.Value;
        int activeIndex = entries.Count > 0
            ? Math.Clamp(session.SelectedIndex.Value, 0, entries.Count - 1)
            : -1;

        var leadingIcon = mode switch
        {
            QuickOpenMode.GoToLine => Workbench.Glyph(ArcIcons.Hash, 14),
            QuickOpenMode.DocumentSymbol => Workbench.Glyph(ArcIcons.AtSign, 14),
            QuickOpenMode.WorkspaceSymbol => Workbench.Glyph(ArcIcons.Hash, 14),
            QuickOpenMode.CommandPalette => Workbench.Glyph(ArcIcons.ChevronRight, 14),
            _ => Workbench.Glyph(ArcIcons.Search, 14),
        };

        var placeholder = mode switch
        {
            QuickOpenMode.GoToLine => owner.L("quickOpen.goToLinePlaceholder"),
            QuickOpenMode.DocumentSymbol => owner.L("quickOpen.documentSymbolPlaceholder"),
            QuickOpenMode.WorkspaceSymbol => owner.L("quickOpen.workspaceSymbolPlaceholder"),
            QuickOpenMode.CommandPalette => owner.L("quickOpen.commandPlaceholder"),
            _ => owner.L("quickOpen.filePlaceholder"),
        };

        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "quickopen-input",
            ["aria-label"] = owner.L("quickOpen.aria"),
        };

        var inputControl = new AwA.Arc.Input
        {
            Ref = inputRef,
            Size = ControlSize.Small,
            Value = inputText,
            Placeholder = placeholder,
            Leading = leadingIcon,
            Rest = inputAttrs,
            ValueChanged = text => owner.SetQuickOpenInput(text),
        };

        var rows = new NodeList();
        if (isLoading && entries.Count == 0)
        {
            var loadingRow = new Div
            {
                Class = "wb-qp-loading",
                Children = [Workbench.Glyph(ArcIcons.LoaderCircle, 14, spin: true), new Text(owner.L("quickOpen.loading"))],
            };
            loadingRow.Attributes["data-slot"] = "quickopen-loading";
            rows.Add(loadingRow);
        }
        else if (entries.Count == 0)
        {
            var emptyText = !string.IsNullOrWhiteSpace(statusMessage)
                ? statusMessage!
                : mode switch
                {
                    QuickOpenMode.DocumentSymbol => owner.L("quickOpen.noSymbols"),
                    QuickOpenMode.WorkspaceSymbol => owner.L("quickOpen.noWorkspaceSymbols"),
                    QuickOpenMode.CommandPalette => owner.L("quickOpen.noCommands"),
                    QuickOpenMode.GoToLine => owner.L("quickOpen.noEditor"),
                    _ => owner.L("quickOpen.noFiles"),
                };
            var emptyNode = new Text(emptyText) { Class = "wb-hint" };
            emptyNode.Attributes["data-slot"] = "quickopen-empty";
            rows.Add(emptyNode);
        }
        else
        {
            string? lastGroup = null;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!string.IsNullOrEmpty(entry.GroupLabel) &&
                    !string.Equals(lastGroup, entry.GroupLabel, StringComparison.Ordinal))
                {
                    lastGroup = entry.GroupLabel;
                    var groupSep = new Div
                    {
                        Key = $"qog-{i}-{entry.GroupLabel}",
                        Class = "wb-qp-sep wb-quickopen-group",
                        Children = [new Text(entry.GroupLabel!) { Class = "wb-truncate" }],
                    };
                    groupSep.Attributes["data-slot"] = "quickopen-group";
                    groupSep.Attributes["role"] = "separator";
                    rows.Add(groupSep);
                }

                int itemIndex = i;
                bool isActive = i == activeIndex;
                rows.Add(BuildEntryRow(entry, itemIndex, isActive));
            }
        }

        var list = new Div
        {
            Class = "wb-command-list wb-qp-list wb-quickopen-list",
            Children = rows,
        };
        list.Attributes["data-slot"] = "quickopen-list";
        list.Attributes["role"] = "listbox";

        var panel = new Div
        {
            Class = "wb-palette wb-quickpick wb-quickopen",
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = [inputControl, list],
        };
        panel.Attributes["data-slot"] = "quickopen-panel";
        panel.Attributes["data-mode"] = mode.ToString().ToLowerInvariant();
        panel.Attributes["role"] = "dialog";
        panel.Attributes["aria-label"] = owner.L("quickOpen.aria");

        var shade = new Div
        {
            Class = "wb-command-shade wb-quickpick-shade wb-quickopen-shade",
            Style = "z-index:65;",
            OnClick = _ => owner.CloseQuickOpen(restoreFocus: true),
            OnKeyDownCapture = OnKeyDown,
            Children = [panel],
        };
        shade.Attributes["data-slot"] = "quickopen-overlay";
        shade.Attributes["data-mode"] = mode.ToString().ToLowerInvariant();
        return shade;
    }

    private Node BuildEntryRow(QuickOpenEntry entry, int index, bool isActive)
    {
        var leading = BuildEntryIcon(entry);

        var primaryRow = new NodeList
        {
            new Text(entry.Label) { Class = "wb-qp-label wb-truncate" },
        };

        if (entry.IsDirty)
        {
            primaryRow.Add(new Text("M")
            {
                Style = "font-size:10px;color:#e2c08d;flex-shrink:0;",
            });
        }

        if (!string.IsNullOrWhiteSpace(entry.Description))
        {
            primaryRow.Add(new Text(entry.Description!) { Class = "wb-qp-desc wb-truncate" });
        }

        var textColumn = new NodeList
        {
            new Div { Class = "wb-qp-primary", Children = primaryRow },
        };

        if (!string.IsNullOrWhiteSpace(entry.Detail))
        {
            textColumn.Add(new Text(entry.Detail!) { Class = "wb-qp-detail wb-truncate" });
        }

        var rowChildren = new NodeList
        {
            leading,
            new Div { Class = "wb-qp-content", Children = textColumn },
        };

        if (!string.IsNullOrWhiteSpace(entry.Shortcut))
        {
            rowChildren.Add(new Text(entry.Shortcut!) { Class = "wb-command-id" });
        }
        else if (entry.Kind == QuickOpenEntryKind.DocumentSymbol && entry.LineNumber is { } symLine)
        {
            rowChildren.Add(new Text($":{symLine.ToString(CultureInfo.InvariantCulture)}") { Class = "wb-command-id" });
        }

        var btn = new Button
        {
            Key = $"qo-{index}-{entry.Id}",
            Class = isActive ? "wb-button wb-qp-row wb-quickopen-item wb-chosen" : "wb-button wb-qp-row wb-quickopen-item",
            OnPointerEnter = _ => session.SelectedIndex.Value = index,
            OnClick = e =>
            {
                e.StopPropagation();
                owner.TriggerAcceptQuickOpenFromUi(index);
            },
            Children = rowChildren,
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["role"] = "option";
        btn.Attributes["title"] = string.IsNullOrWhiteSpace(entry.Description)
            ? entry.Label
            : $"{entry.Label} — {entry.Description}";
        btn.Attributes["aria-label"] = entry.Label;
        btn.Attributes["aria-selected"] = isActive ? "true" : "false";
        btn.Attributes["data-slot"] = "quickopen-item";
        btn.Attributes["data-kind"] = entry.Kind.ToString().ToLowerInvariant();
        btn.Attributes["data-index"] = index.ToString(CultureInfo.InvariantCulture);
        btn.Attributes["data-active"] = isActive ? "true" : "false";
        if (!string.IsNullOrWhiteSpace(entry.CommandId))
            btn.Attributes["data-command-id"] = entry.CommandId!;
        if (!string.IsNullOrWhiteSpace(entry.FilePath))
            btn.Attributes["data-path"] = entry.FilePath!;
        return btn;
    }

    private Node BuildEntryIcon(QuickOpenEntry entry) => entry.Kind switch
    {
        QuickOpenEntryKind.File => Workbench.FileIcon(entry.Label),
        QuickOpenEntryKind.GoToLine => Workbench.Glyph(ArcIcons.CornerDownRight, 14),
        QuickOpenEntryKind.Command => Workbench.Glyph(ArcIcons.Command, 14),
        QuickOpenEntryKind.DocumentSymbol => BuildSymbolKindBadge(entry.Symbol?.Kind ?? 0),
        _ => Workbench.Glyph(ArcIcons.File, 14),
    };

    private Node BuildSymbolKindBadge(int kind)
    {
        var (badge, color, _, _) = DocumentSymbolDisplay.DescribeKind(kind, owner.L);
        var node = new Div
        {
            Class = "wb-symbol-badge",
            Style = $"width:16px;height:16px;display:flex;align-items:center;justify-content:center;flex-shrink:0;font-size:10px;font-weight:700;border-radius:3px;background:#2a2d2e;color:{color};",
            Children = [new Text(badge)],
        };
        node.Attributes["data-slot"] = "quickopen-symbol-badge";
        return node;
    }
}
