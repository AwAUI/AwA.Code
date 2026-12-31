using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Commands;
using AwA.Code.Desktop.Commanding;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code Dark Modern Visual Keyboard Shortcuts Editor (<c>⌘K ⌘S</c>).
/// Self-contained inline-styled table view supporting VS Code query tokens (<c>@source:user</c>,
/// <c>@assigned</c>, <c>@unassigned</c>, quoted chord queries), interactive key-chord capture,
/// live conflict warnings, atomic <c>keybindings.json</c> mutations, and paginated rendering.
/// </summary>
internal sealed partial class KeybindingsEditorView(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is KeybindingsEditorView v && ReferenceEquals(owner, v.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((KeybindingsEditorView)other).owner;

    protected override Node Build()
    {
        _ = owner.KeybindingsUiRevisionState.Value;
        _ = owner.KeybindingsRevisionState.Value;

        var searchQuery = owner.KeybindingsSearchQueryState.Value;
        var editingCommandId = owner.KeybindingsEditingCommandIdState.Value;
        var capturedChord = owner.KeybindingsCapturedChordState.Value;
        var statusMessage = owner.KeybindingsEditorStatusMessageState.Value;
        var statusIsError = owner.KeybindingsEditorStatusIsErrorState.Value;
        var visibleLimit = owner.KeybindingsVisibleLimitState.Value;

        var platform = owner.CommandService.Keybindings.HostPlatform;
        bool isMac = platform == KeybindingPlatformKind.MacOS;
        var catalog = owner.BuildKeybindingsCatalogSnapshot();
        var filtered = UserKeybindingsEditorService.FilterCatalog(catalog, searchQuery, platform);

        int renderCount = Math.Min(filtered.Count, Math.Max(20, visibleLimit));

        var rootChildren = new NodeList
        {
            BuildSearchHeader(searchQuery, filtered.Count, catalog.Count),
        };

        if (!string.IsNullOrWhiteSpace(statusMessage))
            rootChildren.Add(BuildStatusBanner(statusMessage!, statusIsError));

        rootChildren.Add(BuildTableHeader());

        var rows = new NodeList();
        if (filtered.Count == 0)
        {
            var emptyBox = new Div
            {
                Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;padding:36px 16px;gap:6px;color:#8c8c8c;font-size:12.5px;",
                Children =
                [
                    new Text(owner.L("keybindings.noMatches")) { Style = "color:#cccccc;font-size:13px;" },
                    new Text(owner.L("keybindings.noMatchesHint")),
                ],
            };
            emptyBox.Attributes["data-slot"] = "keybindings-empty";
            rows.Add(emptyBox);
        }
        else
        {
            for (int i = 0; i < renderCount; i++)
            {
                var entry = filtered[i];
                bool isEditing = string.Equals(editingCommandId, entry.CommandId, StringComparison.Ordinal);
                rows.Add(BuildRow(entry, i, isEditing, capturedChord, catalog, platform, isMac));
            }

            if (filtered.Count > renderCount)
            {
                int remaining = filtered.Count - renderCount;
                var showMoreBtn = Workbench.ActionButton(
                    owner.L("keybindings.showMore"),
                    "wb-ext-btn",
                    owner.ShowMoreKeybindingsRowsOnUi,
                    new Text(owner.L("keybindings.showMoreCount", remaining)));
                showMoreBtn.Attributes["data-slot"] = "keybindings-show-more";
                rows.Add(new Div
                {
                    Key = "keybindings-show-more-wrap",
                    Style = "display:flex;justify-content:center;padding:12px 16px;",
                    Children = [showMoreBtn],
                });
            }
        }

        var listArea = new Div
        {
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow-y:auto;overflow-x:hidden;",
            Children = rows,
        };
        listArea.Attributes["data-slot"] = "keybindings-list";
        rootChildren.Add(listArea);

        var root = new Div
        {
            Class = "wb-keybindings-view",
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;width:100%;height:100%;background:#1f1f1f;color:#cccccc;overflow:hidden;",
            Children = rootChildren,
        };
        root.Attributes["data-slot"] = "keybindings-editor-view";
        return root;
    }

    private Node BuildSearchHeader(string searchQuery, int matchedCount, int totalCount)
    {
        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "keybindings-search-input",
            ["aria-label"] = owner.L("keybindings.searchAria"),
        };

        var searchInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Value = searchQuery,
            Placeholder = owner.L("keybindings.searchPlaceholder"),
            ValueChanged = owner.SetKeybindingsSearchQueryOnUi,
            Rest = inputAttrs,
        };

        var searchRowChildren = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex:1;min-width:0;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Search, 14),
                    new Div { Style = "flex:1;min-width:0;", Children = [searchInput] },
                ],
            },
        };

        if (!string.IsNullOrEmpty(searchQuery))
        {
            var clearBtn = Workbench.ActionButton(
                owner.L("keybindings.clearSearch"),
                "wb-tool",
                () => owner.SetKeybindingsSearchQueryOnUi(string.Empty),
                Workbench.Glyph(ArcIcons.X, 13));
            clearBtn.Attributes["data-slot"] = "keybindings-search-clear";
            searchRowChildren.Add(clearBtn);
        }

        var openJsonBtn = Workbench.ActionButton(
            owner.L("keybindings.openJson"),
            "wb-ext-btn",
            owner.OpenKeybindingsJsonFileOnUi,
            Workbench.Glyph(ArcIcons.FileCode, 13),
            new Text(owner.L("keybindings.openJson")));
        openJsonBtn.Attributes["data-slot"] = "keybindings-open-json";
        searchRowChildren.Add(openJsonBtn);

        bool hasUserFilter = ContainsToken(searchQuery, "@source:user");
        bool hasAssignedFilter = ContainsToken(searchQuery, "@assigned");
        bool hasUnassignedFilter = ContainsToken(searchQuery, "@unassigned");
        bool isAllActive = string.IsNullOrWhiteSpace(searchQuery);

        var pills = new NodeList
        {
            BuildFilterPill("keybindings-filter-all", owner.L("keybindings.all"), isAllActive, () => owner.ApplyKeybindingsFilterPillOnUi(null)),
            BuildFilterPill("keybindings-filter-user", owner.L("keybindings.userModified"), hasUserFilter, () => owner.ApplyKeybindingsFilterPillOnUi("@source:user")),
            BuildFilterPill("keybindings-filter-assigned", owner.L("keybindings.assigned"), hasAssignedFilter, () => owner.ApplyKeybindingsFilterPillOnUi("@assigned")),
            BuildFilterPill("keybindings-filter-unassigned", owner.L("keybindings.unassigned"), hasUnassignedFilter, () => owner.ApplyKeybindingsFilterPillOnUi("@unassigned")),
            new Div { Class = "wb-fill" },
            new Text(owner.L("keybindings.shownCount", matchedCount, totalCount))
            {
                Style = "font-size:11.5px;color:#9d9d9d;flex-shrink:0;",
            },
        };

        var bar = new Div
        {
            Style = "display:flex;flex-direction:column;gap:8px;padding:12px 16px 10px;background:#181818;border-bottom:1px solid #2b2b2b;flex-shrink:0;",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:8px;min-width:0;",
                    Children = searchRowChildren,
                },
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;flex-wrap:wrap;gap:6px;min-width:0;",
                    Children = pills,
                },
            ],
        };
        bar.Attributes["data-slot"] = "keybindings-search-bar";
        return bar;
    }

    private static Node BuildFilterPill(string slot, string label, bool active, Action onClick)
    {
        var bg = active ? "#04395e" : "#252526";
        var border = active ? "#0078d4" : "#3c3c3c";
        var fg = active ? "#ffffff" : "#cccccc";

        var btn = new Button
        {
            Key = slot,
            Class = "wb-button",
            Style = $"height:22px;padding:0 9px;border-radius:3px;font-size:11.5px;background:{bg};border:1px solid {border};color:{fg};",
            OnClick = _ => onClick(),
            Children = [new Text(label)],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["data-active"] = active ? "true" : "false";
        btn.Attributes["aria-label"] = label;
        return btn;
    }

    private Node BuildStatusBanner(string message, bool isError)
    {
        var bg = isError ? "#3e1f1e" : "#1c2c3b";
        var border = isError ? "#7a3432" : "#2b5478";
        var fg = isError ? "#ffb8b3" : "#a7d5ff";
        var icon = isError ? ArcIcons.CircleAlert : ArcIcons.CircleCheck;

        var dismissBtn = Workbench.ActionButton(
            owner.L("keybindings.closeNotice"),
            "wb-tool",
            owner.DismissKeybindingsEditorStatusOnUi,
            Workbench.Glyph(ArcIcons.X, 12));

        var banner = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 16px;background:{bg};border-bottom:1px solid {border};color:{fg};font-size:12px;flex-shrink:0;",
            Children =
            [
                Workbench.Glyph(icon, 13),
                new Text(message) { Class = "wb-truncate", Style = "flex:1;min-width:0;" },
                dismissBtn,
            ],
        };
        banner.Attributes["data-slot"] = "keybindings-status-banner";
        banner.Attributes["data-error"] = isError ? "true" : "false";
        return banner;
    }

    private Node BuildTableHeader()
    {
        var header = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:10px;height:28px;padding:0 16px;background:#202021;border-bottom:1px solid #2b2b2b;font-size:11.5px;font-weight:600;color:#9d9d9d;flex-shrink:0;",
            Children =
            [
                new Text(owner.L("keybindings.command")) { Style = "flex:2.6;min-width:160px;" },
                new Text(owner.L("keybindings.keybinding")) { Style = "flex:1.6;min-width:140px;" },
                new Text(owner.L("keybindings.when")) { Style = "flex:1.5;min-width:120px;" },
                new Text(owner.L("keybindings.source")) { Style = "width:68px;flex-shrink:0;" },
                new Text(owner.L("keybindings.actions")) { Style = "width:96px;flex-shrink:0;text-align:right;" },
            ],
        };
        header.Attributes["data-slot"] = "keybindings-table-header";
        return header;
    }

    private Node BuildRow(
        KeybindingCatalogEntry entry,
        int index,
        bool isEditing,
        string capturedChord,
        IReadOnlyList<KeybindingCatalogEntry> fullCatalog,
        KeybindingPlatformKind platform,
        bool isMac)
    {
        var displayTitle = !string.IsNullOrWhiteSpace(entry.Category)
            ? $"{entry.Category}: {entry.Title}"
            : entry.Title;

        var commandCol = new Div
        {
            Style = "display:flex;flex-direction:column;gap:1px;flex:2.6;min-width:160px;overflow:hidden;",
            Children =
            [
                new Text(displayTitle) { Class = "wb-truncate", Style = "font-size:12.5px;color:#e6e6e6;font-weight:500;" },
                new Text(entry.CommandId) { Class = "wb-truncate", Style = "font-size:11px;color:#858585;" },
            ],
        };

        Node bindingCol;
        if (isEditing)
        {
            bindingCol = new Div
            {
                Style = "display:flex;flex-direction:column;flex:1.6;min-width:180px;",
                Children =
                [
                    new KeybindingInlineCaptureBox(owner, entry, capturedChord, fullCatalog, platform)
                    {
                        Key = $"capture:{entry.CommandId}",
                    },
                ],
            };
        }
        else
        {
            bindingCol = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;flex-wrap:wrap;gap:4px;flex:1.6;min-width:140px;",
                Children = BuildKeycapBadges(entry.EffectiveKey, entry.IsRemovedByUser, isMac),
            };
        }

        Node whenCol;
        if (!string.IsNullOrWhiteSpace(entry.When))
        {
            var pill = new Div
            {
                Style = "display:inline-flex;align-items:center;max-width:100%;padding:1px 6px;border-radius:3px;background:#252526;border:1px solid #333333;font-size:11px;color:#b8b8b8;",
                Children = [new Text(entry.When!) { Class = "wb-truncate" }],
            };
            whenCol = new Div
            {
                Style = "display:flex;align-items:center;flex:1.5;min-width:120px;overflow:hidden;",
                Children = [pill],
            };
        }
        else
        {
            whenCol = new Div
            {
                Style = "display:flex;align-items:center;flex:1.5;min-width:120px;color:#666666;font-size:11.5px;",
                Children = [new Text("—")],
            };
        }

        var (sourceLabel, sourceStyle) = FormatSourceBadge(entry.Source, entry.IsUserModified);
        var sourceBadge = new Div
        {
            Style = sourceStyle,
            Children = [new Text(sourceLabel)],
        };
        sourceBadge.Attributes["data-slot"] = "keybindings-source-badge";
        var sourceCol = new Div
        {
            Style = "display:flex;align-items:center;width:68px;flex-shrink:0;",
            Children = [sourceBadge],
        };

        var actionButtons = new NodeList();
        var editBtn = Workbench.ActionButton(
            owner.L("keybindings.edit", entry.CommandId),
            "wb-tool",
            () => owner.BeginEditKeybindingOnUi(entry.CommandId, entry.EffectiveKey),
            Workbench.Glyph(ArcIcons.Pencil, 13));
        editBtn.Attributes["data-slot"] = "keybindings-edit-btn";
        editBtn.Attributes["data-command-id"] = entry.CommandId;
        actionButtons.Add(editBtn);

        if (!string.IsNullOrWhiteSpace(entry.EffectiveKey))
        {
            var removeBtn = Workbench.ActionButton(
                owner.L("keybindings.remove", entry.CommandId),
                "wb-tool",
                () => owner.TriggerRemoveKeybindingFromUi(entry),
                Workbench.Glyph(ArcIcons.Trash2, 13));
            removeBtn.Attributes["data-slot"] = "keybindings-remove-btn";
            removeBtn.Attributes["data-command-id"] = entry.CommandId;
            actionButtons.Add(removeBtn);
        }

        if (entry.IsUserModified)
        {
            var resetBtn = Workbench.ActionButton(
                owner.L("keybindings.reset", entry.CommandId),
                "wb-tool",
                () => owner.TriggerResetKeybindingFromUi(entry),
                Workbench.Glyph(ArcIcons.RotateCcw, 13));
            resetBtn.Attributes["data-slot"] = "keybindings-reset-btn";
            resetBtn.Attributes["data-command-id"] = entry.CommandId;
            actionButtons.Add(resetBtn);
        }

        var actionsCol = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:3px;width:96px;flex-shrink:0;",
            Children = actionButtons,
        };

        var rowBg = isEditing
            ? "#252c36"
            : index % 2 == 1 ? "#222223" : "transparent";
        var leftAccent = entry.IsUserModified ? "#0078d4" : "transparent";

        var row = new Div
        {
            Key = $"kb-row:{entry.CommandId}",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:10px;min-height:36px;padding:6px 16px 6px 14px;border-left:2px solid {leftAccent};border-bottom:1px solid #262626;background:{rowBg};flex-shrink:0;",
            Children = [commandCol, bindingCol, whenCol, sourceCol, actionsCol],
        };
        row.Attributes["data-slot"] = "keybindings-row";
        row.Attributes["data-command-id"] = entry.CommandId;
        row.Attributes["data-source"] = entry.Source.ToString().ToLowerInvariant();
        row.Attributes["data-user-modified"] = entry.IsUserModified ? "true" : "false";
        if (!string.IsNullOrWhiteSpace(entry.EffectiveKey))
            row.Attributes["data-effective-key"] = entry.EffectiveKey;
        return row;
    }

    private (string Label, string Style) FormatSourceBadge(KeybindingSourceKind source, bool isUserModified)
    {
        if (source == KeybindingSourceKind.User || isUserModified)
        {
            return (
                owner.L("keybindings.sourceUser"),
                "display:inline-flex;align-items:center;padding:1px 7px;border-radius:3px;font-size:11px;font-weight:600;background:#1c3852;border:1px solid #0078d4;color:#75beff;");
        }

        if (source == KeybindingSourceKind.Extension)
        {
            return (
                owner.L("keybindings.sourceExtension"),
                "display:inline-flex;align-items:center;padding:1px 7px;border-radius:3px;font-size:11px;background:#2f263d;border:1px solid #59447a;color:#d2b5ff;");
        }

        return (
            owner.L("keybindings.sourceDefault"),
            "display:inline-flex;align-items:center;padding:1px 7px;border-radius:3px;font-size:11px;background:#2a2a2c;border:1px solid #3c3c3c;color:#9d9d9d;");
    }

    internal NodeList BuildKeycapBadges(string? effectiveKey, bool isRemovedByUser, bool isMac)
    {
        var nodes = new NodeList();
        if (string.IsNullOrWhiteSpace(effectiveKey))
        {
            var emptyText = isRemovedByUser ? owner.L("keybindings.removed") : "—";
            var color = isRemovedByUser ? "#cca700" : "#666666";
            nodes.Add(new Text(emptyText) { Style = $"font-size:11.5px;color:{color};" });
            return nodes;
        }

        var chords = effectiveKey.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int c = 0; c < chords.Length; c++)
        {
            if (c > 0)
            {
                nodes.Add(new Text(" ") { Style = "width:4px;" });
            }

            var caps = SplitStrokeIntoKeycaps(chords[c], isMac);
            for (int k = 0; k < caps.Count; k++)
            {
                if (!isMac && k > 0)
                {
                    nodes.Add(new Text("+") { Style = "font-size:10px;color:#7a7a7a;" });
                }

                var cap = new Div
                {
                    Style = "display:inline-flex;align-items:center;justify-content:center;min-width:20px;height:20px;padding:0 6px;border-radius:3px;background:#2d2d30;border:1px solid #454545;border-bottom:2px solid #181818;font-size:11px;font-weight:500;color:#e6e6e6;",
                    Children = [new Text(caps[k])],
                };
                cap.Attributes["data-slot"] = "keybindings-kbd";
                nodes.Add(cap);
            }
        }

        return nodes;
    }

    internal static List<string> SplitStrokeIntoKeycaps(string strokeText, bool isMac)
    {
        var rawParts = new List<string>(4);
        int start = 0;
        for (int i = 0; i < strokeText.Length; i++)
        {
            if (strokeText[i] == '+' && i > start)
            {
                rawParts.Add(strokeText[start..i]);
                start = i + 1;
            }
        }
        if (start < strokeText.Length)
            rawParts.Add(strokeText[start..]);

        var formatted = new List<string>(rawParts.Count);
        for (int i = 0; i < rawParts.Count; i++)
        {
            var token = rawParts[i].Trim();
            if (token.Length == 0)
                continue;

            formatted.Add(FormatSingleKeycap(token, isMac));
        }

        return formatted;
    }

    private static string FormatSingleKeycap(string token, bool isMac)
    {
        if (isMac)
        {
            return token.ToLowerInvariant() switch
            {
                "cmd" or "meta" or "command" or "primary" => "⌘",
                "shift" => "⇧",
                "alt" or "option" => "⌥",
                "ctrl" or "control" => "⌃",
                "enter" or "return" => "↵",
                "backspace" => "⌫",
                "delete" => "⌦",
                "escape" or "esc" => "Esc",
                "up" or "arrowup" => "↑",
                "down" or "arrowdown" => "↓",
                "left" or "arrowleft" => "←",
                "right" or "arrowright" => "→",
                _ => token.Length == 1 ? token.ToUpperInvariant() : token,
            };
        }

        return token.ToLowerInvariant() switch
        {
            "primary" or "ctrl" or "control" => "Ctrl",
            "shift" => "Shift",
            "alt" or "option" => "Alt",
            "meta" or "win" or "super" or "cmd" => "Win",
            "escape" or "esc" => "Esc",
            _ => token.Length == 1 ? token.ToUpperInvariant() : token,
        };
    }

    private static bool ContainsToken(string query, string token)
    {
        if (string.IsNullOrWhiteSpace(query))
            return false;

        var parts = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (string.Equals(parts[i], token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

/// <summary>
/// Inline interactive key-chord capture and edit box inside a <see cref="KeybindingsEditorView"/> row.
/// Records modifier/function keystrokes automatically via <see cref="DesktopKeyMapper.TryToKeyStroke"/>,
/// also accepts direct text input (e.g. <c>primary+shift+y</c>), displays live conflict counts via
/// <see cref="UserKeybindingsEditorService.FindConflicts"/>, and saves on Enter / cancels on Escape.
/// </summary>
internal sealed class KeybindingInlineCaptureBox(
    Workbench owner,
    KeybindingCatalogEntry entry,
    string capturedChord,
    IReadOnlyList<KeybindingCatalogEntry> catalog,
    KeybindingPlatformKind platform) : Component
{
    private readonly Ref<Element> inputRef = new();
    private Workbench owner = owner;
    private KeybindingCatalogEntry entry = entry;
    private string capturedChord = capturedChord;
    private IReadOnlyList<KeybindingCatalogEntry> catalog = catalog;
    private KeybindingPlatformKind platform = platform;
    private int capturedViaKeyDownCount;

    protected override bool PropsEqual(Component other) =>
        other is KeybindingInlineCaptureBox box &&
        ReferenceEquals(owner, box.owner) &&
        Equals(entry, box.entry) &&
        string.Equals(capturedChord, box.capturedChord, StringComparison.Ordinal) &&
        platform == box.platform &&
        ReferenceEquals(catalog, box.catalog);

    protected override bool CanAdoptProps(Component other) =>
        other is KeybindingInlineCaptureBox box &&
        ReferenceEquals(owner, box.owner) &&
        string.Equals(entry.CommandId, box.entry.CommandId, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var next = (KeybindingInlineCaptureBox)other;
        owner = next.owner;
        entry = next.entry;
        capturedChord = next.capturedChord;
        catalog = next.catalog;
        platform = next.platform;
    }

    protected override void OnMount() => inputRef.Current?.Focus();

    private void OnKeyDownCapture(KeyEvent e)
    {
        if (e.IsRepeat || DesktopKeyMapper.IsImeOrDeadKey(e))
            return;

        if (e.PhysicalKey == PhysicalKey.Escape && e.Modifiers == KeyModifiers.None)
        {
            e.PreventDefault();
            e.StopPropagation();
            owner.CancelEditKeybindingOnUi();
            return;
        }

        if (e.PhysicalKey == PhysicalKey.Enter && e.Modifiers == KeyModifiers.None)
        {
            e.PreventDefault();
            e.StopPropagation();
            owner.TriggerSaveKeybindingFromUi(entry);
            return;
        }

        bool hasChordModifier =
            e.Modifiers.HasFlag(KeyModifiers.Control) ||
            e.Modifiers.HasFlag(KeyModifiers.Meta) ||
            e.Modifiers.HasFlag(KeyModifiers.Alt);

        bool isFunctionKey = e.PhysicalKey is >= PhysicalKey.F1 and <= PhysicalKey.F12;

        if (!hasChordModifier && !isFunctionKey)
            return;

        if (!DesktopKeyMapper.TryToKeyStroke(e, out var stroke))
            return;

        var currentChord = owner.KeybindingsCapturedChordState.Peek();
        var strokeText = FormatStrokeForJson(stroke, platform);
        string nextChord;
        if (capturedViaKeyDownCount == 1 && !string.IsNullOrWhiteSpace(currentChord) && !currentChord.Contains(' '))
        {
            nextChord = $"{currentChord} {strokeText}";
            capturedViaKeyDownCount = 2;
        }
        else
        {
            nextChord = strokeText;
            capturedViaKeyDownCount = 1;
        }

        e.PreventDefault();
        e.StopPropagation();
        owner.SetKeybindingsCapturedChordOnUi(nextChord);
    }

    protected override Node Build()
    {
        var liveChord = owner.KeybindingsCapturedChordState.Value;
        var conflicts = string.IsNullOrWhiteSpace(liveChord)
            ? Array.Empty<KeybindingConflictInfo>()
            : UserKeybindingsEditorService.FindConflicts(
                catalog,
                liveChord,
                excludeCommandId: entry.CommandId,
                platform: platform);

        bool hasInput = !string.IsNullOrWhiteSpace(liveChord);
        bool isValidChord = !hasInput || UserKeybindingsEditorService.TryNormalizeKeyChord(
            liveChord,
            platform,
            out _,
            out _,
            out _);

        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "keybindings-capture-input",
            ["aria-label"] = owner.L("keybindings.inputAria", entry.CommandId),
        };

        var input = new AwA.Arc.Input
        {
            Ref = inputRef,
            Size = ControlSize.Small,
            Value = liveChord,
            Invalid = hasInput && !isValidChord,
            Placeholder = owner.L("keybindings.inputPlaceholder"),
            ValueChanged = v =>
            {
                capturedViaKeyDownCount = 0;
                owner.SetKeybindingsCapturedChordOnUi(v);
            },
            OnSubmit = _ => owner.TriggerSaveKeybindingFromUi(entry),
            Rest = inputAttrs,
        };

        var saveBtn = new Button
        {
            Class = "wb-button",
            Style = "height:24px;padding:0 8px;border-radius:3px;font-size:11.5px;background:#0078d4;color:#ffffff;flex-shrink:0;",
            Disabled = !hasInput || !isValidChord,
            OnClick = _ => owner.TriggerSaveKeybindingFromUi(entry),
            Children = [new Text(owner.L("keybindings.saveEnter"))],
        };
        saveBtn.Attributes["type"] = "button";
        saveBtn.Attributes["data-slot"] = "keybindings-save-btn";
        saveBtn.Attributes["data-command-id"] = entry.CommandId;
        saveBtn.Attributes["aria-label"] = owner.L("keybindings.saveAria");

        var cancelBtn = new Button
        {
            Class = "wb-button",
            Style = "height:24px;padding:0 8px;border-radius:3px;font-size:11.5px;background:#2d2d30;border:1px solid #3c3c3c;color:#cccccc;flex-shrink:0;",
            OnClick = _ => owner.CancelEditKeybindingOnUi(),
            Children = [new Text(owner.L("keybindings.cancelEsc"))],
        };
        cancelBtn.Attributes["type"] = "button";
        cancelBtn.Attributes["data-slot"] = "keybindings-cancel-btn";
        cancelBtn.Attributes["aria-label"] = owner.L("keybindings.cancelAria");

        var children = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;min-width:0;",
                Children =
                [
                    new Div { Style = "flex:1;min-width:120px;", Children = [input] },
                    saveBtn,
                    cancelBtn,
                ],
            },
        };

        if (hasInput && !isValidChord)
        {
            var errNote = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;font-size:11px;color:#ffb8b3;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.CircleAlert, 12),
                    new Text(owner.L("keybindings.invalid")),
                ],
            };
            errNote.Attributes["data-slot"] = "keybindings-capture-error";
            children.Add(errNote);
        }
        else if (conflicts.Count > 0)
        {
            var sample = conflicts[0].Title;
            var conflictText = owner.L("keybindings.conflicts", conflicts.Count, sample);
            var warnBox = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;padding:3px 6px;border-radius:3px;background:#362917;border:1px solid #705122;font-size:11px;color:#f2c97d;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.TriangleAlert, 12),
                    new Text(conflictText) { Class = "wb-truncate" },
                ],
            };
            warnBox.Attributes["data-slot"] = "keybindings-conflict-warning";
            warnBox.Attributes["data-conflict-count"] = conflicts.Count.ToString(CultureInfo.InvariantCulture);
            children.Add(warnBox);
        }

        var box = new Div
        {
            Style = "display:flex;flex-direction:column;gap:4px;padding:6px 8px;border-radius:4px;background:#1e1e1f;border:1px solid #0078d4;",
            OnKeyDownCapture = OnKeyDownCapture,
            Children = children,
        };
        box.Attributes["data-slot"] = "keybindings-capture-box";
        box.Attributes["data-command-id"] = entry.CommandId;
        return box;
    }

    private static string FormatStrokeForJson(KeyStroke stroke, KeybindingPlatformKind platform)
    {
        var formatted = stroke.Format(platform);
        return UserKeybindingsEditorService.TryNormalizeKeyChord(formatted, platform, out var jsonKey, out _, out _)
            ? jsonKey
            : formatted.ToLowerInvariant();
    }
}
