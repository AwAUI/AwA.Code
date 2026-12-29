using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Debug;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using PopoverPrimitive = AwAUI.Controls.Primitives.Popover;
using PopperAlign = AwAUI.Controls.Primitives.PopperAlign;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code Dark Modern Run &amp; Debug sidebar renderer and top-center floating debug action toolbar:
/// configuration/compound launcher, floating &amp; sidebar stepping/restart toolbars, editable Variables,
/// Watch, Call Stack, Exception Breakpoints, and inline Condition/HitCount/Logpoint Breakpoint editor.
/// </summary>
internal static class DebugPanel
{
    private const int MaxVariableExpansionDepth = 6;

    /// <summary>
    /// Renders the VS Code top-center floating debug action toolbar pill whenever a debug session
    /// is active (<see cref="DebugSessionState.Initializing"/>, <see cref="DebugSessionState.Running"/>,
    /// or <see cref="DebugSessionState.Stopped"/>). Returns <see langword="null"/> when inactive.
    /// </summary>
    internal static Node? RenderFloatingToolbar(Workbench owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var state = owner.DebugSessionState.Value;
        bool isActive = state is DebugSessionState.Initializing or DebugSessionState.Running or DebugSessionState.Stopped;
        if (!isActive)
            return null;

        bool isPaused = state == DebugSessionState.Stopped;
        bool isRunning = state == DebugSessionState.Running;
        var configName = owner.DebugActiveConfigDisplayNameState.Value;

        var continueBtn = ToolbarButton(
            owner.L("debug.continue"),
            ArcIcons.Play,
            "var(--wb-success-icon)",
            owner.TriggerContinueDebugFromUi,
            "debug-float-continue",
            disabled: !isPaused);

        var pauseBtn = ToolbarButton(
            owner.L("debug.pause"),
            ArcIcons.Pause,
            "var(--wb-debug-step-icon)",
            owner.TriggerPauseDebugFromUi,
            "debug-float-pause",
            disabled: !isRunning);

        var stepOverBtn = ToolbarButton(
            owner.L("debug.stepOver"),
            ArcIcons.Redo2,
            "var(--wb-debug-step-icon)",
            owner.TriggerStepOverDebugFromUi,
            "debug-float-step-over",
            disabled: !isPaused);

        var stepIntoBtn = ToolbarButton(
            owner.L("debug.stepInto"),
            ArcIcons.ArrowDown,
            "var(--wb-debug-step-icon)",
            owner.TriggerStepIntoDebugFromUi,
            "debug-float-step-into",
            disabled: !isPaused);

        var stepOutBtn = ToolbarButton(
            owner.L("debug.stepOut"),
            ArcIcons.ArrowUp,
            "var(--wb-debug-step-icon)",
            owner.TriggerStepOutDebugFromUi,
            "debug-float-step-out",
            disabled: !isPaused);

        var restartBtn = ToolbarButton(
            owner.L("debug.restart"),
            ArcIcons.RotateCw,
            "var(--wb-success-icon)",
            owner.TriggerRestartDebugFromUi,
            "debug-float-restart",
            disabled: state == DebugSessionState.Initializing);

        var stopBtn = ToolbarButton(
            owner.L("debug.stop"),
            ArcIcons.Square,
            "var(--wb-debug-stop-icon)",
            owner.TriggerStopDebugFromUi,
            "debug-float-stop",
            disabled: false);

        var gripDot = new Div
        {
            Class = "wb-debug-float-grip",
            Style = "width:6px;height:6px;border-radius:3px;background:#cc6633;margin:0 4px 0 2px;flex-shrink:0;",
        };
        if (!string.IsNullOrWhiteSpace(configName))
            gripDot.Attributes["title"] = owner.L("debug.activeSession", configName);

        var bar = new Div
        {
            Key = "debug-floating-toolbar",
            Class = "wb-debug-floating-toolbar wb-popover-enter",
            Children = [gripDot, continueBtn, pauseBtn, stepOverBtn, stepIntoBtn, stepOutBtn, restartBtn, stopBtn],
        };
        bar.Attributes["data-slot"] = "debug-floating-toolbar";
        bar.Attributes["data-debug-state"] = state.ToString().ToLowerInvariant();
        bar.Attributes["role"] = "toolbar";
        bar.Attributes["aria-label"] = owner.L("debug.toolbarAria");
        return bar;
    }

    internal static void RenderSidebar(Workbench owner, NodeList heading, NodeList body)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(body);

        var configs = owner.LaunchConfigs.Value;
        var compounds = owner.LaunchCompoundsState.Value;
        var launchDiagnostics = owner.LaunchConfigDiagnostics.Value;
        var selectedConfigName = owner.SelectedLaunchConfigName.Value;
        var state = owner.DebugSessionState.Value;
        var threads = owner.ActiveThreads.Value;
        var frames = owner.ActiveStackFrames.Value;
        var selectedFrameId = owner.SelectedFrameId.Value;
        var scopes = owner.ActiveScopes.Value;
        var expandedVars = owner.ExpandedVariables.Value;
        var expandedVarRefs = owner.ExpandedVariableRefs.Value;
        var watchExprs = owner.WatchExpressions.Value;
        var watchValues = owner.WatchValues.Value;
        var watchInput = owner.DebugWatchInputTextState.Value;
        var feedback = owner.DebugFeedbackMessageState.Value;
        _ = owner.DebugBreakpointsRevisionState.Value;
        _ = owner.DebugCapabilitiesRevisionState.Value;

        var varsExpanded = owner.DebugVariablesExpandedState.Value;
        var watchExpanded = owner.DebugWatchExpandedState.Value;
        var callStackExpanded = owner.DebugCallStackExpandedState.Value;
        var breakpointsExpanded = owner.DebugBreakpointsExpandedState.Value;

        bool isActive = state is DebugSessionState.Initializing or DebugSessionState.Running or DebugSessionState.Stopped;
        bool isPaused = state == DebugSessionState.Stopped;
        bool isRunning = state == DebugSessionState.Running;

        // Heading bar actions: open/create launch.json (gear) and add configuration (+).
        // Refresh is triggered automatically when opening the launch configuration dropdown.
        heading.Add(DebugTool(
            owner.L("debug.openLaunch"),
            ArcIcons.Settings,
            owner.TriggerOpenOrCreateLaunchJsonFromUi,
            "debug-action-configure",
            disabled: false));

        heading.Add(DebugTool(
            owner.L("debug.addConfig"),
            ArcIcons.Plus,
            owner.TriggerCreateOrAddLaunchConfigFromUi,
            "debug-action-add-config",
            disabled: false));

        // Top launcher row: compact green Play button + searchable configuration/compound Select dropdown.
        body.Add(BuildLauncherBar(owner, configs, compounds, selectedConfigName, state));

        // Empty-config quick-create CTA banner when no launch.json configurations exist yet.
        if (configs.Count == 0 && compounds.Count == 0 && !isActive)
        {
            body.Add(BuildEmptyConfigCta(owner));
        }

        // Active debug toolbar: Continue / Pause / Step Over / Step Into / Step Out / Restart / Stop.
        if (isActive)
        {
            body.Add(BuildActiveDebugToolbar(owner, state, isPaused, isRunning));
            if (state is DebugSessionState.Initializing or DebugSessionState.Running)
                body.Add(WorkbenchMotion.BuildProgressBar("debug-progress", active: true));
        }

        // Inline feedback banner or launch.json error notice.
        if (!string.IsNullOrWhiteSpace(feedback))
        {
            body.Add(BuildFeedbackBanner(owner, feedback, owner.ClearDebugFeedbackOnUi));
        }
        else if (launchDiagnostics.Any(static d => d.Severity == LaunchJsonDiagnosticSeverity.Error))
        {
            var firstErr = launchDiagnostics.First(static d => d.Severity == LaunchJsonDiagnosticSeverity.Error);
            body.Add(BuildFeedbackBanner(owner, $"launch.json: {firstErr.Message}", null));
        }

        // Section 1: Variables (grouped by Scope, expandable nested objects, inline SetVariable edit).
        RenderVariablesSection(owner, body, state, isPaused, isActive, scopes, expandedVars, expandedVarRefs, varsExpanded);

        // Section 2: Watch (add expression input + live values + delete).
        RenderWatchSection(owner, body, watchExprs, watchValues, watchInput, watchExpanded);

        // Section 3: Call Stack (threads + clickable stack frames).
        RenderCallStackSection(owner, body, state, isActive, threads, frames, selectedFrameId, callStackExpanded);

        // Section 4: Breakpoints (Exception filters + workspace breakpoints + condition/hit/logpoint editor + bulk actions).
        RenderBreakpointsSection(owner, body, breakpointsExpanded);
    }

    private static Node BuildLauncherBar(
        Workbench owner,
        IReadOnlyList<LaunchConfiguration> configs,
        IReadOnlyList<LaunchCompoundConfiguration> compounds,
        string? selectedConfigName,
        DebugSessionState state)
    {
        bool startDisabled = state == DebugSessionState.Initializing;
        var dropdownOpen = owner.DebugConfigDropdownOpenState.Value;
        var dropdownFilter = owner.DebugConfigDropdownFilterState.Value;

        var playIcon = Workbench.Glyph(ArcIcons.Play, 14);
        playIcon.Style = "width:14px;height:14px;flex-shrink:0;pointer-events:none;color:var(--wb-success-icon);";

        var startBtn = CreateActionButton(
            label: owner.L("debug.start"),
            cls: "wb-tool",
            onClick: owner.TriggerStartDebuggingFromUi,
            disabled: startDisabled,
            playIcon);
        startBtn.Style = startDisabled
            ? "width:26px;height:26px;border-radius:4px;opacity:0.45;cursor:default;flex-shrink:0;"
            : "width:26px;height:26px;border-radius:4px;flex-shrink:0;";
        startBtn.Attributes["data-slot"] = "debug-action-start";

        int totalCount = configs.Count + compounds.Count;
        bool isCompoundSelected = !string.IsNullOrWhiteSpace(selectedConfigName) &&
            !configs.Any(c => string.Equals(c.Name, selectedConfigName, StringComparison.Ordinal)) &&
            compounds.Any(c => string.Equals(c.Name, selectedConfigName, StringComparison.Ordinal));

        var rawActiveName = !string.IsNullOrWhiteSpace(selectedConfigName)
            ? selectedConfigName
            : configs.Count > 0
                ? configs[0].Name
                : compounds.Count > 0
                    ? compounds[0].Name
                    : owner.L("debug.defaultConfig");
        var activeName = isCompoundSelected ? owner.L("debug.compound", rawActiveName) : rawActiveName;

        var chevronIcon = Workbench.Glyph(ArcIcons.ChevronDown, 12);
        chevronIcon.Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:var(--wb-muted);";

        var configSelector = CreateActionButton(
            label: owner.L("debug.currentConfig", activeName),
            cls: "wb-ext-btn",
            onClick: static () => { },
            disabled: false,
            new Text(activeName) { Class = "wb-truncate", Style = "flex:1;min-width:0;text-align:left;" },
            chevronIcon);
        configSelector.Style = "flex:1;min-width:0;width:100%;height:26px;padding:0 8px;gap:6px;background:var(--wb-surface);border:1px solid var(--wb-border-strong);border-radius:4px;color:var(--wb-text);";
        configSelector.Attributes["data-slot"] = "debug-config-selector";
        configSelector.Attributes["data-config-count"] = totalCount.ToString(CultureInfo.InvariantCulture);
        configSelector.Attributes["data-compound-count"] = compounds.Count.ToString(CultureInfo.InvariantCulture);
        configSelector.Attributes["aria-haspopup"] = "listbox";
        configSelector.Attributes["aria-expanded"] = dropdownOpen ? "true" : "false";

        var popupItems = new NodeList(totalCount + 5);
        if (totalCount > 0)
        {
            var filterInput = new AwA.Arc.Input
            {
                Size = ControlSize.Small,
                Value = dropdownFilter,
                Placeholder = owner.L("debug.searchConfigsPlaceholder"),
                ValueChanged = owner.SetDebugConfigDropdownFilterOnUi,
                Rest = new AttributeDictionary { ["data-slot"] = "debug-config-dropdown-filter" },
            };
            popupItems.Add(new Div
            {
                Style = "padding:4px 6px 6px;",
                Children = [filterInput],
            });
        }

        var query = dropdownFilter.Trim();
        int matchedEntries = 0;
        for (int i = 0; i < configs.Count; i++)
        {
            var cfg = configs[i];
            if (query.Length > 0 && !cfg.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            matchedEntries++;
            bool isSelected = string.Equals(cfg.Name, rawActiveName, StringComparison.Ordinal) && !isCompoundSelected;
            var capturedName = cfg.Name;
            popupItems.Add(BuildConfigDropdownItem(
                label: cfg.Name,
                selected: isSelected,
                slot: "debug-config-option",
                onClick: () =>
                {
                    owner.SelectLaunchConfigurationNameOnUi(capturedName);
                    owner.SetDebugConfigDropdownOpenOnUi(false);
                }));
        }

        for (int i = 0; i < compounds.Count; i++)
        {
            var compound = compounds[i];
            var display = owner.L("debug.compound", compound.Name);
            if (query.Length > 0 &&
                !compound.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !display.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            matchedEntries++;
            bool isSelected = string.Equals(compound.Name, rawActiveName, StringComparison.Ordinal) && isCompoundSelected;
            var capturedName = compound.Name;
            popupItems.Add(BuildConfigDropdownItem(
                label: display,
                selected: isSelected,
                slot: "debug-config-option",
                onClick: () =>
                {
                    owner.SelectLaunchConfigurationNameOnUi(capturedName);
                    owner.SetDebugConfigDropdownOpenOnUi(false);
                }));
        }

        if (matchedEntries > 0)
        {
            popupItems.Add(new Div
            {
                Style = "height:1px;margin:4px 6px;background:var(--wb-border);flex-shrink:0;",
            });
        }

        popupItems.Add(BuildConfigDropdownAction(
            label: owner.L("debug.addConfig"),
            icon: ArcIcons.Plus,
            slot: "debug-config-dropdown-add",
            onClick: () =>
            {
                owner.SetDebugConfigDropdownOpenOnUi(false);
                owner.TriggerCreateOrAddLaunchConfigFromUi();
            }));

        popupItems.Add(BuildConfigDropdownAction(
            label: owner.L("debug.openLaunch"),
            icon: ArcIcons.Settings,
            slot: "debug-config-dropdown-open-launch",
            onClick: () =>
            {
                owner.SetDebugConfigDropdownOpenOnUi(false);
                owner.TriggerOpenOrCreateLaunchJsonFromUi();
            }));

        var selectorPopover = new PopoverPrimitive.Root
        {
            Key = "debug-config-popover",
            Open = dropdownOpen,
            OnOpenChange = owner.SetDebugConfigDropdownOpenOnUi,
            Children =
            [
                new PopoverPrimitive.Anchor
                {
                    AsChild = true,
                    Children =
                    [
                        new Div
                        {
                            Style = "display:flex;flex:1;min-width:0;width:100%;",
                            Children = [new PopoverPrimitive.Trigger { AsChild = true, Children = [configSelector] }],
                        },
                    ],
                },
                new PopoverPrimitive.Portal
                {
                    Children =
                    [
                        new PopoverPrimitive.Content
                        {
                            Side = Side.Bottom,
                            SideOffset = 4,
                            Align = PopperAlign.Start,
                            CollisionPadding = 8,
                            Class = "wb-ext-title-menu wb-debug-config-menu",
                            Attributes = new AttributeDictionary
                            {
                                ["data-slot"] = "debug-config-dropdown",
                                ["role"] = "listbox",
                            },
                            Children = popupItems,
                        },
                    ],
                },
            ],
        };

        var bar = new Div
        {
            Class = "wb-debug-launcher",
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;padding:8px 10px 8px;min-width:0;flex-shrink:0;",
            Children =
            [
                new Tooltip { Key = "debug-tip-start", Content = owner.L("debug.start"), Side = Side.Bottom, Children = [startBtn] },
                new Div { Style = "display:flex;flex:1;min-width:0;", Children = [selectorPopover] },
            ],
        };
        bar.Attributes["data-slot"] = "debug-launcher-bar";
        bar.Attributes["data-debug-state"] = state.ToString().ToLowerInvariant();
        return bar;
    }

    private static Button BuildConfigDropdownItem(string label, bool selected, string slot, Action onClick)
    {
        Node leading = selected
            ? Workbench.Glyph(ArcIcons.Check, 12)
            : new Div { Style = "width:12px;height:12px;flex-shrink:0;" };
        var btn = new Button
        {
            Class = selected ? "wb-menu-item wb-debug-config-item-selected" : "wb-menu-item",
            OnClick = _ => onClick(),
            Children =
            [
                leading,
                new Text(label) { Class = "wb-truncate", Style = "flex:1;min-width:0;text-align:left;" },
            ],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["role"] = "option";
        btn.Attributes["aria-selected"] = selected ? "true" : "false";
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["data-config-name"] = label;
        return btn;
    }

    private static Button BuildConfigDropdownAction(string label, SvgDocument icon, string slot, Action onClick)
    {
        var btn = new Button
        {
            Class = "wb-menu-item",
            OnClick = _ => onClick(),
            Children =
            [
                Workbench.Glyph(icon, 12),
                new Text(label) { Class = "wb-truncate", Style = "flex:1;min-width:0;text-align:left;" },
            ],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["role"] = "menuitem";
        btn.Attributes["data-slot"] = slot;
        return btn;
    }

    private static Node BuildEmptyConfigCta(Workbench owner)
    {
        var recommended = owner.GetRecommendedLaunchTemplateOnUi();

        var createBtn = CreateActionButton(
            owner.L("debug.chooseTemplate"),
            "wb-ext-btn wb-ext-btn-primary",
            owner.TriggerCreateOrAddLaunchConfigFromUi,
            disabled: false,
            new Text(owner.L("debug.createLaunch")));
        createBtn.Style = "height:28px;padding:0 10px;gap:5px;justify-content:center;width:100%;border-radius:4px;";
        createBtn.Attributes["data-slot"] = "debug-create-launch-json-btn";

        var ctaChildren = new NodeList(3)
        {
            new Text(owner.L("debug.noLaunchConfig"))
            {
                Style = "font-size:12px;color:var(--wb-muted);line-height:1.45;white-space:normal;",
            },
            createBtn,
        };

        if (recommended is not null)
        {
            var quickLabel = owner.L("debug.oneClickConfig", recommended.ConfigName);
            var quickBtn = CreateActionButton(
                owner.L("debug.generateConfig", recommended.ConfigName),
                "wb-ext-btn",
                owner.TriggerQuickGenerateTopLaunchConfigFromUi,
                disabled: false,
                Workbench.Glyph(ArcIcons.Play, 12),
                new Text(quickLabel) { Class = "wb-truncate", Style = "min-width:0;" });
            quickBtn.Style = "height:26px;padding:0 10px;gap:5px;justify-content:center;width:100%;border-radius:4px;";
            quickBtn.Attributes["data-slot"] = "debug-quick-generate-btn";
            quickBtn.Attributes["data-template-id"] = recommended.Id;
            ctaChildren.Add(quickBtn);
        }

        var section = new Div
        {
            Key = "debug-empty-config-cta",
            Class = "wb-debug-empty-cta",
            Style = "display:flex;flex-direction:column;gap:8px;padding:4px 12px 12px;border-bottom:1px solid var(--wb-border);flex-shrink:0;",
            Children = ctaChildren,
        };
        section.Attributes["data-slot"] = "debug-empty-config-cta";
        return section;
    }

    private static Node BuildActiveDebugToolbar(
        Workbench owner,
        DebugSessionState state,
        bool isPaused,
        bool isRunning)
    {
        var continueBtn = ToolbarButton(
            owner.L("debug.continue"),
            ArcIcons.Play,
            "var(--wb-success-icon)",
            owner.TriggerContinueDebugFromUi,
            "debug-btn-continue",
            disabled: !isPaused);

        var pauseBtn = ToolbarButton(
            owner.L("debug.pause"),
            ArcIcons.Pause,
            "var(--wb-debug-step-icon)",
            owner.TriggerPauseDebugFromUi,
            "debug-btn-pause",
            disabled: !isRunning);

        var stepOverBtn = ToolbarButton(
            owner.L("debug.stepOver"),
            ArcIcons.Redo2,
            "var(--wb-debug-step-icon)",
            owner.TriggerStepOverDebugFromUi,
            "debug-btn-step-over",
            disabled: !isPaused);

        var stepIntoBtn = ToolbarButton(
            owner.L("debug.stepInto"),
            ArcIcons.ArrowDown,
            "var(--wb-debug-step-icon)",
            owner.TriggerStepIntoDebugFromUi,
            "debug-btn-step-into",
            disabled: !isPaused);

        var stepOutBtn = ToolbarButton(
            owner.L("debug.stepOut"),
            ArcIcons.ArrowUp,
            "var(--wb-debug-step-icon)",
            owner.TriggerStepOutDebugFromUi,
            "debug-btn-step-out",
            disabled: !isPaused);

        var restartBtn = ToolbarButton(
            owner.L("debug.restart"),
            ArcIcons.RotateCw,
            "var(--wb-success-icon)",
            owner.TriggerRestartDebugFromUi,
            "debug-btn-restart",
            disabled: state == DebugSessionState.Initializing);

        var stopBtn = ToolbarButton(
            owner.L("debug.stop"),
            ArcIcons.Square,
            "var(--wb-debug-stop-icon)",
            owner.TriggerStopDebugFromUi,
            "debug-btn-stop",
            disabled: false);

        var toolbar = new Div
        {
            Class = "wb-debug-toolbar",
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:2px;margin:0 10px 6px;padding:3px 6px;border-radius:4px;background:var(--wb-surface);border:1px solid var(--wb-border-strong);flex-shrink:0;",
            Children = [continueBtn, pauseBtn, stepOverBtn, stepIntoBtn, stepOutBtn, restartBtn, stopBtn],
        };
        toolbar.Attributes["data-slot"] = "debug-toolbar";
        toolbar.Attributes["data-debug-state"] = state.ToString().ToLowerInvariant();
        return toolbar;
    }

    private static void RenderVariablesSection(
        Workbench owner,
        NodeList body,
        DebugSessionState state,
        bool isPaused,
        bool isActive,
        IReadOnlyList<DapScope> scopes,
        IReadOnlyDictionary<int, IReadOnlyList<DapVariable>> expandedVars,
        HashSet<int> expandedVarRefs,
        bool expanded)
    {
        body.Add(BuildGroupHeader(
            slot: "debug-section-variables",
            title: owner.L("debug.variables"),
            count: isPaused ? scopes.Count : null,
            expanded: expanded,
            badgeClass: "wb-ext-badge wb-ext-badge-muted",
            badgeSlot: "debug-variables-badge",
            onToggle: () => owner.ToggleDebugSectionExpandedOnUi("variables")));

        if (!expanded)
            return;

        if (!isPaused)
        {
            body.Add(new Text(isActive ? owner.L("debug.runningState", state) : owner.L("debug.notPaused")) { Class = "wb-hint" });
            return;
        }

        if (scopes.Count == 0)
        {
            body.Add(new Text(owner.L("debug.noScopes")) { Class = "wb-hint" });
            return;
        }

        for (int i = 0; i < scopes.Count; i++)
        {
            var scope = scopes[i];
            var scopeRow = new Div
            {
                Key = $"scope:{scope.Name}:{scope.VariablesReference}",
                Style = "display:flex;flex-direction:row;align-items:center;height:21px;padding:0 10px 0 14px;gap:5px;color:var(--wb-muted);font-size:11px;font-weight:600;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Layers, 12),
                    new Text(scope.Name) { Class = "wb-truncate" },
                ],
            };
            scopeRow.Attributes["data-slot"] = "debug-scope-row";
            scopeRow.Attributes["data-scope-name"] = scope.Name;
            body.Add(scopeRow);

            if (scope.VariablesReference > 0 && expandedVars.TryGetValue(scope.VariablesReference, out var vars))
            {
                bool canEditVars = owner.SupportsDebugSetVariable;
                var editingVar = owner.DebugEditingVariableState.Value;
                var editingVarInput = owner.DebugEditVariableInputState.Value;
                for (int j = 0; j < vars.Count; j++)
                {
                    RenderVariableRowRecursive(
                        owner,
                        body,
                        vars[j],
                        parentVariablesReference: scope.VariablesReference,
                        depth: 0,
                        parentKey: $"s{i}",
                        expandedVars,
                        expandedVarRefs,
                        canEditVars,
                        editingVar,
                        editingVarInput);
                }
            }
            else if (scope.Expensive && scope.VariablesReference > 0)
            {
                var capturedRef = scope.VariablesReference;
                var loadBtn = CreateActionButton(
                    owner.L("debug.loadScope", scope.Name),
                    "wb-button",
                    () => owner.TriggerToggleVariableExpandedFromUi(capturedRef),
                    disabled: false,
                    new Text(owner.L("debug.clickToLoad", scope.Name)) { Style = "font-size:11px;color:var(--wb-link);" });
                loadBtn.Style = "height:20px;padding:0 10px 0 26px;";
                loadBtn.Attributes["data-slot"] = "debug-scope-load";
                body.Add(loadBtn);
            }
        }
    }

    private static void RenderVariableRowRecursive(
        Workbench owner,
        NodeList body,
        DapVariable variable,
        int parentVariablesReference,
        int depth,
        string parentKey,
        IReadOnlyDictionary<int, IReadOnlyList<DapVariable>> expandedVars,
        HashSet<int> expandedVarRefs,
        bool canEditVars,
        (int VariablesReference, string Name)? editingVar,
        string editingVarInput)
    {
        bool expandable = variable.VariablesReference > 0 && depth < MaxVariableExpansionDepth;
        bool isExpanded = expandable && expandedVarRefs.Contains(variable.VariablesReference);
        int indentPx = 22 + depth * 12;
        var rowKey = $"{parentKey}:{variable.Name}:{variable.VariablesReference}";
        bool isEditingThis = editingVar is { } ev &&
            ev.VariablesReference == parentVariablesReference &&
            string.Equals(ev.Name, variable.Name, StringComparison.Ordinal);

        var children = new NodeList();
        if (expandable)
        {
            var capturedRef = variable.VariablesReference;
            var expandBtn = CreateActionButton(
                isExpanded ? owner.L("debug.collapseVariable", variable.Name) : owner.L("debug.expandVariable", variable.Name),
                "wb-tool",
                () => owner.TriggerToggleVariableExpandedFromUi(capturedRef),
                disabled: false,
                Workbench.Glyph(isExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight, 12));
            expandBtn.Style = "width:16px;height:18px;";
            expandBtn.Attributes["data-slot"] = "debug-var-expand";
            expandBtn.Attributes["data-var-ref"] = capturedRef.ToString(CultureInfo.InvariantCulture);
            expandBtn.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
            children.Add(expandBtn);
        }
        else
        {
            children.Add(new Div { Style = "width:16px;flex-shrink:0;" });
        }

        children.Add(new Text($"{variable.Name}:")
        {
            Style = "font-family:SF Mono, Menlo, monospace;font-size:12px;color:var(--wb-code-key);flex-shrink:0;",
        });
        children.Add(new Text(variable.Value)
        {
            Class = "wb-truncate",
            Style = "font-family:SF Mono, Menlo, monospace;font-size:12px;color:var(--wb-code-val);flex:1;min-width:0;",
        });

        if (!string.IsNullOrWhiteSpace(variable.Type))
        {
            children.Add(new Text(variable.Type)
            {
                Style = "font-size:10px;color:var(--wb-subtle);flex-shrink:0;",
            });
        }

        if (canEditVars && parentVariablesReference > 0 && !string.IsNullOrWhiteSpace(variable.Name))
        {
            var capturedParentRef = parentVariablesReference;
            var capturedVar = variable;
            var editBtn = DebugMiniButton(
                owner.L("debug.editVariable", variable.Name),
                ArcIcons.Pencil,
                () => owner.BeginEditDebugVariableOnUi(capturedParentRef, capturedVar),
                "debug-var-edit",
                disabled: false);
            editBtn.Attributes["data-var-name"] = variable.Name;
            children.Add(editBtn);
        }

        var row = new Div
        {
            Key = rowKey,
            Style = $"display:flex;flex-direction:row;align-items:center;height:21px;padding:0 10px 0 {indentPx}px;gap:4px;min-width:0;",
            Children = children,
        };
        row.Attributes["data-slot"] = "debug-variable-row";
        row.Attributes["data-var-name"] = variable.Name;
        body.Add(row);

        if (isEditingThis)
        {
            var inputAttrs = new AttributeDictionary
            {
                ["data-slot"] = "debug-var-edit-input",
                ["aria-label"] = owner.L("debug.editVariableAria", variable.Name),
            };
            var editInput = new AwA.Arc.Input
            {
                Size = ControlSize.Small,
                Value = editingVarInput,
                Placeholder = owner.L("debug.newValue"),
                ValueChanged = owner.SetDebugEditVariableInputOnUi,
                OnSubmit = _ => owner.CommitEditDebugVariableFromUi(),
                Rest = inputAttrs,
            };
            var inputWrap = new Div
            {
                Style = "flex:1;min-width:0;",
                OnKeyDownCapture = e =>
                {
                    if (e.PhysicalKey == PhysicalKey.Escape)
                    {
                        e.PreventDefault();
                        e.StopPropagation();
                        owner.CancelEditDebugVariableOnUi();
                    }
                },
                Children = [editInput],
            };
            var commitBtn = DebugMiniButton(owner.L("debug.commitValue"), ArcIcons.Check, owner.CommitEditDebugVariableFromUi, "debug-var-edit-commit", disabled: false);
            var cancelBtn = DebugMiniButton(owner.L("debug.cancelEdit"), ArcIcons.X, owner.CancelEditDebugVariableOnUi, "debug-var-edit-cancel", disabled: false);

            var editRow = new Div
            {
                Key = $"{rowKey}:edit",
                Class = "wb-debug-var-edit-row",
                Style = $"display:flex;flex-direction:row;align-items:center;padding:3px 10px 3px {indentPx + 16}px;gap:4px;min-width:0;",
                Children = [inputWrap, commitBtn, cancelBtn],
            };
            editRow.Attributes["data-slot"] = "debug-var-edit-row";
            body.Add(editRow);
        }

        if (isExpanded && expandedVars.TryGetValue(variable.VariablesReference, out var nested))
        {
            for (int k = 0; k < nested.Count; k++)
            {
                RenderVariableRowRecursive(
                    owner,
                    body,
                    nested[k],
                    parentVariablesReference: variable.VariablesReference,
                    depth: depth + 1,
                    rowKey,
                    expandedVars,
                    expandedVarRefs,
                    canEditVars,
                    editingVar,
                    editingVarInput);
            }
        }
    }

    private static void RenderWatchSection(
        Workbench owner,
        NodeList body,
        IReadOnlyList<string> watchExprs,
        IReadOnlyList<DebugWatchEntry> watchValues,
        string watchInput,
        bool expanded)
    {
        body.Add(BuildGroupHeader(
            slot: "debug-section-watch",
            title: owner.L("debug.watch"),
            count: watchExprs.Count,
            expanded: expanded,
            badgeClass: "wb-ext-badge wb-ext-badge-muted",
            badgeSlot: "debug-watch-badge",
            onToggle: () => owner.ToggleDebugSectionExpandedOnUi("watch")));

        if (!expanded)
            return;

        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "debug-watch-input",
            ["aria-label"] = owner.L("debug.addWatchAria"),
        };
        var input = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Value = watchInput,
            Placeholder = owner.L("debug.addWatch"),
            ValueChanged = owner.SetDebugWatchInputTextOnUi,
            OnSubmit = _ => owner.TriggerSubmitWatchInputFromUi(),
            Rest = inputAttrs,
        };

        var addBtn = DebugMiniButton(
            owner.L("debug.addWatchAria"),
            ArcIcons.Plus,
            () => owner.TriggerSubmitWatchInputFromUi(),
            "debug-watch-add",
            disabled: string.IsNullOrWhiteSpace(watchInput));

        var addBar = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;padding:4px 10px 4px 14px;min-width:0;",
            Children = [new Div { Style = "flex:1;min-width:0;", Children = [input] }, addBtn],
        };
        addBar.Attributes["data-slot"] = "debug-watch-add-bar";
        body.Add(addBar);

        if (watchExprs.Count == 0)
        {
            body.Add(new Text(owner.L("debug.noWatches")) { Class = "wb-hint" });
            return;
        }

        var valueLookup = new Dictionary<string, DebugWatchEntry>(StringComparer.Ordinal);
        for (int i = 0; i < watchValues.Count; i++)
            valueLookup[watchValues[i].Expression] = watchValues[i];

        for (int i = 0; i < watchExprs.Count; i++)
        {
            var expr = watchExprs[i];
            valueLookup.TryGetValue(expr, out var entry);
            var displayVal = entry switch
            {
                { IsEvaluating: true } => owner.L("debug.evaluating"),
                { Value: { } v } => v,
                { ErrorMessage: { } err } => err,
                _ => owner.L("debug.unavailable"),
            };
            var valueColor = entry?.Value is not null ? "var(--wb-code-watch)" : "var(--wb-muted)";

            var capturedExpr = expr;
            var removeBtn = DebugMiniButton(
                owner.L("debug.removeWatch", expr),
                ArcIcons.X,
                () => owner.RemoveDebugWatchExpression(capturedExpr),
                "debug-watch-remove",
                disabled: false);

            var row = new Div
            {
                Key = $"watch:{expr}",
                Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding:0 8px 0 18px;gap:5px;min-width:0;",
                Children =
                [
                    new Text($"{expr}:")
                    {
                        Style = "font-family:SF Mono, Menlo, monospace;font-size:12px;color:var(--wb-code-key);flex-shrink:0;",
                    },
                    new Text(displayVal)
                    {
                        Class = "wb-truncate",
                        Style = $"font-family:SF Mono, Menlo, monospace;font-size:12px;color:{valueColor};flex:1;min-width:0;",
                    },
                    removeBtn,
                ],
            };
            row.Attributes["data-slot"] = "debug-watch-row";
            row.Attributes["data-watch-expr"] = expr;
            body.Add(row);
        }
    }

    private static void RenderCallStackSection(
        Workbench owner,
        NodeList body,
        DebugSessionState state,
        bool isActive,
        IReadOnlyList<DapThread> threads,
        IReadOnlyList<DapStackFrame> frames,
        int? selectedFrameId,
        bool expanded)
    {
        body.Add(BuildGroupHeader(
            slot: "debug-section-callstack",
            title: owner.L("debug.callStack"),
            count: frames.Count > 0 ? frames.Count : null,
            expanded: expanded,
            badgeClass: "wb-ext-badge wb-ext-badge-muted",
            badgeSlot: "debug-callstack-badge",
            onToggle: () => owner.ToggleDebugSectionExpandedOnUi("callstack")));

        if (!expanded)
            return;

        if (!isActive)
        {
            body.Add(new Text(owner.L("debug.noSession")) { Class = "wb-hint" });
            return;
        }

        if (threads.Count > 0)
        {
            for (int i = 0; i < threads.Count; i++)
            {
                var thread = threads[i];
                var statusLabel = state == DebugSessionState.Stopped ? owner.L("debug.paused") : owner.L("debug.running");
                var statusBadgeClass = state == DebugSessionState.Stopped
                    ? "wb-ext-badge wb-ext-badge-warn"
                    : "wb-ext-badge wb-ext-badge-ok";

                var threadRow = new Div
                {
                    Key = $"thread:{thread.Id}",
                    Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding:0 10px 0 14px;gap:6px;min-width:0;",
                    Children =
                    [
                        Workbench.Glyph(ArcIcons.Activity, 12),
                        new Text(string.IsNullOrWhiteSpace(thread.Name) ? $"Thread {thread.Id}" : thread.Name)
                        {
                            Class = "wb-truncate",
                            Style = "font-size:12px;color:var(--wb-text-bright);flex:1;min-width:0;",
                        },
                        new Div { Class = statusBadgeClass, Children = [new Text(statusLabel)] },
                    ],
                };
                threadRow.Attributes["data-slot"] = "debug-thread-row";
                threadRow.Attributes["data-thread-id"] = thread.Id.ToString(CultureInfo.InvariantCulture);
                body.Add(threadRow);
            }
        }

        if (frames.Count == 0)
        {
            body.Add(new Text(state == DebugSessionState.Stopped ? owner.L("debug.noFrames") : owner.L("debug.programRunning")) { Class = "wb-hint" });
            return;
        }

        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            bool isSelected = selectedFrameId == frame.Id;
            var fileName = !string.IsNullOrWhiteSpace(frame.Source?.Name)
                ? frame.Source!.Name!
                : !string.IsNullOrWhiteSpace(frame.Source?.Path)
                    ? Path.GetFileName(frame.Source!.Path!)
                    : "<unknown>";
            var loc = string.Create(CultureInfo.InvariantCulture, $"{fileName}:{frame.Line}");

            var capturedFrameId = frame.Id;
            var frameBtn = CreateActionButton(
                owner.L("debug.switchFrame", frame.Name, loc),
                isSelected ? "wb-current" : "",
                () => owner.TriggerSelectDebugStackFrameFromUi(capturedFrameId),
                disabled: false,
                new Text(frame.Name)
                {
                    Class = "wb-truncate",
                    Style = "font-size:12px;color:inherit;flex:1;min-width:0;text-align:left;",
                },
                new Text(loc)
                {
                    Style = "font-size:11px;color:var(--wb-muted);flex-shrink:0;",
                });
            frameBtn.Key = $"frame:{frame.Id}";
            frameBtn.Style = "width:100%;height:22px;padding:0 10px 0 26px;gap:6px;";
            frameBtn.Attributes["data-slot"] = "debug-frame-row";
            frameBtn.Attributes["data-frame-id"] = frame.Id.ToString(CultureInfo.InvariantCulture);
            frameBtn.Attributes["data-selected"] = isSelected ? "true" : "false";
            body.Add(frameBtn);
        }
    }

    private static void RenderBreakpointsSection(Workbench owner, NodeList body, bool expanded)
    {
        var allByFile = owner.BreakpointStore.GetAllBreakpoints();
        var activeSessionId = owner.ActiveDebugSessionId;
        var exceptionFilters = owner.GetAvailableExceptionBreakpointFilters();
        var enabledFilters = owner.BreakpointStore.GetEnabledExceptionFilters();
        var editingBpId = owner.DebugEditingBreakpointIdState.Value;
        var editCond = owner.DebugEditBpConditionState.Value;
        var editHit = owner.DebugEditBpHitConditionState.Value;
        var editLog = owner.DebugEditBpLogMessageState.Value;

        var flattened = new List<BreakpointProjection>();
        foreach (var file in allByFile.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
        {
            var projected = owner.BreakpointStore.GetProjectedBreakpointsForFile(file, activeSessionId);
            for (int i = 0; i < projected.Count; i++)
                flattened.Add(projected[i]);
        }

        bool anyEnabled = flattened.Any(static p => p.Intent.Enabled);
        var toggleAllBtn = DebugMiniButton(
            flattened.Count == 0
                ? owner.L("debug.disableAllBpNoBp")
                : anyEnabled ? owner.L("debug.disableAllBp") : owner.L("debug.enableAllBp"),
            anyEnabled ? ArcIcons.Ban : ArcIcons.CircleCheck,
            () => owner.SetAllDebugBreakpointsEnabledOnUi(!anyEnabled),
            "debug-breakpoints-toggle-all",
            disabled: flattened.Count == 0);

        var clearAllBtn = DebugMiniButton(
            flattened.Count == 0 ? owner.L("debug.clearAllBpNoBp") : owner.L("debug.clearAllBp"),
            ArcIcons.Trash2,
            owner.TriggerClearAllBreakpointsFromUi,
            "debug-breakpoints-clear-all",
            disabled: flattened.Count == 0);

        body.Add(BuildGroupHeader(
            slot: "debug-section-breakpoints",
            title: owner.L("debug.breakpoints"),
            count: flattened.Count,
            expanded: expanded,
            badgeClass: flattened.Count > 0 ? "wb-ext-badge wb-ext-badge-ok" : "wb-ext-badge wb-ext-badge-muted",
            badgeSlot: "debug-breakpoints-badge",
            onToggle: () => owner.ToggleDebugSectionExpandedOnUi("breakpoints"),
            toggleAllBtn,
            clearAllBtn));

        if (!expanded)
            return;

        // Exception Breakpoints checkboxes (adapter-advertised or standard raised/uncaught defaults).
        for (int i = 0; i < exceptionFilters.Count; i++)
        {
            var filter = exceptionFilters[i];
            bool isChecked = enabledFilters.Contains(filter.Filter, StringComparer.Ordinal);
            var capturedFilterId = filter.Filter;

            var checkIcon = isChecked
                ? (Node)Workbench.Glyph(ArcIcons.Check, 11)
                : new Div { Style = "width:11px;height:11px;" };
            var checkBtn = CreateActionButton(
                string.IsNullOrWhiteSpace(filter.Description) ? filter.Label : $"{filter.Label} — {filter.Description}",
                "wb-button",
                () => owner.SetDebugExceptionFilterEnabledOnUi(capturedFilterId, !isChecked),
                disabled: false,
                checkIcon);
            checkBtn.Style = isChecked
                ? "width:15px;height:15px;justify-content:center;border-radius:3px;background:var(--wb-accent);border:1px solid var(--wb-accent);color:#ffffff;"
                : "width:15px;height:15px;justify-content:center;border-radius:3px;background:var(--wb-checkbox-bg);border:1px solid var(--wb-checkbox-border);color:var(--wb-subtle);";
            checkBtn.Attributes["data-slot"] = "debug-exception-filter-toggle";
            checkBtn.Attributes["data-filter-id"] = filter.Filter;
            checkBtn.Attributes["aria-checked"] = isChecked ? "true" : "false";

            var filterRow = new Div
            {
                Key = $"exfilter:{filter.Filter}",
                Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding:0 8px 0 14px;gap:6px;min-width:0;",
                Children =
                [
                    checkBtn,
                    new Text(filter.Label) { Class = "wb-truncate", Style = "font-size:12px;color:var(--wb-text);flex:1;min-width:0;" },
                ],
            };
            filterRow.Attributes["data-slot"] = "debug-exception-filter-row";
            filterRow.Attributes["data-filter-id"] = filter.Filter;
            filterRow.Attributes["aria-checked"] = isChecked ? "true" : "false";
            body.Add(filterRow);
        }

        if (flattened.Count == 0)
        {
            body.Add(new Text(owner.L("debug.clickLineToAddBp")) { Class = "wb-hint" });
            return;
        }

        for (int i = 0; i < flattened.Count; i++)
        {
            var proj = flattened[i];
            var bp = proj.Intent;
            int displayLine = proj.VerifiedLine is >= 1 ? proj.VerifiedLine.Value : bp.Line;
            var fileName = Path.GetFileName(bp.FilePath);
            var capturedPath = bp.FilePath;
            var capturedLine = bp.Line;
            var capturedBp = bp;
            bool isEditing = string.Equals(editingBpId, bp.Id, StringComparison.Ordinal);

            var checkIcon = bp.Enabled
                ? (Node)Workbench.Glyph(ArcIcons.Check, 11)
                : new Div { Style = "width:11px;height:11px;" };
            var toggleBtn = CreateActionButton(
                bp.Enabled ? owner.L("debug.disableBp", fileName, displayLine) : owner.L("debug.enableBp", fileName, displayLine),
                "wb-button",
                () => owner.TriggerToggleBreakpointEnabledFromUi(capturedPath, capturedLine),
                disabled: false,
                checkIcon);
            toggleBtn.Style = bp.Enabled
                ? "width:15px;height:15px;justify-content:center;border-radius:3px;background:var(--wb-accent);border:1px solid var(--wb-accent);color:#ffffff;"
                : "width:15px;height:15px;justify-content:center;border-radius:3px;background:var(--wb-checkbox-bg);border:1px solid var(--wb-checkbox-border);color:var(--wb-subtle);";
            toggleBtn.Attributes["data-slot"] = "debug-breakpoint-toggle";
            toggleBtn.Attributes["aria-checked"] = bp.Enabled ? "true" : "false";

            var dotColor = !bp.Enabled
                ? "var(--wb-disabled)"
                : proj.IsVerified == false
                    ? "var(--wb-subtle)"
                    : !string.IsNullOrWhiteSpace(bp.LogMessage)
                        ? "var(--wb-debug-bp-logpoint)"
                        : "var(--wb-debug-bp-active)";
            var dot = new Div
            {
                Style = $"width:8px;height:8px;border-radius:4px;background:{dotColor};flex-shrink:0;",
            };

            var jumpBtn = CreateActionButton(
                owner.L("debug.gotoBp", bp.FilePath, displayLine),
                "wb-button",
                () => owner.TriggerJumpToBreakpointFromUi(capturedPath, displayLine),
                disabled: false,
                new Text(fileName) { Class = "wb-truncate", Style = "font-size:12px;color:inherit;flex:1;min-width:0;text-align:left;" },
                new Text(string.Create(CultureInfo.InvariantCulture, $":{displayLine}"))
                {
                    Style = "font-size:11px;color:var(--wb-muted);flex-shrink:0;",
                });
            jumpBtn.Style = "flex:1;min-width:0;height:22px;padding:0 4px;gap:3px;";
            jumpBtn.Attributes["data-slot"] = "debug-breakpoint-jump";

            var rowChildren = new NodeList { toggleBtn, dot, jumpBtn };

            if (!string.IsNullOrWhiteSpace(bp.Condition))
            {
                var condBadge = new Div
                {
                    Class = "wb-debug-bp-badge wb-debug-bp-badge-cond",
                    Children = [new Text("cond")],
                };
                condBadge.Attributes["data-slot"] = "debug-breakpoint-badge-cond";
                condBadge.Attributes["title"] = owner.L("debug.condition", bp.Condition);
                rowChildren.Add(condBadge);
            }
            if (!string.IsNullOrWhiteSpace(bp.HitCondition))
            {
                var hitBadge = new Div
                {
                    Class = "wb-debug-bp-badge wb-debug-bp-badge-hit",
                    Children = [new Text("hit")],
                };
                hitBadge.Attributes["data-slot"] = "debug-breakpoint-badge-hit";
                hitBadge.Attributes["title"] = owner.L("debug.hitCount", bp.HitCondition);
                rowChildren.Add(hitBadge);
            }
            if (!string.IsNullOrWhiteSpace(bp.LogMessage))
            {
                var logBadge = new Div
                {
                    Class = "wb-debug-bp-badge wb-debug-bp-badge-log",
                    Children = [new Text("log")],
                };
                logBadge.Attributes["data-slot"] = "debug-breakpoint-badge-log";
                logBadge.Attributes["title"] = owner.L("debug.logpoint", bp.LogMessage);
                rowChildren.Add(logBadge);
            }

            var editBtn = DebugMiniButton(
                owner.L("debug.editBp", fileName, displayLine),
                ArcIcons.Pencil,
                () => owner.BeginEditBreakpointOnUi(capturedBp),
                "debug-breakpoint-edit",
                disabled: false);
            rowChildren.Add(editBtn);

            var removeBtn = DebugMiniButton(
                owner.L("debug.removeBp", fileName, displayLine),
                ArcIcons.X,
                () => owner.TriggerRemoveBreakpointFromUi(capturedPath, capturedLine),
                "debug-breakpoint-remove",
                disabled: false);
            rowChildren.Add(removeBtn);

            var row = new Div
            {
                Key = $"bp:{bp.Id}",
                Style = "display:flex;flex-direction:row;align-items:center;height:22px;padding:0 8px 0 14px;gap:4px;min-width:0;",
                Children = rowChildren,
            };
            row.Attributes["data-slot"] = "debug-breakpoint-row";
            row.Attributes["data-line"] = displayLine.ToString(CultureInfo.InvariantCulture);
            row.Attributes["data-enabled"] = bp.Enabled ? "true" : "false";
            body.Add(row);

            if (isEditing)
            {
                var condInput = new AwA.Arc.Input
                {
                    Size = ControlSize.Small,
                    Value = editCond,
                    Placeholder = owner.L("debug.conditionPlaceholder"),
                    ValueChanged = owner.SetDebugEditBpConditionOnUi,
                    OnSubmit = _ => owner.CommitEditBreakpointOnUi(capturedPath, capturedLine),
                    Rest = new AttributeDictionary { ["data-slot"] = "debug-bp-input-condition" },
                };
                var hitInput = new AwA.Arc.Input
                {
                    Size = ControlSize.Small,
                    Value = editHit,
                    Placeholder = owner.L("debug.hitPlaceholder"),
                    ValueChanged = owner.SetDebugEditBpHitConditionOnUi,
                    OnSubmit = _ => owner.CommitEditBreakpointOnUi(capturedPath, capturedLine),
                    Rest = new AttributeDictionary { ["data-slot"] = "debug-bp-input-hit" },
                };
                var logInput = new AwA.Arc.Input
                {
                    Size = ControlSize.Small,
                    Value = editLog,
                    Placeholder = owner.L("debug.logPlaceholder"),
                    ValueChanged = owner.SetDebugEditBpLogMessageOnUi,
                    OnSubmit = _ => owner.CommitEditBreakpointOnUi(capturedPath, capturedLine),
                    Rest = new AttributeDictionary { ["data-slot"] = "debug-bp-input-log" },
                };
                var saveBtn = CreateActionButton(
                    owner.L("debug.saveBpCondition"),
                    "wb-ext-btn wb-ext-btn-primary",
                    () => owner.CommitEditBreakpointOnUi(capturedPath, capturedLine),
                    disabled: false,
                    new Text(owner.L("debug.save")));
                saveBtn.Attributes["data-slot"] = "debug-breakpoint-editor-save";
                var cancelBtn = CreateActionButton(
                    owner.L("debug.cancelEdit"),
                    "wb-ext-btn",
                    owner.CancelEditBreakpointOnUi,
                    disabled: false,
                    new Text(owner.L("debug.cancel")));
                cancelBtn.Attributes["data-slot"] = "debug-breakpoint-editor-cancel";

                var editorBox = new Div
                {
                    Key = $"bp-edit:{bp.Id}",
                    Class = "wb-debug-bp-editor",
                    OnKeyDownCapture = e =>
                    {
                        if (e.PhysicalKey == PhysicalKey.Escape)
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            owner.CancelEditBreakpointOnUi();
                        }
                    },
                    Children =
                    [
                        condInput,
                        hitInput,
                        logInput,
                        new Div
                        {
                            Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:4px;margin-top:2px;",
                            Children = [cancelBtn, saveBtn],
                        },
                    ],
                };
                editorBox.Attributes["data-slot"] = "debug-breakpoint-editor";
                body.Add(editorBox);
            }
        }
    }

    private static Node BuildFeedbackBanner(Workbench owner, string message, Action? onDismiss)
    {
        _ = owner.WorkspaceTrustRevisionState.Value;
        bool isInstallingNetCoreDbg = owner.IsInstallingNetCoreDbgState.Value;
        var installProgress = owner.NetCoreDbgInstallProgressState.Value;

        var topChildren = new NodeList
        {
            Workbench.Glyph(ArcIcons.CircleAlert, 13),
            new Text(message) { Style = "flex:1;min-width:0;" },
        };
        if (onDismiss is not null)
        {
            topChildren.Add(DebugMiniButton(owner.L("debug.closeNotice"), ArcIcons.X, onDismiss, "debug-feedback-dismiss", disabled: false));
        }

        var bannerChildren = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:flex-start;gap:6px;min-width:0;",
                Children = topChildren,
            },
        };

        if (isInstallingNetCoreDbg && !string.IsNullOrWhiteSpace(installProgress))
        {
            var progressText = new Text(installProgress!)
            {
                Style = "font-size:11px;color:var(--wb-link);line-height:1.35;white-space:normal;",
            };
            progressText.Attributes["data-slot"] = "debug-install-netcoredbg-progress";
            bannerChildren.Add(progressText);
        }

        if (!owner.IsWorkspaceTrusted && !string.IsNullOrWhiteSpace(owner.GetCurrentWorkspaceTrustRoot()))
        {
            var trustBtn = CreateActionButton(
                owner.L("debug.trustToDebug"),
                "wb-ext-btn wb-ext-btn-primary",
                () => owner.OpenWorkspaceTrustPromptOnUi(
                    actionReason: owner.L("debug.trustReason"),
                    onTrustedAction: owner.TriggerStartDebuggingFromUi),
                disabled: false,
                Workbench.Glyph(ArcIcons.ShieldCheck, 12),
                new Text(owner.L("debug.trustWorkspace")));
            trustBtn.Style = "height:22px;padding:0 8px;gap:5px;align-self:flex-start;";
            trustBtn.Attributes["data-slot"] = "debug-trust-workspace-btn";
            bannerChildren.Add(trustBtn);
        }
        else if (owner.IsWorkspaceTrusted)
        {
            if (message.Contains(owner.L("debug.noConfigFound"), StringComparison.Ordinal))
            {
                var createBtn = CreateActionButton(
                    owner.L("debug.oneClickLaunch"),
                    "wb-ext-btn wb-ext-btn-primary",
                    owner.TriggerCreateOrAddLaunchConfigFromUi,
                    disabled: false,
                    Workbench.Glyph(ArcIcons.FilePlus, 12),
                    new Text(owner.L("debug.oneClickLaunchShort")));
                createBtn.Style = "height:22px;padding:0 8px;gap:5px;align-self:flex-start;";
                createBtn.Attributes["data-slot"] = "debug-banner-create-launch-btn";
                bannerChildren.Add(createBtn);
            }
            else if (message.Contains("netcoredbg", StringComparison.OrdinalIgnoreCase))
            {
                var actionButtons = new NodeList();
                var installBtn = CreateActionButton(
                    isInstallingNetCoreDbg
                        ? owner.L("debug.installingNetcoredbg")
                        : owner.L("debug.installNetcoredbgHint"),
                    "wb-ext-btn wb-ext-btn-primary",
                    () => owner.TriggerInstallNetCoreDbgFromUi(autoStartDebugAfterInstall: true),
                    disabled: isInstallingNetCoreDbg,
                    Workbench.Glyph(isInstallingNetCoreDbg ? ArcIcons.LoaderCircle : ArcIcons.Download, 12, spin: isInstallingNetCoreDbg),
                    new Text(isInstallingNetCoreDbg ? owner.L("debug.installingNetcoredbg") : owner.L("debug.installNetcoredbg")));
                installBtn.Style = isInstallingNetCoreDbg
                    ? "height:22px;padding:0 8px;gap:5px;opacity:0.7;cursor:default;"
                    : "height:22px;padding:0 8px;gap:5px;";
                installBtn.Attributes["data-slot"] = "debug-install-netcoredbg-btn";
                actionButtons.Add(installBtn);

                if (owner.HasWorkspaceLaunchJsonFile)
                {
                    var openLaunchBtn = CreateActionButton(
                        owner.L("debug.openLaunch"),
                        "wb-ext-btn",
                        owner.TriggerOpenExistingLaunchJsonFromUi,
                        disabled: false,
                        Workbench.Glyph(ArcIcons.FileCode, 12),
                        new Text(owner.L("debug.openLaunchShort")));
                    openLaunchBtn.Style = "height:22px;padding:0 8px;gap:5px;";
                    openLaunchBtn.Attributes["data-slot"] = "debug-banner-open-launch-btn";
                    actionButtons.Add(openLaunchBtn);
                }

                bannerChildren.Add(new Div
                {
                    Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;gap:6px;",
                    Children = actionButtons,
                });
            }
            else if ((message.Contains("debuggerPath", StringComparison.OrdinalIgnoreCase) ||
                      message.Contains("launch.json", StringComparison.OrdinalIgnoreCase)) &&
                     owner.HasWorkspaceLaunchJsonFile)
            {
                var openLaunchBtn = CreateActionButton(
                    owner.L("debug.openLaunch"),
                    "wb-ext-btn",
                    owner.TriggerOpenExistingLaunchJsonFromUi,
                    disabled: false,
                    Workbench.Glyph(ArcIcons.FileCode, 12),
                    new Text(owner.L("debug.openLaunchShort")));
                openLaunchBtn.Style = "height:22px;padding:0 8px;gap:5px;align-self:flex-start;";
                openLaunchBtn.Attributes["data-slot"] = "debug-banner-open-launch-btn";
                bannerChildren.Add(openLaunchBtn);
            }
        }

        var banner = new Div
        {
            Style = "display:flex;flex-direction:column;gap:6px;margin:0 10px 6px;padding:6px 8px;border-radius:3px;background:var(--wb-danger-bg);border:1px solid var(--wb-danger-border);color:var(--wb-danger-fg);font-size:11px;line-height:1.35;",
            Children = bannerChildren,
        };
        banner.Attributes["data-slot"] = "debug-feedback";
        return banner;
    }

    private static Node BuildGroupHeader(
        string slot,
        string title,
        int? count,
        bool expanded,
        string badgeClass,
        string badgeSlot,
        Action onToggle,
        params Node[] trailingActions)
    {
        var chevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(expanded, 14, ArcThemeManager.MotionLevel),
        };
        var toggleChildren = new NodeList
        {
            chevron,
            new Text(title) { Class = "wb-truncate", Style = "font-size:11px;font-weight:600;color:var(--wb-text);" },
        };

        if (count.HasValue)
        {
            var badge = new Div
            {
                Class = badgeClass,
                Children = [new Text(count.Value.ToString(CultureInfo.InvariantCulture))],
            };
            badge.Attributes["data-slot"] = badgeSlot;
            toggleChildren.Add(badge);
        }

        var toggleBtn = Workbench.ActionButton(
            title,
            "wb-scm-group-toggle",
            onToggle,
            [.. toggleChildren]);
        toggleBtn.Style = "flex:1;min-width:0;height:22px;padding:0 4px 0 6px;gap:4px;";
        toggleBtn.Attributes["aria-expanded"] = expanded ? "true" : "false";

        var children = new NodeList { toggleBtn };
        for (int i = 0; i < trailingActions.Length; i++)
            children.Add(trailingActions[i]);

        var header = new Div
        {
            Class = "wb-scm-group-header",
            Style = "display:flex;flex-direction:row;align-items:center;height:24px;padding-right:6px;margin-top:4px;border-top:1px solid var(--wb-border);min-width:0;",
            Children = children,
        };
        header.Attributes["data-slot"] = slot;
        header.Attributes["data-expanded"] = expanded ? "true" : "false";
        return header;
    }

    private static Node DebugTool(string label, SvgDocument icon, Action click, string slot, bool disabled)
    {
        var btn = CreateActionButton(label, "wb-tool", click, disabled, Workbench.Glyph(icon));
        if (disabled)
            btn.Style = "opacity:0.45;cursor:default;";
        btn.Attributes["data-slot"] = slot;
        return new Tooltip
        {
            Key = slot,
            Content = label,
            Side = Side.Bottom,
            Children = [btn],
        };
    }

    private static Node ToolbarButton(
        string label,
        SvgDocument icon,
        string iconColor,
        Action click,
        string slot,
        bool disabled)
    {
        var glyph = Workbench.Glyph(icon, 14);
        glyph.Style = $"width:14px;height:14px;flex-shrink:0;pointer-events:none;color:{(disabled ? "var(--wb-disabled)" : iconColor)};";

        var btn = CreateActionButton(label, "wb-tool", click, disabled, glyph);
        btn.Style = disabled
            ? "width:24px;height:22px;opacity:0.4;cursor:default;"
            : "width:24px;height:22px;";
        btn.Attributes["data-slot"] = slot;
        return new Tooltip
        {
            Key = slot,
            Content = label,
            Side = Side.Bottom,
            Children = [btn],
        };
    }

    private static Button DebugMiniButton(string label, SvgDocument icon, Action click, string slot, bool disabled)
    {
        var btn = CreateActionButton(label, "wb-tool", click, disabled, Workbench.Glyph(icon, 13));
        btn.Style = disabled
            ? "width:20px;height:20px;opacity:0.45;cursor:default;"
            : "width:20px;height:20px;";
        btn.Attributes["data-slot"] = slot;
        return btn;
    }

    private static Button CreateActionButton(string label, string cls, Action onClick, bool disabled, params Node[] children)
    {
        var button = new Button
        {
            Class = "wb-button " + cls,
            Disabled = disabled,
            OnClick = _ =>
            {
                if (!disabled)
                    onClick();
            },
            Children = [.. children],
        };
        button.Attributes["type"] = "button";
        button.Attributes["title"] = label;
        button.Attributes["aria-label"] = label;
        if (disabled)
            button.Attributes["aria-disabled"] = "true";
        return button;
    }
}
