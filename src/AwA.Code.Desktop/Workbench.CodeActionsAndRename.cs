using System.Globalization;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop.LanguageServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using CoreTextRange = AwA.Code.Core.TextRange;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Cross-file LSP <c>WorkspaceEdit</c> execution, reflection-free Code Action / Rename / References /
/// DocumentSymbol / Formatting APIs, Arc editor external edit/command bridges, and compact native
/// Code Action menu &amp; Rename input overlays for <see cref="Workbench"/>.
/// </summary>
public sealed partial class Workbench
{
    private const string RedundantTypeScriptCodeActionCommand = "_typescript.applyCodeActionCommand";

    private sealed class CodeActionMenuSession(
        EditorTab targetTab,
        Uri documentUri,
        IReadOnlyList<LanguageClientCodeAction> actions,
        Point anchor,
        Element? previousFocus)
    {
        public EditorTab TargetTab { get; } = targetTab;
        public Uri DocumentUri { get; } = documentUri;
        public IReadOnlyList<LanguageClientCodeAction> Actions { get; } = actions;
        public Point Anchor { get; } = anchor;
        public Element? PreviousFocus { get; } = previousFocus;
        public State<int> SelectedIndex { get; } = new(FindFirstEnabledIndex(actions));

        private static int FindFirstEnabledIndex(IReadOnlyList<LanguageClientCodeAction> items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(items[i].DisabledReason))
                    return i;
            }
            return items.Count > 0 ? 0 : -1;
        }
    }

    private sealed class RenameInputSession(
        EditorTab targetTab,
        Uri documentUri,
        int lineNumber,
        int column,
        string initialText,
        Point anchor,
        Element? previousFocus)
    {
        public EditorTab TargetTab { get; } = targetTab;
        public Uri DocumentUri { get; } = documentUri;
        public int LineNumber { get; } = lineNumber;
        public int Column { get; } = column;
        public string InitialText { get; } = initialText;
        public Point Anchor { get; } = anchor;
        public Element? PreviousFocus { get; } = previousFocus;
        public State<string> Text { get; } = new(initialText);
        public State<string?> InlineError { get; } = new((string?)null);
        public State<bool> IsSubmitting { get; } = new(false);
    }

    private readonly State<CodeActionMenuSession?> codeActionMenu = new((CodeActionMenuSession?)null);
    private readonly State<RenameInputSession?> renameInput = new((RenameInputSession?)null);
    private readonly Lock lspUiQueryLock = new();
    private readonly Lock reverseApplyEditLock = new();
    private readonly List<Action<LspWorkspaceEditApplyResult>> reverseApplyEditListeners = [];
    private readonly HashSet<Task> inFlightServerApplyEdits = [];
    private CancellationTokenSource? activeCodeActionQueryCts;
    private CancellationTokenSource? activeRenameQueryCts;

    public bool IsCodeActionMenuOpen => codeActionMenu.Peek() is not null;
    public IReadOnlyList<LanguageClientCodeAction> VisibleCodeActions => codeActionMenu.Peek()?.Actions ?? [];
    public int SelectedCodeActionIndex => codeActionMenu.Peek()?.SelectedIndex.Peek() ?? -1;

    public bool IsRenameInputOpen => renameInput.Peek() is not null;
    public string RenameInputText => renameInput.Peek()?.Text.Peek() ?? string.Empty;
    public string? RenameInputError => renameInput.Peek()?.InlineError.Peek();

    // ---- Unified cross-file WorkspaceEdit preview & execution ----

    public WorkspaceEditPreviewPlan PreviewLspWorkspaceEdit(LanguageClientWorkspaceEdit edit) =>
        LspWorkspaceEditCoordinator.BuildPreview(this, edit);

    public Task<LspWorkspaceEditApplyResult> ApplyLspWorkspaceEditAsync(
        LanguageClientWorkspaceEdit edit,
        string source = "lsp",
        bool openModifiedUnopenedFilesInTab = true,
        CancellationToken cancellation = default) =>
        LspWorkspaceEditCoordinator.ExecuteAsync(this, edit, source, openModifiedUnopenedFilesInTab, cancellation);

    // ---- Reflection-free LSP feature APIs ----

    public async Task<IReadOnlyList<LanguageClientCodeAction>> RequestLspCodeActionsAsync(
        Uri documentUri,
        int startLine,
        int startColumn,
        int endLine,
        int endColumn,
        string? onlyKind = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return [];

        NormalizeRangeOrder(ref startLine, ref startColumn, ref endLine, ref endColumn);

        IReadOnlyList<LanguageClientCodeAction> lspActions = [];
        if (languageServices is { } mgr)
        {
            lspActions = await mgr.RequestCodeActionsAsync(
                session, startLine, startColumn, endLine, endColumn, onlyKind, triggerKind: 1, cancellation: ct).ConfigureAwait(false);
        }

        var extActions = await QueryExtensionCodeActionsAsync(
            session.CanonicalUri,
            session.Buffer.LanguageId,
            startLine,
            startColumn,
            endLine,
            endColumn,
            onlyKind,
            ct).ConfigureAwait(false);

        if (extActions.Count == 0)
            return lspActions;
        if (lspActions.Count == 0)
            return extActions;

        List<LanguageClientCodeAction> merged = [with(capacity: lspActions.Count + extActions.Count)];
        for (int i = 0; i < lspActions.Count; i++)
            merged.Add(lspActions[i]);
        for (int i = 0; i < extActions.Count; i++)
            merged.Add(extActions[i]);
        return merged;
    }

    public async Task<LspCodeActionApplyResult> ApplyLspCodeActionAsync(
        Uri documentUri,
        LanguageClientCodeAction action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(action);

        if (!string.IsNullOrWhiteSpace(action.DisabledReason))
            return LspCodeActionApplyResult.Failed(action.DisabledReason);

        if (!WindowScope.IsActive || IsTeardownStarted)
            return LspCodeActionApplyResult.Failed("Window is closed or tearing down.");

        var mgr = languageServices;
        if (mgr is null && !string.Equals(action.ResolveToken, "ext-code-action", StringComparison.Ordinal))
            return LspCodeActionApplyResult.Failed("Language services are not initialized.");

        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return LspCodeActionApplyResult.Failed("Target document is not open.");

        var expectedEpoch = WorkspaceEpoch;
        var resolved = action;
        if (mgr is not null &&
            !string.Equals(action.ResolveToken, "ext-code-action", StringComparison.Ordinal) &&
            (action.NeedsResolve || (action.Edit is null && action.Command is null && !string.IsNullOrEmpty(action.ResolveToken))))
        {
            var resolvedCandidate = await mgr.ResolveCodeActionAsync(session, action, ct).ConfigureAwait(false);
            if (resolvedCandidate is null)
                return LspCodeActionApplyResult.Failed("Failed to resolve lazy code action.");
            resolved = resolvedCandidate;
            if (!string.IsNullOrWhiteSpace(resolved.DisabledReason))
                return LspCodeActionApplyResult.Failed(resolved.DisabledReason, resolved);
        }

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return LspCodeActionApplyResult.Failed("Workspace changed while applying code action.", resolved);

        var modifiedFiles = new List<Uri>();
        var openedUnopenedFiles = new List<Uri>();
        var seenModified = new HashSet<string>(StringComparer.Ordinal);
        var seenOpened = new HashSet<string>(StringComparer.Ordinal);
        int totalEditCount = 0;

        LspWorkspaceEditApplyResult? directEditResult = null;
        bool hasDirectEdit = resolved.Edit is { } directEdit && (!directEdit.IsEmpty || directEdit.HasResourceOperations);

        if (hasDirectEdit)
        {
            directEditResult = await ApplyLspWorkspaceEditAsync(
                resolved.Edit!,
                source: "codeAction",
                openModifiedUnopenedFilesInTab: true,
                cancellation: ct).ConfigureAwait(false);

            if (!directEditResult.Applied)
            {
                return LspCodeActionApplyResult.Failed(
                    directEditResult.FailureReason ?? "Failed to apply code action workspace edit.",
                    resolved,
                    directEditResult);
            }

            MergeApplyResult(directEditResult, modifiedFiles, openedUnopenedFiles, seenModified, seenOpened, ref totalEditCount);
        }

        bool commandExecuted = false;
        if (resolved.Command is { } cmd)
        {
            bool skipRedundantCommand = hasDirectEdit &&
                string.Equals(cmd.Id, RedundantTypeScriptCodeActionCommand, StringComparison.Ordinal);

            if (!skipRedundantCommand)
            {
                var reverseResults = new List<LspWorkspaceEditApplyResult>();
                Action<LspWorkspaceEditApplyResult> listener = r =>
                {
                    lock (reverseResults)
                        reverseResults.Add(r);
                };

                RegisterReverseApplyEditListener(listener);
                try
                {
                    if (string.Equals(resolved.ResolveToken, "ext-code-action", StringComparison.Ordinal))
                    {
                        object?[]? extArgs = null;
                        if (cmd.Arguments is { Count: > 0 } argElements)
                        {
                            extArgs = new object?[argElements.Count];
                            for (int a = 0; a < argElements.Count; a++)
                                extArgs[a] = argElements[a];
                        }
                        var dispatchRes = await DispatchCommandAsync(cmd.Id, CommandOrigin.Api, target: null, args: extArgs, cancellation: ct).ConfigureAwait(false);
                        commandExecuted = dispatchRes.Succeeded;
                    }
                    else if (mgr is not null)
                    {
                        commandExecuted = await mgr.ExecuteServerCommandAsync(session, cmd, ct).ConfigureAwait(false);
                        await DrainPendingServerApplyEditsAsync(ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    UnregisterReverseApplyEditListener(listener);
                }

                string? reverseFailure = null;
                bool anyReverseApplied = false;
                lock (reverseResults)
                {
                    for (int i = 0; i < reverseResults.Count; i++)
                    {
                        var r = reverseResults[i];
                        if (r.Applied)
                        {
                            anyReverseApplied = true;
                            MergeApplyResult(r, modifiedFiles, openedUnopenedFiles, seenModified, seenOpened, ref totalEditCount);
                        }
                        else
                        {
                            reverseFailure ??= r.FailureReason ?? "Server workspace/applyEdit rejected.";
                        }
                    }
                }

                if (!hasDirectEdit)
                {
                    if (reverseFailure is not null && !anyReverseApplied)
                        return LspCodeActionApplyResult.Failed(reverseFailure, resolved, directEditResult);
                    if (!commandExecuted && !anyReverseApplied)
                        return LspCodeActionApplyResult.Failed($"Failed to execute code action command '{cmd.Id}'.", resolved, directEditResult);
                }
            }
        }
        else if (!hasDirectEdit)
        {
            if (resolved.Edit is { IsEmpty: true })
            {
                return new LspCodeActionApplyResult(
                    Applied: true,
                    FailureReason: null,
                    ModifiedFiles: [],
                    OpenedUnopenedFiles: [],
                    TotalEditCount: 0,
                    CommandExecuted: false,
                    ResolvedAction: resolved,
                    EditResult: LspWorkspaceEditApplyResult.Empty());
            }

            return LspCodeActionApplyResult.Failed("Code action contains neither edits nor a command.", resolved);
        }

        return new LspCodeActionApplyResult(
            Applied: true,
            FailureReason: null,
            ModifiedFiles: modifiedFiles,
            OpenedUnopenedFiles: openedUnopenedFiles,
            TotalEditCount: totalEditCount,
            CommandExecuted: commandExecuted,
            ResolvedAction: resolved,
            EditResult: directEditResult);
    }

    public async Task<bool> ExecuteLspServerCommandAsync(
        Uri documentUri,
        LanguageClientCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(command);

        if (!WindowScope.IsActive || IsTeardownStarted)
            return false;

        if (languageServices is not { } mgr)
            return false;

        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return false;

        var executed = await mgr.ExecuteServerCommandAsync(session, command, ct).ConfigureAwait(false);
        if (executed)
            await DrainPendingServerApplyEditsAsync(ct).ConfigureAwait(false);
        return executed;
    }

    public async Task<LanguageClientPrepareRenameResult?> RequestLspPrepareRenameAsync(
        Uri documentUri,
        int line,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return null;

        if (languageServices is { } mgr &&
            mgr.TryGetReadySessionStatusForDocument(session, out var status) &&
            status.SupportsRename)
        {
            var lspPrepared = await mgr.RequestPrepareRenameAsync(session, line, column, ct).ConfigureAwait(false);
            if (lspPrepared is not null)
                return lspPrepared;
        }

        return await QueryExtensionPrepareRenameAsync(
            session.CanonicalUri,
            session.Buffer.LanguageId,
            line,
            column,
            ct).ConfigureAwait(false);
    }

    public async Task<LspRenameExecutionResult> ApplyLspRenameAsync(
        Uri documentUri,
        int line,
        int column,
        string newName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        if (string.IsNullOrWhiteSpace(newName))
            return LspRenameExecutionResult.Rejected("New symbol name cannot be empty.");

        if (!WindowScope.IsActive || IsTeardownStarted)
            return LspRenameExecutionResult.Rejected("Window is closed or tearing down.");

        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return LspRenameExecutionResult.Rejected("Target document is not open.");

        bool hasLspRename = languageServices is { } mgr &&
            mgr.TryGetReadySessionStatusForDocument(session, out var status) &&
            status.SupportsRename;
        bool hasExtRename = HasExtensionRenameProvider(session.CanonicalUri, session.Buffer.LanguageId);

        if (!hasLspRename && !hasExtRename)
            return LspRenameExecutionResult.Rejected("Active language server does not support symbol rename.");

        var expectedEpoch = WorkspaceEpoch;

        LanguageClientRenameResult? renameResponse = null;
        if (hasLspRename && languageServices is { } activeMgr)
        {
            // 1. Validate with prepareRename first (zero mutations when rejected!).
            var prepared = await activeMgr.RequestPrepareRenameAsync(session, line, column, ct).ConfigureAwait(false);
            if (prepared is null)
                return LspRenameExecutionResult.Rejected("Unable to prepare symbol rename at this location.");
            if (!prepared.CanRename)
                return LspRenameExecutionResult.Rejected(
                    string.IsNullOrWhiteSpace(prepared.RejectReason)
                        ? "The element can't be renamed."
                        : prepared.RejectReason);

            if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
                return LspRenameExecutionResult.Rejected("Workspace changed while preparing rename.");

            // 2. Request cross-file rename edits from the language server.
            renameResponse = await activeMgr.RequestRenameAsync(session, line, column, newName, ct).ConfigureAwait(false);
        }

        if (renameResponse is null && hasExtRename)
        {
            var extPrepared = await QueryExtensionPrepareRenameAsync(
                session.CanonicalUri, session.Buffer.LanguageId, line, column, ct).ConfigureAwait(false);
            if (extPrepared is not null && !extPrepared.CanRename)
                return LspRenameExecutionResult.Rejected(
                    string.IsNullOrWhiteSpace(extPrepared.RejectReason)
                        ? "The element can't be renamed."
                        : extPrepared.RejectReason);

            if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
                return LspRenameExecutionResult.Rejected("Workspace changed while preparing rename.");

            renameResponse = await QueryExtensionRenameAsync(
                session.CanonicalUri, session.Buffer.LanguageId, line, column, newName, ct).ConfigureAwait(false);
        }

        if (renameResponse is null)
            return LspRenameExecutionResult.Rejected("Language server did not return rename edits.");
        if (!string.IsNullOrWhiteSpace(renameResponse.RejectReason))
            return LspRenameExecutionResult.Rejected(renameResponse.RejectReason);
        if (renameResponse.Edit is null || renameResponse.Edit.IsEmpty)
            return LspRenameExecutionResult.Rejected("No rename edits were returned by the language server.");

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return LspRenameExecutionResult.Rejected("Workspace changed before rename edits could be applied.");

        // 3. Apply atomically across open and unopened workspace files without silent disk writes.
        var applyResult = await ApplyLspWorkspaceEditAsync(
            renameResponse.Edit,
            source: "lsp.rename",
            openModifiedUnopenedFilesInTab: true,
            cancellation: ct).ConfigureAwait(false);

        return new LspRenameExecutionResult(
            Applied: applyResult.Applied,
            RejectReason: applyResult.FailureReason,
            ModifiedFiles: applyResult.ModifiedFiles,
            OpenedUnopenedFiles: applyResult.OpenedUnopenedFiles,
            TotalEditCount: applyResult.TotalEditCount);
    }

    public async Task<IReadOnlyList<LanguageClientLocation>> RequestLspReferencesAsync(
        Uri documentUri,
        int line,
        int column,
        bool includeDeclaration = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return [];

        if (languageServices is { } mgr)
        {
            var lsp = await mgr.RequestReferencesAsync(session, line, column, includeDeclaration, ct).ConfigureAwait(false);
            if (lsp.Count > 0)
                return lsp;
        }

        return await QueryExtensionReferencesLocationsAsync(
            session.CanonicalUri, session.Buffer.LanguageId, line, column, includeDeclaration, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LanguageClientDocumentSymbol>> RequestLspDocumentSymbolsAsync(
        Uri documentUri,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        if (session is null || session.IsDisposed)
            return [];

        if (languageServices is { } mgr)
        {
            var lsp = await mgr.RequestDocumentSymbolsAsync(session, ct).ConfigureAwait(false);
            if (lsp.Count > 0)
                return lsp;
        }

        return await QueryExtensionDocumentSymbolsAsync(
            session.CanonicalUri, session.Buffer.LanguageId, ct).ConfigureAwait(false);
    }

    public async Task<LspWorkspaceEditApplyResult> FormatDocumentWithLspAsync(
        Uri documentUri,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        if (!WindowScope.IsActive || IsTeardownStarted)
            return LspWorkspaceEditApplyResult.Rejected("Window is closed or tearing down.");

        var mgr = languageServices;
        var captured = await InvokeOnUiAsync(() =>
        {
            var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
            if (session is null || session.IsDisposed)
                return ((EditorSession Session, int ExpectedVersion, int TabSize, bool InsertSpaces, bool ReadOnly)?)null;

            var matchingTab = tabs.Peek().FirstOrDefault(t => ReferenceEquals(t.Session, session));
            var settings = matchingTab?.Settings.Peek();
            int tabSize = settings?.TabSize ?? 4;
            bool insertSpaces = settings?.InsertSpaces ?? true;
            bool readOnly = IsSessionReadOnlyOnUi(session);
            return (session, session.Buffer.Version, tabSize, insertSpaces, readOnly);
        }, ct).ConfigureAwait(false);

        if (captured is not { } info)
            return LspWorkspaceEditApplyResult.Rejected("Target document is not open.");
        if (info.ReadOnly)
            return LspWorkspaceEditApplyResult.Rejected("Document is read-only.");

        IReadOnlyList<LanguageClientTextEdit> edits = [];
        if (mgr is not null)
            edits = await mgr.RequestFormattingAsync(info.Session, info.TabSize, info.InsertSpaces, ct).ConfigureAwait(false);
        if (edits.Count == 0)
            edits = await QueryExtensionDocumentFormattingEditsAsync(
                info.Session.CanonicalUri,
                info.Session.Buffer.LanguageId,
                info.TabSize,
                info.InsertSpaces,
                ct).ConfigureAwait(false);
        if (edits.Count == 0)
            return LspWorkspaceEditApplyResult.Empty();

        var workspaceEdit = new LanguageClientWorkspaceEdit(
            DocumentEdits: [new LanguageClientDocumentTextEdits(info.Session.CanonicalUri, info.ExpectedVersion, edits)],
            ResourceOperations: []);

        return await ApplyLspWorkspaceEditAsync(
            workspaceEdit,
            source: "lsp.formatting",
            openModifiedUnopenedFilesInTab: false,
            cancellation: ct).ConfigureAwait(false);
    }

    // ---- Interactive Code Action Menu UI ----

    public Task<bool> OpenCodeActionsUiAsync(string? onlyKind = null, CancellationToken ct = default) =>
        OpenCodeActionsUiCoreAsync(target: null, onlyKind: onlyKind, ct: ct);

    internal Task<bool> OpenCodeActionsUiFromCommandAsync(CommandTarget? target, string? onlyKind, CancellationToken ct) =>
        OpenCodeActionsUiCoreAsync(target, onlyKind, ct);

    private async Task<bool> OpenCodeActionsUiCoreAsync(CommandTarget? target, string? onlyKind, CancellationToken ct)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return false;

        var expectedEpoch = WorkspaceEpoch;
        var captured = await InvokeOnUiAsync(() =>
        {
            var tab = ResolveTabForTargetOnUi(target);
            if (tab is null || tab.Session.IsDisposed || comparison.Peek()?.Tab == tab)
                return ((EditorTab Tab, Uri Uri, int StartLine, int StartCol, int EndLine, int EndCol, int Version, Point Anchor, Element? PrevFocus)?)null;

            if (IsTabReadOnlyOnUi(tab))
                return null;

            CloseEditorContextMenu(restoreFocus: false);
            CancelRenameInput(restoreFocus: false);
            tab.View?.HideSuggest();
            tab.View?.HideHover();

            var prevFocus = Root?.FocusManager.FocusedElement;
            var (startLine, startCol, endLine, endCol) = CaptureTabSelectionRangeOnUi(tab);
            var anchor = ComputeEditorOverlayAnchorOnUi(tab, startLine, startCol);
            return (tab, tab.Session.CanonicalUri, startLine, startCol, endLine, endCol, tab.Session.Buffer.Version, anchor, prevFocus);
        }, ct).ConfigureAwait(false);

        if (captured is not { } info)
            return false;

        CancellationTokenSource linkedCts;
        lock (lspUiQueryLock)
        {
            CancelAndDisposeCtsLocked(ref activeCodeActionQueryCts);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            activeCodeActionQueryCts = linkedCts;
        }

        IReadOnlyList<LanguageClientCodeAction> actions;
        try
        {
            actions = await RequestLspCodeActionsAsync(
                info.Uri,
                info.StartLine,
                info.StartCol,
                info.EndLine,
                info.EndCol,
                onlyKind,
                linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }

        if (linkedCts.IsCancellationRequested || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return false;

        return await InvokeOnUiAsync(() =>
        {
            if (linkedCts.IsCancellationRequested ||
                !WindowScope.IsActive ||
                WorkspaceEpoch != expectedEpoch ||
                info.Tab.Session.IsDisposed ||
                info.Tab.Session.Buffer.Version != info.Version)
            {
                return false;
            }

            if (actions.Count == 0)
            {
                codeActionMenu.Value = null;
                return false;
            }

            codeActionMenu.Value = new CodeActionMenuSession(
                info.Tab,
                info.Uri,
                actions,
                info.Anchor,
                info.PrevFocus);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public async Task<LspCodeActionApplyResult> SelectCodeActionAsync(int index, CancellationToken ct = default)
    {
        var captured = await InvokeOnUiAsync(() =>
        {
            var session = codeActionMenu.Peek();
            if (session is null)
                return ((CodeActionMenuSession Session, LanguageClientCodeAction Action)?)null;
            if (index < 0 || index >= session.Actions.Count)
                return null;

            var chosen = session.Actions[index];
            if (!string.IsNullOrWhiteSpace(chosen.DisabledReason))
                return null;

            codeActionMenu.Value = null;
            return (session, chosen);
        }, ct).ConfigureAwait(false);

        if (captured is not { } item)
            return LspCodeActionApplyResult.Failed("No selectable code action at the specified index.");

        var result = await ApplyLspCodeActionAsync(item.Session.DocumentUri, item.Action, ct).ConfigureAwait(false);

        if (WindowScope.IsActive && uiDispatcher.IsAlive)
        {
            await InvokeOnUiAsync(() =>
            {
                if (!result.Applied && !string.IsNullOrWhiteSpace(result.FailureReason))
                    error.Value = result.FailureReason;
                RestoreFocusAfterOverlayOnUi(item.Session.PreviousFocus, item.Session.TargetTab);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    public void CloseCodeActionMenu(bool restoreFocus = true)
    {
        lock (lspUiQueryLock)
            CancelAndDisposeCtsLocked(ref activeCodeActionQueryCts);

        if (!uiDispatcher.CheckAccess() && IsMounted)
            return;

        var existing = codeActionMenu.Peek();
        if (existing is null)
            return;

        codeActionMenu.Value = null;
        if (restoreFocus)
            RestoreFocusAfterOverlayOnUi(existing.PreviousFocus, existing.TargetTab);
    }

    // ---- Interactive Rename Input Box UI ----

    public Task<bool> OpenRenameUiAsync(CancellationToken ct = default) =>
        OpenRenameUiCoreAsync(target: null, ct: ct);

    internal Task<bool> OpenRenameUiFromCommandAsync(CommandTarget? target, CancellationToken ct) =>
        OpenRenameUiCoreAsync(target, ct);

    private async Task<bool> OpenRenameUiCoreAsync(CommandTarget? target, CancellationToken ct)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return false;

        var expectedEpoch = WorkspaceEpoch;
        var captured = await InvokeOnUiAsync(() =>
        {
            var tab = ResolveTabForTargetOnUi(target);
            if (tab is null || tab.Session.IsDisposed || comparison.Peek()?.Tab == tab)
                return ((EditorTab Tab, Uri Uri, int Line, int Col, int Version, Point Anchor, Element? PrevFocus, bool ReadOnly)?)null;

            CloseEditorContextMenu(restoreFocus: false);
            CloseCodeActionMenu(restoreFocus: false);
            tab.View?.HideSuggest();
            tab.View?.HideHover();

            bool readOnly = IsTabReadOnlyOnUi(tab);
            if (readOnly)
            {
                error.Value = L("renameSym.readOnly");
                return (tab, tab.Session.CanonicalUri, 1, 1, tab.Session.Buffer.Version, default(Point), (Element?)null, true);
            }

            var prevFocus = Root?.FocusManager.FocusedElement;
            var (line, col) = CaptureTabCursorPositionOnUi(tab);
            var anchor = ComputeEditorOverlayAnchorOnUi(tab, line, col);
            return (tab, tab.Session.CanonicalUri, line, col, tab.Session.Buffer.Version, anchor, prevFocus, false);
        }, ct).ConfigureAwait(false);

        if (captured is not { } info || info.ReadOnly)
            return false;

        CancellationTokenSource linkedCts;
        lock (lspUiQueryLock)
        {
            CancelAndDisposeCtsLocked(ref activeRenameQueryCts);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            activeRenameQueryCts = linkedCts;
        }

        LanguageClientPrepareRenameResult? prepared;
        try
        {
            prepared = await RequestLspPrepareRenameAsync(info.Uri, info.Line, info.Col, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }

        if (linkedCts.IsCancellationRequested || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return false;

        return await InvokeOnUiAsync(() =>
        {
            if (linkedCts.IsCancellationRequested ||
                !WindowScope.IsActive ||
                WorkspaceEpoch != expectedEpoch ||
                info.Tab.Session.IsDisposed ||
                info.Tab.Session.Buffer.Version != info.Version)
            {
                return false;
            }

            if (prepared is null)
            {
                renameInput.Value = null;
                error.Value = L("renameSym.notSupported");
                return false;
            }

            if (!prepared.CanRename)
            {
                renameInput.Value = null;
                error.Value = string.IsNullOrWhiteSpace(prepared.RejectReason)
                    ? L("renameSym.cannotRename")
                    : prepared.RejectReason;
                return false;
            }

            error.Value = null;
            renameInput.Value = new RenameInputSession(
                info.Tab,
                info.Uri,
                info.Line,
                info.Col,
                prepared.Placeholder ?? string.Empty,
                info.Anchor,
                info.PrevFocus);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public void SetRenameInputText(string text)
    {
        if (renameInput.Peek() is not { } session)
            return;

        if (uiDispatcher.CheckAccess() || !IsMounted)
        {
            session.Text.Value = text ?? string.Empty;
            session.InlineError.Value = null;
        }
        else
        {
            Post(() =>
            {
                if (ReferenceEquals(renameInput.Peek(), session))
                {
                    session.Text.Value = text ?? string.Empty;
                    session.InlineError.Value = null;
                }
            });
        }
    }

    public async Task<LspRenameExecutionResult> CommitRenameInputAsync(CancellationToken ct = default)
    {
        var captured = await InvokeOnUiAsync(() =>
        {
            var session = renameInput.Peek();
            if (session is null)
                return ((RenameInputSession Session, string NewName)?)null;

            if (session.IsSubmitting.Peek())
                return null;

            var candidate = session.Text.Peek().Trim();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                session.InlineError.Value = L("explorer.renameEmpty");
                return null;
            }

            session.InlineError.Value = null;
            session.IsSubmitting.Value = true;
            return (session, candidate);
        }, ct).ConfigureAwait(false);

        if (captured is not { } item)
            return LspRenameExecutionResult.Rejected("Rename input is not open or new name is empty.");

        var result = await ApplyLspRenameAsync(
            item.Session.DocumentUri,
            item.Session.LineNumber,
            item.Session.Column,
            item.NewName,
            ct).ConfigureAwait(false);

        if (WindowScope.IsActive && uiDispatcher.IsAlive)
        {
            await InvokeOnUiAsync(() =>
            {
                if (result.Applied)
                {
                    if (ReferenceEquals(renameInput.Peek(), item.Session))
                        renameInput.Value = null;
                    error.Value = null;
                    RestoreFocusAfterOverlayOnUi(item.Session.PreviousFocus, item.Session.TargetTab);
                }
                else
                {
                    if (ReferenceEquals(renameInput.Peek(), item.Session))
                    {
                        item.Session.IsSubmitting.Value = false;
                        item.Session.InlineError.Value = result.RejectReason ?? L("renameSym.failed");
                    }
                    if (!string.IsNullOrWhiteSpace(result.RejectReason))
                        error.Value = result.RejectReason;
                }
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    public void CancelRenameInput(bool restoreFocus = true)
    {
        lock (lspUiQueryLock)
            CancelAndDisposeCtsLocked(ref activeRenameQueryCts);

        if (!uiDispatcher.CheckAccess() && IsMounted)
            return;

        var existing = renameInput.Peek();
        if (existing is null)
            return;

        renameInput.Value = null;
        if (restoreFocus)
            RestoreFocusAfterOverlayOnUi(existing.PreviousFocus, existing.TargetTab);
    }

    // ---- Command helpers for References & Formatting ----

    internal async Task<IReadOnlyList<LanguageClientLocation>> GoToReferencesFromCommandAsync(
        CommandTarget? target,
        CancellationToken cancellation)
    {
        var expectedEpoch = WorkspaceEpoch;
        var captured = await InvokeOnUiAsync(() =>
        {
            var tab = ResolveTabForTargetOnUi(target);
            if (tab is null || tab.Session.IsDisposed || comparison.Peek()?.Tab == tab)
                return ((Uri Uri, int Line, int Column)?)null;

            var (line, col) = CaptureTabCursorPositionOnUi(tab);
            return (tab.Session.CanonicalUri, line, col);
        }, cancellation).ConfigureAwait(false);

        if (captured is not { } info)
            return [];

        var locations = await RequestLspReferencesAsync(info.Uri, info.Line, info.Column, includeDeclaration: true, ct: cancellation)
            .ConfigureAwait(false);
        if (locations.Count == 0 || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return locations;

        // Prefer navigating to a reference outside the exact cursor location when multiple references exist.
        var chosen = locations[0];
        var currentKey = WorkspaceLanguageServiceManager.NormalizeDocumentUriKey(info.Uri);
        for (int i = 0; i < locations.Count; i++)
        {
            var candidate = locations[i];
            if (!candidate.TargetUri.IsFile)
                continue;

            var candKey = WorkspaceLanguageServiceManager.NormalizeDocumentUriKey(candidate.TargetUri);
            if (!string.Equals(candKey, currentKey, StringComparison.Ordinal) ||
                candidate.StartLineNumber != info.Line)
            {
                chosen = candidate;
                break;
            }
        }

        if (chosen.TargetUri.IsFile)
        {
            var resolvedUri = FindOpenSessionByCanonicalOrRealUri(chosen.TargetUri)?.CanonicalUri ?? chosen.TargetUri;
            var targetRange = new CoreTextRange(
                chosen.StartLineNumber,
                chosen.StartColumn,
                chosen.EndLineNumber,
                chosen.EndColumn);

            await ShowDocumentFromExtensionCoreAsync(
                resolvedUri,
                viewColumn: ExtensionViewColumn.Active,
                preserveFocus: false,
                selection: targetRange,
                cancellation: cancellation).ConfigureAwait(false);
        }

        return locations;
    }

    internal async Task<LspWorkspaceEditApplyResult> FormatTargetDocumentFromCommandAsync(
        CommandTarget? target,
        CancellationToken cancellation)
    {
        var uri = await InvokeOnUiAsync(() =>
        {
            var tab = ResolveTabForTargetOnUi(target);
            if (tab is null || tab.Session.IsDisposed || comparison.Peek()?.Tab == tab)
                return null;
            return tab.Session.CanonicalUri;
        }, cancellation).ConfigureAwait(false);

        if (uri is null)
            return LspWorkspaceEditApplyResult.Rejected("No active editor to format.");

        var result = await FormatDocumentWithLspAsync(uri, cancellation).ConfigureAwait(false);
        if (!result.Applied && !string.IsNullOrWhiteSpace(result.FailureReason) && WindowScope.IsActive && uiDispatcher.IsAlive)
        {
            Post(() => error.Value = result.FailureReason);
        }
        return result;
    }

    // ---- EditorPane CodeEditor external handler bridges ----

    internal async Task<bool> ApplyArcWorkspaceEditFromEditorAsync(
        CodeEditorWorkspaceEdit edit,
        string source,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var lspEdit = edit.ToLanguageClientWorkspaceEdit();
        var result = await ApplyLspWorkspaceEditAsync(
            lspEdit,
            string.IsNullOrWhiteSpace(source) ? "editor" : source,
            openModifiedUnopenedFilesInTab: true,
            cancellation: cancellation).ConfigureAwait(false);

        if (!result.Applied && !string.IsNullOrWhiteSpace(result.FailureReason) && WindowScope.IsActive && uiDispatcher.IsAlive)
        {
            Post(() => error.Value = result.FailureReason);
        }

        return result.Applied;
    }

    internal async Task<bool> ExecuteArcLanguageCommandFromEditorAsync(
        Uri documentUri,
        CodeEditorCommand command,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(command);

        if (string.IsNullOrWhiteSpace(command.Id) || !WindowScope.IsActive || IsTeardownStarted)
            return false;

        if (!string.Equals(command.Id, LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.ShowReferencesCommandId, StringComparison.Ordinal) &&
            languageServices is { } mgr)
        {
            var lspCommand = command.ToLanguageClientCommand();
            var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
            if (session is not null && !session.IsDisposed)
            {
                if (await mgr.ExecuteServerCommandAsync(session, lspCommand, cancellation).ConfigureAwait(false))
                {
                    await DrainPendingServerApplyEditsAsync(cancellation).ConfigureAwait(false);
                    return true;
                }
            }
        }

        if (CommandService.Commands.TryGetDescriptor(command.Id, out _))
        {
            var cmdRes = await DispatchCommandAsync(
                command.Id,
                CommandOrigin.Api,
                target: null,
                args: command.Arguments,
                cancellation: cancellation).ConfigureAwait(false);
            return cmdRes.Succeeded;
        }

        return false;
    }

    // ---- Host callback for server-initiated workspace/applyEdit ----

    private Task<LanguageClientApplyEditResult> HandleLspServerApplyWorkspaceEditAsync(
        string serverId,
        long sessionWorkspaceEpoch,
        LanguageClientWorkspaceEdit edit,
        CancellationToken cancellation)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (reverseApplyEditLock)
            inFlightServerApplyEdits.Add(completion.Task);

        return RunServerApplyWorkspaceEditCoreAsync(serverId, sessionWorkspaceEpoch, edit, completion, cancellation);
    }

    private async Task<LanguageClientApplyEditResult> RunServerApplyWorkspaceEditCoreAsync(
        string serverId,
        long sessionWorkspaceEpoch,
        LanguageClientWorkspaceEdit edit,
        TaskCompletionSource completion,
        CancellationToken cancellation)
    {
        try
        {
            if (!WindowScope.IsActive || IsTeardownStarted)
                return new LanguageClientApplyEditResult(false, "Window is closed or tearing down.");

            if (WorkspaceEpoch != sessionWorkspaceEpoch)
                return new LanguageClientApplyEditResult(false, "Workspace changed before server workspace/applyEdit could be applied.");

            var applyResult = await ApplyLspWorkspaceEditAsync(
                edit,
                source: $"lsp.applyEdit:{serverId}",
                openModifiedUnopenedFilesInTab: true,
                cancellation: cancellation).ConfigureAwait(false);

            NotifyReverseApplyEditListeners(applyResult);
            return new LanguageClientApplyEditResult(
                Applied: applyResult.Applied,
                FailureReason: applyResult.FailureReason,
                FailedChange: applyResult.FailedOperationIndex);
        }
        finally
        {
            lock (reverseApplyEditLock)
                inFlightServerApplyEdits.Remove(completion.Task);
            completion.TrySetResult();
        }
    }

    private async Task DrainPendingServerApplyEditsAsync(CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();

            // Enqueue a strict FIFO UI-dispatcher barrier so any workspace/applyEdit request read
            // before the workspace/executeCommand response has entered HandleLspServerApplyWorkspaceEditAsync
            // and registered itself in inFlightServerApplyEdits.
            await PostUiQueueBarrierAsync(cancellation).ConfigureAwait(false);

            Task[] pending;
            lock (reverseApplyEditLock)
            {
                if (inFlightServerApplyEdits.Count == 0)
                    return;
                pending = [.. inFlightServerApplyEdits];
            }

            await Task.WhenAll(pending).WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private async Task PostUiQueueBarrierAsync(CancellationToken cancellation)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        if (dispatcher is not { } liveDispatcher)
            return;

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetimeReg = uiDispatcher.LifetimeToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            barrier);
        using var callerReg = cancellation.CanBeCanceled
            ? cancellation.Register(
                static state =>
                {
                    var (tcs, ct) = ((TaskCompletionSource, CancellationToken))state!;
                    tcs.TrySetCanceled(ct);
                },
                (barrier, cancellation))
            : default;

        try
        {
            liveDispatcher.Post(() => barrier.TrySetResult());
        }
        catch
        {
            barrier.TrySetResult();
            return;
        }

        await barrier.Task.ConfigureAwait(false);
    }

    // ---- Internal bridges used by LspWorkspaceEditCoordinator ----

    internal Uri? ResolveOpenSessionUriForLsp(Uri documentUri) =>
        FindOpenSessionByCanonicalOrRealUri(documentUri)?.CanonicalUri;

    internal EditorSession? FindOpenSessionForLspOnUi(Uri documentUri) =>
        FindOpenSessionByCanonicalOrRealUri(documentUri);

    internal bool HasAnyTabForSessionOnUi(EditorSession session) =>
        tabs.Peek().Any(t => ReferenceEquals(t.Session, session));

    internal EditorTab? GetCurrentActiveTabForLspOnUi() =>
        current.Peek();

    internal void RestoreActiveTabAfterBackgroundOpenOnUi(EditorTab tab)
    {
        if (!tab.Session.IsDisposed && tabs.Peek().Contains(tab))
            Activate(tab);
    }

    // ---- Parallel contract implementations for Workbench.Layout.cs & Workbench.LanguageServices.cs ----

    partial void AppendCodeActionAndRenameOverlays(NodeList children)
    {
        if (codeActionMenu.Value is { } caSession)
            children.Add(new CodeActionMenuOverlay(this, caSession) { Key = caSession });
        if (renameInput.Value is { } renSession)
            children.Add(new RenameInputOverlay(this, renSession) { Key = renSession });
    }

    partial void QueryCodeActionOrRenameOverlayOpen(ref bool isOpen)
    {
        if (IsCodeActionMenuOpen || IsRenameInputOpen)
            isOpen = true;
    }

    partial void CloseCodeActionAndRenameOverlaysOnTeardown()
    {
        CloseCodeActionMenu(restoreFocus: false);
        CancelRenameInput(restoreFocus: false);
    }

    // ---- Private helpers ----

    private void RegisterReverseApplyEditListener(Action<LspWorkspaceEditApplyResult> listener)
    {
        lock (reverseApplyEditLock)
            reverseApplyEditListeners.Add(listener);
    }

    private void UnregisterReverseApplyEditListener(Action<LspWorkspaceEditApplyResult> listener)
    {
        lock (reverseApplyEditLock)
            reverseApplyEditListeners.Remove(listener);
    }

    private void NotifyReverseApplyEditListeners(LspWorkspaceEditApplyResult result)
    {
        Action<LspWorkspaceEditApplyResult>[] snapshot;
        lock (reverseApplyEditLock)
        {
            if (reverseApplyEditListeners.Count == 0)
                return;
            snapshot = reverseApplyEditListeners.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            try { snapshot[i](result); }
            catch { }
        }
    }

    private static void MergeApplyResult(
        LspWorkspaceEditApplyResult source,
        List<Uri> modifiedFiles,
        List<Uri> openedUnopenedFiles,
        HashSet<string> seenModified,
        HashSet<string> seenOpened,
        ref int totalEditCount)
    {
        totalEditCount += source.TotalEditCount;
        for (int i = 0; i < source.ModifiedFiles.Count; i++)
        {
            var uri = source.ModifiedFiles[i];
            if (seenModified.Add(WorkspaceEditTransactionCoordinator.CanonicalUriKey(uri)))
                modifiedFiles.Add(uri);
        }
        for (int i = 0; i < source.OpenedUnopenedFiles.Count; i++)
        {
            var uri = source.OpenedUnopenedFiles[i];
            if (seenOpened.Add(WorkspaceEditTransactionCoordinator.CanonicalUriKey(uri)))
                openedUnopenedFiles.Add(uri);
        }
    }

    private static void CancelAndDisposeCtsLocked(ref CancellationTokenSource? cts)
    {
        var previous = cts;
        cts = null;
        if (previous is null)
            return;
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
        try { previous.Dispose(); } catch { }
    }

    private static void NormalizeRangeOrder(ref int startLine, ref int startCol, ref int endLine, ref int endCol)
    {
        if (startLine > endLine || (startLine == endLine && startCol > endCol))
        {
            (startLine, endLine) = (endLine, startLine);
            (startCol, endCol) = (endCol, startCol);
        }
    }

    private static (int Line, int Column) CaptureTabCursorPositionOnUi(EditorTab tab)
    {
        if (tab.View?.GetPosition() is { } pos)
            return (pos.LineNumber, pos.Column);
        if (tab.Selections.Count > 0)
            return (tab.Selections[0].PositionLineNumber, tab.Selections[0].PositionColumn);
        return (1, 1);
    }

    private static (int StartLine, int StartCol, int EndLine, int EndCol) CaptureTabSelectionRangeOnUi(EditorTab tab)
    {
        if (tab.View?.GetSelection() is { } sel)
        {
            int sl = sel.SelectionStartLineNumber;
            int sc = sel.SelectionStartColumn;
            int el = sel.PositionLineNumber;
            int ec = sel.PositionColumn;
            NormalizeRangeOrder(ref sl, ref sc, ref el, ref ec);
            return (sl, sc, el, ec);
        }

        if (tab.Selections.Count > 0)
        {
            var primary = tab.Selections[0];
            int sl = primary.SelectionStartLineNumber;
            int sc = primary.SelectionStartColumn;
            int el = primary.PositionLineNumber;
            int ec = primary.PositionColumn;
            NormalizeRangeOrder(ref sl, ref sc, ref el, ref ec);
            return (sl, sc, el, ec);
        }

        return (1, 1, 1, 1);
    }

    private static Point ComputeEditorOverlayAnchorOnUi(EditorTab tab, int lineNumber, int column)
    {
        float baseX = 120f;
        float baseY = 96f;
        if (tab.Group.Bounds.Current is { } groupEl)
        {
            var box = groupEl.GetBoundingClientRect();
            baseX = (float)box.X + 56f;
            baseY = (float)box.Y + 80f;
        }

        float offsetY = Math.Clamp((lineNumber - 1) * 19f, 0f, 260f);
        float offsetX = Math.Clamp((column - 1) * 7.5f, 0f, 320f);
        return new Point(baseX + offsetX, baseY + offsetY);
    }

    private void RestoreFocusAfterOverlayOnUi(Element? previousFocus, EditorTab? targetTab)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        if (prompt.Peek() is not null ||
            trustPrompt.Peek() is not null ||
            IsWorkspaceTrustPromptOpenOnUi ||
            quickPick.Peek() is not null ||
            palette.Peek() ||
            contextMenu.Peek() is not null ||
            IsCodeActionMenuOpen ||
            IsRenameInputOpen)
        {
            return;
        }

        if (targetTab is { Session.IsDisposed: false, View: { } targetView } &&
            ReferenceEquals(current.Peek(), targetTab))
        {
            targetView.FocusEditor();
            return;
        }

        if (previousFocus is { IsAttached: true })
            previousFocus.Focus();
        else
            ActiveEditor?.FocusEditor();
    }

    // ---- Native Code Action Menu Overlay ----

    private sealed partial class CodeActionMenuOverlay(Workbench owner, CodeActionMenuSession session) : Component
    {
        private readonly Ref<Element> menuRef = new();

        protected override void OnMount() => menuRef.Current?.Focus();

        private static int MoveSelectable(IReadOnlyList<LanguageClientCodeAction> actions, int current, int delta)
        {
            if (actions.Count == 0)
                return -1;

            int start = current < 0 || current >= actions.Count
                ? (delta > 0 ? -1 : 0)
                : current;

            for (int step = 1; step <= actions.Count; step++)
            {
                int next = ((start + step * delta) % actions.Count + actions.Count) % actions.Count;
                if (string.IsNullOrWhiteSpace(actions[next].DisabledReason))
                    return next;
            }

            return -1;
        }

        private void OnKeyDown(KeyEvent e)
        {
            if (e.IsRepeat)
            {
                e.PreventDefault();
                e.StopPropagation();
                return;
            }

            switch (e.PhysicalKey)
            {
                case PhysicalKey.Escape:
                    owner.CloseCodeActionMenu(restoreFocus: true);
                    break;

                case PhysicalKey.ArrowDown:
                    session.SelectedIndex.Value = MoveSelectable(session.Actions, session.SelectedIndex.Peek(), +1);
                    break;

                case PhysicalKey.ArrowUp:
                    session.SelectedIndex.Value = MoveSelectable(session.Actions, session.SelectedIndex.Peek(), -1);
                    break;

                case PhysicalKey.Enter:
                {
                    int idx = session.SelectedIndex.Peek();
                    if (idx >= 0 && idx < session.Actions.Count &&
                        string.IsNullOrWhiteSpace(session.Actions[idx].DisabledReason))
                    {
                        _ = owner.SelectCodeActionAsync(idx);
                    }
                    break;
                }

                default:
                    return;
            }

            e.PreventDefault();
            e.StopPropagation();
        }

        protected override Node Build()
        {
            var rootRect = owner.Root?.RootElement?.GetBoundingClientRect();
            double viewWidth = rootRect is { Width: > 0 } r1 ? r1.Width : 1360;
            double viewHeight = rootRect is { Height: > 0 } r2 ? r2.Height : 814;
            double menuWidth = 340;
            double estimatedHeight = Math.Min(360, Math.Max(48, session.Actions.Count * 26 + 32));
            double left = Math.Clamp(session.Anchor.X, 8, Math.Max(8, viewWidth - menuWidth - 8));
            double top = Math.Clamp(session.Anchor.Y, 8, Math.Max(8, viewHeight - estimatedHeight - 8));

            int activeIndex = session.SelectedIndex.Value;
            var rows = new NodeList();
            for (int i = 0; i < session.Actions.Count; i++)
            {
                int itemIndex = i;
                var action = session.Actions[i];
                bool disabled = !string.IsNullOrWhiteSpace(action.DisabledReason);
                bool active = i == activeIndex && !disabled;

                var labelText = action.IsPreferred ? $"★ {action.Title}" : action.Title;
                var rowChildren = new NodeList
                {
                    new Text(labelText) { Class = "wb-truncate wb-ctx-label" },
                };

                if (!string.IsNullOrWhiteSpace(action.Kind))
                {
                    var badge = new Text(action.Kind!) { Class = "wb-ctx-shortcut" };
                    badge.Attributes["data-slot"] = "code-action-kind";
                    rowChildren.Add(badge);
                }

                var cls = "wb-button wb-ctx-item" +
                          (disabled ? " wb-ctx-item-disabled" : active ? " wb-ctx-item-active" : "");

                var btn = new Button
                {
                    Key = $"ca:{i}:{action.Title}",
                    Class = cls,
                    OnPointerEnter = _ =>
                    {
                        if (!disabled)
                            session.SelectedIndex.Value = itemIndex;
                    },
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        if (!disabled)
                            _ = owner.SelectCodeActionAsync(itemIndex);
                    },
                    Children = rowChildren,
                };
                btn.Attributes["type"] = "button";
                btn.Attributes["role"] = "menuitem";
                btn.Attributes["data-slot"] = "code-action-item";
                btn.Attributes["data-index"] = i.ToString(CultureInfo.InvariantCulture);
                btn.Attributes["data-active"] = active ? "true" : "false";
                btn.Attributes["data-disabled"] = disabled ? "true" : "false";
                btn.Attributes["data-preferred"] = action.IsPreferred ? "true" : "false";
                if (!string.IsNullOrWhiteSpace(action.Kind))
                    btn.Attributes["data-kind"] = action.Kind!;
                btn.Attributes["aria-label"] = action.Title;
                btn.Attributes["title"] = disabled ? $"{action.Title} ({action.DisabledReason})" : action.Title;
                rows.Add(btn);
            }

            var menu = new Div
            {
                Ref = menuRef,
                TabIndex = 0,
                Class = "wb-ctx-menu wb-quickinput",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"left:{left:0.#}px;top:{top:0.#}px;min-width:260px;max-width:440px;"),
                OnClick = e => e.StopPropagation(),
                OnPointerDown = e => e.StopPropagation(),
                Children = rows,
            };
            menu.Attributes["data-slot"] = "code-action-menu";
            menu.Attributes["role"] = "menu";

            var overlay = new Div
            {
                Class = "wb-ctx-overlay",
                OnClick = _ => owner.CloseCodeActionMenu(restoreFocus: true),
                OnKeyDownCapture = OnKeyDown,
                Children = [menu],
            };
            overlay.Attributes["data-slot"] = "code-action-overlay";
            return overlay;
        }
    }

    // ---- Native Rename Input Overlay ----

    private sealed partial class RenameInputOverlay(Workbench owner, RenameInputSession session) : Component
    {
        private readonly Ref<Element> inputRef = new();

        protected override void OnMount() => inputRef.Current?.Focus();

        private void OnKeyDown(KeyEvent e)
        {
            if (e.IsRepeat)
                return;

            switch (e.PhysicalKey)
            {
                case PhysicalKey.Escape:
                    e.PreventDefault();
                    e.StopPropagation();
                    owner.CancelRenameInput(restoreFocus: true);
                    break;

                case PhysicalKey.Enter:
                    e.PreventDefault();
                    e.StopPropagation();
                    _ = owner.CommitRenameInputAsync();
                    break;
            }
        }

        protected override Node Build()
        {
            var rootRect = owner.Root?.RootElement?.GetBoundingClientRect();
            double viewWidth = rootRect is { Width: > 0 } r1 ? r1.Width : 1360;
            double viewHeight = rootRect is { Height: > 0 } r2 ? r2.Height : 814;
            double boxWidth = 320;
            double left = Math.Clamp(session.Anchor.X, 8, Math.Max(8, viewWidth - boxWidth - 8));
            double top = Math.Clamp(session.Anchor.Y, 8, Math.Max(8, viewHeight - 96));

            var currentText = session.Text.Value;
            var inlineErr = session.InlineError.Value;
            var submitting = session.IsSubmitting.Value;

            var inputControl = new AwA.Arc.Input
            {
                Ref = inputRef,
                Size = ControlSize.Small,
                Value = currentText,
                Placeholder = owner.L("renameSym.placeholder"),
                ValueChanged = text => owner.SetRenameInputText(text),
            };

            var commitBtn = ActionButton(
                owner.L("explorer.confirmRename"),
                "wb-ext-btn wb-ext-btn-primary",
                () =>
                {
                    if (!submitting)
                        _ = owner.CommitRenameInputAsync();
                },
                new Text(submitting ? owner.L("renameSym.applying") : owner.L("explorer.rename")));
            commitBtn.Attributes["data-slot"] = "rename-commit-button";

            var cancelBtn = ActionButton(
                owner.L("explorer.cancelRename"),
                "wb-ext-btn",
                () => owner.CancelRenameInput(restoreFocus: true),
                new Text(owner.L("explorer.cancel")));
            cancelBtn.Attributes["data-slot"] = "rename-cancel-button";

            var boxChildren = new NodeList
            {
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:6px;",
                    Children =
                    [
                        new Div { Style = "flex:1;min-width:0;", Children = [inputControl] },
                        commitBtn,
                        cancelBtn,
                    ],
                },
            };

            if (!string.IsNullOrWhiteSpace(inlineErr))
            {
                var errNode = new Div
                {
                    Class = "wb-qi-validation wb-qi-validation-error",
                    Children = [new Text(inlineErr!) { Class = "wb-qi-validation-text" }],
                };
                errNode.Attributes["data-slot"] = "rename-input-error";
                boxChildren.Add(errNode);
            }

            var box = new Div
            {
                Class = "wb-ctx-menu wb-quickinput",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"left:{left:0.#}px;top:{top:0.#}px;width:320px;max-width:360px;padding:6px;gap:5px;"),
                OnClick = e => e.StopPropagation(),
                OnPointerDown = e => e.StopPropagation(),
                Children = boxChildren,
            };
            box.Attributes["data-slot"] = "rename-input-box";

            var overlay = new Div
            {
                Class = "wb-ctx-overlay",
                OnClick = _ => owner.CancelRenameInput(restoreFocus: true),
                OnKeyDownCapture = OnKeyDown,
                Children = [box],
            };
            overlay.Attributes["data-slot"] = "rename-input-overlay";
            return overlay;
        }
    }
}
