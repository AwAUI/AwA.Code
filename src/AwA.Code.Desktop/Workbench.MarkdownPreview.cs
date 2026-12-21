using System.Diagnostics;
using System.Text;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Markdown;
using AwAUI.UI;
using CoreTextRange = AwA.Code.Core.TextRange;

namespace AwA.Code.Desktop;

/// <summary>
/// Immutable reactive session state representing an active VS Code Official Live Markdown Preview pane.
/// </summary>
internal sealed record MarkdownPreviewSession(
    EditorTab SourceTab,
    string FilePath,
    string Title,
    bool IsSplitSide,
    long Revision,
    bool IsLiveEditor = false);

/// <summary>
/// Active minimal-region inline source editing session inside Live Markdown Editor mode.
/// </summary>
internal sealed record MarkdownInlineEditSession(
    int StartLine,
    int EndLine,
    string DraftText,
    long SessionId,
    bool HasAppliedEdit);

/// <summary>
/// Target 1-based fractional source line for scrolling <see cref="MarkdownPreviewView"/> in sync with the editor.
/// </summary>
internal readonly record struct MarkdownPreviewScrollSyncTarget(
    double SourceTopLine,
    long Revision);

/// <summary>How a Markdown Preview source-line sync surfaces the bound source editor.</summary>
internal enum MarkdownSourceReveal
{
    /// <summary>Move the source cursor/scroll only; never switch tabs (e.g. in-preview anchor links).</summary>
    SyncOnly,

    /// <summary>Bring a hidden source tab to the front of its group but keep focus in the preview.</summary>
    ShowSource,

    /// <summary>Explicit "Go to Source": activate and focus the source editor.</summary>
    GoToSource,
}

/// <summary>
/// Reactive coordinator on <see cref="Workbench"/> for VS Code Official Live Markdown Preview:
/// manages live buffer synchronization (coalesced onto the UI thread with leak-free unsubscribe),
/// source-line sync, safe internal anchor &amp; workspace-relative link navigation, and code-block copy feedback.
/// </summary>
public sealed partial class Workbench
{
    private const long MaxMarkdownLinkTargetBytes = 2 * 1024 * 1024;
    private const int MarkdownEditorScrollPollIntervalMs = 33;
    private static readonly long MarkdownScrollSyncLoopGuardTicks = Stopwatch.Frequency / 4; // 250ms echo guard

    private readonly State<MarkdownPreviewSession?> markdownPreview = new((MarkdownPreviewSession?)null);
    private readonly State<long> markdownPreviewContentRevision = new(0);
    private readonly State<string?> markdownPreviewCopiedCodeKey = new((string?)null);
    private readonly State<string?> markdownPreviewActiveAnchorSlug = new((string?)null);
    private readonly State<MarkdownPreviewScrollSyncTarget?> markdownPreviewScrollSyncTarget = new((MarkdownPreviewScrollSyncTarget?)null);
    private readonly State<MarkdownInlineEditSession?> markdownInlineEdit = new((MarkdownInlineEditSession?)null);
    private readonly Lock markdownPreviewListenerGate = new();
    private EditorDocument? attachedMarkdownPreviewBuffer;
    private Timer? markdownEditorScrollPollTimer;
    private int markdownEditorScrollPollQueued;
    private long markdownPreviewSessionRevision;
    private long markdownInlineEditSessionSeq;
    private bool applyingMarkdownInlineEditToBuffer;
    private long markdownPreviewScrollSyncRevision;
    private long suppressEditorToPreviewScrollSyncUntilTicks;
    private long suppressPreviewToEditorScrollSyncUntilTicks;
    private double lastSyncedEditorTopLine = double.NaN;
    private int lastSyncedPreviewTargetLine = -1;
    private int markdownPreviewRefreshQueued;
    private int markdownPreviewCleanupRegistered;

    internal State<MarkdownPreviewSession?> MarkdownPreviewState => markdownPreview;
    internal State<long> MarkdownPreviewContentRevisionState => markdownPreviewContentRevision;
    internal State<string?> MarkdownPreviewCopiedCodeKeyState => markdownPreviewCopiedCodeKey;
    internal State<string?> MarkdownPreviewActiveAnchorSlugState => markdownPreviewActiveAnchorSlug;
    internal State<MarkdownPreviewScrollSyncTarget?> MarkdownPreviewScrollSyncTargetState => markdownPreviewScrollSyncTarget;
    internal State<MarkdownInlineEditSession?> MarkdownInlineEditState => markdownInlineEdit;

    /// <summary>True while a Live Markdown Preview session is open in this workbench window.</summary>
    public bool IsMarkdownPreviewOpenOnUi => markdownPreview.Peek() is not null;

    /// <summary>True while the active Markdown surface is in Live Editor (minimal-region editing) mode.</summary>
    public bool IsMarkdownLiveEditorModeOnUi => markdownPreview.Peek()?.IsLiveEditor == true;

    /// <summary>Most recent 1-based source line synced from the Markdown Preview into the editor.</summary>
    public int? LastMarkdownPreviewSyncedLine { get; private set; }

    /// <summary>Most recent 1-based fractional source line scrolled into the Markdown Preview from the source editor.</summary>
    public double? LastMarkdownPreviewSyncedFromEditorLine { get; private set; }

    /// <summary>Most recent 1-based source line scrolled into the source editor from Markdown Preview scrolling.</summary>
    public int? LastMarkdownSourceSyncedFromPreviewLine { get; private set; }

    /// <summary>Most recent fenced code block text copied from the Markdown Preview.</summary>
    public string? LastMarkdownPreviewCopiedCode { get; private set; }

    /// <summary>Diagnostic visibility for verifying zero leaked buffer change listeners after close/dispose.</summary>
    internal bool HasAttachedMarkdownPreviewBufferListener
    {
        get
        {
            lock (markdownPreviewListenerGate)
                return attachedMarkdownPreviewBuffer is not null;
        }
    }

    /// <summary>
    /// Returns true when <paramref name="path"/> has a recognized Markdown file extension
    /// (<c>.md</c>, <c>.markdown</c>, <c>.mdx</c>, <c>.mkd</c>).
    /// </summary>
    public static bool IsMarkdownFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var ext = Path.GetExtension(path.Trim());
        return ext.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".mdx", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".mkd", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMarkdownPreviewSource(EditorTab tab) =>
        IsMarkdownFilePath(tab.Document.Path) ||
        string.Equals(tab.Language, "markdown", StringComparison.OrdinalIgnoreCase);

    private MarkdownPreviewSession? GetInPlaceMarkdownPreviewOnUi(EditorTab? tab) =>
        tab is not null && !wrappedByExternalSettingsHarness && comparison.Value?.Tab != tab &&
        MarkdownPreviewState.Value is { IsSplitSide: false } session && ReferenceEquals(session.SourceTab, tab)
            ? session
            : null;

    private void ReturnFromMarkdownPreviewOnUi(EditorTab tab)
    {
        if (markdownPreview.Peek() is not { IsSplitSide: false } session || !ReferenceEquals(session.SourceTab, tab))
            return;

        CloseMarkdownPreviewOnUi();
        if (!ReferenceEquals(current.Peek(), tab))
            Activate(tab);
    }

    /// <summary>
    /// Opens (or rebinds) the Live Markdown Preview or Live Markdown Editor for <paramref name="tab"/>
    /// (or the active Markdown tab). Must be invoked on the UI thread.
    /// </summary>
    internal bool OpenMarkdownPreviewOnUi(EditorTab? tab = null, bool toSide = true, bool liveEditor = false)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        var target = tab ?? current.Peek();
        if (target is null || target.Session.IsDisposed || target.Session.Buffer.IsDisposed)
            return false;

        var filePath = target.Document.Path;
        if (!IsMarkdownPreviewSource(target))
            return false;

        if (!toSide && !ReferenceEquals(current.Peek(), target))
            Activate(target);

        EnsureMarkdownPreviewCleanupRegistered();
        AttachMarkdownPreviewBufferListener(target.Session.Buffer);

        var title = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(title))
            title = "Untitled.md";

        long rev = Interlocked.Increment(ref markdownPreviewSessionRevision);
        ResetMarkdownPreviewScrollSyncState();
        markdownInlineEdit.Value = null;
        markdownPreviewActiveAnchorSlug.Value = null;
        markdownPreviewCopiedCodeKey.Value = null;
        markdownPreview.Value = new MarkdownPreviewSession(
            SourceTab: target,
            FilePath: filePath,
            Title: title,
            IsSplitSide: toSide,
            Revision: rev,
            IsLiveEditor: liveEditor);
        markdownPreviewContentRevision.Value = markdownPreviewContentRevision.Peek() + 1;

        if (toSide)
        {
            StartMarkdownEditorScrollPollTimer();
            if (target.CaptureTopVisibleLine() is { } initialTopLine && initialTopLine > 1.05)
                RequestMarkdownPreviewScrollToSourceLineOnUi(initialTopLine);
        }
        else
        {
            StopMarkdownEditorScrollPollTimer();
        }
        return true;
    }

    /// <summary>
    /// Opens the block-level Live Markdown Editor (only the selected minimal region reveals raw Markdown).
    /// </summary>
    internal bool OpenMarkdownEditorOnUi(EditorTab? tab = null, bool toSide = false) =>
        OpenMarkdownPreviewOnUi(tab, toSide: toSide, liveEditor: true);

    /// <summary>
    /// Switches the open Markdown Preview surface between Read-Only Preview and Live Editor mode in place.
    /// </summary>
    internal bool SetMarkdownPreviewLiveEditorModeOnUi(bool enabled)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        if (markdownPreview.Peek() is not { } session)
            return false;

        if (session.IsLiveEditor == enabled)
            return true;

        if (!enabled)
            markdownInlineEdit.Value = null;

        markdownPreview.Value = session with { IsLiveEditor = enabled };
        return true;
    }

    /// <summary>
    /// Opens an inline raw-Markdown editing box for the minimal 1-based line region [<paramref name="startLine"/>, <paramref name="endLine"/>].
    /// </summary>
    internal bool BeginMarkdownInlineEditOnUi(int startLine, int endLine)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        if (markdownPreview.Peek() is not { IsLiveEditor: true } session)
            return false;

        var tab = session.SourceTab;
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || tab.Session.Buffer.IsReadOnly)
            return false;

        var region = MarkdownBlockEditor.ExtractRegion(GetMarkdownPreviewSourceTextOnUi(), startLine, endLine);
        long editId = Interlocked.Increment(ref markdownInlineEditSessionSeq);
        markdownInlineEdit.Value = new MarkdownInlineEditSession(
            StartLine: region.StartLine,
            EndLine: region.EndLine,
            DraftText: region.SourceSlice,
            SessionId: editId,
            HasAppliedEdit: false);
        return true;
    }

    /// <summary>
    /// Applies live edits from the active minimal-region inline editor straight to the bound <see cref="EditorDocument"/> buffer.
    /// </summary>
    internal bool UpdateMarkdownInlineEditDraftOnUi(string editedSlice)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        if (markdownPreview.Peek() is not { IsLiveEditor: true } session)
            return false;

        if (markdownInlineEdit.Peek() is not { } activeEdit)
            return false;

        var tab = session.SourceTab;
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || tab.Session.Buffer.IsReadOnly)
            return false;

        var buffer = tab.Session.Buffer;
        var replacement = MarkdownBlockEditor.ComputeLineRangeReplacement(
            buffer.GetText(),
            activeEdit.StartLine,
            activeEdit.EndLine,
            editedSlice);

        if (replacement.HasChange)
        {
            var edit = new EditorDocumentEdit(
                replacement.StartLine,
                replacement.StartColumn,
                replacement.EndLine,
                replacement.EndColumn,
                replacement.ReplacementText);
            var batch = new EditorDocumentEditBatch(buffer.Version, [edit])
            {
                UndoStopBefore = !activeEdit.HasAppliedEdit,
                UndoStopAfter = false,
                Source = "markdown.liveEditor",
            };

            applyingMarkdownInlineEditToBuffer = true;
            try
            {
                var applyResult = buffer.ApplyEdits(batch);
                if (!applyResult.Applied)
                    return false;
            }
            finally
            {
                applyingMarkdownInlineEditToBuffer = false;
            }

            markdownInlineEdit.Value = activeEdit with
            {
                EndLine = replacement.NewEndLine,
                DraftText = editedSlice ?? string.Empty,
                HasAppliedEdit = true,
            };
            markdownPreviewContentRevision.Value = markdownPreviewContentRevision.Peek() + 1;
            return true;
        }

        if (!string.Equals(activeEdit.DraftText, editedSlice ?? string.Empty, StringComparison.Ordinal))
        {
            markdownInlineEdit.Value = activeEdit with { DraftText = editedSlice ?? string.Empty };
        }
        return true;
    }

    /// <summary>
    /// Finishes the active minimal-region inline editing session and restores rich preview rendering for that block.
    /// </summary>
    internal void CommitMarkdownInlineEditOnUi()
    {
        if (markdownInlineEdit.Peek() is null)
            return;

        markdownInlineEdit.Value = null;
        markdownPreviewContentRevision.Value = markdownPreviewContentRevision.Peek() + 1;
    }

    /// <summary>
    /// Toggles a GFM task list checkbox (<c>[ ]</c> ↔ <c>[x]</c>) at 1-based <paramref name="lineNumber"/> directly in the source buffer.
    /// </summary>
    internal bool ToggleMarkdownTaskCheckboxOnUi(int lineNumber)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        if (markdownPreview.Peek() is not { } session)
            return false;

        var tab = session.SourceTab;
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || tab.Session.Buffer.IsReadOnly)
            return false;

        var buffer = tab.Session.Buffer;
        var toggle = MarkdownBlockEditor.ComputeTaskCheckboxToggle(buffer.GetText(), lineNumber);
        if (!toggle.HasChange)
            return false;

        var batch = new EditorDocumentEditBatch(
            buffer.Version,
            [new EditorDocumentEdit(toggle.StartLine, toggle.StartColumn, toggle.EndLine, toggle.EndColumn, toggle.ReplacementText)])
        {
            UndoStopBefore = true,
            UndoStopAfter = true,
            Source = "markdown.taskToggle",
        };

        var result = buffer.ApplyEdits(batch);
        if (result.Applied)
            markdownPreviewContentRevision.Value = markdownPreviewContentRevision.Peek() + 1;
        return result.Applied;
    }

    /// <summary>
    /// Appends a new blank-line-separated block at the end of the Markdown document and opens inline editing on it.
    /// </summary>
    internal bool AppendAndEditMarkdownBlockOnUi()
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        if (markdownPreview.Peek() is not { IsLiveEditor: true } session)
            return false;

        var tab = session.SourceTab;
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || tab.Session.Buffer.IsReadOnly)
            return false;

        var buffer = tab.Session.Buffer;
        var currentText = buffer.GetText();
        if (string.IsNullOrEmpty(currentText))
            return BeginMarkdownInlineEditOnUi(1, 1);

        var (replacement, blockStart, blockEnd) = MarkdownBlockEditor.ComputeAppendBlock(currentText, string.Empty);
        if (replacement.HasChange)
        {
            var batch = new EditorDocumentEditBatch(
                buffer.Version,
                [new EditorDocumentEdit(replacement.StartLine, replacement.StartColumn, replacement.EndLine, replacement.EndColumn, replacement.ReplacementText)])
            {
                UndoStopBefore = true,
                UndoStopAfter = true,
                Source = "markdown.liveEditor",
            };

            applyingMarkdownInlineEditToBuffer = true;
            try
            {
                var applyResult = buffer.ApplyEdits(batch);
                if (!applyResult.Applied)
                    return false;
            }
            finally
            {
                applyingMarkdownInlineEditToBuffer = false;
            }
        }

        markdownPreviewContentRevision.Value = markdownPreviewContentRevision.Peek() + 1;
        return BeginMarkdownInlineEditOnUi(blockStart, blockEnd);
    }

    /// <summary>
    /// Toggles the Live Markdown Preview open or closed on the UI thread.
    /// </summary>
    internal void ToggleMarkdownPreviewOnUi(bool toSide = true)
    {
        if (markdownPreview.Peek() is not null)
        {
            CloseMarkdownPreviewOnUi();
            return;
        }

        OpenMarkdownPreviewOnUi(tab: null, toSide: toSide);
    }

    /// <summary>
    /// Closes the active Live Markdown Preview and detaches its buffer listener cleanly.
    /// </summary>
    internal void CloseMarkdownPreviewOnUi()
    {
        DetachMarkdownPreviewBufferListener();
        Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);
        ResetMarkdownPreviewScrollSyncState();

        if (markdownPreviewActiveAnchorSlug.Peek() is not null)
            markdownPreviewActiveAnchorSlug.Value = null;
        if (markdownPreviewCopiedCodeKey.Peek() is not null)
            markdownPreviewCopiedCodeKey.Value = null;
        if (markdownPreviewScrollSyncTarget.Peek() is not null)
            markdownPreviewScrollSyncTarget.Value = null;
        if (markdownInlineEdit.Peek() is not null)
            markdownInlineEdit.Value = null;
        if (markdownPreview.Peek() is not null)
            markdownPreview.Value = null;
    }

    internal bool IsActiveSplitMarkdownPreviewSourceOnUi(EditorTab tab) =>
        !IsTeardownStarted &&
        WindowScope.IsActive &&
        markdownPreview.Peek() is { IsSplitSide: true } session &&
        ReferenceEquals(session.SourceTab, tab);

    internal int GetMarkdownPreviewSourceLineCountOnUi()
    {
        if (markdownPreview.Peek() is not { } session)
            return 1;

        var tab = session.SourceTab;
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return 1;

        try
        {
            return Math.Max(1, tab.Session.Buffer.LineCount);
        }
        catch (ObjectDisposedException)
        {
            return 1;
        }
    }

    internal bool IsMarkdownPreviewToEditorScrollSyncSuppressedOnUi() =>
        Stopwatch.GetTimestamp() < suppressPreviewToEditorScrollSyncUntilTicks;

    internal void MarkProgrammaticMarkdownPreviewScrollOnUi()
    {
        suppressPreviewToEditorScrollSyncUntilTicks = Stopwatch.GetTimestamp() + MarkdownScrollSyncLoopGuardTicks;
    }

    /// <summary>
    /// Syncs the open split Markdown Preview's vertical scroll position to match the source editor's
    /// current top visible line (editor → preview direction).
    /// </summary>
    internal bool SyncMarkdownPreviewToSourceEditorViewportOnUi(EditorTab sourceTab, bool force = false)
    {
        if (!IsActiveSplitMarkdownPreviewSourceOnUi(sourceTab))
            return false;

        if (!force && Stopwatch.GetTimestamp() < suppressEditorToPreviewScrollSyncUntilTicks)
            return false;

        if (sourceTab.CaptureTopVisibleLine() is not { } topLine)
            return false;

        if (!force && !double.IsNaN(lastSyncedEditorTopLine) && Math.Abs(topLine - lastSyncedEditorTopLine) < 0.05)
            return false;

        RequestMarkdownPreviewScrollToSourceLineOnUi(topLine);
        return true;
    }

    /// <summary>
    /// Requests the active Markdown Preview to scroll to 1-based fractional <paramref name="sourceTopLine"/>.
    /// </summary>
    internal void RequestMarkdownPreviewScrollToSourceLineOnUi(double sourceTopLine)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || markdownPreview.Peek() is null)
            return;

        int lineCount = GetMarkdownPreviewSourceLineCountOnUi();
        double clampedLine = Math.Clamp(double.IsFinite(sourceTopLine) ? sourceTopLine : 1.0, 1.0, lineCount);
        lastSyncedEditorTopLine = clampedLine;
        LastMarkdownPreviewSyncedFromEditorLine = clampedLine;
        suppressPreviewToEditorScrollSyncUntilTicks = Stopwatch.GetTimestamp() + MarkdownScrollSyncLoopGuardTicks;
        long rev = Interlocked.Increment(ref markdownPreviewScrollSyncRevision);
        markdownPreviewScrollSyncTarget.Value = new MarkdownPreviewScrollSyncTarget(clampedLine, rev);
    }

    /// <summary>
    /// Scrolls the bound source Markdown editor viewport to match the Markdown Preview's vertical scroll
    /// position without moving cursor selections or stealing focus (preview → editor direction).
    /// </summary>
    internal bool SyncSourceEditorScrollFromMarkdownPreviewOnUi(double sourceLine, bool force = false)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return false;

        if (markdownPreview.Peek() is not { IsSplitSide: true } session)
            return false;

        if (!force && Stopwatch.GetTimestamp() < suppressPreviewToEditorScrollSyncUntilTicks)
            return false;

        var sourceTab = session.SourceTab;
        if (sourceTab.Session.IsDisposed || sourceTab.Session.Buffer.IsDisposed)
            return false;

        int lineCount = Math.Max(1, sourceTab.Session.Buffer.LineCount);
        int targetLine = Math.Clamp(
            (int)Math.Round(double.IsFinite(sourceLine) ? sourceLine : 1.0),
            1,
            lineCount);

        if (!force && targetLine == lastSyncedPreviewTargetLine)
            return false;

        lastSyncedPreviewTargetLine = targetLine;
        LastMarkdownSourceSyncedFromPreviewLine = targetLine;
        suppressEditorToPreviewScrollSyncUntilTicks = Stopwatch.GetTimestamp() + MarkdownScrollSyncLoopGuardTicks;
        return sourceTab.RevealLineAtTopForScrollSync(targetLine);
    }

    private void ResetMarkdownPreviewScrollSyncState()
    {
        StopMarkdownEditorScrollPollTimer();
        suppressEditorToPreviewScrollSyncUntilTicks = 0;
        suppressPreviewToEditorScrollSyncUntilTicks = 0;
        lastSyncedEditorTopLine = double.NaN;
        lastSyncedPreviewTargetLine = -1;
    }

    private void StartMarkdownEditorScrollPollTimer()
    {
        lock (markdownPreviewListenerGate)
        {
            if (markdownEditorScrollPollTimer is not null)
                return;

            markdownEditorScrollPollTimer = new Timer(
                static state => ((Workbench)state!).OnMarkdownEditorScrollPollTick(),
                this,
                MarkdownEditorScrollPollIntervalMs,
                MarkdownEditorScrollPollIntervalMs);
        }
    }

    private void StopMarkdownEditorScrollPollTimer()
    {
        Timer? timer;
        lock (markdownPreviewListenerGate)
        {
            timer = markdownEditorScrollPollTimer;
            markdownEditorScrollPollTimer = null;
        }

        Interlocked.Exchange(ref markdownEditorScrollPollQueued, 0);
        if (timer is not null)
        {
            try { timer.Dispose(); }
            catch { }
        }
    }

    private void OnMarkdownEditorScrollPollTick()
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        if (Interlocked.CompareExchange(ref markdownEditorScrollPollQueued, 1, 0) != 0)
            return;

        long capturedEpoch = uiDispatcher.CurrentEpoch;
        if (!PostForEpoch(
                capturedEpoch,
                PollMarkdownSourceEditorScrollOnUi,
                DiagnosticCategories.Window,
                "markdown_preview.editor_scroll_poll"))
        {
            Interlocked.Exchange(ref markdownEditorScrollPollQueued, 0);
        }
    }

    private void PollMarkdownSourceEditorScrollOnUi()
    {
        Interlocked.Exchange(ref markdownEditorScrollPollQueued, 0);
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (markdownPreview.Peek() is not { IsSplitSide: true } session)
            return;

        SyncMarkdownPreviewToSourceEditorViewportOnUi(session.SourceTab);
    }

    /// <summary>
    /// Reveals and centers 1-based <paramref name="lineNumber"/> inside the preview's bound source editor.
    /// <paramref name="reveal"/> controls whether a hidden source tab is brought to the front first.
    /// </summary>
    internal void SyncMarkdownPreviewSourceLineOnUi(
        int lineNumber,
        MarkdownSourceReveal reveal = MarkdownSourceReveal.SyncOnly)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (markdownPreview.Peek() is not { } session)
            return;

        var sourceTab = session.SourceTab;
        if (sourceTab.Session.IsDisposed || sourceTab.Session.Buffer.IsDisposed)
            return;

        int lineCount = Math.Max(1, sourceTab.Session.Buffer.LineCount);
        int clampedLine = Math.Clamp(lineNumber, 1, lineCount);
        LastMarkdownPreviewSyncedLine = clampedLine;

        if (reveal != MarkdownSourceReveal.SyncOnly)
            BringMarkdownPreviewSourceToFrontOnUi(session, focusEditor: reveal == MarkdownSourceReveal.GoToSource);

        var applied = sourceTab.ApplySelections(
            [ExtensionSelection.Collapsed(clampedLine, 1)],
            source: "markdown.preview");
        extensions.NotifyTabSelectionsChanged(sourceTab, applied, "markdown.preview");

        sourceTab.RevealLineInCenter(clampedLine);
        if (reveal == MarkdownSourceReveal.GoToSource)
            sourceTab.View?.FocusEditor();
    }

    /// <summary>
    /// Makes a side-by-side preview's source tab the visible tab of its editor group. An in-place
    /// preview already occupies its source tab, so it is left untouched.
    /// </summary>
    private void BringMarkdownPreviewSourceToFrontOnUi(MarkdownPreviewSession session, bool focusEditor)
    {
        var sourceTab = session.SourceTab;
        if (!session.IsSplitSide || !tabs.Peek().Contains(sourceTab))
            return;

        if (focusEditor)
        {
            if (!ReferenceEquals(current.Peek(), sourceTab))
                Activate(sourceTab);
        }
        else if (!ReferenceEquals(sourceTab.Group.Selected.Peek(), sourceTab))
        {
            FocusOrSelectTab(sourceTab, sourceTab.Group, preserveFocus: true);
        }
    }

    /// <summary>
    /// Navigates a Markdown Preview link: resolves internal <c>#slug</c> heading anchors directly
    /// and opens safe workspace-relative file links in <see cref="Workbench"/> via
    /// <see cref="ShowDocumentFromExtensionCoreAsync"/>.
    /// </summary>
    internal async Task<bool> OpenMarkdownPreviewLinkAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !WindowScope.IsActive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        var trimmed = url.Trim();

        // 1. Internal `#slug` anchor within the current previewed Markdown document.
        if (trimmed.StartsWith('#'))
        {
            var rawFragment = trimmed[1..];
            string decodedFragment;
            try { decodedFragment = Uri.UnescapeDataString(rawFragment).Trim(); }
            catch { decodedFragment = rawFragment.Trim(); }

            if (string.IsNullOrEmpty(decodedFragment))
                return false;

            if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
                return NavigateToMarkdownPreviewAnchorOnUi(decodedFragment);

            return await InvokeOnUiAsync(() => NavigateToMarkdownPreviewAnchorOnUi(decodedFragment), ct)
                .ConfigureAwait(false);
        }

        // 2. External links: report safely without spawning OS browser processes in tests/desktop.
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            {
                ShowNotificationOnUi(NotificationSeverity.Info, L("mdPreview.externalLink", trimmed), source: L("mdPreview.source"));
            }
            else
            {
                Post(() => ShowNotificationOnUi(NotificationSeverity.Info, L("mdPreview.externalLink", trimmed), source: L("mdPreview.source")));
            }
            return false;
        }

        // 3. Reject any other explicit URI scheme (javascript:, data:, file:, etc.).
        if (HasExplicitUriScheme(trimmed))
            return false;

        // 4. Relative workspace / sibling file link with optional `#anchor` and `?query`.
        var (sourceFilePath, workspaceRoot) = await CaptureMarkdownLinkContextAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(sourceFilePath))
            return false;

        string pathPart = trimmed;
        string? fragment = null;

        int hashIdx = pathPart.IndexOf('#');
        if (hashIdx >= 0)
        {
            fragment = pathPart[(hashIdx + 1)..];
            pathPart = pathPart[..hashIdx];
        }

        int queryIdx = pathPart.IndexOf('?');
        if (queryIdx >= 0)
            pathPart = pathPart[..queryIdx];

        if (string.IsNullOrWhiteSpace(pathPart))
            return false;

        string decodedPath;
        try { decodedPath = Uri.UnescapeDataString(pathPart); }
        catch { return false; }

        if (string.IsNullOrWhiteSpace(decodedPath) || Path.IsPathRooted(decodedPath))
            return false;

        var sourceDir = Path.GetDirectoryName(sourceFilePath);
        if (string.IsNullOrWhiteSpace(sourceDir))
            return false;

        string normalizedRelative = decodedPath.Replace('/', Path.DirectorySeparatorChar);
        string candidateFullPath;
        try
        {
            candidateFullPath = Path.GetFullPath(Path.Combine(sourceDir, normalizedRelative));
        }
        catch
        {
            return false;
        }

        // Never escape outside the workspace boundary (or source directory if no workspace root is active).
        string? boundaryRoot = ResolveSafeMarkdownLinkBoundary(sourceDir, workspaceRoot);
        if (string.IsNullOrWhiteSpace(boundaryRoot) || !IsPathWithinDirectory(candidateFullPath, boundaryRoot))
            return false;

        if (!File.Exists(candidateFullPath))
            return false;

        CoreTextRange? targetSelection = null;
        if (!string.IsNullOrWhiteSpace(fragment) && IsMarkdownFilePath(candidateFullPath))
        {
            int? headingLine = TryFindHeadingLineInFile(candidateFullPath, fragment);
            if (headingLine is { } line)
                targetSelection = new CoreTextRange(line, 1, line, 1);
        }

        var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(candidateFullPath));
        var openedTab = await ShowDocumentFromExtensionCoreAsync(
            canonicalUri,
            viewColumn: null,
            preserveFocus: false,
            selection: targetSelection,
            cancellation: ct).ConfigureAwait(false);

        return openedTab is not null;
    }

    /// <summary>
    /// Fires a tracked async link navigation from a UI click handler in <see cref="MarkdownPreviewView"/>.
    /// </summary>
    internal void TriggerOpenMarkdownPreviewLinkFromUi(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "markdown_preview.open_link",
            OpenMarkdownPreviewLinkSafeAsync(url),
            WorkspaceEpoch);
    }

    /// <summary>
    /// Copies a Markdown fenced code block to the clipboard and records copy feedback safely.
    /// </summary>
    internal void CopyMarkdownCodeBlockOnUi(string code) =>
        CopyMarkdownCodeBlockOnUi(code, blockKey: null);

    internal void CopyMarkdownCodeBlockOnUi(string code, string? blockKey)
    {
        var text = code ?? string.Empty;
        LastCopiedClipboardText = text;
        LastMarkdownPreviewCopiedCode = text;
        markdownPreviewCopiedCodeKey.Value = blockKey ?? text;

        try
        {
            if (Root?.Input.Clipboard is { } clipboard)
                _ = clipboard.SetTextAsync(text);
        }
        catch
        {
            // Headless test hosts may not expose a native OS clipboard.
        }

        if (!IsTeardownStarted && WindowScope.IsActive)
        {
            ShowNotificationOnUi(
                NotificationSeverity.Info,
                L("mdPreview.codeCopied"),
                source: L("mdPreview.source"));
        }
    }

    /// <summary>
    /// Disposes Markdown Preview subscriptions and clears preview state (called on teardown or tab close).
    /// </summary>
    internal void DisposeMarkdownPreviewOnUi() => CloseMarkdownPreviewOnUi();

    internal void OnTabClosedForMarkdownPreviewOnUi(EditorTab closedTab)
    {
        if (markdownPreview.Peek() is { } session && ReferenceEquals(session.SourceTab, closedTab))
            CloseMarkdownPreviewOnUi();
    }

    /// <summary>
    /// Returns the live source text of the currently previewed Markdown tab on the UI thread.
    /// </summary>
    internal string GetMarkdownPreviewSourceTextOnUi()
    {
        if (markdownPreview.Peek() is not { } session)
            return string.Empty;

        var tab = session.SourceTab;
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return string.Empty;

        try
        {
            return tab.Session.Buffer.GetText();
        }
        catch (ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    private void EnsureMarkdownPreviewCleanupRegistered()
    {
        if (Interlocked.Exchange(ref markdownPreviewCleanupRegistered, 1) == 0)
            WindowScope.RegisterCleanup(DisposeMarkdownPreviewOnTeardown, "markdown_preview");
    }

    private void DisposeMarkdownPreviewOnTeardown()
    {
        DetachMarkdownPreviewBufferListener();
        Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);
        ResetMarkdownPreviewScrollSyncState();

        if (uiDispatcher.CheckAccess())
        {
            if (markdownPreviewActiveAnchorSlug.Peek() is not null)
                markdownPreviewActiveAnchorSlug.Value = null;
            if (markdownPreviewCopiedCodeKey.Peek() is not null)
                markdownPreviewCopiedCodeKey.Value = null;
            if (markdownPreviewScrollSyncTarget.Peek() is not null)
                markdownPreviewScrollSyncTarget.Value = null;
            if (markdownInlineEdit.Peek() is not null)
                markdownInlineEdit.Value = null;
            if (markdownPreview.Peek() is not null)
                markdownPreview.Value = null;
        }
    }

    private void AttachMarkdownPreviewBufferListener(EditorDocument buffer)
    {
        lock (markdownPreviewListenerGate)
        {
            if (ReferenceEquals(attachedMarkdownPreviewBuffer, buffer))
                return;

            if (attachedMarkdownPreviewBuffer is { } previous)
            {
                try { previous.ContentChanged -= OnMarkdownPreviewBufferContentChanged; }
                catch { }
                attachedMarkdownPreviewBuffer = null;
            }

            if (!buffer.IsDisposed)
            {
                buffer.ContentChanged += OnMarkdownPreviewBufferContentChanged;
                attachedMarkdownPreviewBuffer = buffer;
            }
        }
    }

    private void DetachMarkdownPreviewBufferListener()
    {
        EditorDocument? previous;
        lock (markdownPreviewListenerGate)
        {
            previous = attachedMarkdownPreviewBuffer;
            attachedMarkdownPreviewBuffer = null;
        }

        if (previous is not null)
        {
            try { previous.ContentChanged -= OnMarkdownPreviewBufferContentChanged; }
            catch { }
        }
    }

    private void OnMarkdownPreviewBufferContentChanged(EditorDocumentContentChangedEvent _)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (!HasAttachedMarkdownPreviewBufferListener)
            return;

        if (Interlocked.CompareExchange(ref markdownPreviewRefreshQueued, 1, 0) != 0)
            return;

        if (uiDispatcher.IsAlive)
        {
            long capturedEpoch = uiDispatcher.CurrentEpoch;
            if (!PostForEpoch(
                    capturedEpoch,
                    FlushPendingMarkdownPreviewRefreshOnUi,
                    DiagnosticCategories.Window,
                    "markdown_preview.content_refresh"))
            {
                Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);
            }
        }
        else if (uiDispatcher.CheckAccess())
        {
            FlushPendingMarkdownPreviewRefreshOnUi();
        }
        else
        {
            Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);
        }
    }

    private void FlushPendingMarkdownPreviewRefreshOnUi()
    {
        Interlocked.Exchange(ref markdownPreviewRefreshQueued, 0);

        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (markdownPreview.Peek() is not { } session)
            return;

        if (session.SourceTab.Session.IsDisposed || session.SourceTab.Session.Buffer.IsDisposed)
        {
            CloseMarkdownPreviewOnUi();
            return;
        }

        EditorDocument? attached;
        lock (markdownPreviewListenerGate)
            attached = attachedMarkdownPreviewBuffer;

        if (!ReferenceEquals(attached, session.SourceTab.Session.Buffer))
            return;

        if (!applyingMarkdownInlineEditToBuffer && markdownInlineEdit.Peek() is { } activeEdit)
        {
            // External edit (e.g. from split source editor or Undo/Redo) while inline edit was open:
            // close the stale inline region so the updated Markdown renders accurately.
            var refreshed = MarkdownBlockEditor.ExtractRegion(
                GetMarkdownPreviewSourceTextOnUi(),
                activeEdit.StartLine,
                activeEdit.EndLine);
            if (!string.Equals(refreshed.SourceSlice, activeEdit.DraftText, StringComparison.Ordinal))
                markdownInlineEdit.Value = null;
        }

        markdownPreviewContentRevision.Value = markdownPreviewContentRevision.Peek() + 1;
    }

    private bool NavigateToMarkdownPreviewAnchorOnUi(string fragment)
    {
        if (markdownPreview.Peek() is null)
            return false;

        var ast = MarkdownBlockParser.Parse(GetMarkdownPreviewSourceTextOnUi());
        var normalizedTarget = MarkdownBlockParser.CreateSlug(fragment);

        MarkdownHeadingBlock? matched = null;
        for (int i = 0; i < ast.Headings.Count; i++)
        {
            var h = ast.Headings[i];
            if (string.Equals(h.Slug, fragment, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(h.Slug, normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                matched = h;
                break;
            }
        }

        if (matched is null)
            return false;

        markdownPreviewActiveAnchorSlug.Value = matched.Slug;
        RequestMarkdownPreviewScrollToSourceLineOnUi(matched.SourceStartLine);
        SyncMarkdownPreviewSourceLineOnUi(matched.SourceStartLine);
        return true;
    }

    private async Task<(string? SourceFilePath, string? WorkspaceRoot)> CaptureMarkdownLinkContextAsync(CancellationToken ct)
    {
        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            return (markdownPreview.Peek()?.FilePath, WorkspaceFolderPath);

        return await InvokeOnUiAsync(
            () => (markdownPreview.Peek()?.FilePath, WorkspaceFolderPath),
            ct).ConfigureAwait(false);
    }

    private async Task OpenMarkdownPreviewLinkSafeAsync(string url)
    {
        try
        {
            await OpenMarkdownPreviewLinkAsync(url, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Window,
                "markdown_preview.open_link_failed",
                ex,
                WindowId.Value,
                WorkspaceEpoch);
        }
    }

    private static bool HasExplicitUriScheme(string value)
    {
        int colon = value.IndexOf(':');
        if (colon <= 0)
            return false;

        // Avoid treating Windows drive letters (`C:\...`) as a URI scheme; rooted paths are rejected separately.
        if (colon == 1 && char.IsAsciiLetter(value[0]))
            return false;

        if (!char.IsAsciiLetter(value[0]))
            return false;

        for (int i = 1; i < colon; i++)
        {
            char c = value[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
                return false;
        }

        return true;
    }

    private static string? ResolveSafeMarkdownLinkBoundary(string sourceDir, string? workspaceRoot)
    {
        try
        {
            var normalizedSourceDir = Path.GetFullPath(sourceDir);
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var normalizedWs = Path.GetFullPath(workspaceRoot);
                if (IsPathWithinDirectory(normalizedSourceDir, normalizedWs))
                    return normalizedWs;
            }

            return normalizedSourceDir;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPathWithinDirectory(string candidatePath, string directoryPath)
    {
        try
        {
            var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));

            if (Documents.PathComparer.Equals(fullCandidate, fullDir))
                return true;

            var dirWithSep = fullDir + Path.DirectorySeparatorChar;
            return fullCandidate.StartsWith(dirWithSep,
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static int? TryFindHeadingLineInFile(string filePath, string fragment)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length > MaxMarkdownLinkTargetBytes)
                return null;

            string decoded;
            try { decoded = Uri.UnescapeDataString(fragment).Trim(); }
            catch { decoded = fragment.Trim(); }

            var text = File.ReadAllText(filePath, Encoding.UTF8);
            var ast = MarkdownBlockParser.Parse(text);
            var normalizedTarget = MarkdownBlockParser.CreateSlug(decoded);

            for (int i = 0; i < ast.Headings.Count; i++)
            {
                var h = ast.Headings[i];
                if (string.Equals(h.Slug, decoded, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(h.Slug, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                {
                    return h.SourceStartLine;
                }
            }
        }
        catch
        {
        }

        return null;
    }
}
