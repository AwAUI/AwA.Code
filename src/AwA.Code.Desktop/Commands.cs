using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop.Commanding;
using AwA.Code.Desktop.LanguageFeatures;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using CoreCommandDescriptor = AwA.Code.Core.Commands.CommandDescriptor;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private readonly State<bool> palette = new(false);
    private readonly State<string?> pendingChordHint = new((string?)null);
    private readonly State<long> keybindingsRevision = new(0);
    private ContextKeySnapshot? palettePreOpenContext;
    private readonly Lock commandServiceGate = new();
    private WorkbenchCommandService? commandService;
    private long nextInputDispatchSeq;
    private WorkspaceHoverResult? lastHoverResult;

    /// <summary>Most recent hover result returned by <see cref="ShowHoverAsync"/>.</summary>
    public WorkspaceHoverResult? LastHoverResult => Volatile.Read(ref lastHoverResult);

    public sealed record CommandDescriptor(
        string Id,
        string Label,
        string Owner,
        Action Run,
        PhysicalKey? Key = null);

    public string? PendingChordHint => pendingChordHint.Peek();

    internal long ExtensionTrustRevision => extensions.TrustRevision;

    internal WorkbenchCommandService CommandService
    {
        get
        {
            var existing = Volatile.Read(ref commandService);
            if (existing is not null)
                return existing;

            lock (commandServiceGate)
            {
                if (commandService is not null)
                    return commandService;

                var created = new WorkbenchCommandService(this);
                WindowScope.RegisterCleanup(() =>
                {
                    if (uiDispatcher.CheckAccess())
                        CloseEditorContextMenu(restoreFocus: false);
                    DisposePeekPreviewDocumentsOnTeardown();
                    created.Dispose();
                }, "command_service");
                Volatile.Write(ref commandService, created);
                return created;
            }
        }
    }

    public IReadOnlyList<CommandExecutionTrace> GetCommandExecutionTraces() =>
        CommandService.GetRecentTraces();

    // The display locale is fixed for the process and built-in command IDs are a closed set, so resolve each
    // title once. The palette filters on every keystroke and would otherwise allocate two keys per command.
    private readonly ConcurrentDictionary<string, (string? Title, string? English)> builtinCommandTitles = new(StringComparer.Ordinal);

    private (string? Title, string? English) GetBuiltinCommandTitles(string id) =>
        builtinCommandTitles.GetOrAdd(id, static (id, localizer) =>
        {
            string key = "command." + id;
            return (localizer.Get(key), localizer.GetEnglish(key));
        }, Localizer);

    private string GetCommandDisplayTitle(CoreCommandDescriptor command) => command.Owner.Source == CommandSourceKind.Builtin
        ? GetBuiltinCommandTitles(command.Id).Title ?? command.QualifiedTitle
        : command.QualifiedTitle;

    public IReadOnlyList<CommandDescriptor> GetRegisteredCommands()
    {
        var svc = CommandService;
        svc.SyncContributions();
        var ctx = svc.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false);
        var capturedTarget = CaptureTabTarget(current.Peek());
        var list = new List<CommandDescriptor>();

        foreach (var desc in svc.Commands.Snapshot())
        {
            if (desc.Owner.Source == CommandSourceKind.Builtin)
            {
                if (desc.Id is "workbench.action.showCommands" or "undo" or "default:undo" or "redo" or "default:redo")
                    continue;
                if (!svc.Commands.EvaluateEnablement(desc.Id, ctx).IsMatch)
                    continue;
            }

            if (!svc.Menus.IsVisibleInCommandPalette(desc.Id, ctx, out _))
                continue;

            var capturedId = desc.Id;
            var capturedOwner = desc.Owner;
            list.Add(new CommandDescriptor(
                Id: capturedId,
                Label: GetCommandDisplayTitle(desc),
                Owner: capturedOwner.OwnerId,
                Run: () => DispatchUiCommand(
                    capturedId,
                    CommandOrigin.Palette,
                    capturedTarget,
                    arguments: null,
                    expectedOwnerId: capturedOwner.OwnerId,
                    expectedOwnerGeneration: capturedOwner.Generation)));
        }

        return list;
    }

    /// <summary>
    /// Unified typed workbench command dispatch entry routing built-in and extension commands
    /// through <see cref="WindowCommandPlatform"/> with full enablement, authorization, target,
    /// and workspace-epoch verification.
    /// </summary>
    public ValueTask<CommandResult> DispatchCommandAsync(
        string commandId,
        CommandOrigin origin = CommandOrigin.Api,
        CommandTarget? target = null,
        IReadOnlyList<object?>? args = null,
        string? expectedOwnerId = null,
        long? expectedOwnerGeneration = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        return CommandService.ExecuteAsync(
            commandId,
            origin,
            target: target,
            arguments: args,
            expectedOwnerId: expectedOwnerId,
            expectedOwnerGeneration: expectedOwnerGeneration,
            cancellation: cancellation);
    }

    /// <summary>
    /// General workbench command dispatch entry accepting arbitrary arguments without sample-specific logic.
    /// Built-in commands and trusted extension commands both execute through the unified window command platform.
    /// </summary>
    public async Task<object?> ExecuteCommandAsync(
        string commandId,
        object?[]? args = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        var result = await DispatchCommandAsync(
            commandId,
            CommandOrigin.Api,
            target: null,
            args: args,
            cancellation: cancellation).ConfigureAwait(false);

        if (result.Succeeded)
            return result.Value;

        if (result.Status == CommandResultStatus.Cancelled)
            throw new OperationCanceledException(result.Message ?? L("cmds.cancelled", commandId));

        if (result.Exception is not null)
            throw result.Exception;

        throw new InvalidOperationException(result.Message ?? L("cmds.failed", commandId, result.Status));
    }

    internal async Task<(bool Handled, bool LayoutChanged, bool ContentChanged, string? Reason)> ExecuteExtensionWorkbenchCommandViaPlatformAsync(
        string command,
        IReadOnlyList<JsonElement> arguments,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(command))
            return (false, false, false, "Empty workbench command.");

        if (command.EndsWith(".focus", StringComparison.Ordinal) &&
            await InvokeOnUiAsync(() => FocusExtensionViewOnUi(command[..^6]), cancellation).ConfigureAwait(false))
            return (true, true, false, null);

        if (command is "undo" or "default:undo" or "redo" or "default:redo")
        {
            var (handled, changed, reason) = await InvokeOnUiAsync(() =>
            {
                var tab = current.Peek();
                if (tab is null || comparison.Peek() is not null || tab.Session.IsDisposed)
                    return (true, false, (string?)null);
                if (IsTabReadOnlyOnUi(tab))
                    return (false, false, "Target editor is read-only.");

                bool didUndo = command is "undo" or "default:undo";
                bool ok = tab.View is { } editor
                    ? (didUndo ? editor.Undo() : editor.Redo())
                    : (didUndo ? tab.Session.Buffer.Undo() : tab.Session.Buffer.Redo());
                return (true, ok, (string?)null);
            }, cancellation).ConfigureAwait(false);

            return (handled, false, changed, reason);
        }

        if (string.Equals(command, "vscode.open", StringComparison.Ordinal))
        {
            var convertedArgs = arguments.Count > 0
                ? arguments.Select(static a => (object?)a).ToArray()
                : null;
            var opened = await ExecuteVsCodeOpenCommandAsync(convertedArgs, cancellation).ConfigureAwait(false);
            return (opened, opened, false, opened ? null : "Could not open target URI via vscode.open.");
        }

        if (command is "workbench.action.openSettings" or "workbench.action.openSettings2")
        {
            string? initialQuery = null;
            if (arguments.Count > 0 && arguments[0].ValueKind == JsonValueKind.String)
                initialQuery = arguments[0].GetString();

            await InvokeOnUiAsync(() =>
            {
                if (initialQuery is not null)
                    OpenSettingsModalOnUi(initialQuery: initialQuery);
                else
                    OpenSettingsOnUi();
                return true;
            }, cancellation).ConfigureAwait(false);
            return (true, true, false, null);
        }

        if (command is "git.undoCommit")
        {
            string? targetRepoRoot = null;
            if (arguments.Count > 0)
            {
                var arg0 = arguments[0];
                if (arg0.ValueKind == JsonValueKind.String)
                    targetRepoRoot = TryParseFilePathFromCommandArg(arg0.GetString());
                else if (arg0.ValueKind == JsonValueKind.Object)
                {
                    if (arg0.TryGetProperty("fsPath", out var fp) && fp.ValueKind == JsonValueKind.String)
                        targetRepoRoot = fp.GetString();
                    else if (arg0.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
                        targetRepoRoot = p.GetString();
                }
            }

            if (!string.IsNullOrWhiteSpace(targetRepoRoot))
            {
                var undoRes = await UndoLastGitCommitForRepositoryAsync(targetRepoRoot, cancellation).ConfigureAwait(false);
                return (true, false, undoRes.Succeeded, undoRes.ErrorMessage);
            }

            var activeUndoRes = await UndoLastGitCommitAsync(cancellation).ConfigureAwait(false);
            return (true, false, activeUndoRes.Succeeded, activeUndoRes.ErrorMessage);
        }

        if (command is "workbench.action.focusFirstEditorGroup"
            or "workbench.action.focusSecondEditorGroup"
            or "workbench.action.closeActiveEditor"
            or "workbench.action.splitEditorRight"
            or "workbench.action.splitEditorDown"
            or "workbench.view.scm"
            or "git.refresh"
            or "git.stageAll"
            or "git.unstageAll"
            or "git.commit"
            or "git.push"
            or "git.pull"
            or "git.fetch")
        {
            var convertedArgs = arguments.Count > 0
                ? arguments.Select(static a => (object?)a).ToArray()
                : null;
            var result = await DispatchCommandAsync(
                command,
                CommandOrigin.Extension,
                target: null,
                args: convertedArgs,
                cancellation: cancellation).ConfigureAwait(false);

            if (result.Succeeded)
                return (true, true, false, null);
            if (result.Status == CommandResultStatus.Disabled)
                return (true, false, false, null);
            return (false, false, false, result.Message ?? $"Unsupported workbench command '{command}'.");
        }

        return await InvokeOnUiAsync(
            () => TryExecuteExtensionWorkbenchCommandOnUi(command, arguments),
            cancellation).ConfigureAwait(false);
    }

    internal ExtensionHostStatusSnapshot GetCurrentHostStatusSnapshot() => extensions.GetStatusSnapshot();

    internal bool IsExtensionDescriptorTrusted(InstalledExtensionDescriptor ext) => extensions.IsTrusted(ext);

    internal IReadOnlyList<ExtensionCommandContribution> GetTrustedAvailableCommands(ExtensionCatalogSnapshot snapshot) =>
        extensions.GetTrustedAvailableCommands(snapshot);

    internal IReadOnlyList<ExtensionKeybindingContribution> GetTrustedAvailableKeybindings(ExtensionCatalogSnapshot snapshot) =>
        extensions.GetTrustedAvailableKeybindings(snapshot);

    internal IReadOnlyList<ExtensionMenuContribution> GetTrustedAvailableMenus(ExtensionCatalogSnapshot snapshot) =>
        extensions.GetTrustedAvailableMenus(snapshot);

    internal IReadOnlyList<ExtensionSubmenuContribution> GetTrustedAvailableSubmenus(ExtensionCatalogSnapshot snapshot) =>
        extensions.GetTrustedAvailableSubmenus(snapshot);

    internal ExtensionCommandValidationStatus ValidateExtensionCommandForExecution(
        string commandId,
        ExtensionCommandBinding? binding,
        out string? failureMessage) =>
        extensions.ValidateExtensionCommand(commandId, binding, out _, out failureMessage);

    internal Task<ExtensionCommandResult> ExecuteBoundExtensionCommandAsync(
        string commandId,
        object?[]? args,
        ExtensionCommandBinding binding,
        CancellationToken cancellation) =>
        extensions.ExecuteExtensionCommandAsync(commandId, args, binding, cancellation);

    internal void UpdatePendingChordHint(string? hint)
    {
        if (uiDispatcher.CheckAccess())
            pendingChordHint.Value = hint;
        else
            Post(() => pendingChordHint.Value = hint);
    }

    internal void BumpKeybindingsUiRevisionOnUi()
    {
        if (uiDispatcher.CheckAccess())
            keybindingsUiRevision.Value = keybindingsUiRevision.Peek() + 1;
        else
            Post(() => keybindingsUiRevision.Value = keybindingsUiRevision.Peek() + 1);
    }

    private void DispatchUiCommand(
        string commandId,
        CommandOrigin origin,
        CommandTarget? target = null,
        IReadOnlyList<object?>? arguments = null,
        string? expectedOwnerId = null,
        long? expectedOwnerGeneration = null,
        IContextKeyLookup? contextOverride = null,
        string? dispatchId = null)
    {
        var svc = CommandService;
        svc.SyncContributions();
        var effectiveContext = contextOverride ?? svc.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false);

        var valueTask = svc.ExecuteAsync(
            commandId,
            origin,
            target: target,
            arguments: arguments,
            expectedOwnerId: expectedOwnerId,
            expectedOwnerGeneration: expectedOwnerGeneration,
            contextOverride: effectiveContext,
            dispatchId: dispatchId);

        if (valueTask.IsCompleted)
        {
            HandleUiCommandResult(valueTask.Result);
            return;
        }

        var task = valueTask.AsTask();
        Tasks.Track(
            DiagnosticCategories.Commands,
            $"command.ui.{origin.ToString().ToLowerInvariant()}",
            ObserveCommandCompletionAsync(task),
            WorkspaceEpoch);
    }

    private async Task ObserveCommandCompletionAsync(Task<CommandResult> task)
    {
        try
        {
            var result = await task.ConfigureAwait(false);
            Post(() => HandleUiCommandResult(result));
        }
        catch (OperationCanceledException)
        {
            // Cancelled commands never raise an error banner.
        }
        catch (Exception ex)
        {
            Post(() => error.Value = ex.Message);
        }
    }

    private void HandleUiCommandResult(CommandResult result)
    {
        if (result.Succeeded || result.Status == CommandResultStatus.Cancelled)
            return;

        if (result.Status is CommandResultStatus.Stale or CommandResultStatus.Unauthorized or CommandResultStatus.Disabled or CommandResultStatus.Failed)
        {
            if (!string.IsNullOrWhiteSpace(result.Message))
                error.Value = result.Message;
        }
    }

    // ---- Editor context menu & focus hooks ----

    private void HandleEditorPaneContextMenuRequested(EditorPaneContextRequest request)
    {
        if (!WindowScope.IsActive || prompt.Peek() is not null || trustPrompt.Peek() is not null || IsWorkspaceTrustPromptOpenOnUi || IsAnyQuickInputOpenOnUi)
            return;

        if (palette.Peek())
            palette.Value = false;

        request.Tab.View?.HideSuggest();
        request.Tab.View?.HideHover();
        current.Peek()?.View?.HideSuggest();
        current.Peek()?.View?.HideHover();
        OpenEditorContextMenuOnUi(request.Tab, request.Position);
    }

    private void HandleEditorPaneFocusChanged(EditorTab tab, bool focused)
    {
        if (!focused)
            TriggerAutoSaveForFocusChangeOnUi(tab);
        CommandService.NotifyFocusChanged();
    }

    private void OpenEditorContextMenuOnUi(EditorTab targetTab, Point anchor)
    {
        if (targetTab.Session.IsDisposed || comparison.Peek()?.Tab == targetTab)
            return;

        CloseManageMenuOnUi();
        CloseExplorerOrTabContextMenuOnUi();
        ClosePeekViewOnUi(restoreEditorFocus: false);
        targetTab.View?.HideSuggest();
        targetTab.View?.HideHover();
        // Capture live selection state on target view without modifying it.
        targetTab.CaptureViewState();
        var previousFocus = Root?.FocusManager.FocusedElement;
        var capturedTarget = CaptureTabTarget(targetTab);
        if (capturedTarget is null)
            return;

        var svc = CommandService;
        var resolved = svc.ResolveEditorContextMenuOnUi(targetTab, out _);
        if (resolved.IsEmpty)
            return;

        var entries = BuildContextMenuEntries(resolved.Groups, capturedTarget);
        if (entries.Count == 0)
            return;

        activeContextSubmenuId.Value = null;
        contextMenu.Value = new EditorContextMenuSession(
            TargetEditorId: targetTab.EditorId,
            TargetSessionId: targetTab.Session.SessionId,
            TargetUri: targetTab.Session.CanonicalUri,
            Anchor: anchor,
            PreviousFocus: previousFocus,
            Entries: entries);
    }

    private List<EditorContextMenuEntry> BuildContextMenuEntries(
        IReadOnlyList<ResolvedMenuGroup> resolvedGroups,
        CommandTarget capturedTarget)
    {
        var entries = new List<EditorContextMenuEntry>();
        for (int g = 0; g < resolvedGroups.Count; g++)
        {
            var group = resolvedGroups[g];
            if (group.Items.Count == 0)
                continue;

            if (entries.Count > 0)
                entries.Add(EditorContextMenuEntry.Separator($"sep:{g}:{group.GroupName}"));

            foreach (var item in group.Items)
            {
                if (item.Kind == MenuContributionKind.Submenu)
                {
                    var children = item.SubmenuGroups is { Count: > 0 } subGroups
                        ? BuildContextMenuEntries(subGroups, capturedTarget)
                        : [];
                    entries.Add(new EditorContextMenuEntry(
                        Id: item.Id,
                        Label: item.Label,
                        Group: item.GroupName,
                        IsSubmenu: true,
                        IsDisabled: !item.IsEnabled || children.Count == 0,
                        DisabledReason: item.DisabledReason,
                        Children: children));
                }
                else
                {
                    var cmdId = item.Id;
                    var ownerId = item.CommandOwner?.OwnerId;
                    var ownerGen = item.CommandOwner?.Generation;
                    var isEnabled = item.IsEnabled;
                    entries.Add(new EditorContextMenuEntry(
                        Id: cmdId,
                        Label: item.Label,
                        Group: item.GroupName,
                        IsSubmenu: false,
                        IsDisabled: !isEnabled,
                        DisabledReason: item.DisabledReason,
                        ShortcutText: item.KeybindingLabel,
                        Invoke: isEnabled
                            ? () => DispatchUiCommand(
                                cmdId,
                                CommandOrigin.ContextMenu,
                                capturedTarget,
                                arguments: null,
                                expectedOwnerId: ownerId,
                                expectedOwnerGeneration: ownerGen)
                            : null));
                }
            }
        }
        return entries;
    }

    // ---- Real keyboard capture & KeybindingPlatform dispatch ----

    private void KeyDown(KeyEvent e)
    {
        if (e.DefaultPrevented)
            return;

        if (IsAnyQuickInputOpenOnUi || IsFocusedInsideQuickInputOnUi())
        {
            if (CommandService.Keybindings.ClearPendingChord(ChordClearReason.FocusChanged))
                pendingChordHint.Value = null;
            return;
        }

        if (IsTopMenuOpenOnUi)
        {
            if (HandleTopMenuKeyDownOnUi(e))
                return;
        }

        if (ActiveTerminalContextMenu is not null)
        {
            if (e.PhysicalKey == PhysicalKey.Escape)
            {
                e.PreventDefault();
                e.StopPropagation();
                CloseTerminalContextMenuOnUi();
                return;
            }
        }

        if (manageMenuOpen.Peek())
        {
            if (e.PhysicalKey == PhysicalKey.Escape)
            {
                e.PreventDefault();
                e.StopPropagation();
                if (manageMenuActiveSubmenu.Peek() is not null)
                    SetManageMenuActiveSubmenuOnUi(null);
                else
                    CloseManageMenuOnUi();
            }
            return;
        }

        if (IsExplorerOrTabContextMenuOpen)
        {
            if (e.PhysicalKey == PhysicalKey.Escape)
            {
                e.PreventDefault();
                e.StopPropagation();
                CloseExplorerOrTabContextMenuOnUi();
            }
            return;
        }

        if (SettingsModalOpenState.Peek())
        {
            if (e.PhysicalKey == PhysicalKey.Escape)
            {
                e.PreventDefault();
                e.StopPropagation();
                if (SettingsFilterMenuOpenState.Peek())
                    CloseSettingsFilterMenuOnUi();
                else
                    CloseSettingsModalOnUi();
            }
            return;
        }

        if (KeybindingsEditorTabOpenState.Peek() && KeybindingsEditingCommandIdState.Peek() is not null)
        {
            if (CommandService.Keybindings.ClearPendingChord(ChordClearReason.FocusChanged))
                pendingChordHint.Value = null;
            return;
        }

        if (IsWorkspaceTrustPromptOpenOnUi)
        {
            if (e.PhysicalKey == PhysicalKey.Escape)
            {
                e.PreventDefault();
                e.StopPropagation();
                DismissWorkspaceTrustPromptOnUi();
            }
            return;
        }

        if (IsVsCodeImportDialogOpenOnUi)
        {
            if (e.PhysicalKey == PhysicalKey.Escape)
            {
                e.PreventDefault();
                e.StopPropagation();
                CloseVsCodeImportDialogOnUi();
            }
            return;
        }

        if (IsGutterBreakpointEditorOpen)
        {
            if (e.PhysicalKey == PhysicalKey.Escape)
            {
                e.PreventDefault();
                e.StopPropagation();
                CloseGutterBreakpointEditorOnUi(restoreEditorFocus: true);
                return;
            }
            if (CommandService.Keybindings.ClearPendingChord(ChordClearReason.FocusChanged))
                pendingChordHint.Value = null;
            return;
        }

        if (IsGitGutterPeekOpen && e.PhysicalKey == PhysicalKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            CloseGitGutterPeekOnUi(restoreEditorFocus: true);
            return;
        }

        if (notificationDrawerOpen.Peek() && e.PhysicalKey == PhysicalKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            CloseNotificationDrawerOnUi();
            return;
        }

        if (prompt.Peek() is not null ||
            trustPrompt.Peek() is not null ||
            IsWorkspaceTrustPromptOpenOnUi ||
            palette.Peek() ||
            contextMenu.Peek() is not null)
        {
            return;
        }

        if (IsPeekViewOpenOnUi)
        {
            switch (e.PhysicalKey)
            {
                case PhysicalKey.Escape:
                    e.PreventDefault();
                    e.StopPropagation();
                    ClosePeekViewOnUi(restoreEditorFocus: true);
                    return;
                case PhysicalKey.ArrowDown:
                    e.PreventDefault();
                    e.StopPropagation();
                    StepPeekItemOnUi(+1);
                    return;
                case PhysicalKey.ArrowUp:
                    e.PreventDefault();
                    e.StopPropagation();
                    StepPeekItemOnUi(-1);
                    return;
                case PhysicalKey.F4:
                    e.PreventDefault();
                    e.StopPropagation();
                    StepPeekItemOnUi((e.Modifiers & KeyModifiers.Shift) != 0 ? -1 : +1);
                    return;
                case PhysicalKey.Enter:
                    e.PreventDefault();
                    e.StopPropagation();
                    TriggerConfirmPeekSelectionFromUi();
                    return;
            }
        }

        if (DesktopKeyMapper.IsImeOrDeadKey(e) || IsImeComposingOnUi())
        {
            CommandService.Keybindings.ClearPendingChord(ChordClearReason.ImeStarted);
            pendingChordHint.Value = null;
            return;
        }

        // When the editor suggest widget is open with real editor focus, let CodeEditor's SuggestController
        // consume navigation, acceptance, and dismissal keys directly without workbench/user keybindings stealing them.
        var focusedSuggestTab = current.Peek();
        if (focusedSuggestTab is not null &&
            HasRealEditorTextFocusOnUi(focusedSuggestTab) &&
            focusedSuggestTab.View?.IsSuggestOpen == true &&
            e.PhysicalKey is PhysicalKey.Enter or PhysicalKey.Tab or PhysicalKey.ArrowUp or PhysicalKey.ArrowDown or PhysicalKey.Escape)
        {
            if (CommandService.Keybindings.ClearPendingChord(ChordClearReason.FocusChanged))
                pendingChordHint.Value = null;
            return;
        }

        if (focusedSuggestTab is not null &&
            !e.IsRepeat &&
            (e.PhysicalKey == PhysicalKey.Tab || string.Equals(e.Key, KeyValues.Tab, StringComparison.Ordinal)) &&
            e.Modifiers == KeyModifiers.None &&
            HasRealEditorTextFocusOnUi(focusedSuggestTab) &&
            focusedSuggestTab.View?.IsSuggestOpen != true &&
            focusedSuggestTab.View?.IsInSnippetMode != true &&
            CommandService.Keybindings.CurrentPendingChord is null &&
            TryExpandEmmetAtActiveEditorOnUi(fromTabKey: true))
        {
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        if (IsExplorerFilterOpen &&
            e.PhysicalKey == PhysicalKey.Escape &&
            !IsQuickOpenOpenOnUi &&
            CommandService.Keybindings.CurrentPendingChord is null &&
            !(focusedSuggestTab is not null && HasRealEditorTextFocusOnUi(focusedSuggestTab)))
        {
            e.PreventDefault();
            e.StopPropagation();
            ClearExplorerFilterOnUi();
            return;
        }

        if (IsZenModeActive &&
            e.PhysicalKey == PhysicalKey.Escape &&
            !IsQuickOpenOpenOnUi &&
            CommandService.Keybindings.CurrentPendingChord is null &&
            !(focusedSuggestTab is not null &&
              HasRealEditorTextFocusOnUi(focusedSuggestTab) &&
              focusedSuggestTab.View?.IsSuggestOpen == true))
        {
            e.PreventDefault();
            e.StopPropagation();
            ExitZenModeOnUi();
            return;
        }

        // Keyboard context-menu trigger (Shift+F10 or ContextMenu key) when editor has real text focus.
        if (!e.IsRepeat && DesktopKeyMapper.IsContextMenuShortcut(e))
        {
            var focusedTab = current.Peek();
            if (focusedTab is not null && HasRealEditorTextFocusOnUi(focusedTab))
            {
                var anchor = new Point(120, 96);
                if (focusedTab.Group.Bounds.Current is { } el)
                {
                    var box = el.GetBoundingClientRect();
                    anchor = new Point(box.X + 48, box.Y + 84);
                }
                OpenEditorContextMenuOnUi(focusedTab, anchor);
                e.PreventDefault();
                e.StopPropagation();
            }
            return;
        }

        if (!DesktopKeyMapper.TryToKeyStroke(e, out var stroke))
            return;

        var svc = CommandService;
        svc.SyncContributions();
        var activeTab = current.Peek();
        bool hasEditorTextFocus = activeTab is not null && HasRealEditorTextFocusOnUi(activeTab);
        var context = svc.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false);

        var dispatchId = $"key:{WindowId.Value}:{Interlocked.Increment(ref nextInputDispatchSeq)}";
        var input = new KeyInputEvent
        {
            Stroke = stroke,
            InputDomain = hasEditorTextFocus ? KeybindingInputDomain.Editor : KeybindingInputDomain.Workbench,
            WindowId = WindowId.Value,
            FocusEpoch = svc.FocusEpoch,
            IsDefaultPrevented = e.DefaultPrevented,
            IsSystemReserved = false,
            IsImeComposing = false,
            IsRepeat = e.IsRepeat,
            DispatchId = dispatchId,
        };

        var resolution = svc.Keybindings.Resolve(input, context);
        pendingChordHint.Value = resolution.Status == KeybindingResolutionStatus.ChordPending
            ? resolution.PendingChord?.DisplayHint
            : null;

        if (!resolution.ShouldConsumeEvent)
            return;

        e.PreventDefault();
        e.StopPropagation();

        if (resolution.Status != KeybindingResolutionStatus.Matched || resolution.MatchedRule is not { } rule)
            return;

        string? expectedOwnerId = null;
        long? expectedOwnerGen = null;
        if (svc.Commands.TryGetDescriptor(rule.CommandId, out var cmdDesc))
        {
            expectedOwnerId = cmdDesc.Owner.OwnerId;
            expectedOwnerGen = cmdDesc.Owner.Generation;
        }

        var capturedTarget = activeTab is not null ? CaptureTabTarget(activeTab) : null;
        DispatchUiCommand(
            rule.CommandId,
            CommandOrigin.Keybinding,
            capturedTarget,
            rule.Arguments,
            expectedOwnerId,
            expectedOwnerGen,
            contextOverride: context,
            dispatchId: dispatchId);
    }

    // ---- Context, focus, read-only, and target helpers ----

    internal Dictionary<string, ContextValue> CollectContextValuesOnUi(EditorTab? explicitTarget, bool forEditorContextMenu)
    {
        var values = new Dictionary<string, ContextValue>(StringComparer.Ordinal)
        {
            [ContextKeyNames.IsMac] = OperatingSystem.IsMacOS(),
            [ContextKeyNames.IsWindows] = OperatingSystem.IsWindows(),
            [ContextKeyNames.IsLinux] = OperatingSystem.IsLinux(),
            [ContextKeyNames.IsWorkspaceTrusted] = configuration?.IsWorkspaceTrusted ?? false,
            [ContextKeyNames.ShellExecutionSupported] = true,
            [ContextKeyNames.InDebugMode] = IsDebugSessionActive,
            [ContextKeyNames.InQuickInput] = IsAnyQuickInputOpenOnUi,
            [ContextKeyNames.InCommandPalette] = palette.Peek(),
            [ContextKeyNames.ModalDialogOpen] = prompt.Peek() is not null || trustPrompt.Peek() is not null || IsWorkspaceTrustPromptOpenOnUi || SettingsModalOpenState.Peek() || IsVsCodeImportDialogOpenOnUi,
            [ContextKeyNames.TerminalFocus] = false,
            ["explorerResourceFocus"] = !forEditorContextMenu && !IsExplorerOrTabContextMenuOpen && GetFocusedExplorerEntryOnUi() is not null,
            ["explorerHasFileClipboard"] = HasExplorerFileClipboard,
            [ContextKeyNames.SideBarVisible] = sidebar.Peek() is not null,
            [ContextKeyNames.ActiveEditorGroupCount] = GroupCount,
            [ContextKeyNames.HasDirtyFiles] = tabs.Peek().DistinctBy(t => t.Session).Any(t => !t.Session.IsDisposed && t.Document.Dirty),
            ["referenceSearchVisible"] = IsPeekViewOpenOnUi,
            ["config.editor.wordWrap"] = wrap.Peek() ? "on" : "off",
            ["config.editor.minimap.enabled"] = minimap.Peek(),
            ["git.enabled"] = CurrentGitEnabled,
            ["git.state"] = "initialized",
        };

        var currentGitStatus = gitStatus.Peek();
        var openRepoCount = gitRepositories.Peek().Count;
        if (openRepoCount == 0 && currentGitStatus.IsRepository)
            openRepoCount = 1;
        values["gitOpenRepositoryCount"] = openRepoCount;
        if (CurrentGitEnabled && openRepoCount > 0)
            values["scmProvider"] = "git";

        if (Volatile.Read(ref commandService) is { } liveCmdService)
            liveCmdService.CopyConfigContextValuesInto(values);

        if (sidebar.Peek() is { } view)
            values[ContextKeyNames.ActiveViewlet] = view.ToString().ToLowerInvariant();

        var target = explicitTarget ?? current.Peek();
        if (target is not null && !target.Session.IsDisposed)
        {
            bool isDiff = comparison.Peek()?.Tab == target;
            bool isReadOnly = IsTabReadOnlyOnUi(target);
            bool hasTextFocus = forEditorContextMenu
                ? !isDiff
                : !isDiff &&
                  !IsAnyQuickInputOpenOnUi &&
                  !palette.Peek() &&
                  !manageMenuOpen.Peek() &&
                  !SettingsModalOpenState.Peek() &&
                  !SettingsEditorTabOpenState.Peek() &&
                  !KeybindingsEditorTabOpenState.Peek() &&
                  prompt.Peek() is null &&
                  trustPrompt.Peek() is null &&
                  !IsWorkspaceTrustPromptOpenOnUi &&
                  !IsVsCodeImportDialogOpenOnUi &&
                  contextMenu.Peek() is null &&
                  HasRealEditorTextFocusOnUi(target);

            values[ContextKeyNames.ActiveEditor] = target.EditorId;
            values[ContextKeyNames.EditorIsOpen] = true;
            values[ContextKeyNames.ActiveEditorIsDiff] = isDiff;
            values[ContextKeyNames.IsInDiffEditor] = isDiff;
            values[ContextKeyNames.ActiveEditorCanSplit] = !isDiff && GroupCount < 8;
            values[ContextKeyNames.ActiveEditorIsDirty] = target.Document.Dirty;
            values[ContextKeyNames.EditorReadonly] = isReadOnly;
            values[ContextKeyNames.EditorFocus] = hasTextFocus;
            values[ContextKeyNames.EditorTextFocus] = hasTextFocus;
            values[ContextKeyNames.SuggestWidgetVisible] = hasTextFocus && target.View?.IsSuggestOpen == true;
            values[ContextKeyNames.EditorHasSelection] = target.HasNonEmptySelection;
            values[ContextKeyNames.EditorHasMultipleSelections] = target.Selections.Count > 1;
            values[ContextKeyNames.EditorLangId] = target.Language;
            values[ContextKeyNames.ResourceLangId] = target.Language;
            values[ContextKeyNames.Resource] = target.Session.CanonicalUri.AbsoluteUri;
            values[ContextKeyNames.ResourceScheme] = target.Session.CanonicalUri.Scheme;

            var docPath = target.Document.Path;
            if (!string.IsNullOrEmpty(docPath))
            {
                values[ContextKeyNames.ResourcePath] = docPath;
                var fileName = Path.GetFileName(docPath);
                if (!string.IsNullOrEmpty(fileName))
                    values[ContextKeyNames.ResourceFilename] = fileName;
                var dirName = Path.GetDirectoryName(docPath);
                if (!string.IsNullOrEmpty(dirName))
                    values[ContextKeyNames.ResourceDirname] = dirName;
                var ext = Path.GetExtension(docPath);
                if (!string.IsNullOrEmpty(ext))
                    values[ContextKeyNames.ResourceExtname] = ext;
            }
        }
        else
        {
            values[ContextKeyNames.EditorIsOpen] = false;
            values[ContextKeyNames.ActiveEditorIsDiff] = false;
            values[ContextKeyNames.IsInDiffEditor] = false;
            values[ContextKeyNames.ActiveEditorCanSplit] = false;
            values[ContextKeyNames.ActiveEditorIsDirty] = false;
            values[ContextKeyNames.EditorReadonly] = false;
            values[ContextKeyNames.EditorFocus] = false;
            values[ContextKeyNames.EditorTextFocus] = false;
            values[ContextKeyNames.SuggestWidgetVisible] = false;
            values[ContextKeyNames.EditorHasSelection] = false;
            values[ContextKeyNames.EditorHasMultipleSelections] = false;
        }

        foreach (var (key, entry) in extensionContext)
            values.TryAdd(key, entry.Value);
        if (target is not null && GetExtensionDiff(target) is { } diff)
        {
            values[ContextKeyNames.ActiveEditorIsDiff] = true;
            values[ContextKeyNames.ResourceScheme] = diff.Modified.Scheme;
            values["isInDiffEditor"] = true;
            values["resource"] = diff.Modified.Uri;
        }
        return values;
    }

    internal bool IsFocusedInsideQuickInputOnUi()
    {
        var currentEl = Root?.FocusManager.FocusedElement;
        while (currentEl is not null)
        {
            var slot = currentEl.GetAttribute("data-slot");
            if (slot is "quickpick-input" or "quickpick-item" or "quickpick-overlay"
                or "quickinput-input" or "quickinput-overlay" or "inputbox-input" or "inputbox-overlay")
            {
                return true;
            }
            if (currentEl.Classes.Contains("wb-quickpick") || currentEl.Classes.Contains("wb-quickinput"))
                return true;
            currentEl = currentEl.Parent;
        }
        return false;
    }

    internal bool HasRealEditorTextFocusOnUi(EditorTab tab)
    {
        if (tab.Session.IsDisposed || comparison.Peek()?.Tab == tab || tab.View is null)
            return false;

        var focused = Root?.FocusManager.FocusedElement;
        if (focused is null || focused is InputElement)
            return false;

        if (!string.Equals(focused.GetAttribute("data-slot"), "arc-code-editor", StringComparison.Ordinal))
            return false;

        return tab.IsFocused;
    }

    internal bool IsImeComposingOnUi()
    {
        var focused = Root?.FocusManager.FocusedElement;
        if (focused is InputElement input && input.IsComposing)
            return true;
        if (focused?.CustomTextInputClient?.Composition is not null)
            return true;
        return false;
    }

    internal bool IsTabReadOnlyOnUi(EditorTab tab)
    {
        if (tab.Session.IsDisposed)
            return true;
        if (tab.IsReadOnly || tab.View?.IsReadOnly == true || comparison.Peek()?.Tab == tab)
            return true;
        return IsFileReadOnlyOnDisk(tab.Document.Path);
    }

    internal bool IsSessionReadOnlyOnUi(EditorSession session)
    {
        if (session.IsDisposed || session.Buffer.IsReadOnly)
            return true;
        if (IsFileReadOnlyOnDisk(session.Document.Path))
            return true;
        foreach (var tab in tabs.Peek())
        {
            if (ReferenceEquals(tab.Session, session) &&
                (tab.View?.IsReadOnly == true || comparison.Peek()?.Tab == tab))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsFileReadOnlyOnDisk(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                return true;
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            {
                var mode = File.GetUnixFileMode(path);
                if ((mode & UnixFileMode.UserWrite) == 0)
                    return true;
            }
        }
        catch
        {
            // Ignore filesystem probe failures on virtual/in-memory paths.
        }
        return false;
    }

    internal bool IsTargetReadOnlyOnUi(CommandTarget? target)
    {
        var tab = ResolveTabForTargetOnUi(target);
        return tab is not null && IsTabReadOnlyOnUi(tab);
    }

    internal bool IsCapturedTargetStillValidOnUi(CommandTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.EditorId))
            return true;

        var tab = FindTabByEditorId(target.EditorId);
        if (tab is null || tab.Session.IsDisposed)
            return false;

        if (!string.IsNullOrWhiteSpace(target.SessionId) &&
            !string.Equals(tab.Session.SessionId.ToString(CultureInfo.InvariantCulture), target.SessionId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(target.ResourceUri))
        {
            var expectedKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(new Uri(target.ResourceUri));
            var liveKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(tab.Session.CanonicalUri);
            if (!string.Equals(expectedKey, liveKey, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    internal bool ActivateCapturedTargetPreservingSelectionOnUi(CommandTarget target)
    {
        if (!IsCapturedTargetStillValidOnUi(target))
            return false;

        var tab = FindTabByEditorId(target.EditorId!);
        if (tab is null || tab.Session.IsDisposed)
            return false;

        tab.CaptureViewState();
        if (tab.Group.Selected.Peek() != tab)
            tab.Group.Selected.Value = tab;
        if (comparison.Peek()?.Tab == tab)
            comparison.Value = null;
        if (current.Peek() != tab)
        {
            current.Value = tab;
            extensions.NotifyWorkbenchLayoutChanged();
        }
        return true;
    }

    private EditorTab? ResolveTabForTargetOnUi(CommandTarget? target)
    {
        if (target is { EditorId: { Length: > 0 } editorId })
        {
            return IsCapturedTargetStillValidOnUi(target) ? FindTabByEditorId(editorId) : null;
        }
        return current.Peek();
    }

    private CommandTarget? CaptureTabTarget(EditorTab? tab)
    {
        if (tab is null || tab.Session.IsDisposed)
            return null;

        return new CommandTarget(
            TargetKind: "editor",
            EditorId: tab.EditorId,
            ViewId: tab.EditorId,
            SessionId: tab.Session.SessionId.ToString(CultureInfo.InvariantCulture),
            DocumentId: WorkspaceEditTransactionCoordinator.CanonicalUriKey(tab.Session.CanonicalUri),
            ResourceUri: tab.Session.CanonicalUri.AbsoluteUri,
            TargetEpoch: tab.ViewGeneration,
            FocusEpoch: CommandService.FocusEpoch);
    }

    // ---- Built-in UI command implementations invoked ONLY via WorkbenchCommandService ----

    internal void OpenCommandPaletteOnUi()
    {
        CloseEditorContextMenu(restoreFocus: false);
        ClosePeekViewOnUi(restoreEditorFocus: false);
        current.Peek()?.View?.HideSuggest();
        current.Peek()?.View?.HideHover();
        // Capture context BEFORE flipping palette=true so command palette shortcut display
        // and enablement reflect the real editor/workbench context (e.g. editorTextFocus, !inCommandPalette).
        palettePreOpenContext = CommandService.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false);
        palette.Value = true;
    }

    internal ContextKeySnapshot? ConsumePalettePreOpenContextOnUi()
    {
        var captured = palettePreOpenContext;
        palettePreOpenContext = null;
        return captured;
    }

    internal void OpenFilePickerFromCommandOnUi() => Pick(false);
    internal void OpenFolderPickerFromCommandOnUi() => Pick(true);
    internal void ShowExplorerSidebarFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Files;
    }
    internal void ShowSearchSidebarFromCommandOnUi() => sidebar.Value = View.Search;
    internal void ShowExtensionsSidebarFromCommandOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Extensions;
    }
    internal void ToggleSidebarFromCommandOnUi() => sidebar.Value = sidebar.Peek() is null ? View.Files : null;
    internal void ToggleWordWrapFromCommandOnUi()
    {
        wrap.Value = !wrap.Peek();
        NotifyKeybindingsChanged();
    }

    internal void ToggleMinimapFromCommandOnUi()
    {
        minimap.Value = !minimap.Peek();
        NotifyKeybindingsChanged();
    }
    internal void ToggleEditorGroupLayoutFromCommandOnUi()
    {
        SyncLayoutTreeWithLegacyGroupsOnUi();
        var state = layoutGridState.Peek();
        if (state.Root is AwA.Code.Core.Layout.SplitLayoutNode split)
        {
            var nextAxis = split.Axis == AwA.Code.Core.Layout.SplitAxis.Horizontal
                ? AwA.Code.Core.Layout.SplitAxis.Vertical
                : AwA.Code.Core.Layout.SplitAxis.Horizontal;
            layoutGridState.Value = state with
            {
                Revision = state.Revision + 1,
                Root = split with { Axis = nextAxis },
            };
            stacked.Value = nextAxis == AwA.Code.Core.Layout.SplitAxis.Vertical;
            extensions.NotifyWorkbenchLayoutChanged();
            return;
        }

        stacked.Value = !stacked.Peek();
    }

    internal void ToggleBreakpointOnTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is not { } tab ||
            comparison.Peek()?.Tab == tab ||
            tab.Session.IsDisposed)
        {
            return;
        }

        var filePath = tab.Document.Path;
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        var pos = tab.View?.GetPosition();
        int line = pos?.LineNumber ?? (tab.Selections.Count > 0 ? tab.Selections[0].PositionLineNumber : 1);
        ToggleBreakpoint(filePath, Math.Max(1, line));
    }

    internal Task<bool> StartOrContinueDebugFromCommandAsync(CancellationToken cancellation) =>
        DebugState switch
        {
            AwA.Code.Core.Debug.DebugSessionState.Stopped => ContinueDebugAsync(cancellation),
            AwA.Code.Core.Debug.DebugSessionState.Initializing or AwA.Code.Core.Debug.DebugSessionState.Running => Task.FromResult(false),
            _ => StartDebuggingAsync(ct: cancellation),
        };

    internal void SaveTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is { } tab && !IsTabReadOnlyOnUi(tab))
            Save([tab]);
    }

    internal void SaveAllDirtyFromCommandOnUi()
    {
        var dirty = tabs.Peek().DistinctBy(t => t.Session).Where(t => !t.Session.IsDisposed && t.Dirty.Peek()).ToArray();
        if (dirty.Length > 0)
            Save(dirty);
    }

    internal void ShowFindOnTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is { } tab && comparison.Peek()?.Tab != tab)
        {
            tab.View?.HideSuggest();
            tab.View?.HideHover();
            tab.View?.ShowFind();
        }
    }

    internal void TriggerSuggestOnTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is not { } tab ||
            comparison.Peek()?.Tab == tab ||
            IsTabReadOnlyOnUi(tab) ||
            ShouldSuppressSuggestOnUi() ||
            IsPeekViewOpenOnUi)
        {
            return;
        }

        if (tab.View is { } editor)
        {
            editor.FocusEditor();
            _ = editor.TriggerSuggestAsync();
        }
    }

    /// <summary>
    /// Queries dual-engine Hover (LSP-first with instant local/workspace signature + doc comment fallback)
    /// at <paramref name="position"/> (or the active editor's caret) and triggers the editor hover popup.
    /// </summary>
    public Task<WorkspaceHoverResult?> ShowHoverAsync(
        TextPosition? position = null,
        CancellationToken cancellation = default) =>
        ShowHoverOnTargetTabFromCommandAsync(target: null, position, cancellation);

    internal void ShowHoverOnTargetTabFromCommandOnUi(CommandTarget? target)
    {
        _ = ShowHoverOnTargetTabFromCommandAsync(target, explicitPosition: null, WindowScope.LifetimeToken);
    }

    internal async Task<WorkspaceHoverResult?> ShowHoverOnTargetTabFromCommandAsync(
        CommandTarget? target,
        TextPosition? explicitPosition,
        CancellationToken cancellation)
    {
        var captured = await InvokeOnUiAsync(() =>
        {
            if (ResolveTabForTargetOnUi(target) is not { } tab ||
                comparison.Peek()?.Tab == tab ||
                tab.Session.IsDisposed ||
                tab.Session.Buffer.IsDisposed)
            {
                return ((EditorTab Tab, CodeEditor? Editor, EditorHoverAndNavigationRegistration? Registration, TextPosition Position)?)null;
            }

            var pos = explicitPosition
                ?? tab.View?.GetPosition()
                ?? (tab.Selections.Count > 0
                    ? new TextPosition(tab.Selections[0].PositionLineNumber, tab.Selections[0].PositionColumn)
                    : new TextPosition(1, 1));
            return (tab, tab.View, tab.HoverAndNavigation, pos);
        }, cancellation).ConfigureAwait(false);

        if (captured is not { } info)
            return null;

        if (info.Editor is { } editor && WindowScope.IsActive && uiDispatcher.IsAlive)
        {
            Post(() =>
            {
                if (!info.Tab.Session.IsDisposed)
                    _ = editor.ShowHoverAsync(info.Position);
            });
        }

        WorkspaceHoverResult? result;
        if (info.Registration is { IsDisposed: false } reg)
        {
            result = await reg.ProvideHoverAtAsync(info.Position, cancellation).ConfigureAwait(false);
        }
        else
        {
            var provider = new WorkspaceHoverProvider(this);
            result = await provider.ProvideHoverAsync(info.Tab.Session.Buffer, info.Position, cancellation).ConfigureAwait(false);
        }

        Volatile.Write(ref lastHoverResult, result);
        return result;
    }

    internal async Task<bool> RevealDefinitionOnTargetTabFromCommandAsync(
        CommandTarget? target,
        CancellationToken cancellation)
    {
        var captured = await InvokeOnUiAsync(() =>
        {
            if (ResolveTabForTargetOnUi(target) is not { } tab ||
                comparison.Peek()?.Tab == tab ||
                tab.Session.IsDisposed)
            {
                return ((Uri Uri, int Line, int Column, EditorHoverAndNavigationRegistration? Registration, EditorTab Tab)?)null;
            }

            var pos = tab.View?.GetPosition();
            int line = pos?.LineNumber ?? (tab.Selections.Count > 0 ? tab.Selections[0].PositionLineNumber : 1);
            int col = pos?.Column ?? (tab.Selections.Count > 0 ? tab.Selections[0].PositionColumn : 1);
            return (tab.Session.CanonicalUri, line, col, tab.HoverAndNavigation, tab);
        }, cancellation).ConfigureAwait(false);

        if (captured is not { } info)
            return false;

        var targetPos = new TextPosition(info.Line, info.Column);
        if (info.Registration is { IsDisposed: false } reg)
            return await reg.GoToDefinitionAsync(targetPos, cancellation).ConfigureAwait(false);

        var fallbackProvider = new WorkspaceDefinitionProvider(this);
        var links = await fallbackProvider.ProvideDefinitionAsync(info.Tab.Session.Buffer, targetPos, cancellation).ConfigureAwait(false);
        if (links.Count > 0)
        {
            return await NavigateOrPeekWorkspaceLinksFromCommandAsync(info.Tab, info.Uri, targetPos, L("navigation.definition"), links, cancellation)
                .ConfigureAwait(false);
        }

        return await NavigateToLspDefinitionAsync(info.Uri, info.Line, info.Column, cancellation).ConfigureAwait(false);
    }

    internal async Task<bool> PeekDefinitionOnTargetTabFromCommandAsync(
        CommandTarget? target,
        CancellationToken cancellation)
    {
        var captured = await InvokeOnUiAsync(() =>
        {
            if (ResolveTabForTargetOnUi(target) is not { } tab ||
                comparison.Peek()?.Tab == tab ||
                tab.Session.IsDisposed ||
                tab.Session.Buffer.IsDisposed)
            {
                return ((EditorTab Tab, EditorHoverAndNavigationRegistration? Registration, TextPosition Position)?)null;
            }

            var pos = tab.View?.GetPosition()
                ?? (tab.Selections.Count > 0
                    ? new TextPosition(tab.Selections[0].PositionLineNumber, tab.Selections[0].PositionColumn)
                    : new TextPosition(1, 1));
            return (tab, tab.HoverAndNavigation, pos);
        }, cancellation).ConfigureAwait(false);

        if (captured is not { } info)
            return false;

        var defProvider = info.Registration is { IsDisposed: false } reg
            ? reg.DefinitionProvider
            : new WorkspaceDefinitionProvider(this);
        var links = await defProvider.ProvideDefinitionAsync(info.Tab.Session.Buffer, info.Position, cancellation).ConfigureAwait(false);
        if (links.Count == 0)
            return false;

        var locations = links.Select(static l => l.ToLanguageClientLocation()).ToArray();
        await InvokeOnUiAsync(() =>
        {
            if (info.Tab.Session.IsDisposed || info.Tab.Session.Buffer.IsDisposed)
                return false;
            var word = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(info.Tab.Session.Buffer, info.Position)?.Word;
            OpenPeekViewOnUi(
                info.Tab,
                info.Position,
                L("navigation.definition"),
                string.IsNullOrWhiteSpace(word) ? L("navigation.definition") : word,
                locations);
            return true;
        }, cancellation).ConfigureAwait(false);
        return true;
    }

    internal async Task<bool> PeekReferencesOnTargetTabFromCommandAsync(
        CommandTarget? target,
        CancellationToken cancellation)
    {
        var captured = await InvokeOnUiAsync(() =>
        {
            if (ResolveTabForTargetOnUi(target) is not { } tab ||
                comparison.Peek()?.Tab == tab ||
                tab.Session.IsDisposed ||
                tab.Session.Buffer.IsDisposed)
            {
                return ((EditorTab Tab, EditorHoverAndNavigationRegistration? Registration, TextPosition Position)?)null;
            }

            var pos = tab.View?.GetPosition()
                ?? (tab.Selections.Count > 0
                    ? new TextPosition(tab.Selections[0].PositionLineNumber, tab.Selections[0].PositionColumn)
                    : new TextPosition(1, 1));
            return (tab, tab.HoverAndNavigation, pos);
        }, cancellation).ConfigureAwait(false);

        if (captured is not { } info)
            return false;

        var refProvider = info.Registration is { IsDisposed: false } reg
            ? reg.ReferenceProvider
            : new WorkspaceReferenceProvider(this);
        var locations = await refProvider.ProvideReferencesAsync(
            info.Tab.Session.Buffer,
            info.Position,
            includeDeclaration: true,
            ct: cancellation).ConfigureAwait(false);

        if (locations.Count == 0)
            return false;

        await InvokeOnUiAsync(() =>
        {
            if (info.Tab.Session.IsDisposed || info.Tab.Session.Buffer.IsDisposed)
                return false;
            var word = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(info.Tab.Session.Buffer, info.Position)?.Word;
            OpenPeekViewOnUi(
                info.Tab,
                info.Position,
                L("navigation.references"),
                string.IsNullOrWhiteSpace(word) ? L("navigation.references") : word,
                locations);
            return true;
        }, cancellation).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> NavigateOrPeekWorkspaceLinksFromCommandAsync(
        EditorTab tab,
        Uri requestingUri,
        TextPosition anchorPos,
        string kindLabel,
        IReadOnlyList<WorkspaceLocationLink> links,
        CancellationToken cancellation)
    {
        if (links.Count == 0 || tab.Session.IsDisposed)
            return false;

        var unique = new List<WorkspaceLocationLink>(links.Count);
        var seen = new HashSet<(string FileKey, int StartLine, int StartCol)>();
        for (int i = 0; i < links.Count; i++)
        {
            var l = links[i];
            if (l?.TargetUri is null)
                continue;
            var sel = l.TargetSelectionRange;
            var key = BuildPeekFileKey(l.TargetUri, l.TargetUri.OriginalString);
            if (seen.Add((key, Math.Max(1, sel.StartLineNumber), Math.Max(1, sel.StartColumn))))
                unique.Add(l);
        }

        if (unique.Count == 0)
            return false;

        if (unique.Count == 1)
        {
            var sel = unique[0].TargetSelectionRange;
            return await NavigateToLocationTargetAsync(
                requestingUri,
                unique[0].TargetUri,
                sel.StartLineNumber,
                sel.StartColumn,
                sel.EndLineNumber,
                sel.EndColumn,
                cancellation).ConfigureAwait(false);
        }

        var locations = unique.Select(static l => l.ToLanguageClientLocation()).ToArray();
        await InvokeOnUiAsync(() =>
        {
            if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                return false;
            var word = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(tab.Session.Buffer, anchorPos)?.Word;
            OpenPeekViewOnUi(
                tab,
                anchorPos,
                kindLabel,
                string.IsNullOrWhiteSpace(word) ? kindLabel : word,
                locations);
            return true;
        }, cancellation).ConfigureAwait(false);
        return true;
    }

    internal async Task<bool> GoToTypeDefinitionOnTargetTabFromCommandAsync(
        CommandTarget? target,
        CancellationToken cancellation)
    {
        var captured = await InvokeOnUiAsync(() =>
        {
            if (ResolveTabForTargetOnUi(target) is not { } tab ||
                comparison.Peek()?.Tab == tab ||
                tab.Session.IsDisposed)
            {
                return ((Uri Uri, int Line, int Column, EditorHoverAndNavigationRegistration? Registration, EditorTab Tab)?)null;
            }

            var pos = tab.View?.GetPosition();
            int line = pos?.LineNumber ?? (tab.Selections.Count > 0 ? tab.Selections[0].PositionLineNumber : 1);
            int col = pos?.Column ?? (tab.Selections.Count > 0 ? tab.Selections[0].PositionColumn : 1);
            return (tab.Session.CanonicalUri, line, col, tab.HoverAndNavigation, tab);
        }, cancellation).ConfigureAwait(false);

        if (captured is not { } info)
            return false;

        var targetPos = new TextPosition(info.Line, info.Column);
        if (info.Registration is { IsDisposed: false } reg)
            return await reg.GoToTypeDefinitionAsync(targetPos, cancellation).ConfigureAwait(false);

        var provider = new WorkspaceTypeDefinitionProvider(this);
        var links = await provider.ProvideTypeDefinitionAsync(info.Tab.Session.Buffer, targetPos, cancellation).ConfigureAwait(false);
        if (links.Count > 0)
        {
            return await NavigateOrPeekWorkspaceLinksFromCommandAsync(info.Tab, info.Uri, targetPos, L("navigation.typeDefinition"), links, cancellation)
                .ConfigureAwait(false);
        }

        return await NavigateToLspTypeDefinitionAsync(info.Uri, info.Line, info.Column, cancellation).ConfigureAwait(false);
    }

    internal async Task<bool> GoToImplementationOnTargetTabFromCommandAsync(
        CommandTarget? target,
        CancellationToken cancellation)
    {
        var captured = await InvokeOnUiAsync(() =>
        {
            if (ResolveTabForTargetOnUi(target) is not { } tab ||
                comparison.Peek()?.Tab == tab ||
                tab.Session.IsDisposed)
            {
                return ((Uri Uri, int Line, int Column, EditorHoverAndNavigationRegistration? Registration, EditorTab Tab)?)null;
            }

            var pos = tab.View?.GetPosition();
            int line = pos?.LineNumber ?? (tab.Selections.Count > 0 ? tab.Selections[0].PositionLineNumber : 1);
            int col = pos?.Column ?? (tab.Selections.Count > 0 ? tab.Selections[0].PositionColumn : 1);
            return (tab.Session.CanonicalUri, line, col, tab.HoverAndNavigation, tab);
        }, cancellation).ConfigureAwait(false);

        if (captured is not { } info)
            return false;

        var targetPos = new TextPosition(info.Line, info.Column);
        if (info.Registration is { IsDisposed: false } reg)
            return await reg.GoToImplementationAsync(targetPos, cancellation).ConfigureAwait(false);

        var provider = new WorkspaceImplementationProvider(this);
        var links = await provider.ProvideImplementationAsync(info.Tab.Session.Buffer, targetPos, cancellation).ConfigureAwait(false);
        if (links.Count > 0)
        {
            return await NavigateOrPeekWorkspaceLinksFromCommandAsync(info.Tab, info.Uri, targetPos, L("navigation.implementation"), links, cancellation)
                .ConfigureAwait(false);
        }

        return await NavigateToLspImplementationAsync(info.Uri, info.Line, info.Column, cancellation).ConfigureAwait(false);
    }

    internal async Task<bool> RevealDeclarationOnTargetTabFromCommandAsync(
        CommandTarget? target,
        CancellationToken cancellation)
    {
        var captured = await InvokeOnUiAsync(() =>
        {
            if (ResolveTabForTargetOnUi(target) is not { } tab ||
                comparison.Peek()?.Tab == tab ||
                tab.Session.IsDisposed)
            {
                return ((Uri Uri, int Line, int Column, EditorHoverAndNavigationRegistration? Registration, EditorTab Tab)?)null;
            }

            var pos = tab.View?.GetPosition();
            int line = pos?.LineNumber ?? (tab.Selections.Count > 0 ? tab.Selections[0].PositionLineNumber : 1);
            int col = pos?.Column ?? (tab.Selections.Count > 0 ? tab.Selections[0].PositionColumn : 1);
            return (tab.Session.CanonicalUri, line, col, tab.HoverAndNavigation, tab);
        }, cancellation).ConfigureAwait(false);

        if (captured is not { } info)
            return false;

        var targetPos = new TextPosition(info.Line, info.Column);
        if (info.Registration is { IsDisposed: false } reg)
            return await reg.GoToDeclarationAsync(targetPos, cancellation).ConfigureAwait(false);

        var provider = new WorkspaceDeclarationProvider(this);
        var links = await provider.ProvideDeclarationAsync(info.Tab.Session.Buffer, targetPos, cancellation).ConfigureAwait(false);
        if (links.Count > 0)
        {
            return await NavigateOrPeekWorkspaceLinksFromCommandAsync(info.Tab, info.Uri, targetPos, L("navigation.declaration"), links, cancellation)
                .ConfigureAwait(false);
        }

        return await NavigateToLspDeclarationAsync(info.Uri, info.Line, info.Column, cancellation).ConfigureAwait(false);
    }

    internal void JumpToBracketOnTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is not { } tab ||
            comparison.Peek()?.Tab == tab ||
            tab.Session.IsDisposed)
        {
            return;
        }

        tab.View?.JumpToMatchingBracket();
    }

    internal void RunEditorActionOnTargetTabFromCommandOnUi(
        CommandTarget? target,
        bool requiresWritable,
        Action<CodeEditor> action)
    {
        if (ResolveTabForTargetOnUi(target) is not { } tab ||
            comparison.Peek()?.Tab == tab ||
            tab.Session.IsDisposed)
        {
            return;
        }

        if (requiresWritable && IsTabReadOnlyOnUi(tab))
            return;

        if (tab.View is { } editor)
            action(editor);
    }

    internal Task<GitScmOperationResult> PushGitFromCommandAsync(CancellationToken cancellation)
    {
        bool setUpstream = string.IsNullOrWhiteSpace(gitStatus.Peek().UpstreamBranch);
        return PushGitAsync(setUpstream, cancellation);
    }

    internal Task<GitScmOperationResult> AmendGitCommitFromCommandAsync(CancellationToken cancellation)
    {
        var msg = gitCommitMessage.Peek();
        return AmendGitCommitAsync(string.IsNullOrWhiteSpace(msg) ? null : msg, cancellation);
    }

    internal async Task RestartLanguageServersFromCommandAsync(CancellationToken cancellation)
    {
        var statuses = GetLanguageServerStatuses();
        for (int i = 0; i < statuses.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            await RestartLanguageServerAsync(statuses[i].ServerId, cancellation).ConfigureAwait(false);
        }
    }

    internal async Task TrustWorkspaceFromCommandAsync(CancellationToken cancellation)
    {
        await SetWorkspaceTrustedAsync(true, cancellation).ConfigureAwait(false);
        NotifyKeybindingsChanged();
    }

    internal void CompareTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is { } tab && comparison.Peek()?.Tab != tab)
            Compare(tab);
    }

    internal bool OpenMarkdownPreviewFromCommandOnUi(CommandTarget? target, bool toSide, bool liveEditor = false)
    {
        if (ResolveTabForTargetOnUi(target) is not { } tab ||
            tab.Session.IsDisposed ||
            comparison.Peek()?.Tab == tab)
        {
            return false;
        }

        if (gitDiff.Peek() is not null)
            CloseGitDiff();

        return OpenMarkdownPreviewOnUi(tab, toSide, liveEditor);
    }

    internal async Task<CodeWorkspaceDocument?> OpenCodeWorkspaceFileFromCommandAsync(
        IReadOnlyList<object?>? arguments,
        CancellationToken cancellation)
    {
        if (arguments is { Count: > 0 } args)
        {
            string? explicitPath = args[0] switch
            {
                string s => s,
                Uri u when u.IsFile => u.LocalPath,
                JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(explicitPath))
                return await OpenCodeWorkspaceFileAsync(explicitPath, cancellation).ConfigureAwait(false);
        }

        var storage = uiDispatcher.CheckAccess()
            ? ResolveSupportedStorageProviderOnUi()
            : uiDispatcher.IsAlive
                ? await InvokeOnUiAsync(ResolveSupportedStorageProviderOnUi, cancellation).ConfigureAwait(false)
                : null;

        if (storage is { IsSupported: true })
        {
            var picker = new FilePickerOptions { Title = L("multiRoot.openWorkspaceFileTitle") };
            var wsType = new FilePickerFileType(L("multiRoot.workspaceFileType"));
            wsType.Patterns.Add("*.code-workspace");
            picker.FileTypes.Add(wsType);

            var picked = await OpenFileDialogOnUiAsync(storage, picker, cancellation).ConfigureAwait(false);
            if (picked is null || string.IsNullOrWhiteSpace(picked.Path))
                return null;

            return await OpenCodeWorkspaceFileAsync(picked.Path, cancellation).ConfigureAwait(false);
        }

        var input = await ShowInputBoxAsync(
            new QuickInputBoxOptions(
                Title: L("multiRoot.openWorkspaceFileTitle"),
                Prompt: L("multiRoot.openWorkspaceFilePrompt"),
                PlaceHolder: "/path/to/project.code-workspace"),
            cancellation: cancellation).ConfigureAwait(false);
        if (!input.Accepted || string.IsNullOrWhiteSpace(input.Value))
            return null;

        return await OpenCodeWorkspaceFileAsync(input.Value.Trim(), cancellation).ConfigureAwait(false);
    }

    internal void ReturnToEditorFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is { } tab)
            Activate(tab);
    }

    internal void SplitTargetTabRightFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is { } tab && GroupCount < 8 && comparison.Peek()?.Tab != tab)
            Split(tab, Edge.Right);
    }

    internal void SplitTargetTabDownFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is { } tab && GroupCount < 8 && comparison.Peek()?.Tab != tab)
            Split(tab, Edge.Bottom);
    }

    internal void CloseTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is { } tab)
        {
            OnEditorPaneUnmountedForPeekViewOnUi(tab);
            OnTabClosedForMarkdownPreviewOnUi(tab);
            CloseTab(tab);
        }
    }

    internal void FocusEditorGroupFromCommandOnUi(int groupIndex)
    {
        var group = groups.Peek().ElementAtOrDefault(groupIndex);
        if (group?.Selected.Peek() is { } tab)
            Activate(tab);
    }

    internal void NavigateGitGutterPeekFromCommandOnUi(int delta)
    {
        if (IsGitGutterPeekOpen)
            StepGitGutterPeekChangeOnUi(delta);
        else
            OpenGitGutterPeekAtActiveEditorOnUi();
    }

    internal void OpenTestingViewOnUi()
    {
        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Testing;
        if (NativeTestSnapshot.Roots.Count == 0 && !IsTestingDiscovering)
            TriggerRefreshWorkspaceTestsFromUi();
    }

    internal void OpenExplorerFilterFromCommandOnUi()
    {
        if (sidebar.Peek() != View.Files || activeCustomActivityContainerId.Peek() is not null)
        {
            ClearCustomActivityContainerOnUi();
            sidebar.Value = View.Files;
            if (!IsExplorerFilterOpen)
                ToggleExplorerFilterOnUi();
            return;
        }

        ToggleExplorerFilterOnUi();
    }

    internal void UndoTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is not { } tab || IsTabReadOnlyOnUi(tab))
            return;
        if (tab.View is { } editor)
            editor.Undo();
        else
            tab.Session.Buffer.Undo();
    }

    internal void RedoTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is not { } tab || IsTabReadOnlyOnUi(tab))
            return;
        if (tab.View is { } editor)
            editor.Redo();
        else
            tab.Session.Buffer.Redo();
    }

    // ---- Command Palette UI ----

    private sealed partial class CommandPalette(Workbench owner) : Component
    {
        private sealed record PaletteItem(
            string Id,
            string Label,
            string OwnerId,
            long OwnerGeneration,
            bool IsBuiltin,
            string? Shortcut);

        private readonly Ref<Element> input = new();
        private readonly State<string> filter = new("");
        private readonly State<int> selected = new(0);
        private CommandTarget? capturedTarget;
        private ContextKeySnapshot? capturedContext;
        private Element? previousFocus;

        protected override void OnMount()
        {
            previousFocus = owner.Root?.FocusManager.FocusedElement;
            capturedTarget = owner.CaptureTabTarget(owner.current.Peek());
            capturedContext ??= owner.ConsumePalettePreOpenContextOnUi()
                ?? owner.CommandService.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false);
            input.Current?.Focus();
        }

        private static bool IsPrimaryPaletteCommand(string id) => id is
            "actions.find" or
            "editor.action.formatDocument" or
            "editor.action.quickFix" or
            "editor.action.rename" or
            "editor.action.showHover" or
            "editor.action.toggleMinimap" or
            "editor.action.toggleWordWrap" or
            "editor.action.triggerSuggest" or
            "explorer.newFile" or
            "explorer.newFolder" or
            ConfigureLocaleCommand or
            "workbench.action.closeActiveEditor" or
            "workbench.action.closeFolder" or
            "workbench.action.files.openFile" or
            "workbench.action.files.openFolder" or
            "workbench.action.files.save" or
            "workbench.action.files.saveAll" or
            "workbench.action.findInFiles" or
            "workbench.action.openSettings" or
            "workbench.action.quickOpen" or
            "workbench.action.splitEditorRight" or
            "workbench.action.terminal.toggleTerminal" or
            "workbench.action.togglePanel" or
            "workbench.action.toggleSidebarVisibility" or
            "workbench.view.extensions";

        private static int GetPaletteCommandRank(string id) =>
            IsPrimaryPaletteCommand(id) ? 0 : IsSecondaryPaletteCommand(id) ? 2 : 1;

        private static bool IsSecondaryPaletteCommand(string id) => id is
            "editor.action.peekDefinition" or
            "editor.action.referenceSearch.trigger" or
            "editor.action.goToTypeDefinition" or
            "editor.action.goToImplementation" or
            "editor.action.revealDeclaration" or
            "editor.action.jumpToBracket" or
            "workbench.action.navigateBack" or
            "workbench.action.navigateForward" or
            "workbench.action.showAllSymbols" or
            "workbench.action.zoomIn" or
            "workbench.action.zoomOut" or
            "workbench.action.zoomReset" or
            "workbench.action.debug.restart" or
            "workbench.action.debug.pause" or
            "workbench.action.developer.showMemoryStatus" or
            "workbench.action.developer.trimMemory" or
            "workbench.action.manageTrust" or
            "update.checkForUpdates" or
            "update.downloadUpdate" or
            "update.restartToUpdate" or
            "update.showCurrentReleaseNotes" or
            "workbench.action.showAboutDialog" or
            "git.checkout" or
            "git.mergeBranch" or
            "git.abortMerge" or
            "git.toggleViewMode" or
            "git.toggleInlineBlame" or
            "git.viewFileHistory" or
            "git.stash" or
            "git.fetch" or
            "git.pull" or
            "git.push" or
            "git.commitAmend" or
            "git.undoCommit" or
            "editor.fold" or
            "editor.unfold" or
            "editor.foldAll" or
            "editor.unfoldAll" or
            "editor.foldLevel1" or
            "editor.foldLevel2" or
            "editor.action.addSelectionToNextFindMatch" or
            "editor.action.selectHighlights" or
            "editor.action.insertCursorAbove" or
            "editor.action.insertCursorBelow" or
            "cursorUndo" or
            "editor.action.commentLine" or
            "editor.action.blockComment" or
            "editor.action.moveLinesUpAction" or
            "editor.action.moveLinesDownAction" or
            "editor.action.copyLinesUpAction" or
            "editor.action.copyLinesDownAction" or
            "editor.action.deleteLines" or
            "editor.action.insertLineAfter" or
            "editor.action.insertLineBefore" or
            "editor.action.sortLinesAscending" or
            "editor.action.trimTrailingWhitespace" or
            "markdown.showPreviewToSide" or
            "markdown.showPreview" or
            "workbench.action.openWorkspaceFile" or
            "workbench.action.files.newUntitledFile" or
            "workbench.action.files.saveAs" or
            "workbench.action.files.revert" or
            "workbench.action.reopenClosedEditor" or
            "workbench.action.pinEditor" or
            "workbench.action.unpinEditor" or
            "workbench.action.newWindow" or
            "workbench.action.toggleAuxiliaryBar" or
            "workbench.action.terminal.split" or
            "workbench.action.terminal.rename" or
            "workbench.action.terminal.clear" or
            "git.stageSelectedRanges" or
            "git.unstageSelectedRanges" or
            "git.revertSelectedRanges" or
            "workbench.action.addRootFolder" or
            "workbench.action.removeRootFolder" or
            "workbench.action.saveWorkspaceAs" or
            "editor.action.dirtydiff.next" or
            "editor.action.dirtydiff.previous" or
            "editor.debug.action.conditionalBreakpoint" or
            "editor.debug.action.addLogPoint" or
            "explorer.filter" or
            "workbench.action.importVsCodeConfig" or
            "workbench.action.selectTheme" or
            "workbench.action.toggleZenMode" or
            "workbench.action.toggleCenteredLayout" or
            "workbench.files.action.compareWithClipboard" or
            "workbench.view.testing" or
            "testing.refreshTests" or
            "testing.runAll" or
            "testing.reRunFailTests" or
            "testing.cancelRun" or
            "editor.action.sortLinesDescending" or
            "editor.action.deleteDuplicateLines" or
            "editor.action.reverseLines" or
            "editor.action.joinLines" or
            "editor.action.transformToUppercase" or
            "editor.action.transformToLowercase" or
            "editor.action.transformToTitleCase" or
            "editor.action.transformToSnakeCase" or
            "editor.action.transformToCamelCase" or
            "editor.emmet.action.expandAbbreviation" or
            "editor.emmet.action.wrapWithAbbreviation" or
            "editor.showCallHierarchy" or
            "editor.showIncomingCalls" or
            "editor.showOutgoingCalls" or
            "editor.showTypeHierarchy" or
            "editor.showSupertypes" or
            "editor.showSubtypes" or
            "git.viewGraph" or
            "workbench.extensions.action.checkForUpdates" or
            "workbench.extensions.action.updateAllExtensions" or
            "workbench.extensions.action.showOutdatedExtensions";

        private void Close(PaletteItem? chosen = null)
        {
            owner.palette.Value = false;
            if (chosen is null)
            {
                if (previousFocus is { IsAttached: true })
                    previousFocus.Focus();
                else
                    owner.ActiveEditor?.FocusEditor();
                return;
            }

            owner.RecordCommandPaletteMruOnUi(chosen.Id);
            owner.ActiveEditor?.FocusEditor();
            owner.DispatchUiCommand(
                chosen.Id,
                CommandOrigin.Palette,
                capturedTarget,
                arguments: null,
                expectedOwnerId: chosen.OwnerId,
                expectedOwnerGeneration: chosen.OwnerGeneration);
        }

        private void Navigate(KeyEvent e, PaletteItem[] commands)
        {
            switch (e.PhysicalKey)
            {
                case PhysicalKey.Escape: Close(); break;
                case PhysicalKey.ArrowDown when commands.Length > 0:
                    selected.Value = (selected.Peek() + 1) % commands.Length; break;
                case PhysicalKey.ArrowUp when commands.Length > 0:
                    selected.Value = (selected.Peek() + commands.Length - 1) % commands.Length; break;
                case PhysicalKey.Enter:
                    if (commands.ElementAtOrDefault(selected.Peek()) is { } chosen) Close(chosen);
                    break;
                default: return;
            }
            e.PreventDefault();
            e.StopPropagation();
        }

        protected override Node Build()
        {
            // Subscribe to extension, keybinding, MRU, and config.* context revisions so live reloads refresh palette shortcuts and items.
            _ = owner.extensionCatalog.Value;
            _ = owner.extensionHostStatus.Value;
            _ = owner.keybindingsRevision.Value;
            _ = owner.CommandPaletteMruRevisionState.Value;

            var svc = owner.CommandService;
            svc.SyncContributions();
            capturedContext ??= owner.ConsumePalettePreOpenContextOnUi();
            var ctx = MergeLiveConfigIntoContext(owner, capturedContext, svc)
                ?? svc.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false);
            var term = filter.Value.Trim().TrimStart('>').Trim();

            var items = new List<PaletteItem>();
            foreach (var desc in svc.Commands.Snapshot())
            {
                if (desc.Owner.Source == CommandSourceKind.Builtin)
                {
                    if (desc.Id is "workbench.action.showCommands" or "undo" or "default:undo" or "redo" or "default:redo")
                        continue;
                    if (!svc.Commands.EvaluateEnablement(desc.Id, ctx).IsMatch)
                        continue;
                }

                if (!svc.Menus.IsVisibleInCommandPalette(desc.Id, ctx, out _))
                    continue;

                var label = owner.GetCommandDisplayTitle(desc);
                if (term.Length > 0 &&
                    !label.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                    !desc.Id.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                    (desc.Owner.Source != CommandSourceKind.Builtin ||
                     owner.GetBuiltinCommandTitles(desc.Id).English?.Contains(term, StringComparison.OrdinalIgnoreCase) != true))
                {
                    continue;
                }

                items.Add(new PaletteItem(
                    Id: desc.Id,
                    Label: label,
                    OwnerId: desc.Owner.OwnerId,
                    OwnerGeneration: desc.Owner.Generation,
                    IsBuiltin: desc.Owner.Source == CommandSourceKind.Builtin,
                    Shortcut: svc.GetPrimaryShortcutLabel(desc.Id, ctx)));
            }

            var commands = term.Length == 0 && items.Count > 1
                ? items.OrderBy(i =>
                {
                    int mru = owner.GetCommandPaletteMruIndex(i.Id);
                    return mru >= 0 ? (0, mru) : (1, GetPaletteCommandRank(i.Id));
                }).ToArray()
                : items.ToArray();
            var rows = new NodeList();
            for (int i = 0; i < commands.Length; i++)
            {
                var item = commands[i];
                bool isMru = term.Length == 0 && owner.GetCommandPaletteMruIndex(item.Id) >= 0;
                var rowChildren = new NodeList { new Text(item.Label) { Class = "wb-truncate" } };
                if (isMru || !item.IsBuiltin || !string.IsNullOrWhiteSpace(item.Shortcut))
                {
                    rowChildren.Add(new Div { Class = "wb-fill" });
                    if (isMru)
                        rowChildren.Add(new Text(owner.L("palette.recentlyUsed")) { Class = "wb-command-id wb-command-mru" });
                    if (!string.IsNullOrWhiteSpace(item.Shortcut))
                        rowChildren.Add(new Text(item.Shortcut!) { Class = "wb-command-id" });
                    if (!item.IsBuiltin)
                        rowChildren.Add(new Text(item.Id) { Class = "wb-command-id" });
                }
                var btn = ActionButton(item.Label, "wb-command-row" + (i == selected.Value ? " wb-chosen" : ""),
                    () => Close(item), [.. rowChildren]);
                btn.Key = item.Id;
                btn.Attributes["data-command-id"] = item.Id;
                rows.Add(btn);
            }
            if (commands.Length == 0) rows.Add(new Text(owner.L("palette.noMatch")) { Class = "wb-hint" });
            return new Div
            {
                Class = "wb-command-shade", OnClick = _ => Close(), OnKeyDownCapture = e => Navigate(e, commands),
                Children = [new Div
                {
                    Class = "wb-palette", OnClick = e => e.StopPropagation(), Children =
                    [
                        new AwA.Arc.Input
                        {
                            Ref = input, Size = ControlSize.Small, Value = filter.Value, Placeholder = owner.L("palette.search"),
                            Rest = new AttributeDictionary { ["aria-label"] = owner.L("palette.search"), ["data-slot"] = "command-palette-search" },
                            Leading = Glyph(ArcIcons.ChevronRight), ValueChanged = text => { filter.Value = text; selected.Value = 0; },
                        },
                        new Div { Class = "wb-command-list", Children = rows },
                    ],
                }],
            };
        }

        private static ContextKeySnapshot? MergeLiveConfigIntoContext(
            Workbench workbench,
            ContextKeySnapshot? captured,
            WorkbenchCommandService svc)
        {
            if (captured is null)
                return null;

            var merged = new Dictionary<string, ContextValue>(captured.Snapshot(), StringComparer.Ordinal);
            foreach (var key in merged.Keys.Where(static k => k.StartsWith("config.", StringComparison.Ordinal)).ToArray())
                merged.Remove(key);
            merged["config.editor.wordWrap"] = workbench.wrap.Peek() ? "on" : "off";
            merged["config.editor.minimap.enabled"] = workbench.minimap.Peek();
            svc.CopyConfigContextValuesInto(merged);
            return new ContextKeySnapshot(merged, svc.ContextScope.Version);
        }
    }
}
