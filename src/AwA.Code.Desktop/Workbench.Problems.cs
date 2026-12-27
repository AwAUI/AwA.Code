using System.Globalization;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using CoreTextRange = AwA.Code.Core.TextRange;

namespace AwA.Code.Desktop;

internal sealed record BottomPanelTabDescriptor(
    string Id,
    string Title,
    string AriaLabel);

public sealed partial class Workbench
{
    internal const string ProblemsBottomPanelTabId = "problems";
    internal const string OutputBottomPanelTabId = "output";
    internal const string DebugConsoleBottomPanelTabId = "debug-console";
    internal const string ReferencesBottomPanelTabId = "references";
    internal const string TerminalBottomPanelTabId = "terminal";
    internal const double DefaultBottomPanelHeight = 220;
    internal const double MinBottomPanelHeight = 110;
    internal const double MaxBottomPanelHeight = 560;

    internal IReadOnlyList<BottomPanelTabDescriptor> BottomPanelTabs =>
    [
        new BottomPanelTabDescriptor(ProblemsBottomPanelTabId, L("panel.problems"), L("panel.problemsPanel")),
        new BottomPanelTabDescriptor(OutputBottomPanelTabId, L("panel.output"), L("panel.outputPanel")),
        new BottomPanelTabDescriptor(DebugConsoleBottomPanelTabId, L("panel.debugConsole"), L("panel.debugConsolePanel")),
        new BottomPanelTabDescriptor(ReferencesBottomPanelTabId, L("panel.references"), L("panel.referencesPanel")),
        new BottomPanelTabDescriptor(TerminalBottomPanelTabId, L("panel.terminal"), L("panel.terminalPanel")),
    ];

    private static class PanelBottomIconHolder
    {
        internal static readonly SvgDocument Value = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" " +
            "fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.75\" stroke-linecap=\"round\" stroke-linejoin=\"round\">" +
            "<path d=\"M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1 -2 2h-14a2 2 0 0 1 -2 -2v-14a2 2 0 0 1 2 -2z M3 15h18\"/></svg>");
    }

    internal static SvgDocument PanelBottomIcon => PanelBottomIconHolder.Value;

    private readonly State<bool> bottomPanelOpen = new(false);
    private readonly State<string> activeBottomPanelTab = new(ProblemsBottomPanelTabId);
    private readonly State<double> bottomPanelHeight = new(DefaultBottomPanelHeight);
    private readonly State<bool> bottomPanelMaximized = new(false);
    private readonly State<bool> panelSashDragging = new(false);

    private readonly State<WorkspaceDiagnosticCounts> problemCounts = new(WorkspaceDiagnosticCounts.Empty);
    private readonly State<long> problemsStoreRevision = new(0);
    private readonly State<string> problemsFilterText = new("");
    private readonly State<bool> problemsShowErrors = new(true);
    private readonly State<bool> problemsShowWarnings = new(true);
    private readonly State<bool> problemsShowInformation = new(true);
    private readonly State<bool> problemsShowHints = new(true);
    private readonly State<bool> problemsCurrentFileOnly = new(false);
    private readonly State<bool> problemsFlatView = new(false);
    private readonly State<HashSet<string>> collapsedProblemFileGroups = new(new HashSet<string>(StringComparer.Ordinal));
    private readonly State<string?> selectedProblemItemKey = new((string?)null);

    private readonly Ref<Element> centerAreaRef = new();
    private readonly Ref<Element> bottomPanelRef = new();

    private readonly record struct ProblemsSnapshotCacheKey(
        WorkspaceDiagnosticStore Store,
        long StoreRevision,
        string SearchText,
        bool IncludeErrors,
        bool IncludeWarnings,
        bool IncludeInformation,
        bool IncludeHints,
        bool CurrentFileOnly,
        string? CurrentFileUriKey);

    private sealed record CachedProblemsSnapshot(
        ProblemsSnapshotCacheKey Key,
        WorkspaceDiagnosticSnapshot Snapshot);

    private WorkspaceDiagnosticStore? subscribedDiagnosticStore;
    private CachedProblemsSnapshot? cachedProblemsSnapshot;
    private long? panelResizePointer;
    private double panelResizeStartY;
    private double panelResizeStartHeight;
    private double preMaximizeBottomPanelHeight = DefaultBottomPanelHeight;
    private int problemsPanelInitialized;
    private int problemsPanelDetached;
    private int diagnosticUiSyncScheduled;

    internal State<string> ActiveBottomPanelTabState => activeBottomPanelTab;
    internal State<double> BottomPanelHeightState => bottomPanelHeight;
    internal State<bool> BottomPanelMaximizedState => bottomPanelMaximized;
    internal State<bool> PanelSashDraggingState => panelSashDragging;
    internal State<WorkspaceDiagnosticCounts> ProblemCountsState => problemCounts;
    internal State<long> ProblemsStoreRevisionState => problemsStoreRevision;
    internal State<string> ProblemsFilterTextState => problemsFilterText;
    internal State<bool> ProblemsShowErrorsState => problemsShowErrors;
    internal State<bool> ProblemsShowWarningsState => problemsShowWarnings;
    internal State<bool> ProblemsShowInformationState => problemsShowInformation;
    internal State<bool> ProblemsShowHintsState => problemsShowHints;
    internal State<bool> ProblemsCurrentFileOnlyState => problemsCurrentFileOnly;
    internal State<bool> ProblemsFlatViewState => problemsFlatView;
    internal State<HashSet<string>> CollapsedProblemFileGroupsState => collapsedProblemFileGroups;
    internal State<string?> SelectedProblemItemKeyState => selectedProblemItemKey;
    internal State<EditorTab?> ActiveTabState => current;
    internal State<string> WorkspaceFolderState => folder;
    internal Ref<Element> BottomPanelRef => bottomPanelRef;

    public bool IsBottomPanelOpen => bottomPanelOpen.Peek();

    public string ActiveBottomPanelTab => activeBottomPanelTab.Peek();

    public double BottomPanelHeight => bottomPanelHeight.Peek();

    public bool IsProblemsFlatView => problemsFlatView.Peek();

    public WorkspaceDiagnosticCounts ProblemCounts => (subscribedDiagnosticStore ?? DiagnosticStore).GetCounts();

    internal bool CurrentProblemsAutoReveal =>
        ConfigurationSnapshot.Get<bool>("problems.autoReveal", fallback: true);

    internal void RevealActiveFileProblemsIfEnabledOnUi(EditorTab? tab)
    {
        if (tab is null || tab.Session.IsDisposed || Volatile.Read(ref problemsPanelDetached) != 0)
            return;

        if (!CurrentProblemsAutoReveal)
            return;

        var uriKey = WorkspaceEditTransactionCoordinator.CanonicalUriKey(tab.Session.CanonicalUri);
        var snapshot = GetProblemsSnapshot();
        WorkspaceDiagnosticFileGroup? matchingGroup = null;
        for (int i = 0; i < snapshot.FileGroups.Count; i++)
        {
            if (string.Equals(snapshot.FileGroups[i].CanonicalUriKey, uriKey, StringComparison.Ordinal))
            {
                matchingGroup = snapshot.FileGroups[i];
                break;
            }
        }

        if (matchingGroup is null || matchingGroup.Items.Count == 0)
            return;

        var collapsed = collapsedProblemFileGroups.Peek();
        if (collapsed.Contains(uriKey))
        {
            var nextCollapsed = new HashSet<string>(collapsed, StringComparer.Ordinal);
            nextCollapsed.Remove(uriKey);
            collapsedProblemFileGroups.Value = nextCollapsed;
        }

        var currentSelected = selectedProblemItemKey.Peek();
        if (string.IsNullOrEmpty(currentSelected) || !currentSelected.StartsWith(uriKey + "|", StringComparison.Ordinal))
        {
            selectedProblemItemKey.Value = BuildProblemItemKey(matchingGroup.Items[0], ordinal: 0);
        }
    }

    partial void InitializeProblemsPanel()
    {
        if (Interlocked.Exchange(ref problemsPanelInitialized, 1) != 0)
            return;

        var store = DiagnosticStore;
        subscribedDiagnosticStore = store;
        store.Changed += OnDiagnosticStoreChanged;

        if (uiDispatcher.CheckAccess())
            SyncDiagnosticsFromStoreOnUi();
        else
            ScheduleProblemsUiSync();
    }

    partial void DetachProblemsPanel()
    {
        if (Interlocked.Exchange(ref problemsPanelDetached, 1) != 0)
            return;

        var store = Interlocked.Exchange(ref subscribedDiagnosticStore, null);
        if (store is not null)
            store.Changed -= OnDiagnosticStoreChanged;
        InvalidateProblemsSnapshotCache();
    }

    internal void InvalidateProblemsSnapshotCache() =>
        Volatile.Write(ref cachedProblemsSnapshot, null);

    partial void OnProblemsWorkspaceChanged(long workspaceEpoch)
    {
        InvalidateProblemsSnapshotCache();
        void ResetOnUi()
        {
            if (Volatile.Read(ref problemsPanelDetached) != 0 || WorkspaceEpoch != workspaceEpoch)
                return;

            if (collapsedProblemFileGroups.Peek().Count > 0)
                collapsedProblemFileGroups.Value = new HashSet<string>(StringComparer.Ordinal);
            if (selectedProblemItemKey.Peek() is not null)
                selectedProblemItemKey.Value = null;

            SyncDiagnosticsFromStoreOnUi();
        }

        if (uiDispatcher.CheckAccess())
            ResetOnUi();
        else
            Post(ResetOnUi);
    }

    public WorkspaceDiagnosticSnapshot GetProblemsSnapshot()
    {
        var store = subscribedDiagnosticStore ?? DiagnosticStore;
        long storeRevision = store.Revision;
        string searchText = problemsFilterText.Peek();
        bool includeErrors = problemsShowErrors.Peek();
        bool includeWarnings = problemsShowWarnings.Peek();
        bool includeInformation = problemsShowInformation.Peek();
        bool includeHints = problemsShowHints.Peek();
        bool currentFileOnly = problemsCurrentFileOnly.Peek();

        Uri? currentFileUri = null;
        string? currentFileUriKey = null;
        bool missingActiveFile = false;

        if (currentFileOnly)
        {
            var activeTab = current.Peek();
            if (activeTab is null || activeTab.Session.IsDisposed)
            {
                missingActiveFile = true;
            }
            else
            {
                currentFileUri = activeTab.Session.CanonicalUri;
                currentFileUriKey = currentFileUri.AbsoluteUri;
            }
        }

        var cacheKey = new ProblemsSnapshotCacheKey(
            Store: store,
            StoreRevision: storeRevision,
            SearchText: searchText,
            IncludeErrors: includeErrors,
            IncludeWarnings: includeWarnings,
            IncludeInformation: includeInformation,
            IncludeHints: includeHints,
            CurrentFileOnly: currentFileOnly,
            CurrentFileUriKey: currentFileUriKey);

        var cached = Volatile.Read(ref cachedProblemsSnapshot);
        if (cached is not null && cached.Key == cacheKey)
            return cached.Snapshot;

        WorkspaceDiagnosticSnapshot computed;
        if (missingActiveFile)
        {
            computed = new WorkspaceDiagnosticSnapshot(
                Revision: storeRevision,
                TotalCounts: store.GetCounts(),
                FilteredCounts: WorkspaceDiagnosticCounts.Empty,
                FileGroups: [],
                FlatItems: []);
        }
        else
        {
            var filter = new WorkspaceDiagnosticFilter(
                SearchText: searchText,
                IncludeErrors: includeErrors,
                IncludeWarnings: includeWarnings,
                IncludeInformation: includeInformation,
                IncludeHints: includeHints,
                CurrentFileOnlyUri: currentFileUri);

            computed = store.GetSnapshot(filter);
        }

        // Only cache when store revision did not advance mid-query.
        if (store.Revision == storeRevision)
            Volatile.Write(ref cachedProblemsSnapshot, new CachedProblemsSnapshot(cacheKey, computed));

        return computed;
    }

    public void ToggleBottomPanel() => RunProblemsUiMutation(() =>
    {
        if (bottomPanelOpen.Peek())
        {
            CloseBottomPanelOnUi();
        }
        else
        {
            var tab = activeBottomPanelTab.Peek();
            OpenBottomPanelOnUi(tab);
            if (string.Equals(tab, TerminalBottomPanelTabId, StringComparison.Ordinal))
                EnsureDefaultTerminalCreatedFromUi();
        }
    });

    public void OpenBottomPanelTab(string tabId)
    {
        var normalized = NormalizeBottomPanelTabId(tabId);
        RunProblemsUiMutation(() => OpenBottomPanelOnUi(normalized));
    }

    public void ToggleBottomPanelTab(string tabId)
    {
        var normalized = NormalizeBottomPanelTabId(tabId);
        RunProblemsUiMutation(() =>
        {
            if (bottomPanelOpen.Peek() &&
                string.Equals(activeBottomPanelTab.Peek(), normalized, StringComparison.Ordinal))
            {
                CloseBottomPanelOnUi();
            }
            else
            {
                OpenBottomPanelOnUi(normalized);
                if (string.Equals(normalized, TerminalBottomPanelTabId, StringComparison.Ordinal))
                    EnsureDefaultTerminalCreatedFromUi();
            }
        });
    }

    public void OpenProblemsPanel() => OpenBottomPanelTab(ProblemsBottomPanelTabId);

    public void CloseBottomPanel() => RunProblemsUiMutation(CloseBottomPanelOnUi);

    public void SetProblemsFilterText(string? searchText) => RunProblemsUiMutation(() =>
    {
        var normalized = searchText ?? "";
        if (!string.Equals(problemsFilterText.Peek(), normalized, StringComparison.Ordinal))
            problemsFilterText.Value = normalized;
    });

    public void SetProblemsSeverityFilter(
        bool? errors = null,
        bool? warnings = null,
        bool? information = null,
        bool? hints = null) => RunProblemsUiMutation(() =>
    {
        if (errors.HasValue && problemsShowErrors.Peek() != errors.Value)
            problemsShowErrors.Value = errors.Value;
        if (warnings.HasValue && problemsShowWarnings.Peek() != warnings.Value)
            problemsShowWarnings.Value = warnings.Value;
        if (information.HasValue && problemsShowInformation.Peek() != information.Value)
            problemsShowInformation.Value = information.Value;
        if (hints.HasValue && problemsShowHints.Peek() != hints.Value)
            problemsShowHints.Value = hints.Value;
    });

    public void SetProblemsCurrentFileOnly(bool currentFileOnly) => RunProblemsUiMutation(() =>
    {
        if (problemsCurrentFileOnly.Peek() != currentFileOnly)
            problemsCurrentFileOnly.Value = currentFileOnly;
    });

    public void SetProblemsFlatView(bool flatView) => RunProblemsUiMutation(() =>
    {
        if (problemsFlatView.Peek() != flatView)
            problemsFlatView.Value = flatView;
    });

    public void ToggleProblemsFlatView() => RunProblemsUiMutation(() =>
    {
        problemsFlatView.Value = !problemsFlatView.Peek();
    });

    public void ToggleProblemsFileGroupCollapsed(string canonicalUriKey)
    {
        if (string.IsNullOrWhiteSpace(canonicalUriKey))
            return;

        RunProblemsUiMutation(() =>
        {
            var next = new HashSet<string>(collapsedProblemFileGroups.Peek(), StringComparer.Ordinal);
            if (!next.Remove(canonicalUriKey))
                next.Add(canonicalUriKey);
            collapsedProblemFileGroups.Value = next;
        });
    }

    public bool AreAllProblemFileGroupsCollapsed()
    {
        var snapshot = GetProblemsSnapshot();
        if (snapshot.FileGroups.Count == 0)
            return false;

        var collapsed = collapsedProblemFileGroups.Peek();
        if (collapsed.Count < snapshot.FileGroups.Count)
            return false;

        for (int i = 0; i < snapshot.FileGroups.Count; i++)
        {
            if (!collapsed.Contains(snapshot.FileGroups[i].CanonicalUriKey))
                return false;
        }

        return true;
    }

    public void CollapseAllProblemFileGroups() => RunProblemsUiMutation(() =>
    {
        var snapshot = GetProblemsSnapshot();
        var next = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < snapshot.FileGroups.Count; i++)
            next.Add(snapshot.FileGroups[i].CanonicalUriKey);
        collapsedProblemFileGroups.Value = next;
    });

    public void ExpandAllProblemFileGroups() => RunProblemsUiMutation(() =>
    {
        if (collapsedProblemFileGroups.Peek().Count > 0)
            collapsedProblemFileGroups.Value = new HashSet<string>(StringComparer.Ordinal);
    });

    public void ToggleCollapseAllProblemFileGroups() => RunProblemsUiMutation(() =>
    {
        if (AreAllProblemFileGroupsCollapsed())
        {
            if (collapsedProblemFileGroups.Peek().Count > 0)
                collapsedProblemFileGroups.Value = new HashSet<string>(StringComparer.Ordinal);
        }
        else
        {
            var snapshot = GetProblemsSnapshot();
            var next = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.FileGroups.Count; i++)
                next.Add(snapshot.FileGroups[i].CanonicalUriKey);
            collapsedProblemFileGroups.Value = next;
        }
    });

    public static string FormatDiagnosticCopyText(WorkspaceDiagnosticItem item, string? workspaceRoot = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        var severity = item.Severity switch
        {
            WorkspaceDiagnosticSeverity.Error => "Error",
            WorkspaceDiagnosticSeverity.Warning => "Warning",
            WorkspaceDiagnosticSeverity.Information => "Info",
            _ => "Hint",
        };

        string fileDisplay = FormatDiagnosticFileDisplay(item.DocumentUri, workspaceRoot);
        var sourceAndCode = ProblemsPanel.FormatSourceAndCode(item);
        return string.IsNullOrEmpty(sourceAndCode)
            ? $"[{severity}] {fileDisplay}({item.StartLineNumber},{item.StartColumn}): {item.Message}"
            : $"[{severity}] {fileDisplay}({item.StartLineNumber},{item.StartColumn}): {item.Message} [{sourceAndCode}]";
    }

    public string CopyProblemMessageOnUi(WorkspaceDiagnosticItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var formatted = FormatDiagnosticCopyText(item, folder.Peek());
        LastCopiedClipboardText = formatted;

        try
        {
            if (Root?.Input.Clipboard is { } clipboard)
                _ = clipboard.SetTextAsync(formatted);
        }
        catch
        {
            // Headless test hosts may not expose a native OS clipboard.
        }

        return formatted;
    }

    public async Task<bool> QuickFixProblemAsync(WorkspaceDiagnosticItem item, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var navigated = await NavigateToProblemAsync(item, cancellation).ConfigureAwait(false);
        if (!navigated || !WindowScope.IsActive || !uiDispatcher.IsAlive || cancellation.IsCancellationRequested)
            return false;

        bool openedWorkbenchMenu = false;
        try
        {
            openedWorkbenchMenu = await OpenCodeActionsUiAsync(onlyKind: null, ct: cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            openedWorkbenchMenu = false;
        }

        if (!openedWorkbenchMenu && WindowScope.IsActive && uiDispatcher.IsAlive && !cancellation.IsCancellationRequested)
        {
            try
            {
                var editor = await InvokeOnUiAsync(() => ActiveEditor, cancellation).ConfigureAwait(false);
                if (editor is not null)
                    await editor.TriggerCodeActionAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch
            {
                // Editor may have no code action provider registered for this language.
            }
        }

        return true;
    }

    internal void TriggerQuickFixProblem(WorkspaceDiagnosticItem item)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "problems.quickfix",
            QuickFixProblemFromUiAsync(item),
            WorkspaceEpoch);
    }

    public async Task<bool> NavigateToProblemAsync(WorkspaceDiagnosticItem item, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || cancellation.IsCancellationRequested)
            return false;

        if (!item.DocumentUri.IsFile)
            return false;

        var expectedEpoch = WorkspaceEpoch;
        Uri resolvedTargetUri;
        try
        {
            resolvedTargetUri = await InvokeOnUiAsync(
                () => FindOpenSessionByCanonicalOrRealUri(item.DocumentUri)?.CanonicalUri ?? item.DocumentUri,
                cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || cancellation.IsCancellationRequested)
            return false;

        int startLine = Math.Max(1, item.StartLineNumber);
        int startCol = Math.Max(1, item.StartColumn);
        int endLine = Math.Max(startLine, item.EndLineNumber);
        int endCol = endLine == startLine
            ? Math.Max(startCol, item.EndColumn)
            : Math.Max(1, item.EndColumn);

        var targetRange = new CoreTextRange(startLine, startCol, endLine, endCol);

        EditorTab shown;
        try
        {
            shown = await ShowDocumentFromExtensionCoreAsync(
                resolvedTargetUri,
                viewColumn: ExtensionViewColumn.Active,
                preserveFocus: false,
                selection: targetRange,
                cancellation: cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || shown.Session.IsDisposed)
            return false;

        try
        {
            await InvokeOnUiAsync(() =>
            {
                if (shown.Session.IsDisposed || WorkspaceEpoch != expectedEpoch)
                    return false;

                selectedProblemItemKey.Value = BuildProblemItemKey(item);

                int lineCount = Math.Max(1, shown.Session.Buffer.LineCount);
                int clampedStartLine = Math.Clamp(startLine, 1, lineCount);
                int clampedEndLine = Math.Clamp(endLine, clampedStartLine, lineCount);
                int clampedStartCol = Math.Clamp(startCol, 1, shown.Session.Buffer.GetLineContent(clampedStartLine).Length + 1);
                int clampedEndCol = Math.Clamp(endCol, 1, shown.Session.Buffer.GetLineContent(clampedEndLine).Length + 1);
                if (clampedEndLine == clampedStartLine && clampedEndCol < clampedStartCol)
                    clampedEndCol = clampedStartCol;

                if (shown.View is { } liveEditor)
                {
                    liveEditor.RevealRangeInCenterIfOutsideViewport(
                        new AwA.Arc.Editor.TextRange(clampedStartLine, clampedStartCol, clampedEndLine, clampedEndCol));
                    liveEditor.FocusEditor();
                }
                else
                {
                    var pendingSelections = shown.Selections.Count > 0
                        ? shown.Selections
                        : [new ExtensionSelection(clampedStartLine, clampedStartCol, clampedEndLine, clampedEndCol)];
                    shown.RestoreViewState(new EditorViewStateSnapshot(
                        Selections: pendingSelections,
                        RevealLineNumber: clampedStartLine,
                        ArcViewState: null));
                }

                return true;
            }, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        return shown.EditorId is not null;
    }

    public async Task<bool> NavigateToNextProblemAsync(
        bool backwards = false,
        bool currentFileOnly = false,
        CancellationToken cancellation = default)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || cancellation.IsCancellationRequested)
            return false;

        (Uri? CurrentUri, int Line, int Column) cursorState;
        try
        {
            cursorState = await InvokeOnUiAsync(() =>
            {
                var tab = current.Peek();
                if (tab is null || tab.Session.IsDisposed)
                    return ((Uri?)null, 1, 1);

                var (line, col) = GetActiveSelectionStartPositionOnUi(tab);
                return ((Uri?)tab.Session.CanonicalUri, line, col);
            }, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        var store = subscribedDiagnosticStore ?? DiagnosticStore;
        var next = store.FindNextDiagnostic(
            currentDocumentUri: cursorState.CurrentUri,
            currentLine: cursorState.Line,
            currentColumn: cursorState.Column,
            backwards: backwards,
            currentFileOnly: currentFileOnly,
            filter: null);

        if (next is null)
            return false;

        return await NavigateToProblemAsync(next, cancellation).ConfigureAwait(false);
    }

    internal void SelectBottomPanelTab(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId))
            return;

        var normalized = NormalizeBottomPanelTabId(tabId);
        OpenBottomPanelTab(normalized);
        if (string.Equals(normalized, TerminalBottomPanelTabId, StringComparison.Ordinal))
            EnsureDefaultTerminalCreatedFromUi();
    }

    internal void ToggleProblemsPanelFromStatusBar() => ToggleBottomPanelTab(ProblemsBottomPanelTabId);

    internal Node? GetTerminalPanelBodyOnUi()
    {
        AwAUI.UI.Node? body = null;
        BuildTerminalPanelBody(ref body);
        return body;
    }

    internal Node? GetTerminalPanelHeaderActionsOnUi()
    {
        AwAUI.UI.Node? actions = null;
        BuildTerminalPanelHeaderActions(ref actions);
        return actions;
    }

    internal void ToggleTerminalFromCommandOnUi() => HandleToggleTerminalCommand();

    internal void NewTerminalFromCommandOnUi() => HandleNewTerminalCommand();

    internal void ClearProblemsFilters() => RunProblemsUiMutation(() =>
    {
        problemsFilterText.Value = "";
        problemsShowErrors.Value = true;
        problemsShowWarnings.Value = true;
        problemsShowInformation.Value = true;
        problemsShowHints.Value = true;
        problemsCurrentFileOnly.Value = false;
    });

    internal void ToggleBottomPanelMaximized() => RunProblemsUiMutation(() =>
    {
        if (!bottomPanelOpen.Peek())
            return;

        if (bottomPanelMaximized.Peek())
        {
            bottomPanelMaximized.Value = false;
            bottomPanelHeight.Value = Math.Clamp(preMaximizeBottomPanelHeight, MinBottomPanelHeight, MaxBottomPanelHeight);
        }
        else
        {
            preMaximizeBottomPanelHeight = bottomPanelHeight.Peek();
            bottomPanelMaximized.Value = true;
            bottomPanelHeight.Value = ResolveMaxBottomPanelHeight();
        }
    });

    internal void StartBottomPanelResize(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left)
            return;

        panelResizePointer = e.PointerId;
        panelResizeStartY = e.Position.Y;
        panelResizeStartHeight = bottomPanelRef.Current is { } panelEl && panelEl.GetBoundingClientRect().Height > 0
            ? panelEl.GetBoundingClientRect().Height
            : bottomPanelHeight.Peek();
        panelSashDragging.Value = true;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
    }

    internal void MoveBottomPanelResize(PointerEvent e)
    {
        if (panelResizePointer != e.PointerId)
            return;

        double deltaY = panelResizeStartY - e.Position.Y;
        double maxAllowed = ResolveMaxBottomPanelHeight();
        double nextHeight = Math.Clamp(Math.Round(panelResizeStartHeight + deltaY), MinBottomPanelHeight, maxAllowed);
        if (bottomPanelMaximized.Peek())
            bottomPanelMaximized.Value = false;
        if (Math.Abs(bottomPanelHeight.Peek() - nextHeight) >= 0.5)
            bottomPanelHeight.Value = nextHeight;
    }

    internal void EndBottomPanelResize(PointerEvent e)
    {
        if (panelResizePointer != e.PointerId)
            return;

        panelResizePointer = null;
        panelSashDragging.Value = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
    }

    internal void TriggerNavigateToProblem(WorkspaceDiagnosticItem item)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "problems.navigate",
            NavigateToProblemFromUiAsync(item),
            WorkspaceEpoch);
    }

    internal Node? BuildBottomPanel() =>
        bottomPanelOpen.Value ? new BottomPanelHost(this) : null;

    internal Node BuildStatusBarProblemsButton() =>
        new StatusBarProblemsButton(this);

    internal static string BuildProblemItemKey(WorkspaceDiagnosticItem item, int? ordinal = null) =>
        ordinal.HasValue
            ? $"{item.CanonicalUriKey}|{item.ProviderId}|{item.StartLineNumber}:{item.StartColumn}-{item.EndLineNumber}:{item.EndColumn}|{(int)item.Severity}|{item.Code}|{item.Message}|#{ordinal.Value.ToString(CultureInfo.InvariantCulture)}"
            : $"{item.CanonicalUriKey}|{item.ProviderId}|{item.StartLineNumber}:{item.StartColumn}-{item.EndLineNumber}:{item.EndColumn}|{(int)item.Severity}|{item.Code}|{item.Message}";

    internal static string FormatDiagnosticFileDisplay(Uri documentUri, string? workspaceRoot)
    {
        if (!documentUri.IsFile)
            return documentUri.ToString();

        var localPath = documentUri.LocalPath;
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var rel = Path.GetRelativePath(workspaceRoot, localPath);
            if (!rel.StartsWith("..", StringComparison.Ordinal))
                return rel.Replace('\\', '/');

            var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
            var realLocal = LanguageServerConfigParser.NormalizePathWithRealTarget(localPath);
            var realRel = Path.GetRelativePath(realRoot, realLocal);
            if (!realRel.StartsWith("..", StringComparison.Ordinal))
                return realRel.Replace('\\', '/');
        }

        var fileName = Path.GetFileName(localPath);
        return string.IsNullOrEmpty(fileName) ? localPath : fileName;
    }

    private async Task NavigateToProblemFromUiAsync(WorkspaceDiagnosticItem item)
    {
        try
        {
            await NavigateToProblemAsync(item, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled on close or workspace switch.
        }
        catch (Exception ex)
        {
            Post(() => error.Value = ex.Message);
        }
    }

    private async Task QuickFixProblemFromUiAsync(WorkspaceDiagnosticItem item)
    {
        try
        {
            await QuickFixProblemAsync(item, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled on close or workspace switch.
        }
        catch (Exception ex)
        {
            Post(() => error.Value = ex.Message);
        }
    }

    private void OpenBottomPanelOnUi(string tabId)
    {
        var resolvedTab = NormalizeBottomPanelTabId(tabId);
        if (!string.Equals(activeBottomPanelTab.Peek(), resolvedTab, StringComparison.Ordinal))
            activeBottomPanelTab.Value = resolvedTab;
        if (!bottomPanelOpen.Peek())
            bottomPanelOpen.Value = true;
        SyncDiagnosticsFromStoreOnUi();
    }

    private static string NormalizeBottomPanelTabId(string? tabId) =>
        string.IsNullOrWhiteSpace(tabId) ? ProblemsBottomPanelTabId : tabId.Trim();

    private void CloseBottomPanelOnUi()
    {
        bool restoreEditorFocus = IsFocusedInsideBottomPanelOnUi();
        if (bottomPanelMaximized.Peek())
            bottomPanelMaximized.Value = false;
        if (bottomPanelOpen.Peek())
            bottomPanelOpen.Value = false;

        if (restoreEditorFocus &&
            !IsQuickOpenOpenOnUi &&
            prompt.Peek() is null &&
            trustPrompt.Peek() is null &&
            !IsWorkspaceTrustPromptOpenOnUi &&
            quickPick.Peek() is null &&
            contextMenu.Peek() is null &&
            !palette.Peek())
        {
            bool overlayOpen = false;
            QueryCodeActionOrRenameOverlayOpen(ref overlayOpen);
            if (!overlayOpen)
                ActiveEditor?.FocusEditor();
        }
    }

    private double ResolveMaxBottomPanelHeight()
    {
        double maxAllowed = MaxBottomPanelHeight;
        if (centerAreaRef.Current is { } centerEl)
        {
            var area = centerEl.GetBoundingClientRect();
            if (area.Height > MinBottomPanelHeight + 120)
                maxAllowed = Math.Min(MaxBottomPanelHeight, Math.Round(area.Height - 120));
        }

        return Math.Clamp(maxAllowed, MinBottomPanelHeight, MaxBottomPanelHeight);
    }

    private bool IsFocusedInsideBottomPanelOnUi()
    {
        var focused = Root?.FocusManager.FocusedElement;
        if (focused is null)
            return false;

        if (bottomPanelRef.Current is { } panelEl && panelEl.IsInclusiveAncestorOf(focused))
            return true;

        var cursor = focused;
        while (cursor is not null)
        {
            if (string.Equals(cursor.GetAttribute("data-slot"), "bottom-panel", StringComparison.Ordinal) ||
                cursor.Classes.Contains("wb-panel"))
            {
                return true;
            }
            cursor = cursor.Parent;
        }

        return false;
    }

    private void OnDiagnosticStoreChanged(WorkspaceDiagnosticChangeEvent change)
    {
        if (Volatile.Read(ref problemsPanelDetached) != 0)
            return;

        if (uiDispatcher.CheckAccess())
        {
            SyncDiagnosticsFromStoreOnUi();
            return;
        }

        ScheduleProblemsUiSync();
    }

    private void ScheduleProblemsUiSync()
    {
        if (Volatile.Read(ref problemsPanelDetached) != 0 || !uiDispatcher.IsAlive)
            return;

        if (Interlocked.Exchange(ref diagnosticUiSyncScheduled, 1) != 0)
            return;

        if (!uiDispatcher.TryPost(
            SyncDiagnosticsFromStoreOnUi,
            expectedEpoch: null,
            category: DiagnosticCategories.Window,
            operationName: "problems.sync"))
        {
            Interlocked.Exchange(ref diagnosticUiSyncScheduled, 0);
        }
    }

    private void SyncDiagnosticsFromStoreOnUi()
    {
        Interlocked.Exchange(ref diagnosticUiSyncScheduled, 0);
        if (Volatile.Read(ref problemsPanelDetached) != 0)
            return;

        var store = subscribedDiagnosticStore ?? DiagnosticStore;
        var latestCounts = store.GetCounts();
        var latestRevision = store.Revision;

        if (!Equals(problemCounts.Peek(), latestCounts))
            problemCounts.Value = latestCounts;
        if (problemsStoreRevision.Peek() != latestRevision)
            problemsStoreRevision.Value = latestRevision;
    }

    private void RunProblemsUiMutation(Action action)
    {
        if (uiDispatcher.CheckAccess())
            action();
        else
            Post(action);
    }

    private static (int Line, int Column) GetActiveSelectionStartPositionOnUi(EditorTab tab)
    {
        if (tab.View is { } editor)
        {
            var live = editor.GetSelections();
            if (live.Count > 0)
            {
                var s = live[0];
                return CompareEditorPosition(s.SelectionStartLineNumber, s.SelectionStartColumn, s.PositionLineNumber, s.PositionColumn) <= 0
                    ? (s.SelectionStartLineNumber, s.SelectionStartColumn)
                    : (s.PositionLineNumber, s.PositionColumn);
            }
        }

        if (tab.Selections.Count > 0)
        {
            var s = tab.Selections[0];
            return CompareEditorPosition(s.SelectionStartLineNumber, s.SelectionStartColumn, s.PositionLineNumber, s.PositionColumn) <= 0
                ? (s.SelectionStartLineNumber, s.SelectionStartColumn)
                : (s.PositionLineNumber, s.PositionColumn);
        }

        return (1, 1);
    }

    private static int CompareEditorPosition(int lineA, int colA, int lineB, int colB)
    {
        int lineCmp = lineA.CompareTo(lineB);
        return lineCmp != 0 ? lineCmp : colA.CompareTo(colB);
    }

    // Parallel contract hooks implemented by Workbench.Terminal.cs (P5-TERMINAL-UI).
    partial void InitializeTerminalService();
    partial void DetachTerminalServiceOnTeardown();
    partial void BuildTerminalPanelBody(ref AwAUI.UI.Node? body);
    partial void BuildTerminalPanelHeaderActions(ref AwAUI.UI.Node? actions);
    partial void HandleToggleTerminalCommand();
    partial void HandleNewTerminalCommand();
    partial void EnsureDefaultTerminalCreatedFromUi();
}
