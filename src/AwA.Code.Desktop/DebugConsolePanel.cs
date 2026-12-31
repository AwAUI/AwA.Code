using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Debug;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Header action strip for the Debug Console tab inside the bottom panel (clear console action).
/// </summary>
internal sealed partial class DebugConsoleHeaderActions(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is DebugConsoleHeaderActions h && ReferenceEquals(owner, h.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((DebugConsoleHeaderActions)other).owner;

    protected override Node Build()
    {
        var entries = owner.DebugConsoleLines.Value;
        bool hasEntries = entries.Count > 0;

        var clearBtn = new Button
        {
            Class = "wb-button wb-tool",
            Disabled = !hasEntries,
            OnClick = _ =>
            {
                if (hasEntries)
                    owner.ClearDebugConsole();
            },
            Children = [Workbench.Glyph(ArcIcons.Eraser, 14)],
        };
        clearBtn.Attributes["type"] = "button";
        clearBtn.Attributes["title"] = hasEntries ? owner.L("debugConsole.clear") : owner.L("debugConsole.clearEmpty");
        clearBtn.Attributes["aria-label"] = owner.L("debugConsole.clear");
        clearBtn.Attributes["data-slot"] = "debug-console-action-clear";
        if (!hasEntries)
        {
            clearBtn.Attributes["aria-disabled"] = "true";
            clearBtn.Style = "opacity:0.4;cursor:default;";
        }

        var container = new Div
        {
            Class = "wb-panel-actions",
            Children =
            [
                new Tooltip
                {
                    Key = "debug-console-clear",
                    Content = owner.L("debugConsole.clear"),
                    Side = Side.Top,
                    Children = [clearBtn],
                },
            ],
        };
        container.Attributes["data-slot"] = "debug-console-header-actions";
        return container;
    }
}

/// <summary>
/// VS Code Dark Modern Debug Console bottom panel:
/// scrollable categorized output log (<c>stdout</c>, <c>stderr</c>, <c>console</c>, <c>input</c>, <c>result</c>, <c>error</c>)
/// plus a bottom <c>&gt;</c> REPL expression evaluation input bar.
/// </summary>
internal sealed partial class DebugConsolePanel(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is DebugConsolePanel p && ReferenceEquals(owner, p.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((DebugConsolePanel)other).owner;

    protected override Node Build()
    {
        var entries = owner.DebugConsoleLines.Value;
        var state = owner.DebugSessionState.Value;
        var inputValue = owner.DebugConsoleInputTextState.Value;

        var logChildren = new NodeList(Math.Max(1, entries.Count));
        if (entries.Count == 0)
        {
            var empty = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;padding:10px 14px;color:#9d9d9d;font-size:12px;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Terminal, 14),
                    new Text(owner.L("debugConsole.ready")),
                ],
            };
            empty.Attributes["data-slot"] = "debug-console-empty";
            logChildren.Add(empty);
        }
        else
        {
            for (int i = 0; i < entries.Count; i++)
                logChildren.Add(BuildConsoleEntryRow(entries[i]));
        }

        var logArea = new Div
        {
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow-y:auto;overflow-x:hidden;padding:4px 0;background:#1e1e1e;",
            Children = logChildren,
        };
        logArea.Attributes["data-slot"] = "debug-console-log";

        var chevron = Workbench.Glyph(ArcIcons.ChevronRight, 14);
        chevron.Style = "width:14px;height:14px;flex-shrink:0;pointer-events:none;color:#3794ff;";

        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "debug-console-input",
            ["aria-label"] = owner.L("debugConsole.inputAria"),
        };
        var evalInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Value = inputValue,
            Placeholder = state == DebugSessionState.Stopped
                ? owner.L("debugConsole.evalPlaceholder")
                : owner.L("debugConsole.evalPausedPlaceholder"),
            ValueChanged = owner.SetDebugConsoleInputTextOnUi,
            OnSubmit = _ => owner.TriggerSubmitConsoleInputFromUi(),
            Rest = inputAttrs,
        };

        var inputHost = new Div
        {
            Style = "flex:1;min-width:0;",
            OnKeyDownCapture = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Tab &&
                    (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta | KeyModifiers.Alt | KeyModifiers.Shift)) == KeyModifiers.None)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    owner.TriggerDebugConsoleAutocompleteFromUi();
                }
            },
            Children = [evalInput],
        };

        var completeBtn = new Button
        {
            Class = "wb-button wb-tool",
            Disabled = string.IsNullOrWhiteSpace(inputValue),
            OnClick = _ => owner.TriggerDebugConsoleAutocompleteFromUi(),
            Children = [Workbench.Glyph(ArcIcons.Sparkles, 13)],
        };
        completeBtn.Attributes["type"] = "button";
        completeBtn.Attributes["title"] = owner.L("debugConsole.complete");
        completeBtn.Attributes["aria-label"] = owner.L("debugConsole.completeAria");
        completeBtn.Attributes["data-slot"] = "debug-console-complete-btn";
        if (string.IsNullOrWhiteSpace(inputValue))
        {
            completeBtn.Attributes["aria-disabled"] = "true";
            completeBtn.Style = "opacity:0.4;cursor:default;";
        }

        var evalBtn = new Button
        {
            Class = "wb-button wb-tool",
            Disabled = string.IsNullOrWhiteSpace(inputValue),
            OnClick = _ => owner.TriggerSubmitConsoleInputFromUi(),
            Children = [Workbench.Glyph(ArcIcons.CornerDownLeft, 13)],
        };
        evalBtn.Attributes["type"] = "button";
        evalBtn.Attributes["title"] = owner.L("debugConsole.evaluate");
        evalBtn.Attributes["aria-label"] = owner.L("debugConsole.evaluateAria");
        evalBtn.Attributes["data-slot"] = "debug-console-eval-btn";
        if (string.IsNullOrWhiteSpace(inputValue))
        {
            evalBtn.Attributes["aria-disabled"] = "true";
            evalBtn.Style = "opacity:0.4;cursor:default;";
        }

        var inputBar = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;padding:4px 8px;flex-shrink:0;background:#181818;border-top:1px solid #2b2b2b;min-width:0;",
            Children =
            [
                chevron,
                inputHost,
                completeBtn,
                evalBtn,
            ],
        };
        inputBar.Attributes["data-slot"] = "debug-console-input-bar";

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;width:100%;height:100%;overflow:hidden;background:#1e1e1e;",
            Children = [logArea, inputBar],
        };
        root.Attributes["data-slot"] = "debug-console-panel";
        root.Attributes["data-debug-state"] = state.ToString().ToLowerInvariant();
        root.Attributes["data-entry-count"] = entries.Count.ToString(CultureInfo.InvariantCulture);
        return root;
    }

    private static Node BuildConsoleEntryRow(DebugConsoleEntry entry)
    {
        var (prefix, textColor, rowBg) = entry.Kind switch
        {
            DebugConsoleEntryKind.Input => ("> ", "#75beff", "transparent"),
            DebugConsoleEntryKind.Result => ("← ", "#b5cea8", "transparent"),
            DebugConsoleEntryKind.Stderr => ("", "#f48771", "transparent"),
            DebugConsoleEntryKind.Error => ("✕ ", "#ffb8b3", "#351f1e"),
            DebugConsoleEntryKind.Console => ("", "#9cdcfe", "transparent"),
            _ => ("", "#cccccc", "transparent"),
        };

        var displayText = entry.Text.TrimEnd('\r', '\n');
        var children = new NodeList();
        if (prefix.Length > 0)
        {
            children.Add(new Text(prefix)
            {
                Style = $"font-family:SF Mono, Menlo, monospace;font-size:12px;color:{textColor};flex-shrink:0;",
            });
        }

        children.Add(new Text(displayText)
        {
            Style = $"font-family:SF Mono, Menlo, monospace;font-size:12px;color:{textColor};flex:1;min-width:0;line-height:1.4;",
        });

        if (!string.IsNullOrWhiteSpace(entry.TypeName))
        {
            children.Add(new Text(entry.TypeName)
            {
                Style = "font-family:SF Mono, Menlo, monospace;font-size:11px;color:#858585;flex-shrink:0;padding-left:6px;",
            });
        }

        var row = new Div
        {
            Key = entry.Sequence,
            Style = $"display:flex;flex-direction:row;align-items:flex-start;gap:2px;padding:2px 12px;background:{rowBg};min-width:0;",
            Children = children,
        };
        row.Attributes["data-slot"] = "debug-console-entry";
        row.Attributes["data-kind"] = entry.Kind.ToString().ToLowerInvariant();
        return row;
    }
}

/// <summary>
/// Status bar debug indicator reflecting live session state (active VS Code orange pill) or idle breakpoint count.
/// </summary>
internal sealed partial class StatusBarDebugIndicator(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is StatusBarDebugIndicator s && ReferenceEquals(owner, s.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((StatusBarDebugIndicator)other).owner;

    protected override Node Build()
    {
        var state = owner.DebugSessionState.Value;
        var configName = owner.DebugActiveConfigDisplayNameState.Value;
        var pausedLine = owner.ActivePausedLineNumber.Value;
        _ = owner.DebugBreakpointsRevisionState.Value;
        int bpCount = owner.DebugBreakpointCount;

        bool isActive = state is DebugSessionState.Initializing or DebugSessionState.Running or DebugSessionState.Stopped;

        if (!isActive && bpCount == 0)
        {
            var hidden = new Div { Class = "wb-hidden" };
            hidden.Attributes["data-slot"] = "status-debug-indicator-idle";
            hidden.Attributes["data-debug-state"] = state.ToString().ToLowerInvariant();
            return hidden;
        }

        string label;
        string tooltip;
        string style;
        Action onClick;

        if (isActive)
        {
            var statusPart = state switch
            {
                DebugSessionState.Initializing => owner.L("debug.status.initializing"),
                DebugSessionState.Stopped => pausedLine is >= 1
                    ? owner.L("debug.status.pausedLine", pausedLine.Value)
                    : owner.L("debug.status.paused"),
                _ => owner.L("debug.status.running"),
            };
            label = string.IsNullOrWhiteSpace(configName) ? statusPart : $"{configName} · {statusPart}";
            tooltip = owner.L("debug.status.sessionTooltip", label);
            style = "height:100%;padding:0 8px;gap:5px;font-size:12px;background:#cc6633;color:#ffffff;";
            onClick = owner.TriggerStopDebugFromUi;
        }
        else
        {
            label = owner.L("debug.status.breakpoints", bpCount);
            tooltip = owner.L("debug.status.breakpointsTooltip", bpCount);
            style = "height:100%;padding:0 6px;gap:5px;font-size:12px;color:#cccccc;";
            onClick = owner.TriggerStartDebuggingFromUi;
        }

        var btn = Workbench.ActionButton(
            tooltip,
            "wb-changes",
            onClick,
            Workbench.Glyph(ArcIcons.Bug, 13),
            new Text(label));
        btn.Style = style;
        btn.Attributes["data-slot"] = "status-debug-indicator";
        btn.Attributes["data-debug-state"] = state.ToString().ToLowerInvariant();
        btn.Attributes["data-breakpoint-count"] = bpCount.ToString(CultureInfo.InvariantCulture);
        return btn;
    }
}
