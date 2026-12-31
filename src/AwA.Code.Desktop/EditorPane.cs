using System.Globalization;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Git;
using AwA.Code.Core.Languages;
using AwA.Code.Desktop.Configuration;
using AwA.Code.Desktop.LanguageFeatures;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using EditorSelection = AwA.Arc.Editor.TextSelection;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal sealed class EditorSession : IDisposable
{
    private sealed class BufferText(EditorDocumentSnapshot snapshot) : IWorkingCopyText
    {
        private readonly EditorDocumentSnapshot source = snapshot;
        public int Length => source.Length - (source.EndOfLine.Length - 1) * (source.LineCount - 1);
        public string GetText() => source.GetText().Replace("\r\n", "\n").Replace('\r', '\n');
        public bool ContentEquals(string value) => source.EndOfLine == "\n" ? source.ContentEquals(value) : GetText() == value;
        public bool ContentEquals(IWorkingCopyText value) => value is BufferText other && source.EndOfLine == other.source.EndOfLine
            ? source.ContentEquals(other.source) : ContentEquals(value.GetText());
    }

    private static long s_nextSessionId;
    private DocumentLanguageFeatureHost languageFeatureHost;
    private List<IDisposable>? deferredDisposals;

    public long SessionId { get; } = Interlocked.Increment(ref s_nextSessionId);
    public WorkingCopy Document { get; }
    public EditorDocument Buffer { get; private set; }
    public int BufferGeneration { get; private set; }
    public Uri CanonicalUri { get; }
    public readonly State<bool> Dirty;
    public bool IsDisposed { get; private set; }
    public bool HasPendingSaves => Document.HasPendingSaves;

    public event Action<EditorSession, EditorDocumentContentChangedEvent>? ContentChanged;
    public event Action<EditorSession, WorkingCopySave>? Saved;

    public EditorSession(WorkingCopy document)
        : this(document, languageIdOverride: null)
    {
    }

    public EditorSession(WorkingCopy document, string? languageIdOverride)
    {
        Document = document;
        CanonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(document.Path)));
        Dirty = new(document.Dirty);
        var initialLanguage = string.IsNullOrWhiteSpace(languageIdOverride)
            ? EditorTab.LanguageFor(document.Path)
            : LanguageRegistry.NormalizeLanguageId(languageIdOverride);
        Buffer = new EditorDocument(CanonicalUri, document.Text, initialLanguage);
        languageFeatureHost = new DocumentLanguageFeatureHost(Buffer);
        Buffer.ContentChanged += OnBufferContentChanged;
        Document.DidSave += OnDocumentSaved;
    }

    private void OnBufferContentChanged(EditorDocumentContentChangedEvent e)
    {
        if (IsDisposed) return;
        Document.EditSnapshot(new BufferText(Buffer.CaptureTextSnapshot()));
        Dirty.Value = Document.Dirty;
        ContentChanged?.Invoke(this, e);
    }

    private void OnDocumentSaved(WorkingCopySave e)
    {
        if (IsDisposed) return;
        Saved?.Invoke(this, e);
    }

    /// <summary>
    /// Replaces the read-only <see cref="EditorDocument"/> with a fresh instance for windowed large-file
    /// navigation so previous multi-MiB chunks are never retained on the undo stack.
    /// The caller must invoke the returned cleanup action on the next UI tick after the old
    /// <see cref="CodeEditor"/> unmounts.
    /// </summary>
    public Action ReplaceReadOnlyBuffer(string text)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var oldBuffer = Buffer;
        var oldHost = languageFeatureHost;
        oldBuffer.ContentChanged -= OnBufferContentChanged;

        var newBuffer = new EditorDocument(CanonicalUri, text, "plaintext")
        {
            IsReadOnly = true,
        };
        var newHost = new DocumentLanguageFeatureHost(newBuffer);

        Buffer = newBuffer;
        languageFeatureHost = newHost;
        BufferGeneration++;
        newBuffer.ContentChanged += OnBufferContentChanged;

        deferredDisposals ??= [with(capacity: 4)];
        deferredDisposals.Add(oldHost);
        deferredDisposals.Add(oldBuffer);

        return () =>
        {
            deferredDisposals?.Remove(oldHost);
            deferredDisposals?.Remove(oldBuffer);
            try { oldHost.Dispose(); } catch { }
            try { oldBuffer.Dispose(); } catch { }
        };
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        Buffer.ContentChanged -= OnBufferContentChanged;
        Document.DidSave -= OnDocumentSaved;
        ContentChanged = null;
        Saved = null;
        languageFeatureHost.Dispose();
        Buffer.Dispose();
        if (deferredDisposals is { Count: > 0 } pending)
        {
            for (int i = 0; i < pending.Count; i++)
            {
                try { pending[i].Dispose(); } catch { }
            }
            pending.Clear();
        }
    }
}

internal sealed class EditorGroup
{
    private static int nextId;
    public int Id { get; } = Interlocked.Increment(ref nextId);
    internal long? LockedByExtensionHost { get; set; }
    public readonly State<EditorTab?> Selected = new((EditorTab?)null);
    public readonly Ref<Element> Bounds = new();
}

internal sealed class EditorTab(EditorSession session, EditorGroup group)
{
    private static long s_nextEditorId;
    private IReadOnlyList<ExtensionSelection> selections = [ExtensionSelection.Collapsed(1, 1)];
    private IReadOnlyList<EditorSelection>? pendingSelections;
    private CodeEditorViewState? savedArcViewState;
    private int? pendingRevealLine;
    private int? pendingExplicitRevealLine;
    private bool applyingProgrammaticSelections;
    private bool isFocused;
    private bool indentationDetectionEvaluated;
    private bool detectedIndentationValid;
    private bool detectedInsertSpaces;
    private int detectedTabSize;

    public string EditorId { get; } = $"editor-{Interlocked.Increment(ref s_nextEditorId)}";
    public EditorGroup Group { get; } = group;
    public EditorSession Session { get; } = session;
    public WorkingCopy Document => Session.Document;
    public State<bool> Dirty => Session.Dirty;
    public CodeEditor? View { get; set; }
    public int ViewGeneration { get; private set; }
    public bool IsFocused => isFocused;
    public readonly State<bool> Focused = new(false);
    public readonly State<string> Cursor = new("Ln 1, Col 1");
    public readonly State<int> CursorLine = new(1);
    public readonly State<int> CursorColumn = new(1);
    public readonly State<EditorResolvedSettings> Settings = new(EditorResolvedSettings.Default);
    public string Language => Session.Buffer.LanguageId;
    public bool IsReadOnly => !Session.IsDisposed && (Session.Buffer.IsReadOnly || View?.IsReadOnly == true);
    public IReadOnlyList<ExtensionSelection> Selections => selections;
    public bool HasNonEmptySelection => selections.Any(static s =>
        s.SelectionStartLineNumber != s.PositionLineNumber || s.SelectionStartColumn != s.PositionColumn);

    internal DocumentSessionLease? Lease { get; set; }
    internal EditorHoverAndNavigationRegistration? HoverAndNavigation { get; private set; }

    internal bool TryGetDetectedIndentation(out bool insertSpaces, out int tabSize)
    {
        if (!indentationDetectionEvaluated && !Session.IsDisposed && !Session.Buffer.IsDisposed)
        {
            indentationDetectionEvaluated = true;
            if (!Session.Document.IsLargeFileReadOnly)
            {
                detectedIndentationValid = EditorSettingsResolver.TryDetectFileIndentation(
                    Session.Buffer,
                    out detectedInsertSpaces,
                    out detectedTabSize);
            }
        }

        insertSpaces = detectedInsertSpaces;
        tabSize = detectedTabSize;
        return detectedIndentationValid;
    }

    internal void AttachHoverAndNavigation(Workbench owner, CodeEditor editor)
    {
        if (Session.IsDisposed || Session.Buffer.IsDisposed)
            return;

        DetachHoverAndNavigation();
        HoverAndNavigation = EditorHoverAndNavigationRegistration.Attach(owner, editor, this);
    }

    internal void DetachHoverAndNavigation()
    {
        var previous = HoverAndNavigation;
        HoverAndNavigation = null;
        try { previous?.Dispose(); }
        catch { }
    }

    public event Action<EditorTab, IReadOnlyList<ExtensionSelection>, string?>? SelectionsChanged;
    public event Action<EditorTab, bool>? FocusChanged;

    public EditorViewStateSnapshot CaptureViewState()
    {
        if (View is { } editor && !Session.IsDisposed)
        {
            if (editor.CaptureViewState() is { } arcState)
                savedArcViewState = arcState;

            var live = editor.GetSelections();
            if (live.Count > 0)
            {
                var captured = new List<ExtensionSelection>(live.Count);
                for (int i = 0; i < live.Count; i++)
                    captured.Add(ToExtensionSelection(live[i]));
                selections = captured;
                var primary = captured[0];
                CursorLine.Value = primary.PositionLineNumber;
                CursorColumn.Value = primary.PositionColumn;
                Cursor.Value = $"Ln {primary.PositionLineNumber}, Col {primary.PositionColumn}";
                if (CursorLine.Peek() != primary.PositionLineNumber)
                    CursorLine.Value = primary.PositionLineNumber;
            }
        }

        int? revealLine = selections.Count > 0 && selections[0].PositionLineNumber > 1
            ? selections[0].PositionLineNumber
            : pendingRevealLine;
        return new EditorViewStateSnapshot(
            Selections: selections.ToArray(),
            RevealLineNumber: revealLine,
            ArcViewState: savedArcViewState);
    }

    public void RestoreViewState(EditorViewStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (Session.IsDisposed) return;

        savedArcViewState = snapshot.ArcViewState;
        pendingRevealLine = snapshot.RevealLineNumber;

        if (View is { } editor)
        {
            if (savedArcViewState is { } arcState)
            {
                applyingProgrammaticSelections = true;
                try
                {
                    if (editor.RestoreViewState(arcState))
                    {
                        SyncSelectionsFromLiveEditor(editor);
                        pendingSelections = null;
                        pendingRevealLine = null;
                        return;
                    }
                }
                finally
                {
                    applyingProgrammaticSelections = false;
                }
            }

            if (snapshot.Selections.Count > 0)
                ApplySelections(snapshot.Selections, source: "restore");

            if (pendingRevealLine is { } line && line > 1)
            {
                pendingRevealLine = null;
                editor.RevealLineInCenterIfOutsideViewport(Math.Clamp(line, 1, Math.Max(1, Session.Buffer.LineCount)));
            }
            return;
        }

        if (snapshot.Selections.Count > 0)
            ApplySelections(snapshot.Selections, source: "restore");
    }

    public IReadOnlyList<ExtensionSelection> ApplySelections(
        IReadOnlyList<ExtensionSelection> requested,
        string source = "api")
    {
        if (Session.IsDisposed || requested.Count == 0)
            return selections;

        var clamped = new List<ExtensionSelection>(requested.Count);
        var arcSelections = new List<EditorSelection>(requested.Count);
        foreach (var item in requested)
        {
            var anchor = ClampPosition(Session.Buffer, item.SelectionStartLineNumber, item.SelectionStartColumn);
            var active = ClampPosition(Session.Buffer, item.PositionLineNumber, item.PositionColumn);
            clamped.Add(new ExtensionSelection(anchor.LineNumber, anchor.Column, active.LineNumber, active.Column));
            arcSelections.Add(new EditorSelection(anchor.LineNumber, anchor.Column, active.LineNumber, active.Column));
        }

        selections = clamped;
        var primary = clamped[0];
        CursorLine.Value = primary.PositionLineNumber;
        CursorColumn.Value = primary.PositionColumn;
        Cursor.Value = $"Ln {primary.PositionLineNumber}, Col {primary.PositionColumn}";
        if (CursorLine.Peek() != primary.PositionLineNumber)
            CursorLine.Value = primary.PositionLineNumber;

        if (View is { } editor)
        {
            pendingSelections = null;
            applyingProgrammaticSelections = true;
            try
            {
                editor.SetSelections(arcSelections, source);
            }
            finally
            {
                applyingProgrammaticSelections = false;
            }
        }
        else
        {
            pendingSelections = arcSelections;
        }

        return selections;
    }

    public void ApplyPendingSelections()
    {
        if (View is not { } editor || Session.IsDisposed)
            return;

        bool restoredArcState = false;
        if (savedArcViewState is { } arcState)
        {
            applyingProgrammaticSelections = true;
            try
            {
                restoredArcState = editor.RestoreViewState(arcState);
                if (restoredArcState)
                    SyncSelectionsFromLiveEditor(editor);
            }
            finally
            {
                applyingProgrammaticSelections = false;
            }
        }

        if (pendingSelections is { Count: > 0 } pending)
        {
            pendingSelections = null;
            applyingProgrammaticSelections = true;
            try
            {
                editor.SetSelections(pending, "api");
                SyncSelectionsFromLiveEditor(editor);
            }
            finally
            {
                applyingProgrammaticSelections = false;
            }
        }
        else if (!restoredArcState && selections.Count > 0)
        {
            // Preserve existing tab selection state across EditorPane remounts when no full Arc view state was captured.
            var restore = new EditorSelection[selections.Count];
            for (int i = 0; i < selections.Count; i++)
            {
                var s = selections[i];
                var anchor = ClampPosition(Session.Buffer, s.SelectionStartLineNumber, s.SelectionStartColumn);
                var active = ClampPosition(Session.Buffer, s.PositionLineNumber, s.PositionColumn);
                restore[i] = new EditorSelection(anchor.LineNumber, anchor.Column, active.LineNumber, active.Column);
            }

            applyingProgrammaticSelections = true;
            try
            {
                editor.SetSelections(restore, "restore");
            }
            finally
            {
                applyingProgrammaticSelections = false;
            }
        }

        if (pendingExplicitRevealLine is { } explicitLine)
        {
            // An explicit navigation request made while unmounted wins over the restored scroll position.
            pendingExplicitRevealLine = null;
            pendingRevealLine = null;
            editor.RevealLineInCenter(Math.Clamp(explicitLine, 1, Math.Max(1, Session.Buffer.LineCount)));
        }
        else if (!restoredArcState && pendingRevealLine is { } line && line > 1)
        {
            pendingRevealLine = null;
            editor.RevealLineInCenterIfOutsideViewport(Math.Clamp(line, 1, Math.Max(1, Session.Buffer.LineCount)));
        }
    }

    /// <summary>
    /// Centers 1-based <paramref name="lineNumber"/> in the live editor, or defers the reveal until the
    /// next <see cref="AttachView"/> when this tab's pane is currently unmounted.
    /// </summary>
    internal void RevealLineInCenter(int lineNumber)
    {
        if (Session.IsDisposed)
            return;

        if (View is { } editor)
        {
            pendingExplicitRevealLine = null;
            editor.RevealLineInCenter(lineNumber);
            return;
        }

        pendingExplicitRevealLine = lineNumber;
    }

    /// <summary>
    /// Captures the live editor's 1-based fractional top visible source line for scroll synchronization
    /// (for example Markdown preview bidirectional scroll sync), or <see langword="null"/> when unmounted.
    /// </summary>
    internal double? CaptureTopVisibleLine(double estimatedLineHeightPx = 20.0)
    {
        if (Session.IsDisposed || View is not { } editor)
            return null;

        var state = editor.CaptureViewState();
        if (state is null)
            return null;

        double lineHeight = estimatedLineHeightPx > 1.0 ? estimatedLineHeightPx : 20.0;
        double fractionalOffset = double.IsFinite(state.FirstVisibleLineDeltaTop)
            ? Math.Clamp(-state.FirstVisibleLineDeltaTop / lineHeight, 0.0, 0.99)
            : 0.0;

        int maxLine = Math.Max(1, Session.Buffer.LineCount);
        return Math.Clamp(state.FirstVisiblePosition.LineNumber + fractionalOffset, 1.0, maxLine);
    }

    /// <summary>
    /// Scrolls the live editor viewport so 1-based <paramref name="lineNumber"/> sits at the top edge
    /// without altering cursor selections or stealing focus (used by Markdown preview scroll sync).
    /// </summary>
    internal bool RevealLineAtTopForScrollSync(int lineNumber)
    {
        if (Session.IsDisposed || View is not { } editor)
            return false;

        int clamped = Math.Clamp(lineNumber, 1, Math.Max(1, Session.Buffer.LineCount));
        editor.RevealRangeAtTop(new AwA.Arc.Editor.TextRange(clamped, 1, clamped, 1));
        return true;
    }

    private void SyncSelectionsFromLiveEditor(CodeEditor editor)
    {
        var live = editor.GetSelections();
        if (live.Count == 0) return;

        var list = new List<ExtensionSelection>(live.Count);
        for (int i = 0; i < live.Count; i++)
            list.Add(ToExtensionSelection(live[i]));
        selections = list;
        var primary = list[0];
        CursorLine.Value = primary.PositionLineNumber;
        CursorColumn.Value = primary.PositionColumn;
        Cursor.Value = $"Ln {primary.PositionLineNumber}, Col {primary.PositionColumn}";
        if (CursorLine.Peek() != primary.PositionLineNumber)
            CursorLine.Value = primary.PositionLineNumber;
    }

    internal void AttachView(CodeEditor editor)
    {
        if (View is { } previous && !ReferenceEquals(previous, editor))
            previous.TextFocusChanged -= SetFocused;

        ViewGeneration++;
        View = editor;
        editor.TextFocusChanged += SetFocused;
        ApplyPendingSelections();
        SetFocused(editor.HasTextFocus);
    }

    internal void DetachView(CodeEditor? editor)
    {
        if (editor is not null)
        {
            editor.HideSuggest();
            editor.TextFocusChanged -= SetFocused;
        }

        if (editor is not null && ReferenceEquals(View, editor))
        {
            DetachHoverAndNavigation();
            CaptureViewState();
            View = null;
            SetFocused(false);
        }
        else if (editor is null)
        {
            DetachHoverAndNavigation();
            if (View is { } currentView)
            {
                currentView.HideSuggest();
                currentView.TextFocusChanged -= SetFocused;
            }
            View = null;
            SetFocused(false);
        }
    }

    internal void SetFocused(bool focused)
    {
        if (isFocused == focused) return;
        isFocused = focused;
        Focused.Value = focused;
        FocusChanged?.Invoke(this, focused);
    }

    internal void HandleSelectionChanged(CodeEditorCursorSelectionChangedEventArgs e)
    {
        var list = new List<ExtensionSelection>(1 + e.SecondarySelections.Count)
        {
            ToExtensionSelection(e.Selection),
        };
        for (int i = 0; i < e.SecondarySelections.Count; i++)
            list.Add(ToExtensionSelection(e.SecondarySelections[i]));

        selections = list;
        if (applyingProgrammaticSelections)
            return;

        SelectionsChanged?.Invoke(this, list, e.Source);
    }

    private static ExtensionSelection ToExtensionSelection(EditorSelection s) => new(
        s.SelectionStartLineNumber,
        s.SelectionStartColumn,
        s.PositionLineNumber,
        s.PositionColumn);

    private static TextPosition ClampPosition(EditorDocument doc, int lineNumber, int column)
    {
        int line = Math.Clamp(lineNumber, 1, Math.Max(1, doc.LineCount));
        var content = doc.GetLineContent(line);
        int col = Math.Clamp(column, 1, content.Length + 1);
        // Never land inside a UTF-16 surrogate pair.
        int idx = col - 1;
        if (idx > 0 && idx < content.Length && char.IsHighSurrogate(content[idx - 1]) && char.IsLowSurrogate(content[idx]))
            col++;
        return new TextPosition(line, col);
    }

    internal void ResetViewStateForWindowChange()
    {
        savedArcViewState = null;
        pendingSelections = null;
        pendingRevealLine = null;
        pendingExplicitRevealLine = null;
        selections = [ExtensionSelection.Collapsed(1, 1)];
        CursorLine.Value = 1;
        CursorColumn.Value = 1;
        Cursor.Value = "Ln 1, Col 1";
    }

    public static string LanguageFor(string name) => LanguageRegistry.ResolveLanguageId(name);
}

// Only these two settings can rebuild the editor. Never replay the original text on a shell update.
internal sealed partial class EditorPane(EditorTab tab, State<bool> minimap, State<bool> wrap) : Component
{
    private CodeEditor? mountedEditor;
    private readonly State<string> largeFileJumpInput = new(string.Empty);

    /// <summary>Optional hook for editor/context right-click triggers captured before focus shifts.</summary>
    public Action<EditorPaneContextRequest>? OnContextMenuRequested { get; set; }

    /// <summary>Optional hook notifying editor text focus changes (editorTextFocus / editorFocus).</summary>
    public Action<EditorTab, bool>? OnFocusChanged { get; set; }

    /// <summary>Optional predicate identifying whether <see cref="EditorTab"/> was the active view at pointer-down.</summary>
    public Func<EditorTab, bool>? IsActiveTab { get; set; }

    /// <summary>Optional predicate returning true when a modal/overlay should suppress editor suggest.</summary>
    public Func<bool>? SuppressSuggest { get; set; }

    private Workbench? ResolveOwnerWorkbench() =>
        OnFocusChanged?.Target as Workbench ?? OnContextMenuRequested?.Target as Workbench;

    protected override bool CanAdoptProps(Component other) =>
        other is EditorPane pane && ReferenceEquals(tab, pane.Tab);

    internal EditorTab Tab => tab;

    protected override bool PropsEqual(Component other) =>
        other is EditorPane pane && ReferenceEquals(tab, pane.Tab);

    protected override void AdoptProps(Component other)
    {
        var next = (EditorPane)other;
        OnContextMenuRequested = next.OnContextMenuRequested;
        OnFocusChanged = next.OnFocusChanged;
        IsActiveTab = next.IsActiveTab;
        SuppressSuggest = next.SuppressSuggest;
    }

    private void HandleFocusChanged(EditorTab changedTab, bool focused)
    {
        OnFocusChanged?.Invoke(changedTab, focused);
        ResolveOwnerWorkbench()?.OnEditorPaneFocusForGitProOnUi(changedTab, focused);
    }

    private void HandleEditorGutterLineClicked(CodeEditorGutterClickEventArgs e)
    {
        if (tab.Session.IsDisposed)
            return;

        if (((e.Button == PointerButtons.Left && (e.Modifiers & KeyModifiers.Shift) != 0) ||
             e.Button == PointerButtons.Right) &&
            e.LineNumber >= 1 &&
            !string.IsNullOrWhiteSpace(tab.Document.Path))
        {
            var initialMode = (e.Modifiers & KeyModifiers.Alt) != 0
                ? GutterBreakpointEditMode.LogMessage
                : GutterBreakpointEditMode.Condition;
            ResolveOwnerWorkbench()?.OpenGutterBreakpointEditorOnUi(tab.Document.Path, e.LineNumber, initialMode, tab);
            e.Handled = true;
            return;
        }

        ResolveOwnerWorkbench()?.HandleEditorGutterClickOnUi(tab, e);
    }

    private void HandleEditorGitChangeClicked(object? sender, CodeEditorGitChangeClickEventArgs e)
    {
        if (tab.Session.IsDisposed)
            return;
        ResolveOwnerWorkbench()?.HandleEditorGitGutterChangeClickOnUi(tab, e);
    }

    private void HandlePointerDownCapture(PointerEvent e)
    {
        if (e.Button != PointerButtons.Right || OnContextMenuRequested is not { } handler || tab.Session.IsDisposed)
            return;

        if (IsInsidePeekView(e.Target))
            return;

        // Capture live selection before focus shifts so right-clicking an inactive split view preserves target state.
        tab.CaptureViewState();
        var request = new EditorPaneContextRequest(
            Tab: tab,
            EditorId: tab.EditorId,
            SessionId: tab.Session.SessionId,
            ViewGeneration: tab.ViewGeneration,
            Position: e.Position,
            WasActiveView: IsActiveTab?.Invoke(tab) ?? tab.IsFocused,
            IsReadOnly: tab.IsReadOnly,
            HasSelection: tab.HasNonEmptySelection);
        handler(request);
    }

    private static bool IsInsidePeekView(Element? element)
    {
        var current = element;
        while (current is not null)
        {
            var slot = current.GetAttribute("data-slot");
            if (string.Equals(slot, "vscode-peek-view", StringComparison.Ordinal) ||
                string.Equals(slot, "git-gutter-peek", StringComparison.Ordinal) ||
                string.Equals(slot, "gutter-breakpoint-editor", StringComparison.Ordinal))
            {
                return true;
            }
            current = current.Parent;
        }
        return false;
    }

    internal void CaptureBeforeChildUnmount()
    {
        if (mountedEditor is not null && ReferenceEquals(tab.View, mountedEditor) && !tab.Session.IsDisposed)
            tab.CaptureViewState();
    }

    protected override void OnMount()
    {
        tab.FocusChanged += HandleFocusChanged;
        var ownerWorkbench = ResolveOwnerWorkbench();
        ownerWorkbench?.AttachEditorPaneLanguageFeaturesOnUi(tab, this);
        if (tab.View is not null)
            ownerWorkbench?.SyncEditorDebugDecorationsOnUi(tab);
        ownerWorkbench?.ScheduleEditorLoadSettleGcOnUi();
    }

    protected override Node Build()
    {
        // A queued render can outlive the document when a window is torn down.
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return new Fragment();

        var editorSettings = tab.Settings.Value;
        var ownerWorkbench = ResolveOwnerWorkbench();
        if (ownerWorkbench is not null)
        {
            _ = ownerWorkbench.SettingsUiRevisionState.Value;
            _ = ownerWorkbench.AppearanceRevisionState.Value;
            _ = ownerWorkbench.GitProConflictsRevisionState.Value;
        }
        bool useDarkModernPalette = !(ownerWorkbench?.IsLightColorThemeOnUi ?? false);
        bool isLargeReadOnly = !tab.Session.IsDisposed && tab.Document.IsLargeFileReadOnly;
        bool isMetadataReadOnly = !tab.Session.IsDisposed &&
            (isLargeReadOnly || tab.Session.Buffer.IsReadOnly || (ownerWorkbench?.IsMetadataFile(tab.Document.Path) ?? false));
        var externalConflict = ownerWorkbench?.GetExternalFileConflictForTabOnUi(tab);
        var chunkedLargeFile = isLargeReadOnly ? ownerWorkbench?.GetLargeFileWindowStateForTabOnUi(tab) : null;
        var largeFileNotice = isLargeReadOnly && chunkedLargeFile is null
            ? ownerWorkbench?.GetLargeFileNoticeForTabOnUi(tab)
            : null;
        UseEffect(() =>
        {
            ownerWorkbench?.AttachEditorPaneLanguageFeaturesOnUi(tab, this);
            return null;
        }, editorSettings.ConfigurationGeneration);
        var effectiveMinimap = !isLargeReadOnly && (editorSettings.MinimapOverride ?? minimap.Value);
        var effectiveWrap = !isLargeReadOnly && (editorSettings.WordWrapOverride ?? wrap.Value);
        var effectiveFontFamily = editorSettings.FontFamily ?? CodeFontPreferences.DefaultFontFamilies;
        // window.zoomLevel is applied once for the whole window through UIHost.ContentScale (see
        // Workbench.SyncHostContentScaleOnUi); multiplying the editor font here as well would double-scale it.
        var effectiveFontSize = editorSettings.FontSize;
        var effectiveTabSize = editorSettings.TabSize;
        var effectiveInsertSpaces = editorSettings.InsertSpaces;
        if (editorSettings.DetectIndentation && tab.TryGetDetectedIndentation(out var detectedInsertSpaces, out var detectedTabSize))
        {
            if (!editorSettings.HasExplicitInsertSpacesOverride)
                effectiveInsertSpaces = detectedInsertSpaces;
            if (!editorSettings.HasExplicitTabSizeOverride && detectedInsertSpaces)
                effectiveTabSize = detectedTabSize;
        }
        var suppressSuggest = SuppressSuggest is { } explicitSuppress
            ? () => explicitSuppress() ||
                    (ownerWorkbench?.IsPeekViewOpenOnUi ?? false) ||
                    (ownerWorkbench?.IsGitGutterPeekOpen ?? false) ||
                    (ownerWorkbench?.IsGutterBreakpointEditorOpen ?? false)
            : (ownerWorkbench is not null
                ? () => ownerWorkbench.ShouldSuppressSuggestOnUi() ||
                        ownerWorkbench.IsPeekViewOpenOnUi ||
                        ownerWorkbench.IsGitGutterPeekOpen ||
                        ownerWorkbench.IsGutterBreakpointEditorOpen
                : (Func<bool>?)null);
        var activePeek = ownerWorkbench?.ActivePeekViewState.Value;
        var activeGitGutterPeek = ownerWorkbench?.ActiveGitGutterPeekState.Value;
        var activeGutterBpEditor = ownerWorkbench?.ActiveGutterBreakpointEditorState.Value;
        var selectedInGroup = tab.Group.Selected.Value;
        if (activePeek is not null &&
            ReferenceEquals(activePeek.SourceTab, tab) &&
            (tab.Session.IsDisposed || !ReferenceEquals(selectedInGroup, tab)))
        {
            var wbToClose = ownerWorkbench!;
            UseEffect(() =>
            {
                wbToClose.ClosePeekViewIfSourceTabInactiveOnUi();
                return null;
            }, activePeek.SessionId, selectedInGroup);
            activePeek = null;
        }
        IReadOnlyList<DebugInlineValueEntry>? inlineDebugValues = null;
        if (ownerWorkbench is not null)
        {
            var allInline = ownerWorkbench.DebugInlineValuesState.Value;
            if (allInline.Count > 0 && !tab.Session.IsDisposed && !string.IsNullOrWhiteSpace(tab.Document.Path))
            {
                var key = BreakpointStore.NormalizeSourceKey(tab.Document.Path);
                if (allInline.TryGetValue(key, out var entries) && entries.Count > 0)
                    inlineDebugValues = entries;
            }
        }

        var mergeConflicts = ownerWorkbench is not null && !tab.Session.IsDisposed
            ? ownerWorkbench.GetConflictsForTabOnUi(tab)
            : Array.Empty<GitMergeConflictBlock>();

        var paneChildren = new NodeList
        {
            // AwAUI unmounts children in post-order (siblings left-to-right before parent).
            // Placing this zero-element guard before CodeEditor ensures view state (scroll, folds, selections)
            // is captured while CodeEditor is still attached with a live ViewModel.
            new EditorViewStateUnmountGuard(this),
        };

        if (ownerWorkbench is not null && externalConflict is not null)
            paneChildren.Add(BuildExternalConflictBar(ownerWorkbench, tab));

        if (ownerWorkbench is not null && chunkedLargeFile is not null)
            paneChildren.Add(BuildChunkedLargeFileBar(ownerWorkbench, tab, chunkedLargeFile));
        else if (!string.IsNullOrEmpty(largeFileNotice))
            paneChildren.Add(BuildLargeFileReadOnlyBar(largeFileNotice));

        if (ownerWorkbench is not null && mergeConflicts.Count > 0 && !isMetadataReadOnly)
            paneChildren.Add(BuildMergeConflictBar(ownerWorkbench, tab, mergeConflicts));

        paneChildren.Add(
            new CodeEditor(tab.Session.Buffer)
            {
                Key = chunkedLargeFile is not null
                    ? $"chunked-editor:{tab.Session.SessionId}:{tab.Session.BufferGeneration}"
                    : null,
                UseVsCodeDarkModernPalette = useDarkModernPalette,
                IsReadOnly = isMetadataReadOnly,
                Borderless = true,
                ShowMinimap = effectiveMinimap,
                MinimapScale = editorSettings.MinimapScale,
                MinimapShowSlider = editorSettings.MinimapShowSlider,
                MinimapMaxColumn = editorSettings.MinimapMaxColumn,
                MinimapRenderCharacters = editorSettings.MinimapRenderCharacters,
                WordWrap = effectiveWrap,
                TabSize = effectiveTabSize,
                InsertSpaces = effectiveInsertSpaces,
                FontSize = effectiveFontSize,
                LineHeightPx = editorSettings.LineHeightPx,
                ShowLineNumbers = editorSettings.ShowLineNumbers,
                LineNumbersMode = editorSettings.LineNumbersMode,
                ShowIndentGuides = editorSettings.ShowIndentGuides,
                SmoothScrolling = editorSettings.SmoothScrolling,
                StickyScroll = !isLargeReadOnly && editorSettings.StickyScroll,
                StickyScrollMaxLineCount = editorSettings.StickyScrollMaxLineCount,
                ShowCodeLens = !isLargeReadOnly && editorSettings.ShowCodeLens,
                CursorStyle = editorSettings.CursorStyle,
                CursorBlinking = editorSettings.CursorBlinking,
                CursorSmoothCaretAnimation = editorSettings.CursorSmoothCaretAnimation,
                RenderWhitespace = editorSettings.RenderWhitespace,
                BracketPairColorizationEnabled = !isLargeReadOnly && editorSettings.BracketPairColorizationEnabled,
                HoverEnabled = !isLargeReadOnly && editorSettings.HoverEnabled,
                HoverDelayMs = editorSettings.HoverDelayMs,
                QuickSuggestions = !isLargeReadOnly && editorSettings.QuickSuggestions,
                SuggestOnTriggerCharacters = !isLargeReadOnly && editorSettings.SuggestOnTriggerCharacters,
                AcceptSuggestionOnEnter = editorSettings.AcceptSuggestionOnEnter,
                FindSeedSearchStringFromSelection = editorSettings.FindSeedSearchStringFromSelection,
                FindAutoFindInSelection = editorSettings.FindAutoFindInSelection,
                AccessibilityPageSize = editorSettings.AccessibilityPageSize,
                ColorDecorators = !isLargeReadOnly && editorSettings.ColorDecorators,
                FormatOnType = editorSettings.FormatOnType,
                FormatOnPaste = editorSettings.FormatOnPaste,
                LinkedEditing = !isLargeReadOnly && editorSettings.LinkedEditing,
                SemanticHighlighting = !isLargeReadOnly && editorSettings.SemanticHighlighting,
                FontFamily = effectiveFontFamily,
                SuppressSuggestPredicate = suppressSuggest,
                ExternalWorkspaceEditHandler = ownerWorkbench is not null
                    ? (edit, source, ct) => ownerWorkbench.ApplyArcWorkspaceEditFromEditorAsync(edit, source, ct)
                    : null,
                ExternalCommandHandler = ownerWorkbench is not null
                    ? (command, ct) => ownerWorkbench.TryExecuteGitConflictCodeLensCommandOnUi(tab, command)
                        ? Task.FromResult(true)
                        : ownerWorkbench.TryExecuteReferenceCodeLensCommandAsync(tab, command, ct)
                    : null,
                OnNavigateLocation = ownerWorkbench is not null
                    ? link =>
                    {
                        if (tab.Session.IsDisposed || link is null)
                            return Task.FromResult(false);
                        var sel = link.TargetSelectionRange ?? link.Range;
                        return ownerWorkbench.NavigateToLocationTargetAsync(
                            tab.Session.CanonicalUri,
                            link.Uri,
                            sel.StartLineNumber,
                            sel.StartColumn,
                            sel.EndLineNumber,
                            sel.EndColumn);
                    }
                    : null,
                OnShowReferences = ownerWorkbench is not null
                    ? async (title, links) =>
                    {
                        if (tab.Session.IsDisposed)
                            return false;
                        var converted = new LanguageClientLocation[links.Count];
                        for (int i = 0; i < links.Count; i++)
                        {
                            var l = links[i];
                            var sel = l.TargetSelectionRange ?? l.Range;
                            converted[i] = new LanguageClientLocation(
                                l.Uri,
                                sel.StartLineNumber,
                                sel.StartColumn,
                                sel.EndLineNumber,
                                sel.EndColumn);
                        }
                        await ownerWorkbench.ShowReferencesInPanelAsync(
                            string.IsNullOrWhiteSpace(title) ? ownerWorkbench.L("panel.references") : title,
                            converted).ConfigureAwait(false);
                        return true;
                    }
                    : null,
                OnPeekLocations = ownerWorkbench is not null
                    ? (title, anchorPos, links) =>
                        tab.HoverAndNavigation is { IsDisposed: false } reg
                            ? reg.HandleEditorPeekLocationsAsync(title, anchorPos, links)
                            : Task.FromResult(false)
                    : null,
                InlineStyle = "flex:1;width:100%;height:100%;min-height:0;border-width:0;border-radius:0",
                OnReady = editor =>
                {
                    if (mountedEditor is not null && !ReferenceEquals(mountedEditor, editor))
                    {
                        mountedEditor.GutterLineClicked -= HandleEditorGutterLineClicked;
                        mountedEditor.GitChangeClicked -= HandleEditorGitChangeClicked;
                    }
                    mountedEditor = editor;
                    editor.GutterLineClicked -= HandleEditorGutterLineClicked;
                    editor.GutterLineClicked += HandleEditorGutterLineClicked;
                    editor.GitChangeClicked -= HandleEditorGitChangeClicked;
                    editor.GitChangeClicked += HandleEditorGitChangeClicked;
                    tab.AttachView(editor);
                    var wb = ResolveOwnerWorkbench();
                    if (wb is not null)
                    {
                        if (!tab.Document.IsLargeFileReadOnly)
                            tab.AttachHoverAndNavigation(wb, editor);
                        wb.AttachEditorPaneLanguageFeaturesOnUi(tab, this);
                        wb.SyncEditorDebugDecorationsOnUi(tab);
                        wb.OnEditorPaneReadyForGitProOnUi(tab, this, editor);
                    }
                },
                OnCursorPositionChanged = e =>
                {
                    tab.CursorLine.Value = e.Position.LineNumber;
                    tab.CursorColumn.Value = e.Position.Column;
                    tab.Cursor.Value = $"Ln {e.Position.LineNumber}, Col {e.Position.Column}";
                    if (tab.CursorLine.Peek() != e.Position.LineNumber)
                        tab.CursorLine.Value = e.Position.LineNumber;
                    var wb = ResolveOwnerWorkbench();
                    wb?.OnEditorCursorLineChangedForGitBlameOnUi(tab, e.Position.LineNumber);
                    if (wb is not null && wb.IsActiveSplitMarkdownPreviewSourceOnUi(tab))
                        ScheduleMarkdownPreviewScrollSync(wb, followUpFrames: 4);
                },
                OnCursorSelectionChanged = tab.HandleSelectionChanged,
            });

        if (inlineDebugValues is { Count: > 0 })
        {
            var badgeNodes = new NodeList(inlineDebugValues.Count);
            for (int i = 0; i < inlineDebugValues.Count; i++)
            {
                var entry = inlineDebugValues[i];
                var badge = new Div
                {
                    Key = $"inline-val:{entry.LineNumber}",
                    Class = "wb-debug-inline-value-badge",
                    Children =
                    [
                        new Text(string.Create(CultureInfo.InvariantCulture, $"L{entry.LineNumber}"))
                        {
                            Class = "wb-debug-inline-value-line",
                        },
                        new Text(entry.Text) { Class = "wb-debug-inline-value-text wb-truncate" },
                    ],
                };
                badge.Attributes["data-slot"] = "debug-inline-value-badge";
                badge.Attributes["data-line"] = entry.LineNumber.ToString(CultureInfo.InvariantCulture);
                badgeNodes.Add(badge);
            }

            var overlay = new Div
            {
                Key = "debug-inline-values-overlay",
                Class = effectiveMinimap
                    ? "wb-debug-inline-values-overlay wb-debug-inline-values-with-minimap"
                    : "wb-debug-inline-values-overlay",
                Children = badgeNodes,
            };
            overlay.Attributes["data-slot"] = "debug-inline-values-overlay";
            overlay.Attributes["data-count"] = inlineDebugValues.Count.ToString(CultureInfo.InvariantCulture);
            overlay.Attributes["data-minimap"] = effectiveMinimap ? "true" : "false";
            paneChildren.Add(overlay);
        }

        if (ownerWorkbench is not null &&
            activePeek is not null &&
            ReferenceEquals(activePeek.SourceTab, tab) &&
            !tab.Session.IsDisposed)
        {
            paneChildren.Add(new PeekViewOverlay(ownerWorkbench, activePeek, useDarkModernPalette)
            {
                Key = $"vscode-peek:{activePeek.SessionId}",
            });
        }

        if (ownerWorkbench is not null &&
            activeGitGutterPeek is not null &&
            ReferenceEquals(activeGitGutterPeek.SourceTab, tab) &&
            ReferenceEquals(selectedInGroup, tab) &&
            !tab.Session.IsDisposed)
        {
            paneChildren.Add(new GitGutterPeekView(ownerWorkbench, activeGitGutterPeek)
            {
                Key = $"git-gutter-peek:{activeGitGutterPeek.SessionId}",
            });
        }

        if (ownerWorkbench is not null &&
            activeGutterBpEditor is not null &&
            ReferenceEquals(selectedInGroup, tab) &&
            !tab.Session.IsDisposed &&
            (ReferenceEquals(activeGutterBpEditor.SourceTab, tab) ||
             (activeGutterBpEditor.SourceTab is null &&
              Documents.PathComparer.Equals(activeGutterBpEditor.FilePath, tab.Document.Path))))
        {
            paneChildren.Add(new GutterBreakpointPopover(ownerWorkbench, tab, activeGutterBpEditor)
            {
                Key = $"gutter-bp:{activeGutterBpEditor.SessionId}",
            });
        }

        return new Div
        {
            Style = "position:relative;display:flex;flex-direction:column;width:100%;height:100%;min-height:0;",
            OnPointerDownCapture = HandlePointerDownCapture,
            OnPointerMoveCapture = HandlePointerMoveCaptureForScrollSync,
            OnPointerUpCapture = HandlePointerUpCaptureForScrollSync,
            OnKeyDownCapture = HandleKeyDownCaptureForScrollSync,
            Children = paneChildren,
        };
    }

    private int markdownScrollSyncFollowUpRemaining;
    private bool markdownScrollSyncPosted;
    private double lastObservedMarkdownTopLine = double.NaN;

    private void HandlePointerMoveCaptureForScrollSync(PointerEvent e)
    {
        if (e.Buttons == PointerButtons.None)
            return;

        var wb = ResolveOwnerWorkbench();
        if (wb is not null && wb.IsActiveSplitMarkdownPreviewSourceOnUi(tab))
            ScheduleMarkdownPreviewScrollSync(wb, followUpFrames: 2);
    }

    private void HandlePointerUpCaptureForScrollSync(PointerEvent _)
    {
        var wb = ResolveOwnerWorkbench();
        if (wb is not null && wb.IsActiveSplitMarkdownPreviewSourceOnUi(tab))
            ScheduleMarkdownPreviewScrollSync(wb, followUpFrames: 4);
    }

    private void HandleKeyDownCaptureForScrollSync(KeyEvent _)
    {
        var wb = ResolveOwnerWorkbench();
        if (wb is not null && wb.IsActiveSplitMarkdownPreviewSourceOnUi(tab))
            ScheduleMarkdownPreviewScrollSync(wb, followUpFrames: 4);
    }

    private void ScheduleMarkdownPreviewScrollSync(Workbench wb, int followUpFrames)
    {
        markdownScrollSyncFollowUpRemaining = Math.Max(markdownScrollSyncFollowUpRemaining, followUpFrames);
        if (markdownScrollSyncPosted)
            return;

        markdownScrollSyncPosted = true;
        if (Reactive.CurrentThreadDispatcher is { } dispatcher)
        {
            dispatcher.Post(() => PumpMarkdownPreviewScrollSync(wb));
        }
        else
        {
            PumpMarkdownPreviewScrollSync(wb);
        }
    }

    private void PumpMarkdownPreviewScrollSync(Workbench wb)
    {
        markdownScrollSyncPosted = false;
        if (tab.Session.IsDisposed || !wb.IsActiveSplitMarkdownPreviewSourceOnUi(tab))
        {
            markdownScrollSyncFollowUpRemaining = 0;
            lastObservedMarkdownTopLine = double.NaN;
            return;
        }

        double? topLine = tab.CaptureTopVisibleLine();
        if (topLine is { } currentTop)
        {
            bool changed = double.IsNaN(lastObservedMarkdownTopLine) || Math.Abs(currentTop - lastObservedMarkdownTopLine) >= 0.02;
            lastObservedMarkdownTopLine = currentTop;
            if (changed)
                wb.SyncMarkdownPreviewToSourceEditorViewportOnUi(tab);
        }

        if (markdownScrollSyncFollowUpRemaining > 0)
        {
            markdownScrollSyncFollowUpRemaining--;
            if (Reactive.CurrentThreadDispatcher is { } dispatcher)
            {
                markdownScrollSyncPosted = true;
                dispatcher.Post(() => PumpMarkdownPreviewScrollSync(wb));
            }
        }
    }

    private static Node BuildMergeConflictBar(
        Workbench owner,
        EditorTab tab,
        IReadOnlyList<GitMergeConflictBlock> conflicts)
    {
        int activeIdx = 0;
        int cursorLine = tab.Selections.Count > 0 ? tab.Selections[0].PositionLineNumber : 1;
        for (int i = 0; i < conflicts.Count; i++)
        {
            if (cursorLine >= conflicts[i].StartLine && cursorLine <= conflicts[i].EndLine)
            {
                activeIdx = conflicts[i].Index;
                break;
            }
        }

        var acceptCurrent = CreateConflictActionButton(
            owner.L("merge.acceptCurrent"),
            "merge-conflict-accept-current",
            () => owner.ResolveGitConflictOnUi(tab, activeIdx, GitConflictResolutionKind.AcceptCurrent));
        var acceptIncoming = CreateConflictActionButton(
            owner.L("merge.acceptIncoming"),
            "merge-conflict-accept-incoming",
            () => owner.ResolveGitConflictOnUi(tab, activeIdx, GitConflictResolutionKind.AcceptIncoming));
        var acceptBoth = CreateConflictActionButton(
            owner.L("merge.acceptBoth"),
            "merge-conflict-accept-both",
            () => owner.ResolveGitConflictOnUi(tab, activeIdx, GitConflictResolutionKind.AcceptBoth));
        var acceptAllCurrent = CreateConflictActionButton(
            owner.L("merge.acceptAllCurrent"),
            "merge-conflict-accept-all-current",
            () => owner.ResolveAllGitConflictsOnUi(tab, GitConflictResolutionKind.AcceptCurrent));
        var acceptAllIncoming = CreateConflictActionButton(
            owner.L("merge.acceptAllIncoming"),
            "merge-conflict-accept-all-incoming",
            () => owner.ResolveAllGitConflictsOnUi(tab, GitConflictResolutionKind.AcceptIncoming));

        var bar = new Div
        {
            Key = "merge-conflict-bar",
            Class = "wb-merge-conflict-bar",
            Style = "display:flex;flex-direction:row;align-items:center;flex-wrap:wrap;gap:6px;padding:4px 10px;flex-shrink:0;background:#352218;border-bottom:1px solid #6b4423;color:#f5d0a9;font-size:11px;",
            Children =
            [
                Workbench.Glyph(ArcIcons.TriangleAlert, 13),
                new Text(owner.L("merge.conflictCount", conflicts.Count))
                {
                    Style = "font-weight:600;color:#ffd8a8;",
                },
                acceptCurrent,
                acceptIncoming,
                acceptBoth,
                acceptAllCurrent,
                acceptAllIncoming,
            ],
        };
        bar.Attributes["data-slot"] = "merge-conflict-bar";
        bar.Attributes["data-conflict-count"] = conflicts.Count.ToString(CultureInfo.InvariantCulture);
        return bar;
    }

    private static Node BuildExternalConflictBar(Workbench owner, EditorTab tab)
    {
        var reloadBtn = CreateConflictActionButton(
            owner.L("editorPane.externalReload"),
            "external-conflict-reload",
            () => owner.ReloadExternalConflictOnUi(tab));
        var compareBtn = CreateConflictActionButton(
            owner.L("editorPane.externalCompare"),
            "external-conflict-compare",
            () => owner.CompareExternalConflictOnUi(tab));
        var keepBtn = CreateConflictActionButton(
            owner.L("editorPane.externalKeepLocal"),
            "external-conflict-dismiss",
            () => owner.DismissExternalConflictOnUi(tab));

        var bar = new Div
        {
            Key = "external-conflict-bar",
            Class = "wb-conflict-banner",
            Children =
            [
                Workbench.Glyph(ArcIcons.TriangleAlert, 13),
                new Text(owner.L("editorPane.externalModified"))
                {
                    Class = "wb-truncate wb-conflict-banner-text",
                },
                new Div { Class = "wb-fill" },
                reloadBtn,
                compareBtn,
                keepBtn,
            ],
        };
        bar.Attributes["data-slot"] = "external-conflict-banner";
        return bar;
    }

    private static Node BuildLargeFileReadOnlyBar(string notice)
    {
        var bar = new Div
        {
            Key = "large-file-readonly-bar",
            Class = "wb-large-file-banner",
            Children =
            [
                Workbench.Glyph(ArcIcons.Info, 13),
                new Text(notice) { Class = "wb-truncate" },
            ],
        };
        bar.Attributes["data-slot"] = "large-file-readonly-banner";
        return bar;
    }

    private Node BuildChunkedLargeFileBar(Workbench owner, EditorTab tab, LargeFileWindowState state)
    {
        var window = state.Window;
        bool busy = state.IsLoading;
        bool canPrev = window.HasPrevious && !busy;
        bool canNext = window.HasNext && !busy;

        var summaryText = owner.FormatLargeFileWindowSummaryOnUi(state);
        var summaryNode = new Text(summaryText)
        {
            Class = "wb-truncate wb-large-file-range",
        };
        summaryNode.Attributes["data-slot"] = "large-file-range";
        summaryNode.Attributes["title"] = owner.L("file.largeChunkedReadOnly");

        var startBtn = CreateLargeFileNavButton(
            owner.L("file.largeChunk.start"),
            "large-file-nav-start",
            disabled: !canPrev,
            () => owner.TriggerNavigateLargeFileStartOnUi(tab));
        var prevBtn = CreateLargeFileNavButton(
            owner.L("file.largeChunk.prev"),
            "large-file-nav-prev",
            disabled: !canPrev,
            () => owner.TriggerNavigateLargeFilePreviousOnUi(tab));
        var nextBtn = CreateLargeFileNavButton(
            owner.L("file.largeChunk.next"),
            "large-file-nav-next",
            disabled: !canNext,
            () => owner.TriggerNavigateLargeFileNextOnUi(tab));
        var endBtn = CreateLargeFileNavButton(
            owner.L("file.largeChunk.end"),
            "large-file-nav-end",
            disabled: !canNext,
            () => owner.TriggerNavigateLargeFileEndOnUi(tab));

        var jumpRest = new AttributeDictionary
        {
            ["data-slot"] = "large-file-jump-input",
            ["title"] = owner.L("file.largeChunk.jumpTitle"),
            ["aria-label"] = owner.L("file.largeChunk.jumpTitle"),
        };
        var jumpInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Value = largeFileJumpInput.Value,
            Placeholder = owner.L("file.largeChunk.jumpPlaceholder"),
            Disabled = busy,
            ValueChanged = next => largeFileJumpInput.Value = next,
            OnSubmit = e => owner.TriggerNavigateLargeFileJumpInputOnUi(tab, e.Value),
            Rest = jumpRest,
        };
        var jumpInputWrap = new Div
        {
            Class = "wb-large-file-jump-wrap",
            Children = [jumpInput],
        };

        var jumpBtn = CreateLargeFileNavButton(
            owner.L("file.largeChunk.jump"),
            "large-file-nav-jump",
            disabled: busy,
            () => owner.TriggerNavigateLargeFileJumpInputOnUi(tab, largeFileJumpInput.Peek()));

        var controls = new Div
        {
            Class = "wb-large-file-nav-controls",
            Children = [startBtn, prevBtn, nextBtn, endBtn, jumpInputWrap, jumpBtn],
        };
        controls.Attributes["data-slot"] = "large-file-nav-controls";

        var bar = new Div
        {
            Key = "large-file-chunked-bar",
            Class = "wb-large-file-banner wb-large-file-chunked-banner",
            Children =
            [
                Workbench.Glyph(ArcIcons.Info, 13),
                summaryNode,
                new Div { Class = "wb-fill" },
                controls,
            ],
        };
        bar.Attributes["data-slot"] = "large-file-readonly-banner";
        bar.Attributes["data-chunked"] = "true";
        bar.Attributes["data-loading"] = busy ? "true" : "false";
        bar.Attributes["data-start-offset"] = window.StartOffset.ToString(CultureInfo.InvariantCulture);
        bar.Attributes["data-end-offset"] = window.EndOffset.ToString(CultureInfo.InvariantCulture);
        bar.Attributes["data-total-bytes"] = window.TotalBytes.ToString(CultureInfo.InvariantCulture);
        bar.Attributes["title"] = owner.L("file.largeChunkedReadOnly");
        return bar;
    }

    private static AwAUI.UI.Button CreateLargeFileNavButton(string label, string slot, bool disabled, Action onClick)
    {
        var btn = Workbench.ActionButton(
            label,
            disabled ? "wb-ext-btn wb-large-file-nav-btn wb-large-file-nav-btn-disabled" : "wb-ext-btn wb-large-file-nav-btn",
            () => { if (!disabled) onClick(); },
            new Text(label));
        btn.Disabled = disabled;
        btn.Attributes["data-slot"] = slot;
        return btn;
    }

    private static AwAUI.UI.Button CreateConflictActionButton(string label, string slot, Action onClick)
    {
        var btn = Workbench.ActionButton(label, "wb-ext-btn", onClick, new Text(label));
        btn.Style = "height:20px;padding:0 7px;font-size:11px;";
        btn.Attributes["data-slot"] = slot;
        return btn;
    }

    protected override void OnUnmount()
    {
        tab.FocusChanged -= HandleFocusChanged;
        var wb = ResolveOwnerWorkbench();
        wb?.OnEditorPaneUnmountedForPeekViewOnUi(tab);
        wb?.OnEditorPaneUnmountedForGitGutterPeekOnUi(tab);
        wb?.OnEditorPaneUnmountedForGutterBreakpointEditorOnUi(tab);
        wb?.DetachEditorPaneLanguageFeaturesOnUi(tab, this);
        wb?.OnEditorPaneUnmountForGitProOnUi(tab, this);
        if (mountedEditor is not null)
        {
            mountedEditor.GutterLineClicked -= HandleEditorGutterLineClicked;
            mountedEditor.GitChangeClicked -= HandleEditorGitChangeClicked;
        }
        tab.DetachView(mountedEditor);
        mountedEditor = null;
    }

    private sealed partial class EditorViewStateUnmountGuard(EditorPane owner) : Component
    {
        private EditorPane owner = owner;

        protected override bool CanAdoptProps(Component other) =>
            other is EditorViewStateUnmountGuard guard && ReferenceEquals(owner.Tab, guard.owner.Tab);

        protected override void AdoptProps(Component other) =>
            owner = ((EditorViewStateUnmountGuard)other).owner;

        protected override Node Build() => new Fragment();

        protected override void OnUnmount() => owner.CaptureBeforeChildUnmount();
    }
}

internal sealed partial class CursorLabel(Workbench owner, EditorTab tab) : Component
{
    protected override Node Build() =>
        new AwAUI.UI.Text(owner.L("status.lineColumn", tab.CursorLine.Value, tab.CursorColumn.Value));
}
